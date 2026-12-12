using System.Text;
using System.Text.Json;

namespace CaptionBridge.Core.Analysis;

/// <summary>A question the listener could ask: English (to say aloud) with its Vietnamese meaning.</summary>
public sealed class SuggestedQuestion
{
    public string En { get; set; } = "";
    public string Vi { get; set; } = "";
    /// <summary>Why it is worth asking (Vietnamese, short).</summary>
    public string Why { get; set; } = "";
}

/// <summary>What the AI understood of a meeting so far. Text is Vietnamese except <see cref="SuggestedQuestion.En"/>.</summary>
public sealed class MeetingInsight
{
    public string Summary { get; set; } = "";
    public List<string> KeyPoints { get; set; } = [];
    public List<string> Decisions { get; set; } = [];
    public List<string> ActionItems { get; set; } = [];
    public List<SuggestedQuestion> Questions { get; set; } = [];

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    /// <summary>Reads the model's reply: a JSON object, possibly wrapped in a code fence or a sentence.</summary>
    public static MeetingInsight? Parse(string reply)
    {
        var start = reply.IndexOf('{');
        var end = reply.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            var insight = JsonSerializer.Deserialize<MeetingInsight>(reply[start..(end + 1)], Json);
            if (insight == null) return null;
            insight.Summary = (insight.Summary ?? "").Trim();
            insight.KeyPoints = Clean(insight.KeyPoints);
            insight.Decisions = Clean(insight.Decisions);
            insight.ActionItems = Clean(insight.ActionItems);
            insight.Questions = (insight.Questions ?? []).Where(q => q != null && !string.IsNullOrWhiteSpace(q.En)).ToList();
            foreach (var q in insight.Questions)
            {
                q.En = q.En.Trim();
                q.Vi = (q.Vi ?? "").Trim();
                q.Why = (q.Why ?? "").Trim();
            }
            return insight.IsEmpty ? null : insight;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<string> Clean(List<string>? items) =>
        (items ?? []).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList();

    public bool IsEmpty => Summary.Length == 0 && KeyPoints.Count == 0 && Questions.Count == 0;

    /// <summary>The "- analysis.md" file saved next to the transcript.</summary>
    public string ToMarkdown(string title, DateTimeOffset analyzedAt, int lines)
    {
        var sb = new StringBuilder();
        sb.Append("# ").AppendLine(title);
        sb.AppendLine();
        sb.Append("_AI analysis, ").Append(analyzedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"))
          .Append(", from ").Append(lines).AppendLine(" caption lines. Captions are speech-to-text: check names and numbers._");
        sb.AppendLine();
        sb.AppendLine("## Tóm tắt");
        sb.AppendLine();
        sb.AppendLine(Summary);
        Section(sb, "Ý chính", KeyPoints);
        Section(sb, "Quyết định", Decisions);
        Section(sb, "Việc cần làm", ActionItems);
        if (Questions.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Câu hỏi gợi ý");
            sb.AppendLine();
            foreach (var q in Questions)
            {
                sb.Append("- **").Append(q.En).AppendLine("**");
                if (q.Vi.Length > 0) sb.Append("  ").AppendLine(q.Vi);
                if (q.Why.Length > 0) sb.Append("  _").Append(q.Why).AppendLine("_");
            }
        }
        return sb.ToString();
    }

    private static void Section(StringBuilder sb, string title, List<string> items)
    {
        if (items.Count == 0) return;
        sb.AppendLine();
        sb.Append("## ").AppendLine(title);
        sb.AppendLine();
        foreach (var i in items) sb.Append("- ").AppendLine(i);
    }
}
