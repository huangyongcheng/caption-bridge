using CaptionBridge.Core.Analysis;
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
