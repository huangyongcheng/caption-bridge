using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CaptionBridge.Core.Analysis;
using CaptionBridge.Core.Transcripts;

namespace CaptionBridge.App;

/// <summary>"Ask AI" tab: questions about the selected meeting, answered from its transcript.</summary>
public partial class MeetingsWindow
{
    private static readonly string[] Starters =
    {
        "Tóm tắt cuộc họp trong 5 ý",
        "Sau cuộc họp này ai cần làm gì?",
        "Có deadline hay mốc thời gian nào?",
        "Còn điểm nào chưa rõ hoặc chưa chốt?",
    };

    // Colours are theme resource keys (see Theme), applied with Paint so they follow light/dark mode.
    private const string UserBrush = Theme.Accent, LinkBrush = Theme.AccentText, LineBrush = Theme.Line,
        MutedBrush = Theme.Muted, ErrorBrush = Theme.Danger, InkBrush = Theme.Ink, CardBrush = Theme.Surface;

    /// <summary>Binds a colour property of an element to a theme brush.</summary>
    private static T Paint<T>(T element, DependencyProperty property, string key) where T : FrameworkElement
    {
        element.SetResourceReference(property, key);
        return element;
    }

    private static T Paint<T>(T text, string key) where T : TextElement
    {
        text.SetResourceReference(TextElement.ForegroundProperty, key);
        return text;
    }

    private readonly List<QaTurn> _turns = new();
    private CancellationTokenSource? _ask;

    private void BuildStarters()
    {
        foreach (var text in Starters)
        {
            var button = new Button
            {
                Content = text, Style = (Style)FindResource("ToolButton"), FontSize = 12, Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 6, 6),
            };
            button.Click += (_, _) => _ = AskAsync(text);
            AskStarters.Children.Add(button);
        }
        var clear = new Button
        {
            Content = "🧹 Clear", Style = (Style)FindResource("ToolButton"), FontSize = 12, Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 0, 6), ToolTip = "Delete the questions and answers saved for this meeting",
        };
        clear.Click += OnClearChat;
        AskStarters.Children.Add(clear);
    }

    /// <summary>Shows the saved questions and answers of a meeting.</summary>
    private void LoadChat(MeetingRecord m)
    {
        _ask?.Cancel();
        _turns.Clear();
        try
        {
            if (File.Exists(m.QaPath)) _turns.AddRange(MeetingQa.Parse(MeetingLibrary.ReadShared(m.QaPath)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = $"Could not read the saved questions: {ex.Message}";
        }

        ChatPanel.Children.Clear();
        if (_turns.Count == 0) ShowChatHint();
        foreach (var turn in _turns)
        {
            AddQuestion(turn.Question);
            SetAnswer(AddAnswer(), turn.Answer);
        }
        ScrollChatToEnd();
        AskButton.IsEnabled = m.EnglishPath != null;
    }

    private void ShowChatHint() => ChatPanel.Children.Add(Paint(new TextBlock
    {
        Text = "Hỏi bất cứ điều gì về cuộc họp này. AI trả lời bằng tiếng Việt, chỉ dựa trên transcript, " +
               "và ghi mốc giờ [HH:mm:ss] của đoạn liên quan: bấm vào mốc giờ để xem đúng dòng đó.",
        FontSize = 14, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
        Margin = new Thickness(40, 30, 40, 0),
    }, TextBlock.ForegroundProperty, MutedBrush));

    private void AddQuestion(string text) => ChatPanel.Children.Add(Paint(new Border
    {
        CornerRadius = new CornerRadius(10, 10, 2, 10), Padding = new Thickness(12, 8, 12, 8),
        Margin = new Thickness(80, 6, 0, 6), HorizontalAlignment = HorizontalAlignment.Right,
        Child = new TextBlock { Text = text, Foreground = Brushes.White, FontSize = 14, TextWrapping = TextWrapping.Wrap },
    }, Border.BackgroundProperty, UserBrush));

    private TextBlock AddAnswer()
    {
        var text = Paint(new TextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap, LineHeight = 21 },
            TextBlock.ForegroundProperty, InkBrush);
        var card = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10, 10, 10, 2), Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 6, 40, 6), HorizontalAlignment = HorizontalAlignment.Left, Child = text,
        };
        Paint(card, Border.BackgroundProperty, CardBrush);
        Paint(card, Border.BorderBrushProperty, LineBrush);
        ChatPanel.Children.Add(card);
        return text;
    }

    /// <summary>Shows an answer with its [HH:mm:ss] citations as links into the transcript.</summary>
    private void SetAnswer(TextBlock block, string answer)
    {
        block.Inlines.Clear();
        var at = 0;
        foreach (System.Text.RegularExpressions.Match m in MeetingQa.Timestamp().Matches(answer))
        {
            if (m.Index > at) block.Inlines.Add(new Run(answer[at..m.Index]));
            var time = m.Groups[1].Value;
            var link = Paint(new Hyperlink(new Run(m.Value)) { ToolTip = "Show this line in the transcript" }, LinkBrush);
            link.Click += (_, _) => JumpToLine(time);
            block.Inlines.Add(link);
            at = m.Index + m.Length;
        }
        if (at < answer.Length) block.Inlines.Add(new Run(answer[at..]));
    }

    /// <summary>Opens the bilingual transcript at the line with this time.</summary>
    private void JumpToLine(string time)
    {
        var index = FullText.Text.IndexOf($"[{time}]", StringComparison.Ordinal);
        if (index < 0)
        {
            StatusText.Text = $"No line at {time} in the transcript (the AI may have misquoted the time).";
            return;
        }
        Tabs.SelectedIndex = 1;
        // The tab's content is laid out only once it is shown.
        Dispatcher.BeginInvoke(() =>
        {
            var end = FullText.Text.IndexOf('\n', index);
            FullText.Focus();
            FullText.Select(index, (end < 0 ? FullText.Text.Length : end) - index);
            var line = FullText.GetLineIndexFromCharacterIndex(index);
            if (line >= 0) FullText.ScrollToLine(Math.Max(0, line - 2));
        }, DispatcherPriority.ApplicationIdle);
    }

    private void ScrollChatToEnd() => Dispatcher.BeginInvoke(() => ChatScroll.ScrollToEnd(), DispatcherPriority.Background);

    private void OnAsk(object sender, RoutedEventArgs e) => _ = AskAsync(AskBox.Text);

    private void OnAskKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            // Shift+Enter: a new line in the question.
            var caret = AskBox.CaretIndex;
            AskBox.Text = AskBox.Text.Insert(caret, "\n");
            AskBox.CaretIndex = caret + 1;
            return;
        }
        _ = AskAsync(AskBox.Text);
    }

    private async System.Threading.Tasks.Task AskAsync(string question)
    {
        question = question.Trim();
        if (question.Length == 0 || _ask != null || _current?.Record is not { EnglishPath: not null } m) return;
        var chat = _chat();
        if (chat == null)
        {
            MessageBox.Show(this, "No Anthropic API key yet: add it in tray → Settings.", "Caption Bridge",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var cts = _ask = new CancellationTokenSource();
        Tabs.SelectedIndex = 4;
        if (_turns.Count == 0) ChatPanel.Children.Clear(); // the hint
        if (AskBox.Text.Trim() == question) AskBox.Clear();
        AskButton.IsEnabled = false;
        AddQuestion(question);
        var block = AddAnswer();
        block.Text = "…";
        Paint(block, TextBlock.ForegroundProperty, MutedBrush);
        ScrollChatToEnd();
        StatusText.Text = $"Asking {chat.Name}…";

        var answer = new StringBuilder();
        string? error = null;
        try
        {
            // Read now, not when the meeting was opened: a meeting being recorded keeps growing.
            var transcript = MeetingLibrary.ReadShared(m.EnglishPath);
            await foreach (var piece in chat.AskAsync(transcript, m.Type, _turns.ToList(), question, cts.Token))
            {
                answer.Append(piece);
                Paint(block, TextBlock.ForegroundProperty, InkBrush);
                block.Text = answer.ToString();
                if (ChatScroll.VerticalOffset >= ChatScroll.ScrollableHeight - 40) ChatScroll.ScrollToEnd();
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }
        finally
        {
            if (_ask == cts) _ask = null;
        }
        if (cts.IsCancellationRequested) return; // another meeting was opened: its own chat is on screen now

        AskButton.IsEnabled = true;
        if (error != null)
        {
            Paint(block, TextBlock.ForegroundProperty, ErrorBrush);
            block.Text = (answer.Length > 0 ? answer + "\n\n" : "") + $"(The answer failed: {error}. Nothing was saved; ask again.)";
            StatusText.Text = $"The answer failed: {error}";
            if (AskBox.Text.Length == 0) AskBox.Text = question;
            return;
        }

        var text = answer.ToString().Trim();
        SetAnswer(block, text);
        _turns.Add(new QaTurn(DateTime.Now, question, text));
        SaveChat(m);
        AskBox.Focus();
    }

    private void SaveChat(MeetingRecord m)
    {
        try
        {
            File.WriteAllText(m.QaPath, MeetingQa.ToMarkdown($"{m.Type} {m.Name}", _turns), new UTF8Encoding(true));
            StatusText.Text = $"Saved: {m.QaPath}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = $"Could not save the questions: {ex.Message}";
        }
    }

    private void OnClearChat(object sender, RoutedEventArgs e)
    {
        if (_current == null || _turns.Count == 0 || _ask != null) return;
        var answer = MessageBox.Show(this, $"Delete the {_turns.Count} saved question(s) and answers of this meeting?",
            "Clear questions", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;
        try
        {
            File.Delete(_current.Record.QaPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = $"Could not delete the saved questions: {ex.Message}";
            return;
        }
        _turns.Clear();
        ChatPanel.Children.Clear();
        ShowChatHint();
        StatusText.Text = "Questions cleared.";
    }
}
