using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using CaptionBridge.Core.Learning;

namespace CaptionBridge.App;

/// <summary>
/// "Thêm từ vựng": shows a word before it goes to the vocabulary notebook, so the user can check and
/// edit every field. Nothing is saved here: <see cref="Result"/> is the edited entry when the user
/// clicked Add (ShowDialog() == true), otherwise null.
/// </summary>
public partial class AddWordWindow : Window
{
    public sealed record PosChip(string Key, string Label);

    /// <summary>Parts of speech in display order; the keys are the ones the notebooks store.</summary>
    public static readonly IReadOnlyList<PosChip> PartsOfSpeech = new PosChip[]
    {
        new("noun", "Danh từ"), new("verb", "Động từ"), new("adjective", "Tính từ"), new("adverb", "Trạng từ"),
        new("pronoun", "Đại từ"), new("preposition", "Giới từ"), new("conjunction", "Liên từ"),
        new("interjection", "Thán từ"), new("numeral", "Số từ"), new("phrase", "Cụm từ"), new("other", "Khác"),
    };

    private const string AutofillHintText = "Nhấn Enter hoặc \"Tự động điền\" — AI điền phát âm, nghĩa, ví dụ và mẹo nhớ.";


    /// <summary>The "add to the video list" choice is kept while the app runs, as on Hanzilingo.</summary>
    private static bool _lastVideoChoice;

    private readonly VocabularyEntry _original;
    private readonly IWordAutofill? _autofill;
    private readonly bool _canQueueVideo;
    private readonly CancellationTokenSource _closed = new();
    private List<PosChip> _chips;
    private string _filledFor;   // the word the fields on screen belong to
    private bool _filling;

    public VocabularyEntry? Result { get; private set; }

    /// <summary>The user ticked "Thêm vào danh sách tạo video" (only when the notebook has such a list).</summary>
    public bool AddToVideoQueue { get; private set; }

    /// <param name="notebookName">Where the word will be saved, shown under the title.</param>
    /// <param name="autofill">Fills the fields with AI; null when no API key is set.</param>
    /// <param name="canQueueVideo">The notebook has a video list (Hanzilingo).</param>
    public AddWordWindow(VocabularyEntry entry, string notebookName, IWordAutofill? autofill, bool canQueueVideo)
    {
        InitializeComponent();
        Theme.Track(this);
        _original = entry;
        _autofill = autofill;
        _canQueueVideo = canQueueVideo;
        _filledFor = Normalize(entry.Word);
        Subtitle.Text = $"Kiểm tra và sửa lại nếu cần, rồi bấm Thêm. Sổ từ: {notebookName}";

        WordBox.Text = entry.Word;
        IpaBox.Text = entry.Ipa;
        MeaningBox.Text = entry.Meaning;
        CategoryBox.Text = entry.Category.Length > CategoryBox.MaxLength ? entry.Category[..CategoryBox.MaxLength] : entry.Category;
        ExampleBox.Text = entry.Example;
        ExampleViBox.Text = entry.ExampleVi;
        NoteBox.Text = entry.Note;

        _chips = PartsOfSpeech.ToList();
        PosList.ItemsSource = _chips;
        SelectPos(entry.Pos);

        VideoCheck.IsEnabled = canQueueVideo;
        VideoCheck.IsChecked = canQueueVideo && _lastVideoChoice;
        VideoCheck.ToolTip = canQueueVideo
            ? "Sau khi lưu, đưa từ này vào danh sách tạo video trên Hanzilingo"
            : "Chỉ dùng được khi sổ từ là Hanzilingo (lưu token Hanzilingo trong Settings)";

        ShowHint(autofill != null ? AutofillHintText : "Tự động điền cần Anthropic API key (khay → Settings).", error: false);
        UpdateButtons();
        Loaded += (_, _) =>
        {
            WordBox.Focus();
            WordBox.CaretIndex = WordBox.Text.Length;
        };
        Closed += (_, _) => _closed.Cancel();
    }

    private static string Normalize(string word) => word.Trim().ToLowerInvariant();

    private void SelectPos(string pos)
    {
        var chip = _chips.FirstOrDefault(c => c.Key.Equals(pos, StringComparison.OrdinalIgnoreCase));
        if (chip == null && pos.Length > 0)
        {
            // Unknown value: keep it as its own chip.
            _chips = _chips.Append(chip = new PosChip(pos, pos)).ToList();
            PosList.ItemsSource = _chips;
        }
        PosList.SelectedItem = chip;
    }

    private void ShowHint(string text, bool error)
    {
        AutofillHint.Text = text;
        AutofillHint.SetResourceReference(TextBlock.ForegroundProperty, error ? Theme.Danger : Theme.Muted);
    }

    private void OnRequiredChanged(object sender, TextChangedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        if (AddButton == null || AutofillButton == null) return; // raised while the XAML is still loading
        var hasWord = WordBox.Text.Trim().Length > 0;
        AddButton.IsEnabled = !_filling && hasWord && MeaningBox.Text.Trim().Length > 0;
        AutofillButton.IsEnabled = !_filling && hasWord && _autofill != null;
    }

    /// <summary>Clicking the selected chip again clears it (part of speech is optional).</summary>
    private void OnPosMouseDown(object sender, MouseButtonEventArgs e)
    {
        for (var d = e.OriginalSource as DependencyObject; d != null && d != PosList; d = VisualTreeHelper.GetParent(d))
        {
            if (d is not ListBoxItem { IsSelected: true }) continue;
            PosList.SelectedItem = null;
            e.Handled = true;
            return;
        }
    }

    private void OnWordKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
        e.Handled = true;
        if (AutofillButton.IsEnabled) OnAutofill(sender, e);
    }

    /// <summary>
    /// "Tự động điền". For the word the fields already belong to, only empty fields are filled, so nothing
    /// the user (or the sentence analysis) wrote is lost. After the word was changed, the fields describe
    /// another word and are all replaced.
    /// </summary>
    private async void OnAutofill(object sender, RoutedEventArgs e)
    {
        if (_autofill == null || _filling) return;
        var word = WordBox.Text.Trim();
        if (word.Length == 0) return;
        var replace = Normalize(word) != _filledFor;
        var sentence = ExampleBox.Text.Contains(word, StringComparison.OrdinalIgnoreCase) ? ExampleBox.Text.Trim() : "";

        _filling = true;
        AutofillButton.Content = "Đang điền…";
        ShowHint(AutofillHintText, error: false);
        UpdateButtons();
        try
        {
            var info = await _autofill.AutofillAsync(word, sentence, _closed.Token);
            if (Normalize(WordBox.Text) != Normalize(word)) return; // the word was edited meanwhile

            if (replace || IpaBox.Text.Trim().Length == 0) IpaBox.Text = info.Ipa;
            if (replace || MeaningBox.Text.Trim().Length == 0) MeaningBox.Text = info.Meaning;
            if ((replace || PosList.SelectedItem == null) && info.Pos.Length > 0) SelectPos(info.Pos);
            // An example that contains the word is still a good one: keep it, even for a changed word.
            if (info.Example.Length > 0 && (ExampleBox.Text.Trim().Length == 0 || (replace && sentence.Length == 0)))
            {
                ExampleBox.Text = info.Example;
                ExampleViBox.Text = info.ExampleVi;
            }
            if (replace || NoteBox.Text.Trim().Length == 0) NoteBox.Text = info.Memo;
            _filledFor = Normalize(word);

            if (info.Ipa.Length == 0 || info.Meaning.Length == 0)
                ShowHint("Chưa tìm được tự động hết — phần còn trống bạn nhập tay nhé.", error: true);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            return; // the dialog was closed
        }
        catch (Exception ex)
        {
            ShowHint($"Không tự động điền được: {ex.Message}", error: true);
        }
        finally
        {
            _filling = false;
            if (!_closed.IsCancellationRequested)
            {
                AutofillButton.Content = "✨ Tự động điền";
                UpdateButtons();
            }
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control && AddButton.IsEnabled)
        {
            e.Handled = true;
            OnAdd(sender, e);
        }
    }

    private void OnAdd(object sender, RoutedEventArgs e)
    {
        Result = _original with
        {
            Word = WordBox.Text.Trim(),
            Ipa = IpaBox.Text.Trim().Trim('/').Trim(),
            Pos = (PosList.SelectedItem as PosChip)?.Key ?? "",
            Meaning = MeaningBox.Text.Trim(),
            Example = ExampleBox.Text.Trim(),
            ExampleVi = ExampleBox.Text.Trim().Length == 0 ? "" : ExampleViBox.Text.Trim(),
            Category = CategoryBox.Text.Trim(),
            Note = NoteBox.Text.Trim(),
        };
        AddToVideoQueue = _canQueueVideo && VideoCheck.IsChecked == true;
        if (_canQueueVideo) _lastVideoChoice = AddToVideoQueue;
        DialogResult = true;
    }
}
