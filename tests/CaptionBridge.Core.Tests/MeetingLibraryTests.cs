using CaptionBridge.Core.Analysis;
using CaptionBridge.Core.Learning;
using CaptionBridge.Core.Transcripts;
using CaptionBridge.Core.Translation;
using Microsoft.Extensions.Logging.Abstractions;

namespace CaptionBridge.Core.Tests;

public class MeetingInsightTests
{
    [Fact]
    public void Parses_json_inside_a_code_fence()
    {
        var reply = """
            ```json
            {
              "summary": "Nhóm bàn về tính năng xuất dữ liệu.",
              "keyPoints": ["40% khiếu nại là về xuất dữ liệu", " "],
              "decisions": [],
              "questions": [
                { "en": "Who owns the export fix?", "vi": "Ai phụ trách sửa phần xuất dữ liệu?", "why": "Chưa rõ người làm" },
                { "en": "", "vi": "bỏ qua" }
              ]
            }
            ```
            """;

        var insight = MeetingInsight.Parse(reply);

        Assert.NotNull(insight);
        Assert.Equal("Nhóm bàn về tính năng xuất dữ liệu.", insight.Summary);
        Assert.Single(insight.KeyPoints);
        Assert.Empty(insight.ActionItems);
        var q = Assert.Single(insight.Questions);
        Assert.Equal("Who owns the export fix?", q.En);
    }

    [Theory]
    [InlineData("Sorry, I cannot do that.")]
    [InlineData("{ \"summary\": \"cut off")]
    [InlineData("{}")]
    public void Unusable_reply_gives_null(string reply) => Assert.Null(MeetingInsight.Parse(reply));

    [Fact]
    public void Markdown_has_the_questions()
    {
        var insight = new MeetingInsight
        {
            Summary = "Tóm tắt.",
            Questions = [new SuggestedQuestion { En = "When is the deadline?", Vi = "Hạn chót là khi nào?" }],
        };
        var md = insight.ToMarkdown("AI-Daily 2026-12-12 10-02", DateTimeOffset.Now, 12);
        Assert.Contains("## Tóm tắt", md);
        Assert.Contains("**When is the deadline?**", md);
        Assert.DoesNotContain("## Quyết định", md);
    }

    [Fact]
    public void Tail_cuts_at_a_line_start()
    {
        var text = "[10:00:00] a: one\n[10:00:05] b: two\n[10:00:09] a: three";
        var tail = ClaudeMeetingAnalyzer.Tail(text, 25, out var cut);
        Assert.True(cut);
        Assert.Equal("[10:00:09] a: three", tail);
        Assert.Equal(text, ClaudeMeetingAnalyzer.Tail(text, 1000, out cut));
        Assert.False(cut);
    }
}

public class MeetingLibraryTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 12, 10, 2, 0, TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 12)));

    private static CaptionTranslation Line(string id, string speaker, string text, int second) =>
        new(id, speaker, text, "vi: " + text, false, Start.AddSeconds(second), Start.AddSeconds(second + 1), TimeSpan.Zero);

    [Fact]
    public void Stats_counts_lines_speakers_and_duration()
    {
        var (lines, duration, speakers) = MeetingLibrary.Stats(
            "Meeting transcript (English): AI-Daily — 2026-12-12 10:02\n\n" +
            "[10:02:00] Anna: Good morning\n[10:02:30] The rate: it went up\n[10:05:00] Bob: Thanks\n[10:05:10] Anna: Bye\n");
        Assert.Equal(4, lines);
        Assert.Equal(TimeSpan.FromSeconds(190), duration);
        Assert.Equal(["Anna", "The rate", "Bob"], speakers);
    }

    [Fact]
    public void Scan_finds_meetings_and_move_renames_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var w = new TranscriptWriter(dir, "AI-Daily", Start, NullLogger<TranscriptWriter>.Instance);
            w.Add(Line("L1", "Anna", "Good morning", 0));
            w.Add(Line("L2", "Bob", "Status update", 60));
            w.WriteAnalysis("# analysis");
            Directory.CreateDirectory(Path.Combine(dir, "AI-Daily", "empty folder"));

            var meeting = Assert.Single(MeetingLibrary.Scan(dir));
            Assert.Equal("AI-Daily", meeting.Type);
            Assert.Equal(new DateTime(2026, 12, 12, 10, 2, 0), meeting.Start);
            Assert.Equal(2, meeting.Lines);
            Assert.Equal(TimeSpan.FromSeconds(60), meeting.Duration);
            Assert.True(meeting.HasAnalysis);

            var moved = MeetingLibrary.Move(meeting, dir, "Chapterlead");

            Assert.False(Directory.Exists(meeting.Folder));
            Assert.Equal("Chapterlead", moved.Type);
            Assert.StartsWith("Chapterlead 2026-12-12 10-02", Path.GetFileName(moved.EnglishPath));
            Assert.StartsWith("Chapterlead ", Path.GetFileName(moved.AnalysisPath));
            Assert.Equal(moved.Folder, Assert.Single(MeetingLibrary.Scan(dir)).Folder);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void Analysis_file_follows_a_live_meeting_type_change()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var w = new TranscriptWriter(dir, "AI-Daily", Start, NullLogger<TranscriptWriter>.Instance);
            w.Add(Line("L1", "Anna", "Good morning", 0));
            w.WriteAnalysis("# analysis");
            var old = w.AnalysisPath;

            w.ChangeMeetingType("Meeting-Up");

            Assert.False(File.Exists(old));
            Assert.Equal("# analysis", File.ReadAllText(w.AnalysisPath));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}

public class MeetingQaTests
{
    [Fact]
    public void Round_trips_questions_and_answers()
    {
        var turns = new[]
        {
            new QaTurn(new DateTime(2026, 12, 12, 12, 5, 0), "Ai sửa lỗi đăng nhập?", "Bob Tran sẽ sửa hôm nay [10:02:27].\n- QA đã báo lỗi này"),
            new QaTurn(new DateTime(2026, 12, 12, 12, 6, 0), "Dòng lạ:\n## Q · giả", "### A\nvẫn là câu trả lời"),
        };

        var parsed = MeetingQa.Parse(MeetingQa.ToMarkdown("AI-Daily 2026-12-12 10-02", turns));

        Assert.Equal(turns, parsed);
    }

    [Fact]
    public void Finds_timestamps_in_an_answer()
    {
        var found = MeetingQa.Timestamp().Matches("Hạn là thứ Sáu [10:02:34], có rủi ro [10:02:39].").Select(m => m.Groups[1].Value);
        Assert.Equal(["10:02:34", "10:02:39"], found);
    }

    [Fact]
    public void Empty_or_foreign_text_gives_no_turns() => Assert.Empty(MeetingQa.Parse("# something else\n\ntext"));
}

public class SentenceStudyTests
{
    [Fact]
    public void Parses_transcript_lines_with_and_without_speaker()
    {
        var lines = StudyStore.ParseTranscript(
            "Meeting transcript (English): AI-Daily — 2026-12-12 10:02\r\n\r\n[10:02:00] Bob Tran: today i fix the bug\r\n[10:02:05] and then ship it\r\n");
        Assert.Equal([new TranscriptLine("10:02:00", "Bob Tran", "today i fix the bug"), new TranscriptLine("10:02:05", "", "and then ship it")], lines);
    }

    [Fact]
    public void Reads_study_notes_by_line_number()
    {
        var lines = new[] { new TranscriptLine("10:02:00", "Bob", "today i going fix the login bug"), new TranscriptLine("10:02:05", "Bob", "Thanks.") };
        var reply = """
            {"lines":[
              {"n":2,"corrected":"Thanks.","changes":"","ipa":"/θæŋks/","vi":"Cảm ơn.","words":[{"text":"thanks","ipa":"θæŋks","pos":"Interjection","vi":"cảm ơn"}],"grammar":[]},
              {"n":1,"corrected":"Today I'm going to fix the login bug.","changes":"Thêm 'am' và 'to'.","ipa":"təˈdeɪ","vi":"Hôm nay tôi sẽ sửa lỗi đăng nhập.",
               "words":[{"text":"login bug","ipa":"ˈlɒɡɪn bʌɡ","pos":"phrase","vi":"lỗi đăng nhập"},{"text":" ","vi":"x"}],
               "grammar":[{"name":"be going to + V","pattern":"S + am/is/are + going to + V","vi":"Dự định.","example":"I'm going to call her.","exampleVi":"Tôi sẽ gọi cô ấy."}]}
            ]}
            """;

        var studies = ClaudeSentenceTutor.ParseReply(reply, lines);

        Assert.NotNull(studies);
        Assert.Equal("today i going fix the login bug", studies[0].Original);
        Assert.True(studies[0].WasCorrected);
        Assert.Equal("login bug", Assert.Single(studies[0].Words).Text);
        Assert.Equal("be going to + V", Assert.Single(studies[0].Grammar).Name);
        Assert.False(studies[1].WasCorrected);
        Assert.Equal("θæŋks", studies[1].Ipa);
        Assert.Equal("interjection", studies[1].Words[0].Pos);
    }

    [Fact]
    public void A_missing_line_makes_the_reply_unusable()
    {
        var lines = new[] { new TranscriptLine("", "", "one"), new TranscriptLine("", "", "two") };
        Assert.Null(ClaudeSentenceTutor.ParseReply("""{"lines":[{"n":1,"corrected":"One."}]}""", lines));
    }

    [Fact]
    public void Store_round_trips_by_line_text()
    {
        var path = Path.Combine(Path.GetTempPath(), "cb-learn-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var studies = new Dictionary<string, SentenceStudy>
            {
                [StudyStore.Key("hello   there")] = new() { Original = "hello   there", Corrected = "Hello there.", Vi = "Xin chào." },
            };
            StudyStore.Save(path, studies);
            var loaded = StudyStore.Load(path);
            Assert.Equal("Hello there.", loaded["hello there"].Corrected);
            Assert.Empty(StudyStore.Load(path + ".missing"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class VocabularyNotebookTests
{
    private static readonly VocabularyEntry Entry = new("write down", "raɪt daʊn", "phrase", "ghi lại",
        "Can you write down the risks in Jira?", "Bạn ghi lại các rủi ro vào Jira được không?", "AI-Daily 2026-12-12");

    private sealed class FakeServer(System.Net.HttpStatusCode status, string reply) : HttpMessageHandler
    {
        public HttpRequestMessage? Request;
        public string Body = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request;
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(status) { Content = new StringContent(reply) };
        }
    }

    [Fact]
    public async Task Local_notebook_keeps_one_entry_per_word_and_writes_csv()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cb-vocab-" + Guid.NewGuid().ToString("N"));
        try
        {
            var notebook = new LocalVocabularyNotebook(dir);
            await notebook.AddAsync(Entry, CancellationToken.None);
            await notebook.AddAsync(Entry with { Word = "Write Down", Meaning = "viết ra, \"ghi\" lại" }, CancellationToken.None);
            await notebook.AddAsync(Entry with { Word = "pilot" }, CancellationToken.None);

            var all = notebook.Load();
            Assert.Equal(["Write Down", "pilot"], all.Select(e => e.Word));
            var csv = File.ReadAllText(notebook.CsvPath);
            Assert.StartsWith("word,ipa,part_of_speech,meaning", csv);
            Assert.Contains("\"viết ra, \"\"ghi\"\" lại\"", csv);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task Hanzilingo_request_matches_its_add_vocabulary_api()
    {
        var server = new FakeServer(System.Net.HttpStatusCode.OK, """{"item":{},"created":true}""");
        using var notebook = new HanzilingoNotebook("https://hanzilingo.example", "tok-123", server);

        await notebook.AddAsync(Entry, CancellationToken.None);

        Assert.Equal("https://hanzilingo.example/api/vocab/items", server.Request!.RequestUri!.ToString());
        Assert.Equal("tok-123", server.Request.Headers.GetValues(HanzilingoNotebook.TokenHeader).Single());
        using var body = System.Text.Json.JsonDocument.Parse(server.Body);
        var root = body.RootElement;
        Assert.Equal("write down", root.GetProperty("hanzi_simplified").GetString());
        Assert.Equal("raɪt daʊn", root.GetProperty("pinyin").GetString());
        Assert.Equal("ghi lại", root.GetProperty("meaning_vi").GetString());
        Assert.Equal("en", root.GetProperty("language_code").GetString());
        Assert.Equal("phrase", root.GetProperty("pos").GetString());
        Assert.Equal("AI-Daily 2026-12-12", root.GetProperty("category_name").GetString());
        // "notes" is a JSON string holding the example sentence.
        using var notes = System.Text.Json.JsonDocument.Parse(root.GetProperty("notes").GetString()!);
        var example = notes.RootElement.GetProperty("examples")[0];
        Assert.Equal(Entry.Example, example.GetProperty("zh").GetString());
        Assert.Equal(Entry.ExampleVi, example.GetProperty("vi").GetString());
    }

    [Fact]
    public async Task Hanzilingo_rejected_token_is_reported()
    {
        using var notebook = new HanzilingoNotebook("https://hanzilingo.example", "bad",
            new FakeServer(System.Net.HttpStatusCode.Unauthorized, """{"error":"Unauthorized"}"""));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => notebook.AddAsync(Entry, CancellationToken.None));
        Assert.Contains("token", ex.Message);
    }

    [Fact]
    public void Hanzilingo_token_is_never_sent_over_plain_http() =>
        Assert.Throws<ArgumentException>(() => new HanzilingoNotebook("http://hanzilingo.example", "tok"));
}
