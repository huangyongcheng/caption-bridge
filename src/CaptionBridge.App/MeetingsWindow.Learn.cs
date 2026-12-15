using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CaptionBridge.Core.Learning;
using CaptionBridge.Core.Transcripts;

namespace CaptionBridge.App;

/// <summary>
/// "Learn English" tab: every caption line of the meeting as a sentence to study. Clicking one shows
/// the original, the grammar-corrected version, its words and phrases, and the grammar it uses.
/// </summary>
public partial class MeetingsWindow
{
    /// <summary>One sentence in the list.</summary>
    public sealed class LearnItem(TranscriptLine line) : Observable
    {
        private SentenceStudy? _study;

        public TranscriptLine Line { get; } = line;
        public bool IsBusy { get; set; }
        public string? Error { get; set; }

        public SentenceStudy? Study
        {
            get => _study;
            set
            {
                _study = value;
                foreach (var n in new[] { nameof(Text), nameof(Vi), nameof(HasVi), nameof(Mark), nameof(MarkTip) }) Raise(n);
            }
        }

        public string Header => Line.Speaker.Length > 0 ? $"{Line.Time} · {Line.Speaker}" : Line.Time;
        public string Text => _study?.Corrected ?? Line.Text;
        public string Vi => _study?.Vi ?? "";
        public bool HasVi => Vi.Length > 0;
        public string Mark => _study == null ? "" : _study.WasCorrected ? "✎" : "✓";
        public string MarkTip => _study == null ? "" : _study.WasCorrected ? "Analyzed: the grammar was corrected" : "Analyzed: already correct";
    }

    // Theme resource keys, like the ones in MeetingsWindow.Chat.cs.
    private const string IpaBrush = Theme.Ipa, SoftBrush = Theme.Soft, GoodBrush = Theme.Good;

    private static readonly Dictionary<string, string> PosLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["noun"] = "danh từ", ["verb"] = "động từ", ["adjective"] = "tính từ", ["adverb"] = "trạng từ",
        ["pronoun"] = "đại từ", ["preposition"] = "giới từ", ["conjunction"] = "liên từ", ["interjection"] = "thán từ",
        ["numeral"] = "số từ", ["phrase"] = "cụm từ", ["other"] = "khác",
    };

    private readonly Func<ISentenceTutor?> _tutor;
    private readonly Func<IVocabularyNotebook?> _notebook;
    private readonly HashSet<string> _addedWords = new(StringComparer.OrdinalIgnoreCase);
    private ObservableCollection<LearnItem> _learnItems = new();
    private Dictionary<string, SentenceStudy> _studies = new();
    private MeetingRecord? _learnMeeting;
    private CancellationTokenSource? _learn;      // per meeting: cancels everything when another meeting opens
    private CancellationTokenSource? _learnAll;   // the "Analyze all" run

    private void LoadLearn(MeetingRecord m)
    {
        _learn?.Cancel();
        _learn = new CancellationTokenSource();
        _learnAll = null;
        _learnMeeting = m;
        _studies = new Dictionary<string, SentenceStudy>();
        try
        {
            _studies = StudyStore.Load(m.LearnPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = $"Could not read the study notes: {ex.Message}";
        }

        _learnItems = new ObservableCollection<LearnItem>(StudyStore.ParseTranscript(EnglishText.Text).Select(CreateLearnItem));

        LearnList.ItemsSource = _learnItems;
        LearnAllButton.Content = "✨ Analyze all";
        LearnAllButton.IsEnabled = _learnItems.Count > 0;
        UpdateLearnProgress();
        ShowLearnHint();
    }

    private LearnItem CreateLearnItem(TranscriptLine line)
    {
        var item = new LearnItem(line);
        if (_studies.TryGetValue(StudyStore.Key(line.Text), out var study)) item.Study = study;
        return item;
    }

    /// <summary>The meeting on screen is still being recorded: add its new lines, keeping the selection and the notes.</summary>
    private void UpdateLearn(string english)
    {
        var lines = StudyStore.ParseTranscript(english);
        if (lines.Count == 0) return; // file being moved or unreadable: keep what is shown
        StudyStore.Sync(_learnItems, lines, i => i.Line, CreateLearnItem);
        if (_learnAll == null) LearnAllButton.IsEnabled = true;
        UpdateLearnProgress();
    }

    /// <summary>While the Learn tab shows the live meeting, its new sentences appear without pressing ↻.</summary>
    private void StartLearnRefresh()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) =>
        {
            if (LearnList.IsVisible && _current is { IsLive: true } live) UpdateLearn(ReadOrEmpty(live.Record.EnglishPath));
        };
        timer.Start();
        Closed += (_, _) => timer.Stop();
    }

    private void UpdateLearnProgress()
    {
        var done = _learnItems.Count(i => i.Study != null);
        LearnProgress.Text = _learnItems.Count == 0 ? "No sentences." : $"{done} of {_learnItems.Count} analyzed";
    }

    private void ShowLearnHint()
    {
        LearnDetail.Children.Clear();
        LearnDetail.Children.Add(Paint(new TextBlock
        {
            Text = "Bấm vào một câu bên trái để học câu đó:\ncâu gốc, câu đã sửa ngữ pháp, nghĩa tiếng Việt, từ và cụm từ trong câu, và các cấu trúc ngữ pháp.",
            FontSize = 14, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            Margin = new Thickness(20, 40, 20, 0),
        }, TextBlock.ForegroundProperty, MutedBrush));
    }

    // ---------- pronunciation ----------

    private bool _quietSpeakOption;

    /// <summary>Raised when the user ticks or clears "Tự đọc câu" (so the choice can be saved).</summary>
    public event Action<bool>? SpeakOnClickChanged;

    /// <summary>Whether clicking a sentence reads it aloud. Setting it does not raise <see cref="SpeakOnClickChanged"/>.</summary>
    public bool SpeakOnClick
    {
        get => SpeakOnClickCheck.IsChecked == true;
        set
        {
            _quietSpeakOption = true;
            SpeakOnClickCheck.IsChecked = value;
            _quietSpeakOption = false;
        }
    }

    private void OnSpeakOnClickChanged(object sender, RoutedEventArgs e)
    {
        if (!SpeakOnClick) Pronouncer.Stop();
        if (!_quietSpeakOption) SpeakOnClickChanged?.Invoke(SpeakOnClick);
    }

    /// <summary>A click on a sentence (also on the one already selected) reads it aloud when the option is on.</summary>
    private void OnLearnClicked(object sender, MouseButtonEventArgs e)
    {
        if (!SpeakOnClick) return;
        for (var d = e.OriginalSource as DependencyObject; d != null && d != LearnList; d = VisualTreeHelper.GetParent(d))
        {
            if (d is not ListBoxItem { DataContext: LearnItem item }) continue;
            Say(item.Text);
            return;
        }
    }

    private async void Say(string text)
    {
        if (await Pronouncer.SpeakAsync(text) is { } error) StatusText.Text = error;
    }

    /// <summary>A small 🔊 button that reads <paramref name="text"/> aloud.</summary>
    private Button SpeakButton(string text, string tip)
    {
        var button = new Button
        {
            Content = "🔊", Style = (Style)FindResource("ToolButton"), Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top, ToolTip = tip, Focusable = false,
        };
        button.Click += (_, _) => Say(text);
        return button;
    }

    /// <summary><paramref name="content"/> with a 🔊 button on its right.</summary>
    private UIElement WithSpeaker(UIElement content, string text, string tip)
    {
        var row = new DockPanel { LastChildFill = true };
        var button = SpeakButton(text, tip);
        DockPanel.SetDock(button, Dock.Right);
        row.Children.Add(button);
        row.Children.Add(content);
        return row;
    }

    private void OnLearnSelected(object sender, SelectionChangedEventArgs e)
    {
        if (LearnList.SelectedItem is not LearnItem item) return;
        Pronouncer.Warm(); // a 🔊 click is likely next
        RenderLearn(item);
        if (item.Study == null && !item.IsBusy) _ = StudyAsync(new[] { item }, _learn?.Token ?? CancellationToken.None);
    }

    /// <summary>Analyses the given sentences (one request), saves the notes and refreshes what is on screen.</summary>
    private async Task<bool> StudyAsync(IReadOnlyList<LearnItem> items, CancellationToken ct)
    {
        if (_learnMeeting is not { } meeting || items.Count == 0) return false;
        var studies = _studies;
        var all = _learnItems;
        var tutor = _tutor();
        if (tutor == null)
        {
            foreach (var i in items) i.Error = "No Anthropic API key yet: add it in tray → Settings.";
            RefreshSelected(items);
            return false;
        }

        foreach (var i in items)
        {
            i.IsBusy = true;
            i.Error = null;
        }
        RefreshSelected(items);
        var first = all.IndexOf(items[0]);
        var context = all.Skip(Math.Max(0, first - 3)).Take(Math.Min(3, Math.Max(0, first))).Select(i => i.Line).ToList();
        string? error = null;
        try
        {
            var result = await tutor.StudyAsync(items.Select(i => i.Line).ToList(), context, ct);
            for (var n = 0; n < items.Count; n++)
            {
                studies[StudyStore.Key(items[n].Line.Text)] = result[n];
                items[n].Study = result[n];
            }
            try
            {
                StudyStore.Save(meeting.LearnPath, studies);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StatusText.Text = $"Could not save the study notes: {ex.Message}";
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            foreach (var i in items) i.IsBusy = false;
        }

        if (!ReferenceEquals(_learnMeeting, meeting)) return false; // another meeting is on screen now
        if (error != null)
        {
            foreach (var i in items) i.Error = $"The analysis failed: {error}";
            StatusText.Text = $"Sentence analysis failed: {error}";
        }
        UpdateLearnProgress();
        RefreshSelected(items);
        return error == null && !ct.IsCancellationRequested;
    }

    private void RefreshSelected(IReadOnlyList<LearnItem> changed)
    {
        if (LearnList.SelectedItem is LearnItem selected && changed.Contains(selected)) RenderLearn(selected);
    }

    private async void OnLearnAll(object sender, RoutedEventArgs e)
    {
        if (_learnAll != null)
        {
            _learnAll.Cancel(); // "Stop"
            return;
        }
        if (_learnMeeting is not { } meeting) return;
        if (_tutor() == null)
        {
            MessageBox.Show(this, "No Anthropic API key yet: add it in tray → Settings.", "Caption Bridge",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var run = _learnAll = CancellationTokenSource.CreateLinkedTokenSource(_learn?.Token ?? CancellationToken.None);
        LearnAllButton.Content = "■ Stop";
        try
        {
            while (!run.IsCancellationRequested && ReferenceEquals(_learnMeeting, meeting))
            {
                var batch = _learnItems.Where(i => i.Study == null && !i.IsBusy && i.Error == null)
                    .Take(ClaudeSentenceTutor.MaxBatch).ToList();
                if (batch.Count == 0) break;
                if (!await StudyAsync(batch, run.Token)) break;
            }
        }
        finally
        {
            if (_learnAll == run) _learnAll = null;
            if (ReferenceEquals(_learnMeeting, meeting))
            {
                LearnAllButton.Content = "✨ Analyze all";
                foreach (var i in _learnItems) if (i.Study == null) i.Error = null; // let a later run retry
                UpdateLearnProgress();
            }
        }
    }

    // ---------- detail pane ----------

    private void RenderLearn(LearnItem item)
    {
        var p = LearnDetail.Children;
        p.Clear();
        LearnScroll.ScrollToTop();

        p.Add(SectionTitle("CÂU GỐC", first: true));
        p.Add(WithSpeaker(Body(item.Line.Text, 15, item.Study is { WasCorrected: true } ? MutedBrush : InkBrush),
            item.Line.Text, "Đọc câu gốc"));

        if (item.Study is not { } s)
        {
            p.Add(Body(item.Error ?? "Đang phân tích câu này…", 14, item.Error != null ? ErrorBrush : MutedBrush, top: 16));
            return;
        }

        p.Add(SectionTitle("CÂU ĐÃ SỬA (chỉ sửa ngữ pháp)"));
        p.Add(WithSpeaker(Body(s.Corrected, 17, InkBrush, weight: FontWeights.SemiBold), s.Corrected, "Đọc câu đã sửa"));
        p.Add(s.WasCorrected
            ? Body("✎ " + (s.Changes.Length > 0 ? s.Changes : "Đã sửa ngữ pháp / chính tả."), 13, MutedBrush, top: 4, italic: true)
            : Body("✓ Câu gốc đã đúng, không cần sửa.", 13, GoodBrush, top: 4));
        if (s.Ipa.Length > 0) p.Add(Body($"/{s.Ipa}/", 13, IpaBrush, top: 8));
        if (s.Vi.Length > 0)
            p.Add(Paint(new Border
            {
                CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 9, 12, 9),
                Margin = new Thickness(0, 10, 0, 0), Child = Body(s.Vi, 14, InkBrush),
            }, Border.BackgroundProperty, SoftBrush));

        if (s.Words.Count > 0)
        {
            p.Add(SectionTitle($"TỪ TRONG CÂU NÀY  ·  {s.Words.Count}"));
            foreach (var word in s.Words) p.Add(WordRow(word, s));
        }

        if (s.Grammar.Count > 0)
        {
            p.Add(SectionTitle("CẤU TRÚC NGỮ PHÁP"));
            foreach (var g in s.Grammar) p.Add(GrammarCard(g));
        }
    }

    private static TextBlock SectionTitle(string text, bool first = false) => Paint(new TextBlock
    {
        Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, first ? 0 : 20, 0, 6),
    }, TextBlock.ForegroundProperty, MutedBrush);

    /// <param name="brush">A theme resource key.</param>
    private static TextBlock Body(string text, double size, string brush, double top = 0, FontWeight? weight = null, bool italic = false) => Paint(new TextBlock
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, 0),
        FontWeight = weight ?? FontWeights.Normal, FontStyle = italic ? FontStyles.Italic : FontStyles.Normal,
    }, TextBlock.ForegroundProperty, brush);

    private UIElement WordRow(StudyWord word, SentenceStudy sentence)
    {
        var added = _addedWords.Contains(word.Text);
        var add = new Button
        {
            Content = added ? "✓" : "＋", Style = (Style)FindResource("ToolButton"), Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, IsEnabled = !added,
            ToolTip = "Thêm vào sổ từ vựng",
        };
        add.Click += (_, _) => _ = AddWordAsync(word, sentence, add);
        DockPanel.SetDock(add, Dock.Right);

        var head = new TextBlock { TextWrapping = TextWrapping.Wrap };
        head.Inlines.Add(Paint(new Run(word.Text) { FontSize = 15, FontWeight = FontWeights.SemiBold }, InkBrush));
        if (word.Ipa.Length > 0) head.Inlines.Add(Paint(new Run($"   /{word.Ipa}/") { FontSize = 13 }, IpaBrush));
        if (word.Pos.Length > 0)
            head.Inlines.Add(Paint(new Run("   " + (PosLabels.TryGetValue(word.Pos, out var label) ? label : word.Pos))
                { FontSize = 11, FontWeight = FontWeights.SemiBold }, MutedBrush));

        var text = new StackPanel();
        text.Children.Add(head);
        text.Children.Add(Body(word.Vi, 14, InkBrush, top: 2));

        var speak = SpeakButton(word.Text, $"Đọc “{word.Text}”");
        speak.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(speak, Dock.Right);

        var row = new DockPanel { LastChildFill = true };
        row.Children.Add(add);
        row.Children.Add(speak);
        row.Children.Add(text);
        return Paint(new Border
        {
            BorderThickness = new Thickness(0, 0, 0, 1), Padding = new Thickness(0, 8, 0, 8), Child = row,
        }, Border.BorderBrushProperty, LineBrush);
    }

    private UIElement GrammarCard(StudyGrammar g)
    {
        var card = new StackPanel();
        card.Children.Add(Body(g.Name, 15, InkBrush, weight: FontWeights.SemiBold));
        if (g.Pattern.Length > 0)
            card.Children.Add(Paint(new TextBlock
            {
                Text = g.Pattern, FontFamily = new FontFamily("Consolas"), FontSize = 13,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0),
            }, TextBlock.ForegroundProperty, LinkBrush));
        if (g.Vi.Length > 0) card.Children.Add(Body(g.Vi, 14, InkBrush, top: 6));
        if (g.Example.Length > 0)
        {
            card.Children.Add(WithSpeaker(Body("Ví dụ: " + g.Example, 13, InkBrush, top: 6, italic: true), g.Example, "Đọc câu ví dụ"));
            if (g.ExampleVi.Length > 0) card.Children.Add(Body(g.ExampleVi, 13, MutedBrush, top: 1));
        }
        var border = new Border
        {
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9, 12, 10), Margin = new Thickness(0, 0, 0, 8), Child = card,
        };
        Paint(border, Border.BackgroundProperty, CardBrush);
        return Paint(border, Border.BorderBrushProperty, LineBrush);
    }

    private async Task AddWordAsync(StudyWord word, SentenceStudy sentence, Button button)
    {
        var notebook = _notebook();
        if (notebook == null || _learnMeeting is not { } meeting) return;

        // Nothing is saved until the user has checked (and maybe edited) the entry and clicked Add.
        AddWordWindow dialog;
        try
        {
            dialog = new AddWordWindow(new VocabularyEntry(
                word.Text, word.Ipa, word.Pos, word.Vi, sentence.Corrected, sentence.Vi,
                Category: $"{meeting.Type} {meeting.Start:yyyy-MM-dd}"),
                notebook.Name, _tutor() as IWordAutofill, canQueueVideo: notebook is IVideoQueue) { Owner = this };
            if (dialog.ShowDialog() != true) return;
        }
        catch (Exception ex)
        {
            // Never fail silently: this runs fire-and-forget from the + button.
            StatusText.Text = $"Could not open the Add word dialog: {ex.Message}";
            return;
        }
        if (dialog.Result is not { } entry) return;

        button.IsEnabled = false;
        button.Content = "…";
        try
        {
            var message = await notebook.AddAsync(entry, CancellationToken.None);
            if (dialog.AddToVideoQueue && notebook is IVideoQueue videos)
            {
                // The word is saved either way; a video-list failure is reported, not rolled back.
                try
                {
                    message = await videos.AddToVideoQueueAsync(entry, CancellationToken.None);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    message = $"Đã lưu “{entry.Word}” vào sổ từ, nhưng chưa thêm được vào danh sách tạo video: {ex.Message}";
                }
            }
            _addedWords.Add(word.Text);
            button.Content = "✓";
            StatusText.Text = message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            button.Content = "＋";
            button.IsEnabled = true;
            StatusText.Text = $"Could not add “{entry.Word}”: {ex.Message}";
        }
    }

    /// <summary>The study notes made so far, as text (for Copy).</summary>
    private string LearnAsText()
    {
        var sb = new StringBuilder();
        foreach (var item in _learnItems.Where(i => i.Study != null))
        {
            var s = item.Study!;
            sb.AppendLine($"[{item.Line.Time}] {item.Line.Speaker}".TrimEnd());
            sb.AppendLine($"Gốc:  {s.Original}");
            sb.AppendLine($"Sửa:  {s.Corrected}");
            if (s.Changes.Length > 0) sb.AppendLine($"      ({s.Changes})");
            sb.AppendLine($"Nghĩa: {s.Vi}");
            foreach (var w in s.Words) sb.AppendLine($"  - {w.Text} /{w.Ipa}/ ({w.Pos}): {w.Vi}");
            foreach (var g in s.Grammar) sb.AppendLine($"  * {g.Name}: {g.Pattern} — {g.Vi}");
            sb.AppendLine();
        }
        return sb.ToString();
    }
}
