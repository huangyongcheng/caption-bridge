namespace CaptionBridge.Core.Translation;

public sealed record TranslationLine(string Speaker, string Text);

/// <param name="Context">Previous lines (already translated), for consistency. Not to be translated.</param>
/// <param name="Lines">Lines to translate, in order.</param>
public sealed record TranslationRequest(IReadOnlyList<TranslationLine> Context, IReadOnlyList<TranslationLine> Lines);

/// <summary>A translation provider. Must return exactly one translation per input line, in order.</summary>
public interface ITranslator
{
    string Name { get; }
    Task<IReadOnlyList<string>> TranslateAsync(TranslationRequest request, CancellationToken ct);
}

/// <summary>Terms that must stay unchanged, and preferred translations.</summary>
public sealed class Glossary
{
    /// <summary>Names, products, acronyms: keep exactly as written.</summary>
    public List<string> DoNotTranslate { get; set; } = [];
    /// <summary>English term -> preferred Vietnamese.</summary>
    public Dictionary<string, string> Preferred { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool IsEmpty => DoNotTranslate.Count == 0 && Preferred.Count == 0;
}

/// <summary>Result for one caption line.</summary>
/// <param name="IsFallback">True when translation failed and <see cref="Translated"/> is the original English.</param>
public sealed record CaptionTranslation(
    string LineId, string Speaker, string Original, string Translated, bool IsFallback,
    DateTimeOffset StartedAt, DateTimeOffset FinalizedAt, TimeSpan Latency)
{
    /// <summary>When the line was translated piece by piece while it was spoken: the pieces, in order
    /// (their Vietnamese joined is <see cref="Translated"/>). Null for a line translated in one go.</summary>
    public IReadOnlyList<TranslatedPiece>? Pieces { get; init; }
}

/// <summary>One piece of a long line, translated on its own.</summary>
public sealed record TranslatedPiece(string English, string Vietnamese);
