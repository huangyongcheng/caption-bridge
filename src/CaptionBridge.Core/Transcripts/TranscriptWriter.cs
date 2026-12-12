using System.Globalization;
using System.Text;
using CaptionBridge.Core.Translation;
using Microsoft.Extensions.Logging;

namespace CaptionBridge.Core.Transcripts;

/// <summary>
/// Bilingual transcript for one meeting session, saved as .txt and .srt.
/// Lines are kept by LineId so a revised line replaces its earlier version; both files are
/// rewritten (atomically) after each change, which is cheap at meeting scale.
/// </summary>
public sealed class TranscriptWriter
{
    private readonly object _gate = new();
    private readonly List<string> _order = new();
    private readonly Dictionary<string, CaptionTranslation> _lines = new();
    private readonly ILogger _log;

    public DateTimeOffset SessionStart { get; }
    public string TxtPath { get; }
    public string SrtPath { get; }

    public TranscriptWriter(string folder, DateTimeOffset sessionStart, ILogger<TranscriptWriter> log)
    {
        _log = log;
        SessionStart = sessionStart;
        Directory.CreateDirectory(folder);
        var stem = Path.Combine(folder, $"meeting-{sessionStart:yyyy-MM-dd_HHmmss}");
        TxtPath = stem + ".txt";
        SrtPath = stem + ".srt";
    }

    public int Count { get { lock (_gate) return _order.Count; } }

    public void Add(CaptionTranslation t)
    {
        string txt, srt;
        lock (_gate)
        {
            if (!_lines.ContainsKey(t.LineId)) _order.Add(t.LineId);
            _lines[t.LineId] = t;
            var ordered = _order.Select(id => _lines[id]).ToList();
            txt = TranscriptFormat.Text(ordered, SessionStart);
            srt = TranscriptFormat.Srt(ordered, SessionStart);
        }
        try
        {
            WriteAtomic(TxtPath, txt);
            WriteAtomic(SrtPath, srt);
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
        File.Move(tmp, path, overwrite: true);
    }
}

public static class TranscriptFormat
{
    public static string Text(IEnumerable<CaptionTranslation> lines, DateTimeOffset sessionStart)
    {
        var sb = new StringBuilder();
        sb.Append("Meeting transcript — ").AppendLine(sessionStart.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        sb.AppendLine();
        foreach (var l in lines)
        {
            sb.Append('[').Append(l.StartedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture)).Append("] ");
            if (l.Speaker.Length > 0) sb.Append(l.Speaker).Append(": ");
            sb.AppendLine(l.Translated);
            if (!l.IsFallback) sb.Append("           (EN) ").AppendLine(l.Original);
            else sb.AppendLine("           (EN, not translated)");
            sb.AppendLine();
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
