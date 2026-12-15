using System.Text.Json;
using System.Text.RegularExpressions;

namespace CaptionBridge.Core.Learning;

/// <summary>One caption line of a saved transcript.</summary>
public sealed record TranscriptLine(string Time, string Speaker, string Text);

/// <summary>A word or phrase of a sentence, with what a learner needs to know about it.</summary>
public sealed class StudyWord
{
    public string Text { get; set; } = "";
    public string Ipa { get; set; } = "";
    /// <summary>noun, verb, adjective, adverb, pronoun, preposition, conjunction, interjection, numeral, phrase or other.</summary>
    public string Pos { get; set; } = "";
    /// <summary>Vietnamese meaning in this sentence.</summary>
    public string Vi { get; set; } = "";
}

/// <summary>A grammar structure used in the sentence.</summary>
public sealed class StudyGrammar
{
    public string Name { get; set; } = "";
    /// <summary>The formula, e.g. "S + will + V".</summary>
    public string Pattern { get; set; } = "";
    /// <summary>Vietnamese explanation: what it means and when to use it.</summary>
    public string Vi { get; set; } = "";
    /// <summary>Another English sentence with the same structure, and its Vietnamese meaning.</summary>
    public string Example { get; set; } = "";
    public string ExampleVi { get; set; } = "";
}

/// <summary>The study notes of one caption line.</summary>
public sealed class SentenceStudy
{
    /// <summary>The line as it was captured (speech-to-text).</summary>
    public string Original { get; set; } = "";
    /// <summary>The same sentence with only grammar, spelling and punctuation fixed.</summary>
    public string Corrected { get; set; } = "";
    /// <summary>Vietnamese note on what was fixed; empty if nothing was.</summary>
    public string Changes { get; set; } = "";
    public string Ipa { get; set; } = "";
    public string Vi { get; set; } = "";
    public List<StudyWord> Words { get; set; } = [];
    public List<StudyGrammar> Grammar { get; set; } = [];

    public bool WasCorrected => !string.Equals(StudyStore.Key(Original), StudyStore.Key(Corrected), StringComparison.Ordinal);
}

/// <summary>
/// The "… - learn.json" file of a meeting: study notes per caption line, keyed by the line's text,
/// so a line is analysed once however often it is opened.
/// </summary>
public static partial class StudyStore
{
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^\[(\d\d:\d\d:\d\d)\] (?:([^:\[\]]{1,50}): )?(.*)$")]
    private static partial Regex LinePattern();

    /// <summary>Lookup key of a line: its text with whitespace collapsed.</summary>
    public static string Key(string text) => Spaces().Replace(text ?? "", " ").Trim();

    /// <summary>The caption lines of an English transcript ("[HH:mm:ss] Speaker: text").</summary>
    public static List<TranscriptLine> ParseTranscript(string english)
    {
        var lines = new List<TranscriptLine>();
        foreach (var raw in english.Replace("\r", "").Split('\n'))
        {
            var m = LinePattern().Match(raw);
            if (!m.Success) continue;
            var text = m.Groups[3].Value.Trim();
            if (text.Length > 0) lines.Add(new TranscriptLine(m.Groups[1].Value, m.Groups[2].Value.Trim(), text));
        }
        return lines;
    }

    /// <summary>
    /// Makes <paramref name="items"/> match <paramref name="lines"/> in place (a transcript still being recorded grows,
    /// and its last lines can be revised). Items whose line is unchanged are kept, so their state and the selection survive.
    /// </summary>
    public static void Sync<T>(IList<T> items, IReadOnlyList<TranscriptLine> lines, Func<T, TranscriptLine> lineOf, Func<TranscriptLine, T> create)
    {
        var wanted = lines.ToHashSet();
        for (var i = 0; i < lines.Count; i++)
        {
            while (i < items.Count && !wanted.Contains(lineOf(items[i]))) items.RemoveAt(i);
            if (i < items.Count && lineOf(items[i]) == lines[i]) continue;
            items.Insert(i, create(lines[i]));
        }
        while (items.Count > lines.Count) items.RemoveAt(items.Count - 1);
    }

    public static Dictionary<string, SentenceStudy> Load(string path)
    {
        if (!File.Exists(path)) return new Dictionary<string, SentenceStudy>();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, SentenceStudy>>(File.ReadAllText(path), Json)
                   ?? new Dictionary<string, SentenceStudy>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, SentenceStudy>(); // damaged file: analyse again
        }
    }

    public static void Save(string path, Dictionary<string, SentenceStudy> studies)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(studies, Json));
        File.Move(tmp, path, overwrite: true);
    }
}
