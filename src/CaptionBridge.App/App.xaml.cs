using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using CaptionBridge.Core.Captions;
using CaptionBridge.Core.Config;
using CaptionBridge.Core.Security;
using CaptionBridge.Core.Transcripts;
using CaptionBridge.Core.Translation;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Extensions.Logging;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace CaptionBridge.App;

/// <summary>
/// Composition root: CaptionReader (UIA, background thread) -> TranslationQueue (Claude) -> overlay + transcript.
/// Reader and queue events arrive on worker threads and are marshalled to the UI thread here.
/// </summary>
public partial class App : System.Windows.Application
{
    private static readonly TimeSpan NewMeetingGap = TimeSpan.FromMinutes(15);
    /// <summary>How long the "which meeting is this?" bar stays up; after that the current type is kept.</summary>
    private static readonly TimeSpan AskMeetingTypeFor = TimeSpan.FromMinutes(5);
    private DispatcherTimer _askTimer = null!;

    private Mutex? _singleInstance;
    private EventWaitHandle? _showMeetingsSignal;
    private ILoggerFactory _loggerFactory = null!;
    private ILogger _log = null!;
    private ConfigStore _store = null!;
    private AppConfig _config = null!;
    private CaptionSelectors _selectors = null!;
    private Glossary _glossary = null!;

    private OverlayViewModel _overlayVm = null!;
    private OverlayWindow _overlay = null!;
    private TrayIcon _tray = null!;
    private CaptionReader? _reader;
    private TranslationQueue _queue = null!;
    private volatile ITranslator? _translator;

    private readonly object _transcriptGate = new();
    private TranscriptWriter? _transcript;
    private DateTimeOffset _lastTranscriptLine = DateTimeOffset.MinValue;

    public static string LogFolder { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CaptionBridge", "logs");

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new Mutex(true, @"Local\CaptionBridge.SingleInstance", out var isFirst);
        _showMeetingsSignal = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\CaptionBridge.ShowMeetings");
        if (!isFirst)
        {
            // Already running: starting the app again just brings up its Meetings window.
            _showMeetingsSignal.Set();
            Shutdown();
            return;
        }
        ThreadPool.RegisterWaitForSingleObject(_showMeetingsSignal, (_, _) => Ui(ShowMeetings), null, Timeout.Infinite, false);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(Path.Combine(LogFolder, "caption-bridge-.log"),
                rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .CreateLogger();
        _loggerFactory = new SerilogLoggerFactory(Log.Logger, dispose: false);
        _log = _loggerFactory.CreateLogger<App>();
        _log.LogInformation("Caption Bridge starting ({Version})", typeof(App).Assembly.GetName().Version);

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => _log.LogCritical(args.ExceptionObject as Exception, "Unhandled exception");
        TaskScheduler.UnobservedTaskException += (_, args) => { _log.LogError(args.Exception, "Unobserved task exception"); args.SetObserved(); };

        _store = ConfigStore.CreateDefault();
        _config = LoadOrDefault<AppConfig>(ConfigStore.SettingsFile);
        _selectors = LoadOrDefault<CaptionSelectors>(ConfigStore.SelectorsFile);
        _glossary = LoadOrDefault<Glossary>(ConfigStore.GlossaryFile);
        Theme.Apply(_config.Theme);

        _translator = CreateTranslator();
        _queue =new TranslationQueue(() => _translator, QueueOptions(), _loggerFactory.CreateLogger<TranslationQueue>());
        _queue.Translated += t => Ui(() => OnTranslated(t));
        _queue.InterimTranslated += t => Ui(() => _overlayVm.OnInterim(t));

        _overlayVm = new OverlayViewModel(_config.Overlay);
        _overlay = new OverlayWindow(_overlayVm);
        _overlay.ApplyPlacement(_config.Overlay);
        _overlay.HotkeyError += msg => _tray?.ShowBalloon("Hotkey", msg, System.Windows.Forms.ToolTipIcon.Warning);
        _overlay.MeetingTypeChosen += SetMeetingType;
        _overlayVm.MeetingTypes = _config.Transcript.MeetingTypes;
        _overlayVm.MeetingType = _config.Transcript.MeetingType;
        _askTimer = new DispatcherTimer { Interval = AskMeetingTypeFor };
        _askTimer.Tick += (_, _) => { _askTimer.Stop(); _overlayVm.AskMeetingType = false; };
        // The overlay starts hidden: the Meetings window opens first and has a button for it. Its window
        // handle is still needed now, for the global hotkeys.
        new System.Windows.Interop.WindowInteropHelper(_overlay).EnsureHandle();
        _overlay.ClickThrough = _config.Overlay.ClickThrough;

        _tray = new TrayIcon();
        _tray.StartStopClicked += () => { if (_reader?.IsRunning == true) StopReader(); else StartReader(); UpdateTray(); };
        _tray.ToggleOverlayClicked += ToggleOverlay;
        _tray.ClickThroughClicked += ToggleClickThrough;
        _tray.SettingsClicked += ShowSettings;
        _tray.OpenTranscriptsClicked += () => OpenFolder(_config.Transcript.ResolveFolder());
        _tray.OpenConfigClicked += () => { _store.EnsureUserCopy(ConfigStore.SelectorsFile); _store.EnsureUserCopy(ConfigStore.GlossaryFile); OpenFolder(_store.UserDir); };
        _tray.OpenLogsClicked += () => OpenFolder(LogFolder);
        _tray.ExitClicked += () => _ = ExitAsync();
        _tray.SimulatorClicked += ToggleSimulator;
        _tray.MeetingTypeClicked += SetMeetingType;
        _tray.NewTranscriptClicked += StartNewTranscript;
        _tray.MeetingsClicked += ShowMeetings;
        _tray.AssistantClicked += ToggleAssistant;
        _tray.Trace = m => _log.LogInformation("{TrayEvent}", m);
        _overlay.MeetingsClicked += ShowMeetings;
        _overlay.AssistantClicked += ToggleAssistant;

        InitAssistant();
        RegisterHotkeys();
        StartReader();
        UpdateTray();
        ShowMeetings();

        if (Array.Exists(e.Args, a => a.Equals("--simulate", StringComparison.OrdinalIgnoreCase)))
            ToggleSimulator();

        if (_translator == null && _config.Translator.Enabled)
            _tray.ShowBalloon("Caption Bridge", "No Anthropic API key yet: right-click the tray icon → Settings. Captions are shown in English until then.");
    }

    // ---------- wiring ----------

    private T LoadOrDefault<T>(string file) where T : new()
    {
        try
        {
            return _store.Load<T>(file);
        }
        catch (InvalidDataException ex)
        {
            _log.LogError("{Message}", ex.Message);
            System.Windows.MessageBox.Show($"{ex.Message}\n\nUsing built-in defaults instead.", "Caption Bridge",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return new T();
        }
    }

    private TranslationQueueOptions QueueOptions() => new()
    {
        MaxBatchLines = Math.Clamp(_config.Translator.MaxBatchLines, 1, 3),
        ContextLines = Math.Clamp(_config.Translator.ContextLines, 0, 10),
        TranslateWhileSpeaking = _config.Translator.TranslateWhileSpeaking,
    };

    private ITranslator? CreateTranslator()
    {
        if (!_config.Translator.Enabled) return null;
        var key = ReadApiKey();

        if (key == null && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
        {
            _log.LogWarning("No API key configured; translation is off");
            return null;
        }
        _log.LogInformation("Translator: {Model} (key from {Source})", _config.Translator.Model,
            key != null ? "Credential Manager" : "ANTHROPIC_API_KEY");
        return new ClaudeTranslator(_config.Translator, _glossary, key, _loggerFactory.CreateLogger<ClaudeTranslator>());
    }

    /// <summary>The key from Windows Credential Manager, or null (then the SDK falls back to ANTHROPIC_API_KEY).</summary>
    private string? ReadApiKey()
    {
        try
        {
            return CredentialStore.Read(CredentialStore.ApiKeyTarget);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Could not read the API key from Credential Manager: {Message}", ex.Message);
            return null;
        }
    }

    private void StartReader()
    {
        if (_reader?.IsRunning == true) return;
        _reader?.Dispose();
        _reader = new CaptionReader(_config.Reader, _selectors, _loggerFactory.CreateLogger<CaptionReader>());
        _reader.CaptionPartial += e =>
        {
            _queue.OnPartial(e); // reader thread: settled sentences start translating while the speaker goes on
            Ui(() => _overlayVm.OnPartial(e));
        };
        _reader.CaptionDiscarded += e =>
        {
            _queue.OnDiscarded(e);
            Ui(() => _overlayVm.OnDiscarded(e));
        };
        _reader.CaptionFinal += e =>
        {
            _queue.Enqueue(e); // straight from the reader thread: don't wait for the UI
            Ui(() => _overlayVm.OnFinal(e));
        };
        _reader.StatusChanged += s => Ui(() => { _overlayVm.SetStatus(s); UpdateTray(); });
        _reader.Start();
    }

    /// <summary>Called on the UI thread, so it does not wait for the reader thread (see CaptionReader.Stop).</summary>
    private void StopReader()
    {
        _reader?.Stop(wait: false);
        _overlayVm.SetStatus(new ReaderStatus(ReaderState.Stopped, "Paused — right-click the tray icon → Start reading"));
    }

    private void OnTranslated(CaptionTranslation t)
    {
        _overlayVm.OnTranslated(t);
        TrackMeetingLine(t);
        if (!t.IsFallback && t.Latency > TimeSpan.FromSeconds(1.5))
            _log.LogInformation("Slow translation: {Ms} ms after finalize", (int)t.Latency.TotalMilliseconds);
        WriteTranscript(t);
    }

    private void WriteTranscript(CaptionTranslation t)
    {
        if (!_config.Transcript.Enabled) return;
        lock (_transcriptGate)
        {
            // A long silence means a new meeting: start new files.
            if (_transcript == null || t.FinalizedAt - _lastTranscriptLine > NewMeetingGap)
            {
                try
                {
                    _transcript = new TranscriptWriter(_config.Transcript.ResolveFolder(), _config.Transcript.MeetingType,
                        t.StartedAt, _loggerFactory.CreateLogger<TranscriptWriter>(), _config.Transcript.Srt);
                    _log.LogInformation("Transcript: {Path}", _transcript.Folder);
                    // New meeting: ask which one it is (the last type is used until the user picks).
                    _overlayVm.AskMeetingType = true;
                    _askTimer.Stop();
                    _askTimer.Interval = AskMeetingTypeFor;
                    _askTimer.Start();
                }
                catch (Exception ex)
                {
                    _log.LogWarning("Cannot create transcript: {Message}", ex.Message);
                    return;
                }
            }
            _lastTranscriptLine = t.FinalizedAt;
            _transcript.Add(t);
        }
    }

    /// <summary>Picks the meeting type; a meeting already being written moves to the new type's folder.</summary>
    private void SetMeetingType(string type)
    {
        _config.Transcript.MeetingType = type;
        SaveConfigQuietly();
        _overlayVm.MeetingType = type;
        // Keep the bar a moment so the ✓ is seen; the footer "📁 type ▾" button reopens it to pick again.
        _askTimer.Stop();
        if (_overlayVm.AskMeetingType)
        {
            _askTimer.Interval = TimeSpan.FromSeconds(2.5);
            _askTimer.Start();
        }
        lock (_transcriptGate)
        {
            if (_transcript != null)
            {
                _transcript.ChangeMeetingType(type);
                _log.LogInformation("Transcript moved to {Path}", _transcript.Folder);
            }
        }
        UpdateTray();
    }

    /// <summary>The next caption line starts a new meeting folder (for back-to-back meetings).</summary>
    private void StartNewTranscript()
    {
        lock (_transcriptGate) _transcript = null;
        _overlayVm.Clear();
        ResetAssistant();
        _log.LogInformation("New transcript requested");
        _tray.ShowBalloon("Caption Bridge", $"New meeting: {_config.Transcript.MeetingType}. The next caption starts a new transcript.");
    }

    // ---------- caption simulator ----------

    private const string SimulatorProcess = "powershell";
    private Process? _simulator;
    private bool IsSimulating => _simulator is { HasExited: false };

    /// <summary>
    /// Opens tools\FakeCaptions.ps1, a window that behaves like the Teams caption pane, and lets the
    /// reader search powershell.exe windows too, so the whole pipeline (overlay, Claude, transcript)
    /// can be tested without a meeting.
    /// </summary>
    private void ToggleSimulator()
    {
        if (IsSimulating)
        {
            StopSimulator();
            UpdateTray();
            return;
        }

        var script = Path.Combine(AppContext.BaseDirectory, "tools", "FakeCaptions.ps1");
        if (!File.Exists(script))
        {
            _tray.ShowBalloon("Simulator", $"Not found: {script}", System.Windows.Forms.ToolTipIcon.Warning);
            return;
        }

        // The stopped reader thread may still be finishing a search: replace the list, never edit it in place.
        StopReader();
        if (!_selectors.ProcessNames.Contains(SimulatorProcess, StringComparer.OrdinalIgnoreCase))
            _selectors.ProcessNames = [.. _selectors.ProcessNames, SimulatorProcess];

        _simulator = Process.Start(new ProcessStartInfo("powershell.exe",
            $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true, // no console; the WinForms caption window still shows
        });
        if (_simulator != null)
        {
            _simulator.EnableRaisingEvents = true;
            var started = _simulator;
            started.Exited += (_, _) => Ui(() =>
            {
                if (_simulator != started) return; // already handled by StopSimulator
                StopSimulator(); // user closed the simulator window
                UpdateTray();
            });
        }
        _log.LogInformation("Caption simulator started");
        StartReader();
        UpdateTray();
    }

    private void StopSimulator()
    {
        try
        {
            if (IsSimulating) _simulator!.Kill();
        }
        catch (Exception ex)
        {
            _log.LogDebug("Stopping simulator: {Message}", ex.Message);
        }
        _simulator = null;

        // The stopped reader thread may still be finishing a search: replace the list, never edit it in place.
        var wasRunning = _reader?.IsRunning == true;
        if (wasRunning) _reader!.Stop(wait: false);
        _selectors.ProcessNames = _selectors.ProcessNames
            .Where(p => !p.Equals(SimulatorProcess, StringComparison.OrdinalIgnoreCase)).ToList();
        if (wasRunning && !Dispatcher.HasShutdownStarted) StartReader();
    }

    // ---------- UI actions ----------

    private void RegisterHotkeys() => _overlay.SetHotkeys(new (string, Action)[]
    {
        (_config.Overlay.ClickThroughHotkey, ToggleClickThrough),
        (_config.Overlay.ToggleOverlayHotkey, ToggleOverlay),
    });

    private void ToggleClickThrough()
    {
        _overlay.ClickThrough = !_overlay.ClickThrough;
        _config.Overlay.ClickThrough = _overlay.ClickThrough;
        if (_overlay.ClickThrough && !_overlay.IsVisible) _overlay.Show();
        SaveConfigQuietly();
        UpdateTray();
    }

    private void ToggleOverlay()
    {
        if (_overlay.IsVisible) _overlay.Hide();
        else _overlay.Show();
        UpdateTray();
    }

    private void ShowSettings()
    {
        foreach (Window w in Windows)
        {
            if (w is SettingsWindow open) { open.Activate(); return; }
        }

        _overlay.SavePlacement(_config.Overlay);
        var dlg = new SettingsWindow(_config, _store);
        if (dlg.ShowDialog() != true) return;

        var old = _config;
        _config = dlg.Result;
        _config.Overlay.ClickThrough = _overlay.ClickThrough;
        _config.Analysis.PanelVisible = _assistant.IsVisible;
        SaveConfigQuietly();

        // Reload editable files: the user may have changed them from the dialog.
        _selectors = LoadOrDefault<CaptionSelectors>(ConfigStore.SelectorsFile);
        if (IsSimulating) _selectors.ProcessNames.Add(SimulatorProcess);
        _glossary = LoadOrDefault<Glossary>(ConfigStore.GlossaryFile);
        _translator = CreateTranslator();
        _analyzer = CreateAnalyzer();

        _overlayVm.ApplyOptions(_config.Overlay);
        Theme.Apply(_config.Theme);
        RegisterHotkeys();

        // Reader options and selectors are read when it starts: restart it (if it was running) to apply them.
        if (_reader?.IsRunning == true)
        {
            StopReader();
            StartReader();
        }
        if (old.Translator.Model != _config.Translator.Model)
            _log.LogInformation("Model changed to {Model}", _config.Translator.Model);

        if (!_config.Transcript.Enabled) lock (_transcriptGate) _transcript = null;
        _overlayVm.MeetingTypes = _config.Transcript.MeetingTypes;
        _overlayVm.MeetingType = _config.Transcript.MeetingType;
        UpdateTray();
        _log.LogInformation("Settings saved");
    }

    private void SaveConfigQuietly()
    {
        try
        {
            _store.Save(ConfigStore.SettingsFile, _config);
        }
        catch (Exception ex)
        {
            _log.LogWarning("Could not save settings: {Message}", ex.Message);
        }
    }

    private void UpdateTray() => _tray?.Update(
        reading: _reader?.IsRunning == true,
        overlayVisible: _overlay.IsVisible,
        clickThrough: _overlay.ClickThrough,
        status: _overlayVm.Status,
        simulating: IsSimulating,
        meetingTypes: _config.Transcript.MeetingTypes,
        meetingType: _config.Transcript.MeetingType,
        assistant: _assistant?.IsVisible == true);

    private static void OpenFolder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    private void Ui(Action action)
    {
        if (Dispatcher.HasShutdownStarted) return;
        Dispatcher.BeginInvoke(action, DispatcherPriority.Normal);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _log.LogError(e.Exception, "UI error");
        e.Handled = true;
        _tray?.ShowBalloon("Caption Bridge error", e.Exception.Message, System.Windows.Forms.ToolTipIcon.Error);
    }

    private async Task ExitAsync()
    {
        _log.LogInformation("Exiting");
        try
        {
            _overlay.SavePlacement(_config.Overlay);
            if (_assistant.IsVisible) _assistant.SavePlacement(_config.Analysis);
            _analysisCts?.Cancel();
            SaveConfigQuietly();
            // Reader first, and waiting for it: its last lines must be flushed before the queue completes.
            _reader?.Stop();
            StopSimulator();
            await _queue.CompleteAsync(TimeSpan.FromSeconds(3)); // finish in-flight translations for the transcript
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Error during shutdown");
        }
        finally
        {
            _tray.Dispose();
            foreach (Window w in Windows.OfType<Window>().ToList()) w.Close();
            Pronouncer.Dispose();
            Log.CloseAndFlush();
            _singleInstance?.ReleaseMutex();
            Shutdown();
        }
    }
}
