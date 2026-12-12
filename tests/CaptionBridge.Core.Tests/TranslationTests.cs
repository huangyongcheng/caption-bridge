using CaptionBridge.Core.Captions;
using CaptionBridge.Core.Transcripts;
using CaptionBridge.Core.Translation;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaptionBridge.Core.Tests;

public class ClaudeTranslatorFormatTests
{
    [Fact]
    public void Parses_numbered_reply()
    {
        var r = ClaudeTranslator.ParseNumbered("1. Xin chào mọi người\n2) Chúng ta bắt đầu nhé\n3: Được", 3);
        Assert.Equal(["Xin chào mọi người", "Chúng ta bắt đầu nhé", "Được"], r);
    }

    [Fact]
    public void Joins_wrapped_continuation_lines_and_strips_echoed_speaker()
    {
        var r = ClaudeTranslator.ParseNumbered("1. [Alice] Câu dài\nđược xuống dòng\n2. Hai", 2);
        Assert.Equal(["Câu dài được xuống dòng", "Hai"], r);
    }

    [Fact]
    public void Single_line_without_number_is_accepted()
    {
        Assert.Equal(["Xin chào"], ClaudeTranslator.ParseNumbered("Xin chào", 1));
    }

    [Fact]
    public void Missing_line_returns_null()
    {
        Assert.Null(ClaudeTranslator.ParseNumbered("1. Một", 2));
    }

    [Fact]
    public void User_message_has_context_and_numbered_lines()
    {
        var msg = ClaudeTranslator.BuildUserMessage(new TranslationRequest(
            [new("Alice", "Earlier line")],
            [new("Bob", "First\nline"), new("", "Second")]));

        Assert.Contains("Context (do not translate):\n[Alice] Earlier line", msg.Replace("\r", ""));
        Assert.Contains("1. [Bob] First line", msg);
        Assert.Contains("2. Second", msg);
    }

    [Fact]
    public void System_prompt_includes_glossary()
    {
        var p = ClaudeTranslator.BuildSystemPrompt("Base prompt.", new Glossary
        {
            DoNotTranslate = ["Contoso", "Azure DevOps"],
            Preferred = new() { ["deadline"] = "hạn chót" },
        });
        Assert.StartsWith("Base prompt.", p);
        Assert.Contains("- Azure DevOps", p);
        Assert.Contains("- deadline → hạn chót", p);
    }
}

public class TranslationQueueTests
{
    private sealed class FakeTranslator(Func<TranslationRequest, IReadOnlyList<string>> impl) : ITranslator
    {
        public List<TranslationRequest> Requests { get; } = new();
        public string Name => "fake";
        public TaskCompletionSource? Gate { get; set; }

        public async Task<IReadOnlyList<string>> TranslateAsync(TranslationRequest request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request);
            if (Gate != null) await Gate.Task.WaitAsync(ct);
            return impl(request);
        }
    }

    private static CaptionEvent Final(int n, string speaker = "Alice") =>
        new(CaptionEventKind.Final, $"L{n}", speaker, $"line {n}", DateTimeOffset.Now, DateTimeOffset.Now);

    private static async Task<List<CaptionTranslation>> Collect(TranslationQueue q, int count)
    {
        var results = new List<CaptionTranslation>();
        var done = new TaskCompletionSource();
        q.Translated += t => { lock (results) { results.Add(t); if (results.Count == count) done.TrySetResult(); } };
        return await done.Task.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => results);
    }

    [Fact]
    public async Task Translates_in_order_with_batches_of_at_most_three_and_context()
    {
        var fake = new FakeTranslator(r => r.Lines.Select(l => "VI " + l.Text).ToList())
        {
            Gate = new TaskCompletionSource(),
        };
        await using var q = new TranslationQueue(() => fake, new TranslationQueueOptions { MaxBatchLines = 3, ContextLines = 2 },
            NullLogger<TranslationQueue>.Instance);
        var collect = Collect(q, 5);

        q.Enqueue(Final(1));
        await Task.Delay(100); // worker picks up line 1 alone and blocks on the gate
        for (var i = 2; i <= 5; i++) q.Enqueue(Final(i));
        fake.Gate.SetResult();

        var results = await collect;
        Assert.Equal(["L1", "L2", "L3", "L4", "L5"], results.Select(r => r.LineId));
        Assert.All(results, r => Assert.False(r.IsFallback));
        Assert.Equal("VI line 3", results[2].Translated);

        Assert.Equal([1, 3, 1], fake.Requests.Select(r => r.Lines.Count));
        Assert.Empty(fake.Requests[0].Context);
        Assert.Equal(["line 3", "line 4"], fake.Requests[2].Context.Select(c => c.Text)); // last 2 lines
    }

    [Fact]
    public async Task Falls_back_to_original_text_on_error()
    {
        var fake = new FakeTranslator(_ => throw new HttpRequestException("network down"));
        await using var q = new TranslationQueue(() => fake, new TranslationQueueOptions(), NullLogger<TranslationQueue>.Instance);
        var collect = Collect(q, 1);
        q.Enqueue(Final(1));
        var r = Assert.Single(await collect);
        Assert.True(r.IsFallback);
        Assert.Equal("line 1", r.Translated);
    }

    [Fact]
    public async Task Passes_through_when_translation_is_off()
    {
        await using var q = new TranslationQueue(() => null, new TranslationQueueOptions(), NullLogger<TranslationQueue>.Instance);
        var collect = Collect(q, 1);
        q.Enqueue(Final(1));
        Assert.True(Assert.Single(await collect).IsFallback);
    }

    [Fact]
    public async Task Unsplittable_batch_is_retried_line_by_line()
    {
        var fake = new FakeTranslator(r => r.Lines.Count > 1 ? ["only one"] : ["VI " + r.Lines[0].Text])
        {
            Gate = new TaskCompletionSource(),
        };
        await using var q = new TranslationQueue(() => fake, new TranslationQueueOptions(), NullLogger<TranslationQueue>.Instance);
        var collect = Collect(q, 3);
        q.Enqueue(Final(1));
        await Task.Delay(100);
        q.Enqueue(Final(2));
        q.Enqueue(Final(3));
        fake.Gate.SetResult();

        var results = await collect;
        Assert.Equal(["VI line 1", "VI line 2", "VI line 3"], results.Select(r => r.Translated));
        Assert.All(results, r => Assert.False(r.IsFallback));
    }
}

public class TranscriptFormatTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 11, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Srt_has_relative_times_and_both_languages()
    {
        var lines = new[]
        {
            new CaptionTranslation("L1", "Alice", "Hello", "Xin chào", false,
                Start.AddSeconds(5), Start.AddSeconds(7.25), TimeSpan.Zero),
            new CaptionTranslation("L2", "Bob", "Hi", "Hi", true,
                Start.AddHours(1).AddSeconds(1), Start.AddHours(1).AddSeconds(1.2), TimeSpan.Zero),
        };
        var srt = TranscriptFormat.Srt(lines, Start);
        Assert.Equal(
            "1\n00:00:05,000 --> 00:00:07,250\nAlice: Xin chào\nHello\n\n" +
            "2\n01:00:01,000 --> 01:00:02,000\nBob: Hi\n\n",
            srt);
    }

    [Fact]
    public void Writer_replaces_revised_line()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var w = new TranscriptWriter(dir, "AI-Daily", Start, NullLogger<TranscriptWriter>.Instance);
            w.Add(new CaptionTranslation("L1", "Alice", "We ship Monday", "Thứ Hai", false, Start, Start.AddSeconds(1), TimeSpan.Zero));
            w.Add(new CaptionTranslation("L1", "Alice", "We ship Monday morning", "Sáng thứ Hai", false, Start, Start.AddSeconds(2), TimeSpan.Zero));
            Assert.Equal(1, w.Count);
            var txt = File.ReadAllText(w.FullPath);
            Assert.Contains("Sáng thứ Hai", txt);
            Assert.DoesNotContain("(EN) We ship Monday\r", txt);
            Assert.False(File.Exists(w.SrtPath)); // off by default
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Writer_makes_one_folder_per_meeting_with_full_and_english_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var w = new TranscriptWriter(dir, "AI-Factory", Start, NullLogger<TranscriptWriter>.Instance);
            w.Add(new CaptionTranslation("L1", "Alice", "Hello team", "Chào cả nhóm", false, Start, Start.AddSeconds(1), TimeSpan.Zero));

            var stamp = Start.ToLocalTime().ToString("yyyy-MM-dd HH-mm");
            Assert.Equal(Path.Combine(dir, "AI-Factory", stamp), w.Folder);
            Assert.Equal(2, Directory.GetFiles(w.Folder).Length);
            Assert.Contains("Chào cả nhóm", File.ReadAllText(w.FullPath));
            var en = File.ReadAllText(w.EnglishPath);
            Assert.Contains("Alice: Hello team", en);
            Assert.DoesNotContain("Chào", en);

            // A second meeting in the same minute gets its own folder.
            var w2 = new TranscriptWriter(dir, "AI-Factory", Start, NullLogger<TranscriptWriter>.Instance);
            Assert.NotEqual(w.Folder, w2.Folder);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Changing_meeting_type_moves_the_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var w = new TranscriptWriter(dir, "AI-Daily", Start, NullLogger<TranscriptWriter>.Instance);
            w.Add(new CaptionTranslation("L1", "Bob", "Status update", "Cập nhật", false, Start, Start.AddSeconds(1), TimeSpan.Zero));
            var oldFolder = w.Folder;

            w.ChangeMeetingType("Chapterlead");

            Assert.False(Directory.Exists(oldFolder));
            Assert.StartsWith(Path.Combine(dir, "Chapterlead"), w.Folder);
            Assert.Contains("Bob: Status update", File.ReadAllText(w.EnglishPath));
            Assert.Contains("Chapterlead", Path.GetFileName(w.FullPath));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
