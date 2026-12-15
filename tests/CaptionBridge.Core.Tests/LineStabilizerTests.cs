using CaptionBridge.Core.Captions;

namespace CaptionBridge.Core.Tests;

public class LineStabilizerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 11, 10, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset At(int ms) => T0.AddMilliseconds(ms);

    private static LineStabilizer Create(NewerLineRule rule = NewerLineRule.AnyNewerLine) => new(new StabilizerOptions
    {
        FinalizeDelay = TimeSpan.FromMilliseconds(800),
        NewerLineRule = rule,
        DedupWindow = TimeSpan.FromSeconds(30),
    });

    private static CaptionItem Item(string key, string speaker, string text) => new(key, speaker, text);

    [Fact]
    public void New_line_emits_partial_then_final_after_quiet_delay()
    {
        var s = Create();
        var e1 = s.Update([Item("a", "Alice", "Hello every")], At(0));
        Assert.Single(e1);
        Assert.Equal(CaptionEventKind.Partial, e1[0].Kind);

        var e2 = s.Update([Item("a", "Alice", "Hello everyone")], At(300));
        Assert.Equal(CaptionEventKind.Partial, Assert.Single(e2).Kind);

        Assert.Empty(s.Update([Item("a", "Alice", "Hello everyone")], At(1000))); // 700 ms quiet: not yet

        var e3 = s.Update([Item("a", "Alice", "Hello everyone")], At(1100)); // 800 ms quiet
        var final = Assert.Single(e3);
        Assert.Equal(CaptionEventKind.Final, final.Kind);
        Assert.Equal("Hello everyone", final.Text);
        Assert.Equal("Alice", final.Speaker);
        Assert.Equal(e1[0].LineId, final.LineId);
        Assert.Equal(At(0), final.StartedAt);
    }

    [Fact]
    public void Tick_finalizes_without_new_snapshot()
    {
        var s = Create();
        s.Update([Item("a", "Alice", "Hi")], At(0));
        Assert.Empty(s.Tick(At(799)));
        Assert.Equal(CaptionEventKind.Final, Assert.Single(s.Tick(At(800))).Kind);
        Assert.Empty(s.Tick(At(5000))); // only once
    }

    [Fact]
    public void Newer_line_finalizes_previous_line_immediately()
    {
        var s = Create();
        s.Update([Item("a", "Alice", "First sentence")], At(0));
        var events = s.Update([Item("a", "Alice", "First sentence"), Item("b", "Bob", "Second")], At(100));

        Assert.Contains(events, e => e.Kind == CaptionEventKind.Final && e.Text == "First sentence");
        Assert.Contains(events, e => e.Kind == CaptionEventKind.Partial && e.Text == "Second");
        Assert.DoesNotContain(events, e => e.Kind == CaptionEventKind.Final && e.Text == "Second");
    }

    [Fact]
    public void Same_speaker_rule_keeps_other_speakers_line_open()
    {
        var s = Create(NewerLineRule.SameSpeakerOnly);
        s.Update([Item("a", "Alice", "I think")], At(0));
        var events = s.Update([Item("a", "Alice", "I think"), Item("b", "Bob", "Yes")], At(100));
        Assert.DoesNotContain(events, e => e.Kind == CaptionEventKind.Final);

        events = s.Update([Item("a", "Alice", "I think"), Item("b", "Bob", "Yes"), Item("c", "Alice", "we should")], At(200));
        var final = Assert.Single(events, e => e.Kind == CaptionEventKind.Final);
        Assert.Equal("I think", final.Text);
    }

    [Fact]
    public void Off_rule_only_uses_delay()
    {
        var s = Create(NewerLineRule.Off);
        s.Update([Item("a", "Alice", "One")], At(0));
        Assert.DoesNotContain(s.Update([Item("a", "Alice", "One"), Item("b", "Bob", "Two")], At(100)),
            e => e.Kind == CaptionEventKind.Final);
        Assert.Contains(s.Tick(At(800)), e => e.Kind == CaptionEventKind.Final && e.Text == "One");
    }

    [Fact]
    public void Line_scrolling_out_is_finalized_and_forgotten()
    {
        var s = Create(NewerLineRule.Off);
        s.Update([Item("a", "Alice", "Going away")], At(0));
        var events = s.Update([Item("b", "Bob", "New")], At(100));

        Assert.Contains(events, e => e.Kind == CaptionEventKind.Final && e.Text == "Going away");
        Assert.Equal(1, s.TrackedCount);
    }

    [Fact]
    public void Duplicate_final_from_recreated_element_is_suppressed()
    {
        var s = Create();
        s.Update([Item("a", "Alice", "Same words.")], At(0));
        Assert.Contains(s.Tick(At(800)), e => e.Kind == CaptionEventKind.Final);

        // Teams re-renders the pane: same line, new element id, slightly different punctuation.
        var events = s.Update([Item("a2", "Alice", "same words")], At(1000));
        Assert.Empty(events);
        Assert.Empty(s.Tick(At(5000)));
    }

    [Fact]
    public void Same_text_from_different_speakers_is_not_a_duplicate()
    {
        var s = Create();
        s.Update([Item("a", "Alice", "Yes")], At(0));
        s.Tick(At(800));
        s.Update([Item("a", "Alice", "Yes"), Item("b", "Bob", "Yes")], At(900));
        Assert.Contains(s.Tick(At(1700)), e => e.Kind == CaptionEventKind.Final && e.Speaker == "Bob");
    }

    [Fact]
    public void Repeated_phrase_after_dedup_window_is_translated_again()
    {
        var s = Create();
        s.Update([Item("a", "Alice", "Okay")], At(0));
        s.Tick(At(800));
        s.Update([Item("b", "Alice", "Okay")], At(40_000));
        Assert.Contains(s.Tick(At(41_000)), e => e.Kind == CaptionEventKind.Final && e.Text == "Okay");
    }

    [Fact]
    public void Partial_that_becomes_a_duplicate_is_discarded()
    {
        var s = Create();
        s.Update([Item("a", "Alice", "Thanks")], At(0));
        s.Tick(At(800));

        // A new element starts with different text, then settles on an already-finalized text.
        s.Update([Item("a", "Alice", "Thanks"), Item("b", "Alice", "Than")], At(900));
        s.Update([Item("a", "Alice", "Thanks"), Item("b", "Alice", "Thanks")], At(1000));
        var events = s.Tick(At(1800));
        Assert.Equal(CaptionEventKind.Discarded, Assert.Single(events).Kind);
    }

    [Fact]
    public void Revision_of_finalized_line_emits_new_final_with_same_id()
    {
        var s = Create(NewerLineRule.Off);
        s.Update([Item("a", "Alice", "We ship on Monday")], At(0));
        var first = Assert.Single(s.Tick(At(800)));

        var reopened = s.Update([Item("a", "Alice", "We ship on Monday morning")], At(1000));
        Assert.Equal(CaptionEventKind.Partial, Assert.Single(reopened).Kind);

        var second = Assert.Single(s.Tick(At(1800)));
        Assert.Equal(CaptionEventKind.Final, second.Kind);
        Assert.Equal(first.LineId, second.LineId);
        Assert.Equal("We ship on Monday morning", second.Text);
    }

    [Fact]
    public void Punctuation_only_rewrite_of_final_line_is_ignored()
    {
        var s = Create();
        s.Update([Item("a", "Alice", "we ship on monday")], At(0));
        s.Tick(At(800));
        Assert.Empty(s.Update([Item("a", "Alice", "We ship on Monday.")], At(1000)));
        Assert.Empty(s.Tick(At(3000)));
    }

    [Fact]
    public void Flush_finalizes_open_lines_when_pane_disappears()
    {
        var s = Create();
        s.Update([Item("a", "Alice", "Unfinished")], At(0));
        var events = s.Flush(At(100));
        Assert.Equal(CaptionEventKind.Final, Assert.Single(events).Kind);
        Assert.Equal(0, s.TrackedCount);
    }

    [Fact]
    public void Line_keeps_its_speaker_when_the_named_line_above_scrolls_out()
    {
        var s = Create();
        // Second line has no name in Teams; the extractor inherited "Bob" from the line above.
        s.Update([Item("a", "Bob", "First"), Item("b", "Bob", "Second")], At(0));
        var secondId = s.Tick(At(800)).Single(e => e.Text == "Second").LineId;

        // "a" scrolls out: "b" is now the top line and has no name to inherit.
        var events = s.Update([Item("b", "", "Second"), Item("c", "Alice", "Third")], At(1000));
        Assert.DoesNotContain(events, e => e.LineId == secondId);
        var third = s.Tick(At(1800)).Single();
        Assert.Equal("Third", third.Text);
    }

    [Fact]
    public void Each_line_gets_its_own_id()
    {
        var s = Create();
        var a = s.Update([Item("a", "Alice", "One")], At(0)).Single();
        var b = s.Update([Item("a", "Alice", "One"), Item("b", "Alice", "Two")], At(100)).Single(e => e.Kind == CaptionEventKind.Partial);
        Assert.NotEqual(a.LineId, b.LineId);
    }

    [Theory]
    [InlineData("Hello, World!", "hello world")]
    [InlineData("  multiple   spaces ", "multiple spaces")]
    [InlineData("Xin chào — bạn", "xin chào bạn")]
    [InlineData("state-of-the-art", "state of the art")]
    public void Normalize(string input, string expected) => Assert.Equal(expected, LineStabilizer.Normalize(input));

    [Fact]
    public void Line_ids_do_not_repeat_across_stabilizers()
    {
        // The reader makes a new stabilizer on every restart; the transcript keeps lines by id.
        var first = Create();
        first.Update([Item("a", "Alice", "One")], At(0));
        var second = Create();
        second.Update([Item("a", "Alice", "Two")], At(0));
        Assert.NotEqual(first.Flush(At(100)).Single().LineId, second.Flush(At(100)).Single().LineId);
    }

    [Fact]
    public void Reused_element_with_new_words_starts_a_new_line()
    {
        var s = Create();
        var first = s.Update([Item("a", "Alice", "The login page is slow when you open it")], At(0)).Single();
        var events = s.Update([Item("a", "Alice", "Next we talk about testing")], At(300));

        Assert.Equal([CaptionEventKind.Final, CaptionEventKind.Partial], events.Select(e => e.Kind));
        Assert.Equal(first.LineId, events[0].LineId);
        Assert.Equal("The login page is slow when you open it", events[0].Text);
        Assert.NotEqual(first.LineId, events[1].LineId);
        Assert.Equal("Next we talk about testing", events[1].Text);
    }

    [Fact]
    public void Reused_element_after_final_gets_a_new_line_id()
    {
        var s = Create();
        var first = s.Update([Item("a", "Alice", "Testing is almost finished now")], At(0)).Single();
        s.Tick(At(1000));
        var next = s.Update([Item("a", "Alice", "Everyone can join on Friday")], At(5000)).Single();
        Assert.Equal(CaptionEventKind.Partial, next.Kind);
        Assert.NotEqual(first.LineId, next.LineId);
    }

    [Fact]
    public void Rewrites_of_the_same_sentence_keep_the_line()
    {
        var s = Create();
        var first = s.Update([Item("a", "Alice", "we fixed the login because I'm sure")], At(0)).Single();
        var e1 = s.Update([Item("a", "Alice", "We fixed the login, because I am sure that")], At(200)).Single();
        var e2 = s.Update([Item("a", "Alice", "So we fixed the login because I'm sure that not")], At(400)).Single();
        Assert.Equal(first.LineId, e1.LineId);
        Assert.Equal(first.LineId, e2.LineId);
    }
}
