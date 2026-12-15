using CaptionBridge.Core.Learning;
using CaptionBridge.Core.Transcripts;

namespace CaptionBridge.Core.Tests;

public class LearnSyncTests
{
    private sealed class Item(TranscriptLine line) { public TranscriptLine Line { get; } = line; }

    private static TranscriptLine Line(int n, string? text = null) => new($"16:03:{n:00}", "Alice", text ?? $"line {n}");

    private static void Sync(List<Item> items, params TranscriptLine[] lines)
    {
        StudyStore.Sync(items, lines, i => i.Line, l => new Item(l));
        Assert.Equal(lines, items.Select(i => i.Line));
    }

    [Fact]
    public void New_lines_are_added_and_known_items_kept()
    {
        var items = new List<Item> { new(Line(1)), new(Line(2)) };
        var before = items.ToList();
        Sync(items, Line(1), Line(2), Line(3), Line(4));
        Assert.Same(before[0], items[0]);
        Assert.Same(before[1], items[1]);
    }

    [Fact]
    public void A_revised_or_inserted_line_leaves_the_others_alone()
    {
        var items = new List<Item> { new(Line(1)), new(Line(2)), new(Line(4)) };
        var last = items[2];
        Sync(items, Line(1), Line(2, "line two"), Line(3), Line(4));
        Assert.Same(last, items[3]);
    }

    [Fact]
    public void Removed_and_repeated_lines_end_up_matching()
    {
        Sync([new(Line(1)), new(Line(2)), new(Line(3))], Line(2));
        Sync([new(Line(1)), new(Line(2))], Line(1), Line(1), Line(2));
        Sync([new(Line(2)), new(Line(1))], Line(1), Line(2));
    }
}
