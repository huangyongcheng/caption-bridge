using System.Text;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Models.Messages;
using CaptionBridge.Core.Config;
using Microsoft.Extensions.Logging;

namespace CaptionBridge.Core.Translation;

/// <summary>
/// Translates caption lines with the Claude Messages API (official Anthropic .NET SDK).
/// Lines are numbered in the request and the reply is parsed back by number, so a batch of
/// 1–3 lines needs one round trip. The system prompt + glossary are stable and marked for
/// prompt caching; the per-request context and lines go in the user message.
/// Timeouts, 429 and 5xx are retried by the SDK with exponential backoff (MaxRetries).
/// </summary>
public sealed class ClaudeTranslator : ITranslator
{
    private readonly AnthropicClient _client;
    private readonly TranslatorOptions _options;
    private readonly ILogger _log;
    private readonly string _systemPrompt;

    public string Name => $"Claude ({_options.Model})";

    /// <param name="apiKey">Key from Credential Manager. Null: the SDK's default resolution
    /// (ANTHROPIC_API_KEY, or a profile from <c>ant auth login</c>).</param>
    public ClaudeTranslator(TranslatorOptions options, Glossary glossary, string? apiKey, ILogger<ClaudeTranslator> log)
    {
        _options = options;
        _log = log;
        _systemPrompt = BuildSystemPrompt(options.SystemPrompt, glossary);
        _client = string.IsNullOrWhiteSpace(apiKey)
            ? new AnthropicClient
            {
                Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds),
                MaxRetries = options.MaxRetries,
            }
            : new AnthropicClient
            {
                ApiKey = apiKey,
                Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds),
                MaxRetries = options.MaxRetries,
            };
    }

    public async Task<IReadOnlyList<string>> TranslateAsync(TranslationRequest request, CancellationToken ct)
    {
        if (request.Lines.Count == 0) return [];

        var response = await _client.Messages.Create(new MessageCreateParams
        {
            Model = _options.Model,
            MaxTokens = _options.MaxTokens,
            // Short, latency-sensitive task: no thinking, low effort.
            Thinking = new ThinkingConfigDisabled(),
            OutputConfig = new OutputConfig { Effort = Effort.Low },
            System = new List<TextBlockParam>
            {
                new() { Text = _systemPrompt, CacheControl = new CacheControlEphemeral() },
            },
            Messages = [new UserMessageParam { Content = BuildUserMessage(request) }],
        }, cancellationToken: ct);

        if (response.StopReason == "refusal")
            throw new TranslationException("The model declined to translate this text.");

        var text = string.Concat(response.Content.Select(b => b.Value).OfType<TextBlock>().Select(t => t.Text));
        _log.LogDebug("Claude usage: in={In} out={Out} cacheRead={CacheRead}",
            response.Usage.InputTokens, response.Usage.OutputTokens, response.Usage.CacheReadInputTokens);

        var parsed = ParseNumbered(text, request.Lines.Count);
        if (parsed == null)
            throw new TranslationException($"Could not split the reply into {request.Lines.Count} line(s).");
        return parsed;
    }

    internal static string BuildSystemPrompt(string basePrompt, Glossary glossary)
    {
        var sb = new StringBuilder(basePrompt.Trim());
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("The input is live speech-to-text from a meeting: it can be unpunctuated or contain recognition errors. " +
                      "Translate the intended meaning, in a natural spoken register.");
        sb.AppendLine("Lines under \"Context\" were already translated; use them only to keep terms, pronouns and tone consistent.");
        sb.AppendLine("A line may be only the next piece of a sentence that started in the last context line or goes on later: " +
                      "translate just that piece so that the pieces read naturally one after another.");
        sb.AppendLine("Reply with one line per numbered input line, in the same order, each starting with its number and a period " +
                      "(\"1. …\"). Do not include the speaker's name, notes, or the English text.");

        if (glossary.DoNotTranslate.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Keep these terms exactly as written (do not translate):");
            foreach (var term in glossary.DoNotTranslate.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().Order())
                sb.Append("- ").AppendLine(term.Trim());
        }
        if (glossary.Preferred.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Preferred translations:");
            foreach (var (en, vi) in glossary.Preferred.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase))
                sb.Append("- ").Append(en.Trim()).Append(" → ").AppendLine(vi.Trim());
        }
        return sb.ToString().TrimEnd();
    }

    internal static string BuildUserMessage(TranslationRequest request)
    {
        var sb = new StringBuilder();
        if (request.Context.Count > 0)
        {
            sb.AppendLine("Context (do not translate):");
            foreach (var c in request.Context) sb.Append(Label(c.Speaker)).AppendLine(OneLine(c.Text));
            sb.AppendLine();
        }
        sb.AppendLine(request.Lines.Count == 1 ? "Translate this line:" : $"Translate these {request.Lines.Count} lines:");
        for (var i = 0; i < request.Lines.Count; i++)
            sb.Append(i + 1).Append(". ").Append(Label(request.Lines[i].Speaker)).AppendLine(OneLine(request.Lines[i].Text));
        return sb.ToString().TrimEnd();

        static string Label(string speaker) => string.IsNullOrWhiteSpace(speaker) ? "" : $"[{speaker.Trim()}] ";
        static string OneLine(string s) => Regex.Replace(s, @"\s+", " ").Trim();
    }

    private static readonly Regex NumberedLine = new(@"^\s*(\d+)\s*[\.\):]\s*(.*)$", RegexOptions.Compiled);

    /// <summary>Parse "1. …" lines. Returns null if the expected numbers are not all present.</summary>
    internal static IReadOnlyList<string>? ParseNumbered(string reply, int expected)
    {
        var lines = reply.Replace("\r", "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var byNumber = new Dictionary<int, string>();
        var current = -1;
        foreach (var line in lines)
        {
            var m = NumberedLine.Match(line);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var n) && n >= 1 && n <= expected && !byNumber.ContainsKey(n))
            {
                current = n;
                byNumber[n] = StripSpeaker(m.Groups[2].Value.Trim());
            }
            else if (current > 0)
            {
                byNumber[current] = (byNumber[current] + " " + line).Trim(); // wrapped continuation
            }
        }

        if (byNumber.Count == expected && byNumber.Values.All(v => v.Length > 0))
            return Enumerable.Range(1, expected).Select(i => byNumber[i]).ToList();

        // Single line and the model forgot the number: take the whole reply.
        if (expected == 1 && byNumber.Count == 0 && lines.Length > 0)
            return [StripSpeaker(string.Join(" ", lines))];

        return null;
    }

    private static string StripSpeaker(string s) => Regex.Replace(s, @"^\[[^\]]{1,60}\]\s*", "");
}

public sealed class TranslationException(string message) : Exception(message);
