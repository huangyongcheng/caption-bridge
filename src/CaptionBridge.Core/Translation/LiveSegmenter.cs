using CaptionBridge.Core.Captions;

namespace CaptionBridge.Core.Translation;

/// <summary>
/// Splits a caption line that is still being spoken into a part that can be translated now and a tail
/// that Teams may still rewrite. Teams keeps one speaker's whole monologue as one growing line, so waiting
/// for the line to finish can take a minute; finished sentences are translated as soon as they are safe.
/// Pure; works on whitespace-separated words.
/// </summary>
public static class LiveSegmenter
{
    /// <summary>Words that must follow a break before the text before it counts as settled (Teams rewrites the last few).</summary>
    public const int StableTailWords = 2;
    /// <summary>A comma ends a piece only once the piece is this long.</summary>
    public const int CommaBreakWords = 8;
    /// <summary>A piece without any punctuation is cut at this length.</summary>
    public const int MaxPieceWords = 20;

    public static string[] Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);

    /// <summary>How many leading words of <paramref name="words"/> can be translated now (0 = none yet).</summary>
    public static int SettledWords(IReadOnlyList<string> words)
    {
        var settled = 0;
        var pieceStart = 0;
        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i];
            var length = i - pieceStart + 1;
            if (!EndsSentence(w) && !(EndsClause(w) && length >= CommaBreakWords) && length < MaxPieceWords) continue;
            pieceStart = i + 1;
            if (words.Count - pieceStart >= StableTailWords) settled = pieceStart;
        }
        return settled;
    }

    /// <summary>
    /// The words of <paramref name="text"/> after <paramref name="prefixWords"/> words, when those words still
    /// read <paramref name="prefix"/> (ignoring case and punctuation); null when Teams has rewritten them.
    /// </summary>
    public static string? Remainder(string text, string prefix, int prefixWords)
    {
        var words = Words(text);
        if (words.Length < prefixWords) return null;
        var head = string.Join(' ', words.Take(prefixWords));
        if (LineStabilizer.Normalize(head) != LineStabilizer.Normalize(prefix)) return null;
        return string.Join(' ', words.Skip(prefixWords));
    }

    private static bool EndsSentence(string word)
    {
        var w = word.TrimEnd('"', '\'', ')', '”', '’');
        if (w.Length < 2 || w[^1] is not ('.' or '?' or '!')) return false;
        // "e.g." / "U.S." / "Mr." are not sentence ends.
        return !(w.Count(c => c == '.') > 1 || w is "Mr." or "Mrs." or "Ms." or "Dr." or "vs." or "etc.");
    }

    private static bool EndsClause(string word) => word.EndsWith(',') || word.EndsWith(';') || word.EndsWith(':');
}
