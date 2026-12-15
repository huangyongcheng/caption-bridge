using System.Text.Json;
using System.Text.Json.Serialization;
using CaptionBridge.Core.Captions;

namespace CaptionBridge.Core.Config;

public sealed class ReaderOptions
{
    public int PollIntervalMs { get; set; } = 250;
    /// <summary>A line is final once unchanged for this long.</summary>
    public int FinalizeDelayMs { get; set; } = 800;
    public NewerLineRule NewerLineRule { get; set; } = NewerLineRule.AnyNewerLine;
    public int DedupWindowSeconds { get; set; } = 30;
    /// <summary>How often to look for the Teams window / caption pane when not connected.</summary>
    public int ReconnectIntervalMs { get; set; } = 2000;
    public int SearchMaxNodes { get; set; } = 60_000;
    public int ContainerMaxNodes { get; set; } = 3_000;

    public StabilizerOptions ToStabilizerOptions() => new()
    {
        FinalizeDelay = TimeSpan.FromMilliseconds(FinalizeDelayMs),
        NewerLineRule = NewerLineRule,
        DedupWindow = TimeSpan.FromSeconds(DedupWindowSeconds),
    };
}

public sealed class TranslatorOptions
{
    public bool Enabled { get; set; } = true;
    public string Model { get; set; } = "claude-haiku-5-5";
    public string SystemPrompt { get; set; } =
        "Translate meeting captions from English to natural Vietnamese. Keep names and product terms unchanged. Output only the translation.";
    /// <summary>Lines per request (1–3).</summary>
    public int MaxBatchLines { get; set; } = 3;
    /// <summary>Previous lines sent as context (3–5).</summary>
    public int ContextLines { get; set; } = 4;
    public int TimeoutSeconds { get; set; } = 8;
    /// <summary>SDK retries (with exponential backoff) on timeouts, 429 and 5xx.</summary>
    public int MaxRetries { get; set; } = 2;
    public int MaxTokens { get; set; } = 1024;
    /// <summary>Translate the finished sentences of a long caption line while the speaker is still talking.</summary>
    public bool TranslateWhileSpeaking { get; set; } = true;
}

public sealed class OverlayOptions
{
    public double FontSize { get; set; } = 22;
    /// <summary>Background opacity, 0–1 (text stays fully opaque).</summary>
    public double Opacity { get; set; } = 0.75;
    public bool ShowOriginal { get; set; } = true;
    public bool ClickThrough { get; set; }
    public string ClickThroughHotkey { get; set; } = "Ctrl+Alt+T";
    public string ToggleOverlayHotkey { get; set; } = "Ctrl+Alt+H";
    /// <summary>Window placement; NaN = centre near the bottom of the primary screen.</summary>
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
    public double Width { get; set; } = 900;
    public double Height { get; set; } = 260;
}

public sealed class TranscriptOptions
{
    public bool Enabled { get; set; } = true;
    /// <summary>Empty: %USERPROFILE%\Documents\TeamsCaptions.</summary>
    public string Folder { get; set; } = "";
    /// <summary>One sub-folder per meeting type; pick the type from the tray before (or during) the meeting.</summary>
    public List<string> MeetingTypes { get; set; } = new() { "AI-Factory", "AI-Daily", "Meeting-Up", "Chapterlead" };
    /// <summary>Current meeting type (sub-folder for the next transcript).</summary>
    public string MeetingType { get; set; } = "AI-Daily";
    /// <summary>Also write a bilingual .srt subtitle file.</summary>
    public bool Srt { get; set; }

    public string ResolveFolder() => string.IsNullOrWhiteSpace(Folder)
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "TeamsCaptions")
        : Environment.ExpandEnvironmentVariables(Folder);
}

/// <summary>The AI assistant: live summary and suggested questions, and analysis of saved meetings.</summary>
public sealed class AnalysisOptions
{
    public string Model { get; set; } = "claude-haiku-5-5";
    /// <summary>The assistant panel is open: analyse the meeting while it runs.</summary>
    public bool PanelVisible { get; set; }
    /// <summary>Shortest time between two live analyses.</summary>
    public int IntervalSeconds { get; set; } = 45;
    /// <summary>New caption lines needed before the live analysis is refreshed.</summary>
    public int MinNewLines { get; set; } = 4;
    public int TimeoutSeconds { get; set; } = 45;
    public int MaxTokens { get; set; } = 3000;
    /// <summary>Panel placement; NaN = top-right of the primary screen.</summary>
    public double Left { get; set; } = double.NaN;
    public double Top { get; set; } = double.NaN;
    public double Width { get; set; } = 420;
    public double Height { get; set; } = 520;
}

/// <summary>Where "add to vocabulary notebook" sends words.</summary>
public sealed class VocabularyOptions
{
    /// <summary>Used when a Hanzilingo token is saved in Settings; otherwise words go to a local file.</summary>
    public string HanzilingoUrl { get; set; } = "https://hanzilingo.com";
}

public sealed class AppConfig
{
    /// <summary>Colours of the Meetings, Add-word and Settings windows: System (follow Windows), Light or Dark.</summary>
    public string Theme { get; set; } = "System";
    /// <summary>Learn English: clicking a sentence reads it aloud.</summary>
    public bool SpeakSentenceOnClick { get; set; }
    public VocabularyOptions Vocabulary { get; set; } = new();
    public AnalysisOptions Analysis { get; set; } = new();
    public ReaderOptions Reader { get; set; } = new();
    public TranslatorOptions Translator { get; set; } = new();
    public OverlayOptions Overlay { get; set; } = new();
    public TranscriptOptions Transcript { get; set; } = new();
}

/// <summary>
/// Loads JSON config files. Lookup order: %APPDATA%\CaptionBridge\{file} (user copy, written by the
/// settings window) then the file next to the exe (shipped defaults), then built-in defaults.
/// </summary>
public sealed class ConfigStore(string appDir, string userDir)
{
    public const string SettingsFile = "appsettings.json";
    public const string SelectorsFile = "selectors.json";
    public const string GlossaryFile = "glossary.json";

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() },
    };

    public string AppDir { get; } = appDir;
    public string UserDir { get; } = userDir;

    public static ConfigStore CreateDefault() => new(
        AppContext.BaseDirectory,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CaptionBridge"));

    /// <summary>The file that is in effect (user copy first), or null if neither exists.</summary>
    public string? Locate(string fileName)
    {
        var user = Path.Combine(UserDir, fileName);
        if (File.Exists(user)) return user;
        var app = Path.Combine(AppDir, fileName);
        return File.Exists(app) ? app : null;
    }

    public T Load<T>(string fileName) where T : new()
    {
        var path = Locate(fileName);
        if (path == null) return new T();
        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Json) ?? new T();
        }
        catch (Exception ex)
        {
            throw new InvalidDataException($"Could not read {path}: {ex.Message}", ex);
        }
    }

    /// <summary>Writes to the user folder (never next to the exe).</summary>
    public void Save<T>(string fileName, T value)
    {
        Directory.CreateDirectory(UserDir);
        var path = Path.Combine(UserDir, fileName);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, Json));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Copy a shipped file to the user folder so it can be edited, and return its path.</summary>
    public string EnsureUserCopy(string fileName)
    {
        var user = Path.Combine(UserDir, fileName);
        if (File.Exists(user)) return user;
        Directory.CreateDirectory(UserDir);
        var app = Path.Combine(AppDir, fileName);
        if (File.Exists(app)) File.Copy(app, user);
        return user;
    }
}
