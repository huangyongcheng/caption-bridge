using System.Globalization;
using System.Text.RegularExpressions;

namespace CaptionBridge.Core.Transcripts;

/// <summary>One saved meeting: a folder written by <see cref="TranscriptWriter"/>.</summary>
public sealed record MeetingRecord(
    string Type, string Folder, DateTime Start, string? FullPath, string? EnglishPath, string? AnalysisPath,
    int Lines, TimeSpan Duration, IReadOnlyList<string> Speakers)
{
    public string Name => Path.GetFileName(Folder);
    public bool HasAnalysis => AnalysisPath != null;
    /// <summary>Where the analysis of this meeting is (or would be) saved.</summary>
    /// <summary>Questions asked about this meeting and their answers.</summary>
    public string QaPath => Path.Combine(Folder, $"{Type} {Name}{MeetingLibrary.QaSuffix}");
    /// <summary>English study notes of this meeting's sentences.</summary>
    public string LearnPath => Path.Combine(Folder, $"{Type} {Name}{MeetingLibrary.LearnSuffix}");
    public string AnalysisTarget => AnalysisPath ?? Path.Combine(Folder, $"{Type} {Name}{MeetingLibrary.AnalysisSuffix}");
}

/// <summary>
/// Reads the transcript folder tree: &lt;root&gt;\&lt;meeting type&gt;\&lt;yyyy-MM-dd HH-mm&gt;\ with
/// "… - full.txt", "… - en.txt" and (after an AI analysis) "… - analysis.md".
/// </summary>
public static class MeetingLibrary
{
    public const string FullSuffix = " - full.txt";
    public const string EnglishSuffix = " - en.txt";
    public const string AnalysisSuffix = " - analysis.md";
    public const string QaSuffix = " - qa.md";
    public const string LearnSuffix = " - learn.json";

    private static readonly Regex Line = new(@"^\[(\d\d:\d\d:\d\d)\] (?:([^:\[\]]{1,50}): )?", RegexOptions.Compiled);

    /// <summary>All meetings under the root, newest first.</summary>
    public static IReadOnlyList<MeetingRecord> Scan(string root)
    {
        var result = new List<MeetingRecord>();
        if (!Directory.Exists(root)) return result;
        foreach (var typeDir in Directory.EnumerateDirectories(root))
        foreach (var dir in Directory.EnumerateDirectories(typeDir))
        {
            try
            {
                if (Read(dir) is { } m) result.Add(m);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable folder: leave it out of the list.
            }
        }
        return result.OrderByDescending(m => m.Start).ToList();
    }

    /// <summary>Reads one meeting folder; null if it holds no transcript.</summary>
    public static MeetingRecord? Read(string folder)
    {
        var files = Directory.GetFiles(folder);
        var full = files.FirstOrDefault(f => f.EndsWith(FullSuffix, StringComparison.OrdinalIgnoreCase));
        var english = files.FirstOrDefault(f => f.EndsWith(EnglishSuffix, StringComparison.OrdinalIgnoreCase));
        if (full == null && english == null) return null;
        var analysis = files.FirstOrDefault(f => f.EndsWith(AnalysisSuffix, StringComparison.OrdinalIgnoreCase));

        var name = Path.GetFileName(folder);
        var start = name.Length >= 16 && DateTime.TryParseExact(name[..16], "yyyy-MM-dd HH-mm",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed
            : Directory.GetCreationTime(folder);

        var (lines, duration, speakers) = english != null ? Stats(ReadShared(english)) : (0, TimeSpan.Zero, []);
        return new MeetingRecord(Path.GetFileName(Path.GetDirectoryName(folder)!), folder, start, full, english, analysis,
            lines, duration, speakers);
    }

    /// <summary>Line count, time from first to last line, and speakers, from the English transcript.</summary>
    public static (int Lines, TimeSpan Duration, IReadOnlyList<string> Speakers) Stats(string english)
    {
        var count = 0;
        TimeSpan? min = null;
        var max = TimeSpan.Zero;
        var speakers = new List<string>();
        foreach (var raw in english.Split('\n'))
        {
            var m = Line.Match(raw);
            if (!m.Success) continue;
            count++;
            if (TimeSpan.TryParseExact(m.Groups[1].Value, @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var t))
            {
                if (min == null || t < min) min = t;
                if (t > max) max = t;
            }
            var speaker = m.Groups[2].Value.Trim();
            if (speaker.Length > 0 && !speakers.Contains(speaker, StringComparer.OrdinalIgnoreCase)) speakers.Add(speaker);
        }
        var duration = min == null ? TimeSpan.Zero : max - min.Value;
        if (duration > TimeSpan.FromHours(12)) duration = TimeSpan.FromDays(1) - duration; // ran past midnight
        return (count, duration, speakers);
    }

    /// <summary>Reads a file that the app may be rewriting at the same moment.</summary>
    public static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs);
        return reader.ReadToEnd();
    }

    /// <summary>Moves a finished meeting to another type's folder and renames its files to match.</summary>
    public static MeetingRecord Move(MeetingRecord meeting, string root, string newType)
    {
        var type = TranscriptWriter.SafeName(newType);
        if (string.Equals(type, meeting.Type, StringComparison.OrdinalIgnoreCase)) return meeting;

        var parent = Path.Combine(root, type);
        Directory.CreateDirectory(parent);
        var target = Path.Combine(parent, meeting.Name);
        for (var n = 2; Directory.Exists(target); n++) target = Path.Combine(parent, $"{meeting.Name} ({n})");
        Directory.Move(meeting.Folder, target);

        var prefix = meeting.Type + " ";
        foreach (var file in Directory.GetFiles(target))
        {
            var fileName = Path.GetFileName(file);
            if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var renamed = Path.Combine(target, type + " " + fileName[prefix.Length..]);
            if (!File.Exists(renamed)) File.Move(file, renamed);
        }
        return Read(target) ?? throw new IOException($"No transcript found in {target} after the move.");
    }
}
