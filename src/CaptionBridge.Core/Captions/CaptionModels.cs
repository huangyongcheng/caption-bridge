namespace CaptionBridge.Core.Captions;

/// <summary>One caption line as currently shown by Teams (raw, may still be changing).</summary>
/// <param name="Key">Stable identity of the line's UI element (UIA RuntimeId), used to follow rewrites.</param>
public sealed record CaptionItem(string Key, string Speaker, string Text);

public enum CaptionEventKind
{
    /// <summary>The line is new or changed and is still being spoken.</summary>
    Partial,
    /// <summary>The line stopped changing. Emitted again with the same LineId if Teams later revises it.</summary>
    Final,
    /// <summary>A line that was shown as Partial turned out to be a duplicate and will never get a Final.</summary>
    Discarded,
}

/// <param name="LineId">Our id for the line ("L1", "L2", …). A revision keeps the id.</param>
/// <param name="StartedAt">When the line first appeared.</param>
/// <param name="Timestamp">When this event was produced.</param>
public sealed record CaptionEvent(
    CaptionEventKind Kind, string LineId, string Speaker, string Text,
    DateTimeOffset StartedAt, DateTimeOffset Timestamp);

public enum ReaderState { Stopped, WaitingForTeams, WaitingForCaptions, Reading }

public sealed record ReaderStatus(ReaderState State, string Message);
