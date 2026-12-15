using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CaptionBridge.Core.Analysis;
using CaptionBridge.Core.Learning;
using CaptionBridge.Core.Security;
using CaptionBridge.Core.Transcripts;
using CaptionBridge.Core.Translation;
using Microsoft.Extensions.Logging;

namespace CaptionBridge.App;

/// <summary>
/// AI assistant: while its panel is open, the meeting so far is sent to Claude every so often and the
/// panel shows a summary and questions worth asking. Also opens the Meetings window. UI thread only.
/// </summary>
public partial class App
{
    private volatile IMeetingAnalyzer? _analyzer;
    private volatile IMeetingChat? _chat;
    private volatile ISentenceTutor? _tutor;
    private AssistantViewModel _assistantVm = null!;
    private AssistantWindow _assistant = null!;
    private DispatcherTimer _assistTimer = null!;

    // Lines of the current meeting (a revised line replaces its earlier version).
    private readonly List<string> _meetingOrder = new();
    private readonly Dictionary<string, CaptionTranslation> _meetingLines = new();
    private DateTimeOffset _lastMeetingLine = DateTimeOffset.MinValue;
    private int _meetingGeneration;
    private int _unanalyzedLines;
    private bool _analyzedOnce;
    private bool _analyzing;
    private DateTimeOffset _lastAnalysis = DateTimeOffset.MinValue;
    private CancellationTokenSource? _analysisCts;

    private void InitAssistant()
    {
        _analyzer = CreateAnalyzer();
        _assistantVm = new AssistantViewModel();
        _assistant = new AssistantWindow(_assistantVm);
        _assistant.ApplyPlacement(_config.Analysis, _overlay);
        _assistant.RefreshRequested += () => _ = AnalyzeNowAsync();
        _assistant.HideRequested += ToggleAssistant;
        _assistTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _assistTimer.Tick += (_, _) => AssistantTick();
        if (_config.Analysis.PanelVisible) ShowAssistant();
    }

    private IMeetingAnalyzer? CreateAnalyzer()
    {
        var key = ReadApiKey();
        _chat = null;
        _tutor = null;
        if (key == null && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"))) return null;
        _tutor = new ClaudeSentenceTutor(_config.Analysis, key, _loggerFactory.CreateLogger<ClaudeSentenceTutor>());
        _chat = new ClaudeMeetingChat(_config.Analysis, key, _loggerFactory.CreateLogger<ClaudeMeetingChat>());
        return new ClaudeMeetingAnalyzer(_config.Analysis, key, _loggerFactory.CreateLogger<ClaudeMeetingAnalyzer>());
    }

    private void ToggleAssistant()
    {
        if (_assistant.IsVisible)
        {
            _assistant.SavePlacement(_config.Analysis);
            _assistant.Hide();
            _assistTimer.Stop();
            _analysisCts?.Cancel();
            _config.Analysis.PanelVisible = false;
        }
        else
        {
            ShowAssistant();
        }
        SaveConfigQuietly();
        UpdateTray();
    }

    private void ShowAssistant()
    {
        _config.Analysis.PanelVisible = true;
        _assistant.Show();
        _assistTimer.Start();
        AssistantTick();
    }

    /// <summary>Called for every translated line: keeps the current meeting's lines for the assistant.</summary>
    private void TrackMeetingLine(CaptionTranslation t)
    {
        if (_meetingOrder.Count > 0 && t.FinalizedAt - _lastMeetingLine > NewMeetingGap) ResetAssistant();
        _lastMeetingLine = t.FinalizedAt;
        if (!_meetingLines.ContainsKey(t.LineId))
        {
            _meetingOrder.Add(t.LineId);
            _unanalyzedLines++;
        }
        _meetingLines[t.LineId] = t;
    }

    /// <summary>A new meeting starts: forget the previous one's lines and analysis.</summary>
    private void ResetAssistant()
    {
        _meetingGeneration++;
        _analysisCts?.Cancel();
        _meetingOrder.Clear();
        _meetingLines.Clear();
        _unanalyzedLines = 0;
        _analyzedOnce = false;
        _lastAnalysis = DateTimeOffset.MinValue;
        _assistantVm.Show(null);
        _assistantVm.Status = "";
    }

    private void AssistantTick()
    {
        if (!_assistant.IsVisible) return;
        var analyzer = _analyzer;
        _assistantVm.CanAnalyze = analyzer != null && _meetingOrder.Count > 0;
        if (analyzer == null)
        {
            _assistantVm.Hint = "No Anthropic API key yet.\nAdd it in tray → Settings.";
            return;
        }
        if (_meetingOrder.Count == 0)
        {
            _assistantVm.Hint = "Waiting for captions…\nThe summary and suggested questions appear here once the meeting is under way.";
            return;
        }
        if (_analyzing) return;
        if (!_assistantVm.HasInsight) _assistantVm.Hint = "Listening…\nThe first analysis comes after a few lines.";

        var a = _config.Analysis;
        // First analysis as soon as there is a little to go on; after that, only when enough is new.
        var enough = _analyzedOnce ? _unanalyzedLines >= Math.Max(1, a.MinNewLines) : _meetingOrder.Count >= Math.Min(3, Math.Max(1, a.MinNewLines));
        var due = DateTimeOffset.Now - _lastAnalysis >= TimeSpan.FromSeconds(Math.Max(10, a.IntervalSeconds));
        if (enough && due) _ = AnalyzeNowAsync();
    }

    private async Task AnalyzeNowAsync()
    {
        var analyzer = _analyzer;
        if (_analyzing || analyzer == null || _meetingOrder.Count == 0) return;

        var lines = _meetingOrder.Select(id => _meetingLines[id]).ToList();
        var generation = _meetingGeneration;
        var type = _config.Transcript.MeetingType;
        var transcript = TranscriptFormat.English(lines, lines[0].StartedAt, type);
        var cts = _analysisCts = new CancellationTokenSource();

        _analyzing = true;
        _unanalyzedLines = 0;
        _assistantVm.IsBusy = true;
        _assistantVm.Status = $"Analyzing {lines.Count} lines…";
        var started = DateTimeOffset.Now;
        try
        {
            var insight = await analyzer.AnalyzeAsync(new AnalysisRequest(transcript, Live: true, type), cts.Token);
            if (generation != _meetingGeneration) return; // a new meeting started meanwhile
            _analyzedOnce = true;
            _assistantVm.Show(insight);
            _assistantVm.Status = $"Updated {DateTimeOffset.Now:HH:mm:ss} · {lines.Count} lines · {analyzer.Name}";
            _log.LogInformation("Live analysis: {Lines} lines, {Questions} questions, {Ms} ms",
                lines.Count, insight.Questions.Count, (int)(DateTimeOffset.Now - started).TotalMilliseconds);

            lock (_transcriptGate)
            {
                if (_transcript != null)
                    _transcript.WriteAnalysis(insight.ToMarkdown(
                        $"{_transcript.MeetingType} {Path.GetFileName(_transcript.Folder)}", DateTimeOffset.Now, lines.Count));
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (generation == _meetingGeneration) _unanalyzedLines += lines.Count; // try again when the panel is back
        }
        catch (Exception ex)
        {
            _log.LogWarning("Live analysis failed: {Message}", ex.Message);
            if (generation == _meetingGeneration)
            {
                _assistantVm.Status = "Analysis failed: " + ex.Message;
                if (!_assistantVm.HasInsight) _assistantVm.Hint = "The analysis failed:\n" + ex.Message;
            }
        }
        finally
        {
            _analyzing = false;
            _lastAnalysis = DateTimeOffset.Now;
            _assistantVm.IsBusy = false;
        }
    }

    // ---------- Meetings window ----------

    private HanzilingoNotebook? _hanzilingo;
    private string? _hanzilingoKey;

    /// <summary>Hanzilingo when its token is saved in Settings, otherwise a file in the transcripts folder.</summary>
    private IVocabularyNotebook CreateNotebook()
    {
        string? token = null;
        try { token = CredentialStore.Read(CredentialStore.HanzilingoTokenTarget); }
        catch (Exception ex) { _log.LogWarning("Could not read the Hanzilingo token: {Message}", ex.Message); }

        if (!string.IsNullOrWhiteSpace(token))
        {
            try
            {
                // One client per (address, token); a changed setting makes a new one.
                var key = _config.Vocabulary.HanzilingoUrl + "\n" + token;
                if (_hanzilingo == null || _hanzilingoKey != key)
                {
                    _hanzilingo?.Dispose();
                    _hanzilingo = new HanzilingoNotebook(_config.Vocabulary.HanzilingoUrl, token);
                    _hanzilingoKey = key;
                }
                return _hanzilingo;
            }
            catch (Exception ex) when (ex is ArgumentException or UriFormatException)
            {
                _log.LogWarning("Hanzilingo address is not usable ({Message}); using the local notebook", ex.Message);
            }
        }
        return new LocalVocabularyNotebook(Path.Combine(_config.Transcript.ResolveFolder(), "_Vocabulary"));
    }

    private void ShowMeetings()
    {
        foreach (Window w in Windows)
        {
            if (w is not MeetingsWindow open) continue;
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var window = new MeetingsWindow(
            () => _config.Transcript.ResolveFolder(),
            () => _config.Transcript.MeetingTypes,
            () => _analyzer,
            () => _chat,
            () => _tutor,
            CreateNotebook,
            () => { lock (_transcriptGate) return _transcript?.Folder; });
        window.OverlayClicked += ToggleOverlay;
        window.SettingsClicked += ShowSettings;
        window.SpeakOnClick = _config.SpeakSentenceOnClick;
        window.SpeakOnClickChanged += on =>
        {
            _config.SpeakSentenceOnClick = on;
            SaveConfigQuietly();
        };
        window.ThemeToggleClicked += () =>
        {
            _config.Theme = Theme.IsDark ? Theme.Light : Theme.Dark;
            Theme.Apply(_config.Theme);
            SaveConfigQuietly();
        };
        window.Show();
        window.Activate();
    }
}
