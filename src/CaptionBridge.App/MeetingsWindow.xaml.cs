using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using CaptionBridge.Core.Analysis;
using CaptionBridge.Core.Learning;
using CaptionBridge.Core.Transcripts;
using Microsoft.VisualBasic.FileIO;

namespace CaptionBridge.App;

/// <summary>Browse, read, re-file, delete and AI-analyse the saved meeting transcripts.</summary>
public partial class MeetingsWindow : Window
{
    public sealed record TypeChip(string? Type, string Label);

    public sealed class MeetingItem(MeetingRecord record, bool isLive)
    {
        public MeetingRecord Record { get; } = record;
        public bool IsLive { get; } = isLive;
        public string Type => Record.Type;
        public bool HasAnalysis => Record.HasAnalysis;
        public string DateText => Record.Start.ToString("ddd d MMM yyyy · HH:mm", CultureInfo.CurrentCulture);
        public string MetaText
        {
            get
            {
                var minutes = Math.Max(1, (int)Math.Round(Record.Duration.TotalMinutes));
                var speakers = Record.Speakers.Count > 0 ? $" · {Record.Speakers.Count} speaker{(Record.Speakers.Count == 1 ? "" : "s")}" : "";
                return $"{minutes} min · {Record.Lines} lines{speakers}";
            }
        }
    }

    /// <summary>The "Captions" button: show or hide the live caption overlay.</summary>
    public event Action? OverlayClicked;
    private void OnOverlayButton(object sender, RoutedEventArgs e) => OverlayClicked?.Invoke();

    public event Action? SettingsClicked;
    private void OnSettingsButton(object sender, RoutedEventArgs e) => SettingsClicked?.Invoke();

    /// <summary>The moon/sun button: switch between light and dark mode (the app saves the choice).</summary>
    public event Action? ThemeToggleClicked;
    private void OnThemeButton(object sender, RoutedEventArgs e)
    {
        ThemeToggleClicked?.Invoke();
        ThemeButton.Content = Theme.IsDark ? "☀" : "🌙";
    }

    private readonly Func<string> _root;
    private readonly Func<IReadOnlyList<string>> _types;
    private readonly Func<IMeetingAnalyzer?> _analyzer;
    private readonly Func<IMeetingChat?> _chat;
    private readonly Func<string?> _liveFolder;
    private readonly Dictionary<string, string> _searchText = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<MeetingRecord> _all = Array.Empty<MeetingRecord>();
    private MeetingItem? _current;
    private CancellationTokenSource? _analysis;
    private bool _loading;

    /// <param name="liveFolder">Folder of the meeting being recorded right now, if any (it can't be moved or deleted here).</param>
    public MeetingsWindow(Func<string> root, Func<IReadOnlyList<string>> types, Func<IMeetingAnalyzer?> analyzer,
        Func<IMeetingChat?> chat, Func<ISentenceTutor?> tutor, Func<IVocabularyNotebook?> notebook, Func<string?> liveFolder)
    {
        InitializeComponent();
        Theme.Track(this);
        _chat = chat;
        _tutor = tutor;
        _notebook = notebook;
        BuildStarters();
        _root = root;
        _types = types;
        _analyzer = analyzer;
        _liveFolder = liveFolder;
        ThemeButton.Content = Theme.IsDark ? "☀" : "🌙";
        Activated += (_, _) => ThemeButton.Content = Theme.IsDark ? "☀" : "🌙"; // may have changed in Settings
        Loaded += (_, _) => Reload(null);
        StartLearnRefresh();
        Activated += (_, _) => { if (IsLoaded) Reload(_current?.Record.Folder); };
        Closed += (_, _) => { _analysis?.Cancel(); _ask?.Cancel(); _learn?.Cancel(); Pronouncer.Stop(); };
    }

    // ---------- list ----------

    /// <summary>Re-reads the folder tree, keeping the filter and (if it still exists) the selection.</summary>
    public void Reload(string? selectFolder)
    {
        _loading = true;
        try
        {
            _all = MeetingLibrary.Scan(_root());
            _searchText.Clear();

            var selectedType = (TypeFilter.SelectedItem as TypeChip)?.Type;
            var types = _types().Concat(_all.Select(m => m.Type)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var chips = new List<TypeChip> { new(null, $"All  {_all.Count}") };
            chips.AddRange(types.Select(t => new TypeChip(t, $"{t}  {_all.Count(m => SameType(m.Type, t))}")));
            TypeFilter.ItemsSource = chips;
            TypeFilter.SelectedItem = chips.FirstOrDefault(c => c.Type != null && SameType(c.Type, selectedType)) ?? chips[0];
        }
        finally
        {
            _loading = false;
        }
        ApplyFilter(selectFolder);
    }

    private static bool SameType(string a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void ApplyFilter(string? selectFolder)
    {
        var type = (TypeFilter.SelectedItem as TypeChip)?.Type;
        var words = SearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var live = _liveFolder();

        var items = _all
            .Where(m => type == null || SameType(m.Type, type))
            .Where(m => words.Length == 0 || words.All(w => SearchTextOf(m).Contains(w, StringComparison.OrdinalIgnoreCase)))
            .Select(m => new MeetingItem(m, SameType(m.Folder, live)))
            .ToList();

        _loading = true;
        MeetingList.ItemsSource = items;
        _loading = false;
        EmptyList.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyList.Text = _all.Count == 0
            ? "No meetings yet.\nTranscripts appear here once captions are read."
            : "No meetings match the filter.";

        selectFolder ??= _current?.Record.Folder;
        var select = items.FirstOrDefault(i => SameType(i.Record.Folder, selectFolder)) ?? items.FirstOrDefault();
        MeetingList.SelectedItem = select;
        // Re-reading the files resets the scroll position, so only do it when something changed.
        var unchanged = select != null && _current != null && SameType(select.Record.Folder, _current.Record.Folder)
            && select.Record.Lines == _current.Record.Lines && select.Record.AnalysisPath == _current.Record.AnalysisPath
            && select.IsLive == _current.IsLive;
        if (unchanged) _current = select;
        else Show(select);

        StatusText.Text = $"{items.Count} of {_all.Count} meeting{(_all.Count == 1 ? "" : "s")}  ·  {_root()}";
    }

    /// <summary>Everything the search box looks in (file text is read once per reload).</summary>
    private string SearchTextOf(MeetingRecord m)
    {
        if (_searchText.TryGetValue(m.Folder, out var text)) return text;
        text = $"{m.Type} {m.Name} {m.Start:dddd d MMMM yyyy} {string.Join(' ', m.Speakers)}";
        try
        {
            if (m.FullPath != null) text += "\n" + MeetingLibrary.ReadShared(m.FullPath);
            else if (m.EnglishPath != null) text += "\n" + MeetingLibrary.ReadShared(m.EnglishPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return _searchText[m.Folder] = text;
    }

    private void OnRefresh(object sender, RoutedEventArgs e) => Reload(_current?.Record.Folder);
    private void OnSearchChanged(object sender, TextChangedEventArgs e) { if (IsLoaded) ApplyFilter(null); }
    private void OnFilterChanged(object sender, SelectionChangedEventArgs e) { if (!_loading) ApplyFilter(null); }

    private void OnMeetingSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading) Show(MeetingList.SelectedItem as MeetingItem);
    }

    // ---------- detail ----------

    private void Show(MeetingItem? item)
    {
        var sameMeeting = item != null && _current != null && SameType(item.Record.Folder, _current.Record.Folder);
        if (!sameMeeting) _analysis?.Cancel();
        _current = item;
        Detail.Visibility = item == null ? Visibility.Hidden : Visibility.Visible;
        NoSelection.Visibility = item == null ? Visibility.Visible : Visibility.Collapsed;
        if (item == null) return;

        var m = item.Record;
        TitleText.Text = $"{m.Type} — {m.Start.ToString("dddd d MMMM yyyy, HH:mm", CultureInfo.CurrentCulture)}";
        SubText.Text = (item.IsLive ? "● Being recorded now  ·  " : "") + item.MetaText +
                       (m.Speakers.Count > 0 ? "  ·  " + string.Join(", ", m.Speakers) : "");

        FullText.Text = ReadOrEmpty(m.FullPath);
        EnglishText.Text = ReadOrEmpty(m.EnglishPath);
        if (!sameMeeting || _analysis == null) ShowAnalysis(ReadOrEmpty(m.AnalysisPath));
        if (!sameMeeting) LoadChat(m);
        if (!sameMeeting) LoadLearn(m);
        else UpdateLearn(EnglishText.Text);

        _loading = true;
        MoveBox.ItemsSource = _types().Where(t => !SameType(t, m.Type)).ToList();
        MoveBox.SelectedIndex = -1;
        _loading = false;
        // The meeting being recorded is re-filed with the overlay's meeting-type picker instead.
        MoveBox.IsEnabled = !item.IsLive;
        DeleteButton.IsEnabled = !item.IsLive;
        AnalyzeButton.IsEnabled = m.EnglishPath != null && _analysis == null;
        if (_analysis == null) AnalyzeButton.Content = m.HasAnalysis ? "✨ Analyze again" : "✨ Analyze with AI";
    }

    private static string ReadOrEmpty(string? path)
    {
        if (path == null) return "";
        try
        {
            return MeetingLibrary.ReadShared(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"(Could not read {path}: {ex.Message})";
        }
    }

    private void ShowAnalysis(string text, string? placeholder = null)
    {
        AnalysisText.Text = text;
        NoAnalysis.Visibility = text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (placeholder != null) NoAnalysisText.Text = placeholder;
        else if (text.Length == 0)
            NoAnalysisText.Text = "No analysis yet. “Analyze with AI” sends the English transcript to Claude and returns a " +
                                  "Vietnamese summary, key points, decisions, action items and follow-up questions.";
    }

    private async void OnAnalyze(object sender, RoutedEventArgs e)
    {
        if (_current?.Record is not { EnglishPath: not null } m || _analysis != null) return;
        var analyzer = _analyzer();
        if (analyzer == null)
        {
            MessageBox.Show(this, "No Anthropic API key yet: add it in tray → Settings.", "Caption Bridge",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var cts = _analysis = new CancellationTokenSource();
        AnalyzeButton.IsEnabled = false;
        AnalyzeButton.Content = "Analyzing…";
        Tabs.SelectedIndex = 0;
        var previous = AnalysisText.Text;
        ShowAnalysis("", $"Analyzing {m.Lines} lines with {analyzer.Name}…");
        string? error = null;
        string? markdown = null;
        try
        {
            var transcript = MeetingLibrary.ReadShared(m.EnglishPath);
            var insight = await analyzer.AnalyzeAsync(new AnalysisRequest(transcript, Live: false, m.Type), cts.Token);
            markdown = insight.ToMarkdown($"{m.Type} {m.Name}", DateTimeOffset.Now, m.Lines);
            File.WriteAllText(m.AnalysisTarget, markdown, new System.Text.UTF8Encoding(true));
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
            if (_analysis == cts) _analysis = null;
        }

        if (cts.IsCancellationRequested)
        {
            // Another meeting was opened meanwhile: just refresh its button.
            if (_current != null) Show(_current);
            return;
        }
        Reload(m.Folder); // picks up the saved file and the ✨ mark
        if (_current != null) Show(_current);
        if (error != null)
        {
            ShowAnalysis(previous, $"The analysis failed: {error}");
            StatusText.Text = $"Analysis failed: {error}";
        }
        else if (markdown != null)
        {
            StatusText.Text = $"Analysis saved: {m.AnalysisTarget}";
        }
    }

    private void OnOpenFolder(object sender, RoutedEventArgs e)
    {
        if (_current == null) return;
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_current.Record.Folder}\"") { UseShellExecute = true });
    }

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        var (text, what) = Tabs.SelectedIndex switch
        {
            0 => (AnalysisText.Text, "analysis"),
            1 => (FullText.Text, "Vietnamese + English transcript"),
            3 => (LearnAsText(), "study notes"),
            4 => (_turns.Count == 0 ? "" : MeetingQa.ToMarkdown($"{_current?.Record.Type} {_current?.Record.Name}", _turns), "questions and answers"),
            _ => (EnglishText.Text, "English transcript"),
        };
        if (text.Length == 0)
        {
            StatusText.Text = "Nothing to copy on this tab.";
            return;
        }
        try
        {
            Clipboard.SetText(text);
            StatusText.Text = $"Copied the {what} ({text.Length:N0} characters).";
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            StatusText.Text = "The clipboard is busy, try again.";
        }
    }

    private void OnMoveSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _current == null || MoveBox.SelectedItem is not string type) return;
        try
        {
            var moved = MeetingLibrary.Move(_current.Record, _root(), type);
            _current = null;
            Reload(moved.Folder);
            StatusText.Text = $"Moved to {type}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Could not move the meeting (is a file open in another app?):\n{ex.Message}", "Caption Bridge",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            Reload(_current?.Record.Folder);
        }
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (_current is not { IsLive: false } item) return;
        var m = item.Record;
        var answer = MessageBox.Show(this,
            $"Delete this meeting?\n\n{m.Type} — {item.DateText}\n{item.MetaText}\n\nIts folder goes to the Recycle Bin.",
            "Delete meeting", MessageBoxButton.OKCancel, MessageBoxImage.Warning, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;
        try
        {
            FileSystem.DeleteDirectory(m.Folder, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
            _current = null;
            Reload(null);
            StatusText.Text = "Sent to the Recycle Bin.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            MessageBox.Show(this, $"Could not delete the meeting:\n{ex.Message}", "Caption Bridge",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
