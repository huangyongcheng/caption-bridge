using System.Globalization;
using System.Text;
using CaptionBridge.Core.Translation;
using Microsoft.Extensions.Logging;

namespace CaptionBridge.Core.Transcripts;

/// <summary>
/// Transcript of one meeting, in its own folder: &lt;root&gt;\&lt;meeting type&gt;\&lt;yyyy-MM-dd HH-mm&gt;\ with
/// "... - full.txt" (Vietnamese + English) and "... - en.txt" (English only, for AI analysis); optionally a bilingual .srt.
/// Lines are kept by LineId so a revised line replaces its earlier version; the files are
/// rewritten (atomically) after each change, which is cheap at meeting scale.
/// </summary>
public sealed class TranscriptWriter
{
    private readonly object _gate = new();
    private readonly List<string> _order = new();
    private readonly Dictionary<string, CaptionTranslation> _lines = new();
    private readonly ILogger _log;
    private readonly string _root;
    private readonly bool _writeSrt;

    public DateTimeOffset SessionStart { get; }
    public string MeetingType { get; private set; } = "";
    public string Folder { get; private set; } = "";
    public string FullPath { get; private set; } = "";
    public string EnglishPath { get; private set; } = "";
    public string SrtPath { get; private set; } = "";
    /// <summary>AI analysis of this meeting (written by the app's assistant, not by this class's line updates).</summary>
    public string AnalysisPath { get; private set; } = "";
    /// <summary>Q&amp;A about this meeting (written by the Meetings window).</summary>
    public string QaPath { get; private set; } = "";
    /// <summary>English study notes (written by the Meetings window).</summary>
    public string LearnPath { get; private set; } = "";

    public TranscriptWriter(string root, string meetingType, DateTimeOffset sessionStart,
        ILogger<TranscriptWriter> log, bool writeSrt = false)
    {
        _log = log;
        _root = root;
        _writeSrt = writeSrt;
        SessionStart = sessionStart;
        SetLocation(meetingType);
    }

    public int Count { get { lock (_gate) return _order.Count; } }

    /// <summary>Folder-safe name of a meeting type; empty means "Other".</summary>
    public static string SafeName(string meetingType)
    {
        var name = string.Concat((meetingType ?? "").Trim().Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return name.Length == 0 ? "Other" : name;
    }

    private void SetLocation(string meetingType)
    {
        MeetingType = SafeName(meetingType);
        var stamp = SessionStart.ToLocalTime().ToString("yyyy-MM-dd HH-mm", CultureInfo.InvariantCulture);
        var parent = Path.Combine(_root, MeetingType);
        var folder = Path.Combine(parent, stamp);
        for (var n = 2; Directory.Exists(folder); n++) folder = Path.Combine(parent, $"{stamp} ({n})");
        Directory.CreateDirectory(folder);
        Folder = folder;
        var stem = Path.Combine(folder, $"{MeetingType} {stamp}");
        FullPath = stem + " - full.txt";
        EnglishPath = stem + " - en.txt";
        SrtPath = stem + ".srt";
        AnalysisPath = stem + MeetingLibrary.AnalysisSuffix;
        QaPath = stem + MeetingLibrary.QaSuffix;
        LearnPath = stem + MeetingLibrary.LearnSuffix;
    }

    /// <summary>
    /// Moves this meeting to another type (the type was picked after the meeting started):
    /// writes the files in the new folder and removes the old ones.
    /// </summary>
    public void ChangeMeetingType(string meetingType)
    {
        if (SafeName(meetingType) == MeetingType) return;
        lock (_gate)
        {
            var oldFolder = Folder;
            var oldFiles = new[] { FullPath, EnglishPath, SrtPath };
            var oldAnalysis = AnalysisPath;
            var oldQa = QaPath;
            var oldLearn = LearnPath;
            SetLocation(meetingType);
            WriteAllLocked();
            try
            {
                if (File.Exists(oldAnalysis)) File.Move(oldAnalysis, AnalysisPath, overwrite: true);
                if (File.Exists(oldQa)) File.Move(oldQa, QaPath, overwrite: true);
                if (File.Exists(oldLearn)) File.Move(oldLearn, LearnPath, overwrite: true);
                foreach (var f in oldFiles) if (File.Exists(f)) File.Delete(f);
                if (!Directory.EnumerateFileSystemEntries(oldFolder).Any()) Directory.Delete(oldFolder);
            }
            catch (Exception ex)
            {
                _log.LogWarning("Could not remove old transcript folder: {Message}", ex.Message);
            }
        }
    }

    /// <summary>Saves (replaces) the AI analysis next to the transcript.</summary>
    public void WriteAnalysis(string markdown)
    {
        lock (_gate)
        {
            try
            {
                WriteAtomic(AnalysisPath, markdown);
            }
            catch (Exception ex)
            {
                _log.LogWarning("Could not write the analysis: {Message}", ex.Message);
            }
        }
    }

    public void Add(CaptionTranslation t)
    {
        lock (_gate)
        {
            if (!_lines.ContainsKey(t.LineId)) _order.Add(t.LineId);
            _lines[t.LineId] = t;
            WriteAllLocked();
        }
    }

    private void WriteAllLocked()
    {
        if (_order.Count == 0) return;
        var ordered = _order.Select(id => _lines[id]).ToList();
        try
        {
            WriteAtomic(FullPath, TranscriptFormat.Text(ordered, SessionStart, MeetingType));
            WriteAtomic(EnglishPath, TranscriptFormat.English(ordered, SessionStart, MeetingType));
            if (_writeSrt) WriteAtomic(SrtPath, TranscriptFormat.Srt(ordered, SessionStart));
        }
        catch (Exception ex)
        {
            _log.LogWarning("Could not write transcript: {Message}", ex.Message);
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, content, new UTF8Encoding(true)); // BOM so Notepad/players detect UTF-8
        // The file may be held briefly by OneDrive sync, an antivirus scan or an editor: retry, then
        // write in place. The next line rewrites the whole file anyway, so nothing is lost for long.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tmp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 3)
            {
                Thread.Sleep(100 * (attempt + 1));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                using (var w = new StreamWriter(fs, new UTF8Encoding(true)))
                    w.Write(content);
                File.Delete(tmp);
                return;
            }
        }
    }
}

public static class TranscriptFormat
{
    private static string Header(string title, DateTimeOffset sessionStart, string meetingType) =>
        $"{title}: {meetingType} — {sessionStart.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)}";

    private static string Time(CaptionTranslation l) =>
        l.StartedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>Vietnamese with the English original under each line.</summary>
    public static string Text(IEnumerable<CaptionTranslation> lines, DateTimeOffset sessionStart, string meetingType = "")
    {
        var sb = new StringBuilder();
        sb.AppendLine(Header("Meeting transcript", sessionStart, meetingType));
        sb.AppendLine();
        foreach (var l in lines)
        {
            sb.Append('[').Append(Time(l)).Append("] ");
            if (l.Speaker.Length > 0) sb.Append(l.Speaker).Append(": ");
            sb.AppendLine(l.Translated);
            if (!l.IsFallback) sb.Append("           (EN) ").AppendLine(l.Original);
            else sb.AppendLine("           (EN, not translated)");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>English only, one line per caption: the file to give an AI for meeting analysis.</summary>
    public static string English(IEnumerable<CaptionTranslation> lines, DateTimeOffset sessionStart, string meetingType = "")
    {
        var sb = new StringBuilder();
        sb.AppendLine(Header("Meeting transcript (English)", sessionStart, meetingType));
        sb.AppendLine();
        foreach (var l in lines)
        {
            sb.Append('[').Append(Time(l)).Append("] ");
            if (l.Speaker.Length > 0) sb.Append(l.Speaker).Append(": ");
            sb.AppendLine(OneLine(l.Original));
        }
        return sb.ToString();
    }

    /// <summary>SRT cues: Vietnamese on the first line, English on the second; times relative to the session start.</summary>
    public static string Srt(IEnumerable<CaptionTranslation> lines, DateTimeOffset sessionStart)
    {
        var sb = new StringBuilder();
        var index = 0;
        foreach (var l in lines)
        {
            var start = l.StartedAt - sessionStart;
            var end = l.FinalizedAt - sessionStart;
            if (start < TimeSpan.Zero) start = TimeSpan.Zero;
            if (end < start + TimeSpan.FromSeconds(1)) end = start + TimeSpan.FromSeconds(1);

            sb.Append(++index).Append('\n');
            sb.Append(Stamp(start)).Append(" --> ").Append(Stamp(end)).Append('\n');
            var speaker = l.Speaker.Length > 0 ? l.Speaker + ": " : "";
            sb.Append(speaker).Append(OneLine(l.Translated)).Append('\n');
            if (!l.IsFallback) sb.Append(OneLine(l.Original)).Append('\n');
            sb.Append('\n');
        }
        return sb.ToString();
    }

    public static string Stamp(TimeSpan t) =>
        $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";

    private static string OneLine(string s) => s.Replace("\r", " ").Replace("\n", " ").Trim();
}
