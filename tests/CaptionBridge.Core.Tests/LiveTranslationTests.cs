using CaptionBridge.Core.Captions;
using CaptionBridge.Core.Translation;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaptionBridge.Core.Tests;

public class LiveSegmenterTests
{
    private static int Settled(string text) => LiveSegmenter.SettledWords(LiveSegmenter.Words(text));

    [Fact]
    public void A_sentence_is_settled_once_a_few_words_follow_it()
    {
        Assert.Equal(0, Settled("The new build passed every test."));
        Assert.Equal(0, Settled("The new build passed every test. Deploy"));
        Assert.Equal(6, Settled("The new build passed every test. Deploy it"));
        Assert.Equal(6, Settled("The new build passed every test. Deploy it to the staging server tonight"));
    }

    [Fact]
    public void Abbreviations_do_not_end_a_sentence()
    {
        Assert.Equal(0, Settled("We use tools e.g. Jira and Confluence every day"));
        Assert.Equal(0, Settled("Ask Mr. Smith about the release plan"));
    }

    [Fact]
    public void Long_clauses_break_at_a_comma_short_ones_do_not()
    {
        Assert.Equal(0, Settled("Yes, I think we should ship it on Friday"));
        Assert.Equal(8, Settled("When you open a ticket for the team, it shows up in Jira"));
        var longClause = "we moved the release because the team found that one of the servers was not ready yet, because nobody had checked it";
        Assert.Equal(17, Settled(longClause));
    }

    [Fact]
    public void Text_without_punctuation_is_cut_every_twenty_words()
    {
        var words = string.Join(' ', Enumerable.Range(1, 45).Select(i => $"w{i}"));
        Assert.Equal(40, Settled(words));
        Assert.Equal(0, Settled(string.Join(' ', Enumerable.Range(1, 21).Select(i => $"w{i}"))));
    }

    [Fact]
    public void Remainder_ignores_punctuation_and_case_but_not_rewritten_words()
    {
        Assert.Equal("Here is the plan.", LiveSegmenter.Remainder("Hello to everyone. Here is the plan.", "hello to everyone", 3));
        Assert.Equal("", LiveSegmenter.Remainder("Hello to everyone.", "Hello to everyone.", 3));
        Assert.Null(LiveSegmenter.Remainder("Hello to everybody. Here", "Hello to everyone.", 3));
        Assert.Null(LiveSegmenter.Remainder("So", "Hello to everyone.", 3));
    }
}

public class LiveTranslationQueueTests
{
    private sealed class FakeTranslator : ITranslator
    {
        public List<TranslationRequest> Requests { get; } = new();
        public string Name => "fake";

        public Task<IReadOnlyList<string>> TranslateAsync(TranslationRequest request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request);
            return Task.FromResult<IReadOnlyList<string>>(request.Lines.Select(l => $"<{l.Text}>").ToList());
        }
    }

    private static CaptionEvent Event(CaptionEventKind kind, string text) =>
        new(kind, "L1", "Alice", text, DateTimeOffset.Now, DateTimeOffset.Now);

    private const string First = "The new build passed every test.";
    private const string Second = "Deploy it to the staging server tonight please.";

    [Fact]
    public async Task Settled_sentences_are_translated_while_speaking_and_only_the_rest_at_the_end()
    {
        var fake = new FakeTranslator();
        await using var q = new TranslationQueue(() => fake, new TranslationQueueOptions(), NullLogger<TranslationQueue>.Instance);
        var interim = new TaskCompletionSource<InterimTranslation>();
        var final = new TaskCompletionSource<CaptionTranslation>();
        q.InterimTranslated += t => interim.TrySetResult(t);
        q.Translated += t => final.TrySetResult(t);

        q.OnPartial(Event(CaptionEventKind.Partial, First));
        q.OnPartial(Event(CaptionEventKind.Partial, First + " Deploy it to"));
        var piece = await interim.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("<The new build passed every test.>", piece.Vietnamese);
        Assert.Equal(6, piece.Words);

        q.OnPartial(Event(CaptionEventKind.Partial, First + " Deploy it to the"));
        q.Enqueue(Event(CaptionEventKind.Final, First + " " + Second));
        var done = await final.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(done.IsFallback);
        Assert.Equal($"<{First}> <{Second}>", done.Translated);
        Assert.Equal([new TranslatedPiece(First, $"<{First}>"), new TranslatedPiece(Second, $"<{Second}>")], done.Pieces!);
        Assert.Equal([First, Second], fake.Requests.Select(r => r.Lines.Single().Text));
        Assert.Equal(First, fake.Requests[1].Context.Last().Text); // the end knows how the line began
    }

    [Fact]
    public async Task A_rewritten_beginning_is_translated_whole()
    {
        var fake = new FakeTranslator();
        await using var q = new TranslationQueue(() => fake, new TranslationQueueOptions(), NullLogger<TranslationQueue>.Instance);
        var interim = new TaskCompletionSource<InterimTranslation>();
        var final = new TaskCompletionSource<CaptionTranslation>();
        q.InterimTranslated += t => interim.TrySetResult(t);
        q.Translated += t => final.TrySetResult(t);

        q.OnPartial(Event(CaptionEventKind.Partial, First + " Deploy it to"));
        await interim.Task.WaitAsync(TimeSpan.FromSeconds(5));
        const string rewritten = "The new build passed all tests. Deploy it to the staging server tonight please.";
        q.Enqueue(Event(CaptionEventKind.Final, rewritten));

        var done = await final.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal($"<{rewritten}>", done.Translated);
        Assert.Null(done.Pieces);
    }

    [Fact]
    public async Task Nothing_is_sent_early_when_the_option_is_off()
    {
        var fake = new FakeTranslator();
        await using var q = new TranslationQueue(() => fake, new TranslationQueueOptions { TranslateWhileSpeaking = false },
            NullLogger<TranslationQueue>.Instance);
        var final = new TaskCompletionSource<CaptionTranslation>();
        q.Translated += t => final.TrySetResult(t);

        q.OnPartial(Event(CaptionEventKind.Partial, First + " Deploy it to the"));
        q.Enqueue(Event(CaptionEventKind.Final, First + " " + Second));
        await final.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(fake.Requests);
    }
}
