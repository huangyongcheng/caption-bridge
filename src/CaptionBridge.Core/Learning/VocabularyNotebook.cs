using System.Text;
using System.Text.Json;

namespace CaptionBridge.Core.Learning;

/// <summary>A word or phrase to remember, with the sentence it came from.</summary>
/// <param name="Pos">noun, verb, adjective, adverb, pronoun, preposition, conjunction, interjection, numeral, phrase or other.</param>
/// <param name="Category">Where it came from, e.g. "AI-Daily 2026-12-12".</param>
public sealed record VocabularyEntry(
    string Word, string Ipa, string Pos, string Meaning, string Example, string ExampleVi, string Category)
{
    public DateTime AddedAt { get; init; } = DateTime.Now;
    /// <summary>The user's own memory aid or remark ("ghi nhớ"); may be empty.</summary>
    public string Note { get; init; } = "";
}

/// <summary>A vocabulary notebook that words can be added to.</summary>
public interface IVocabularyNotebook
{
    string Name { get; }
    /// <summary>Adds the entry; returns a short message for the status bar. Throws on failure.</summary>
    Task<string> AddAsync(VocabularyEntry entry, CancellationToken ct);
}

/// <summary>A notebook that can also put a word on its "make a video" list ("danh sách tạo video").</summary>
public interface IVideoQueue
{
    /// <summary>Adds the word to the video list; returns a short message for the status bar. Throws on failure.</summary>
    Task<string> AddToVideoQueueAsync(VocabularyEntry entry, CancellationToken ct);
}

/// <summary>
/// Notebook kept on this PC: vocabulary.json (the data) and vocabulary.csv (the same list, for
/// importing into another app) in one folder. A word added again replaces its earlier entry.
/// </summary>
public sealed class LocalVocabularyNotebook(string folder) : IVocabularyNotebook
{
    private readonly object _gate = new();

    public string Name => "Local notebook";
    public string JsonPath { get; } = Path.Combine(folder, "vocabulary.json");
    public string CsvPath { get; } = Path.Combine(folder, "vocabulary.csv");

    public List<VocabularyEntry> Load()
    {
        lock (_gate) return LoadLocked();
    }

    private List<VocabularyEntry> LoadLocked()
    {
        if (!File.Exists(JsonPath)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<VocabularyEntry>>(File.ReadAllText(JsonPath), StudyStore.Json) ?? [];
        }
        catch (JsonException)
        {
            // Keep the unreadable file instead of overwriting it with a new list.
            File.Copy(JsonPath, JsonPath + ".damaged", overwrite: true);
            return [];
        }
    }

    public Task<string> AddAsync(VocabularyEntry entry, CancellationToken ct)
    {
        lock (_gate)
        {
            Directory.CreateDirectory(folder);
            var all = LoadLocked();
            var replaced = all.RemoveAll(e => string.Equals(e.Word.Trim(), entry.Word.Trim(), StringComparison.OrdinalIgnoreCase)) > 0;
            all.Add(entry);

            var tmp = JsonPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(all, StudyStore.Json));
            File.Move(tmp, JsonPath, overwrite: true);
            File.WriteAllText(CsvPath, ToCsv(all), new UTF8Encoding(true));
            return Task.FromResult(replaced
                ? $"Updated “{entry.Word}” in the notebook ({all.Count} words): {JsonPath}"
                : $"Added “{entry.Word}” to the notebook ({all.Count} words): {JsonPath}");
        }
    }

    public static string ToCsv(IEnumerable<VocabularyEntry> entries)
    {
        var sb = new StringBuilder("word,ipa,part_of_speech,meaning,example,example_vi,category,added_at,note\r\n");
        foreach (var e in entries)
            sb.AppendJoin(',', new[] { e.Word, e.Ipa, e.Pos, e.Meaning, e.Example, e.ExampleVi, e.Category, e.AddedAt.ToString("yyyy-MM-dd HH:mm"), e.Note ?? "" }
                .Select(Cell)).Append("\r\n");
        return sb.ToString();

        static string Cell(string s) => s.IndexOfAny([',', '"', '\n', '\r']) < 0 ? s : "\"" + s.Replace("\"", "\"\"") + "\"";
    }
}

/// <summary>
/// The user's vocabulary notebook on Hanzilingo ("sổ từ vựng"): POST /api/vocab/items with the user's
/// app token in the x-extension-token header (Hanzilingo: Settings → Extension).
/// </summary>
public sealed class HanzilingoNotebook : IVocabularyNotebook, IVideoQueue, IDisposable
{
    public const string TokenHeader = "x-extension-token";

    private readonly HttpClient _http;
    private readonly Uri _endpoint;
    private readonly Uri _videoEndpoint;

    public string Name => "Hanzilingo";

    /// <param name="handler">For tests; null uses the network.</param>
    public HanzilingoNotebook(string baseUrl, string token, HttpMessageHandler? handler = null)
    {
        var root = new Uri(baseUrl.TrimEnd('/') + "/");
        // The token is a secret: only ever send it over HTTPS (plain HTTP is for a local dev server).
        if (root.Scheme != Uri.UriSchemeHttps && !root.IsLoopback)
            throw new ArgumentException("The Hanzilingo address must start with https://", nameof(baseUrl));
        _endpoint = new Uri(root, "api/vocab/items");
        _videoEndpoint = new Uri(root, "api/flutter/vocab/create-video");
        _http = handler == null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(20);
        _http.DefaultRequestHeaders.Add(TokenHeader, token.Trim());
    }

    /// <summary>The request body for one entry (field names are Hanzilingo's; they date from its Chinese-only days).</summary>
    public static string BuildBody(VocabularyEntry e)
    {
        var examples = e.Example.Length == 0
            ? Array.Empty<object>()
            : new object[] { new { zh = e.Example, vi = e.ExampleVi } };
        var body = new Dictionary<string, object?>
        {
            ["hanzi_simplified"] = e.Word.Trim(),
            ["pinyin"] = e.Ipa,
            ["meaning_vi"] = e.Meaning,
            ["language_code"] = "en",
            ["category_name"] = e.Category.Length > 60 ? e.Category[..60] : e.Category,
            // "notes" is a JSON string, not an object.
            ["notes"] = examples.Length == 0 && string.IsNullOrWhiteSpace(e.Note)
                ? null
                : JsonSerializer.Serialize(new { examples, memo = e.Note?.Trim() ?? "" }, StudyStore.Json),
        };
        if (e.Pos.Length > 0) body["pos"] = e.Pos; // left out: Hanzilingo works it out
        return JsonSerializer.Serialize(body, new JsonSerializerOptions { Encoder = StudyStore.Json.Encoder });
    }

    public async Task<string> AddAsync(VocabularyEntry entry, CancellationToken ct)
    {
        using var content = new StringContent(BuildBody(entry), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(_endpoint, content, ct);
        if (response.IsSuccessStatusCode) return $"Added “{entry.Word}” to Hanzilingo ({entry.Category}).";
        throw await FailureAsync(response, ct);
    }

    /// <summary>
    /// The request body of Hanzilingo's "Thêm vào danh sách tạo video" for token clients (the same fields
    /// its own Add-word panel sends).
    /// </summary>
    public static string BuildVideoBody(VocabularyEntry e)
    {
        var body = new Dictionary<string, object?>
        {
            ["word"] = e.Word.Trim(),
            ["phonetic"] = e.Ipa,
            ["meaning_vi"] = e.Meaning,
        };
        if (e.Example.Length > 0)
        {
            body["example"] = e.Example;
            body["example_translation"] = e.ExampleVi;
        }
        return JsonSerializer.Serialize(body, new JsonSerializerOptions { Encoder = StudyStore.Json.Encoder });
    }

    public async Task<string> AddToVideoQueueAsync(VocabularyEntry entry, CancellationToken ct)
    {
        using var content = new StringContent(BuildVideoBody(entry), Encoding.UTF8, "application/json");
        using var response = await _http.PostAsync(_videoEndpoint, content, ct);
        if (response.IsSuccessStatusCode) return $"Added “{entry.Word}” to Hanzilingo and to its video list.";
        if ((int)response.StatusCode is 403 or 404)
            throw new InvalidOperationException(
                $"Hanzilingo answered {(int)response.StatusCode}: this account or token cannot use the video list.");
        throw await FailureAsync(response, ct);
    }

    private static async Task<InvalidOperationException> FailureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var detail = "";
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("error", out var error)) detail = error.ToString();
        }
        catch (JsonException)
        {
        }
        return new InvalidOperationException((int)response.StatusCode == 401
            ? "Hanzilingo did not accept the token. Check it in tray → Settings."
            : $"Hanzilingo answered {(int)response.StatusCode}{(detail.Length > 0 ? ": " + detail : "")}.");
    }

    public void Dispose() => _http.Dispose();
}
