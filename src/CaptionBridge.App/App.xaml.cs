using System;
using System.Diagnostics;
using System.IO;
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

    private Mutex? _singleInstance;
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
        if (!isFirst)
        {
            System.Windows.MessageBox.Show("Caption Bridge is already running (see the tray icon).", "Caption Bridge");
            Shutdown();
            return;
        }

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

        _translator = CreateTranslator();
        _queue = new TranslationQueue(() => _translator, QueueOptions(), _loggerFactory.CreateLogger<TranslationQueue>());
        _queue.Translated += t => Ui(() => OnTranslated(t));

        _overlayVm = new OverlayViewModel(_config.Overlay);
        _overlay = new OverlayWindow(_overlayVm);
        _overlay.ApplyPlacement(_config.Overlay);
        _overlay.HotkeyError += msg => _tray?.ShowBalloon("Hotkey", msg, System.Windows.Forms.ToolTipIcon.Warning);
        _overlay.Show();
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

        RegisterHotkeys();
        StartReader();
        UpdateTray();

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
    };

    private ITranslator? CreateTranslator()
    {
        if (!_config.Translator.Enabled) return null;
        string? key = null;
        try { key = CredentialStore.Read(CredentialStore.ApiKeyTarget); }
        catch (Exception ex) { _log.LogWarning("Could not read the API key from Credential Manager: {Message}", ex.Message); }

        if (key == null && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
        {
            _log.LogWarning("No API key configured; translation is off");
            return null;
        }
        _log.LogInformation("Translator: {Model} (key from {Source})", _config.Translator.Model,
            key != null ? "Credential Manager" : "ANTHROPIC_API_KEY");
        return new ClaudeTranslator(_config.Translator, _glossary, key, _loggerFactory.CreateLogger<ClaudeTranslator>());
    }

    private void StartReader()
    {
        if (_reader?.IsRunning == true) return;
        _reader?.Dispose();
        _reader = new CaptionReader(_config.Reader, _selectors, _loggerFactory.CreateLogger<CaptionReader>());
        _reader.CaptionPartial += e => Ui(() => _overlayVm.OnPartial(e));
        _reader.CaptionDiscarded += e => Ui(() => _overlayVm.OnDiscarded(e));
        _reader.CaptionFinal += e =>
        {
            _queue.Enqueue(e); // straight from the reader thread: don't wait for the UI
            Ui(() => _overlayVm.OnFinal(e));
        };
        _reader.StatusChanged += s => Ui(() => { _overlayVm.SetStatus(s); UpdateTray(); });
        _reader.Start();
    }

    private void StopReader()
    {
        _reader?.Stop();
        _overlayVm.SetStatus(new ReaderStatus(ReaderState.Stopped, "Paused — right-click the tray icon → Start reading"));
    }

    private void OnTranslated(CaptionTranslation t)
    {
        _overlayVm.OnTranslated(t);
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
                    _transcript = new TranscriptWriter(_config.Transcript.ResolveFolder(), t.StartedAt,
                        _loggerFactory.CreateLogger<TranscriptWriter>());
                    _log.LogInformation("Transcript: {Path}", _transcript.TxtPath);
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
        SaveConfigQuietly();

        // Reload editable files: the user may have changed them from the dialog.
        _selectors = LoadOrDefault<CaptionSelectors>(ConfigStore.SelectorsFile);
        _glossary = LoadOrDefault<Glossary>(ConfigStore.GlossaryFile);
        _translator = CreateTranslator();

        _overlayVm.ApplyOptions(_config.Overlay);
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
        status: _overlayVm.Status);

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
            SaveConfigQuietly();
            _reader?.Stop();
            await _queue.CompleteAsync(TimeSpan.FromSeconds(3)); // finish in-flight translations for the transcript
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Error during shutdown");
        }
        finally
        {
            _tray.Dispose();
            _overlay.Close();
            Log.CloseAndFlush();
            _singleInstance?.ReleaseMutex();
            Shutdown();
        }
    }
}
