using System.Text;
using System.Text.Json;

namespace Webezida.Services;

public record LlmDraft(
    string Title,
    string Lead,
    string Body,
    string Category,
    string[] Tags,
    string[] Facts,
    string ValidationStatus,
    string Confidence,
    string Model,
    string? Error,
    string Summary = "",
    string Language = "",
    string ImagePromptJson = "{}",
    /// <summary>Up to three headline variants (TASK.md section 3); null when the path produced none.</summary>
    string[]? TitleVariants = null,
    /// <summary>Section 16 length-retry trace (JOB 0), carried from GatewayDraft so the pipeline can
    /// persist it: "length_retry_attempted before=.. bar=.. after=.. adopted=..", or "" when the single
    /// expansion retry was not attempted.</summary>
    string LengthRetryTrace = "");

public class LlmService
{
    public const string PromptVersion = "webezida-v1";
    private readonly IHttpClientFactory _http;
    private readonly IConfiguration _cfg;
    private readonly IPromptBudgetService _budget;
    private readonly ILogger<LlmService> _log;

    public LlmService(IHttpClientFactory http, IConfiguration cfg, IPromptBudgetService budget, ILogger<LlmService> log)
    {
        _http = http; _cfg = cfg; _budget = budget; _log = log;
    }

    public bool IsConfigured() =>
        SecretResolver.HasKey(_cfg, "Llm:ApiKey", "LLM_API_KEY");

    public string ActiveModel() =>
        IsConfigured() ? (_cfg["Llm:Model"] ?? "default") : "local-fallback-v1";

    public async Task<LlmDraft> GenerateAsync(
        string title, string text, string category, string sourceName, string sourceUrl,
        List<string> facts, CancellationToken ct)
    {
        if (!IsConfigured())
            return LocalDraft(title, text, category, facts);

        try
        {
            var baseUrl = (_cfg["Llm:BaseUrl"] ?? "https://api.openai.com/v1").TrimEnd('/');
            var model = _cfg["Llm:Model"] ?? "gpt-4o-mini";
            var key = SecretResolver.Read(_cfg, "Llm:ApiKey", "LLM_API_KEY");
            var lang = DetectLang(title + " " + text);
            var (sys0, user0, _) = NewsPromptBuilder.Build(new GatewayRequest(
                0, title, sourceName, sourceUrl, null, text, facts, category, "", lang, null));
            // centralized budget applies to the legacy direct-LLM path too (spec section 4)
            var (sys, user, budget) = _budget.Fit(sys0, user0, model, operation: "legacy-direct");
            if (!budget.Sent)
                return LocalDraft(title, text, category, facts,
                    $"prompt too long: {budget.FinalInputChars} chars exceeds hard max {budget.HardMax}");

            var client = _http.CreateClient("llm");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(60));
            var payload = new
            {
                model,
                temperature = 0.3,
                max_tokens = 900,
                response_format = new { type = "json_object" },
                messages = new object[]
                {
                    new { role = "system", content = sys },
                    new { role = "user", content = user }
                }
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions");
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await client.SendAsync(req, cts.Token);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            if (!resp.IsSuccessStatusCode)
                return LocalDraft(title, text, category, facts, $"LLM HTTP {(int)resp.StatusCode}: {TextUtil.Truncate(body, 300)}");
            using var doc = JsonDocument.Parse(body);
            var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
            var draft = ParseModelJson(content, category, title, text, facts, model);
            // validation: body must not contain numbers absent from source
            var validation = ValidateNumbers(draft.Body + " " + draft.Title, title + " " + text);
            return draft with { ValidationStatus = validation, Confidence = validation == "ok" ? "medium" : "low" };
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "LLM generation failed, using local fallback");
            return LocalDraft(title, text, category, facts, TextUtil.Truncate(ex.Message, 300));
        }
    }

    private LlmDraft ParseModelJson(string content, string fallbackCat, string title, string text, List<string> facts, string model)
    {
        try
        {
            var clean = content.Trim();
            if (clean.StartsWith("```")) // strip fences just in case
                clean = System.Text.RegularExpressions.Regex.Replace(clean, @"^```[a-z]*\n?|```$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
            using var d = JsonDocument.Parse(clean);
            var r = d.RootElement;
            string G(string k) => r.TryGetProperty(k, out var v) ? (v.GetString() ?? "") : "";
            var t = TextUtil.Truncate(G("title").Trim(), 200);
            var lead = TextUtil.Truncate(G("lead").Trim(), 400);
            var bdy = TextUtil.Truncate(G("body").Trim(), 1500);
            var cat = Models.NewsCategories.Normalize(G("category"));
            if (cat == "other") cat = Models.NewsCategories.Normalize(fallbackCat);
            string[] tags = [];
            if (r.TryGetProperty("tags", out var tg) && tg.ValueKind == JsonValueKind.Array)
                tags = tg.EnumerateArray().Select(x => (x.GetString() ?? "").Trim().ToLowerInvariant())
                    .Where(x => x.Length is >= 2 and <= 32).Take(5).ToArray();
            if (string.IsNullOrWhiteSpace(t)) t = TextUtil.Truncate(title, 200);
            if (string.IsNullOrWhiteSpace(bdy)) return LocalDraft(title, text, fallbackCat, facts, "empty model body");
            // three headline variants (TASK.md section 3), main one first
            var variants = r.TryGetProperty("titles", out var tv) && tv.ValueKind == JsonValueKind.Array
                ? tv.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => TextUtil.Truncate(x.GetString()!.Trim(), 200))
                    .Where(x => x.Length >= 8).Distinct(StringComparer.Ordinal).Take(3).ToArray()
                : [];
            if (variants.Length == 0) variants = [t];
            else if (!variants.Contains(t, StringComparer.Ordinal)) t = variants[0];
            return new LlmDraft(t, lead, bdy, cat, tags,
                r.TryGetProperty("facts_used", out var fu) && fu.ValueKind == JsonValueKind.Array
                    ? fu.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x != "").Take(10).ToArray() : [.. facts.Take(5)],
                "ok", "medium", model, null, TitleVariants: variants);
        }
        catch
        {
            return LocalDraft(title, text, fallbackCat, facts, "model returned invalid JSON");
        }
    }

    /// <summary>Offline fallback: extractive, facts-only, zero hallucination. Used when no API key or on LLM error.</summary>
    public LlmDraft LocalDraft(string title, string text, string category, List<string> facts, string? note = null)
    {
        var sentences = System.Text.RegularExpressions.Regex.Split((text ?? "").Trim(), @"(?<=[.!?…])\s+")
            .Select(s => s.Trim()).Where(s => s.Length >= 30).Take(5).ToList();
        string body;
        if (sentences.Count >= 2)
            body = string.Join(" ", sentences.Take(4));
        else if (!string.IsNullOrWhiteSpace(text))
            body = TextUtil.Truncate(text.Trim(), 600);
        else
            body = title.Trim();
        var lead = sentences.Count > 0 ? TextUtil.Truncate(sentences[0], 220) : TextUtil.Truncate(title, 220);
        var tags = TextUtil.ExtractKeywords(title + " " + text, 5).ToArray();
        return new LlmDraft(
            TextUtil.Truncate(title.Trim(), 200), lead, TextUtil.Truncate(body, 1200),
            Models.NewsCategories.Normalize(category), tags, facts.Take(8).ToArray(),
            "fallback-extractive", "low", "local-fallback-v1", note,
            // an offline extractive draft has exactly one honest headline
            TitleVariants: [TextUtil.Truncate(title.Trim(), 200)]);
    }

    /// <summary>Number tokens with their thousands/decimals separators intact: "16 000", "16,000",
    /// "1 600 000", "91,7", "91.7". A space only groups when exactly three digits follow it, so
    /// "80.9, 91.7" stays two numbers instead of collapsing into one. The space-grouped alternative
    /// comes FIRST on purpose: alternation is ordered, and a leading plain "16" would be matched
    /// before the spaced form could ever be tried, leaving "000" to be compared on its own.</summary>
    private static readonly System.Text.RegularExpressions.Regex NumToken = new(
        @"\d+(?:[ \u00A0\u202F]\d{3})+|\d+(?:[.,\u00A0\u202F]\d+)*",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Verifies that every number of three or more digits in the finished text really occurs
    /// in the source material. Both sides are compared as separator-free digit runs, because a Russian
    /// rewrite writes "16 000" where the English source wrote "16,000" and "91,7" where the source
    /// wrote "91.7" — comparing raw strings flagged every such honest number as a mismatch.</summary>
    public static string ValidateNumbers(string generated, string source)
    {
        var genNums = DigitRuns(generated);
        if (genNums.Count == 0) return "ok";
        var srcDigits = new HashSet<string>(DigitRuns(source));
        foreach (var digits in genNums)
            if (digits.Length >= 3 && !srcDigits.Contains(digits))
                return "number-mismatch";
        return "ok";
    }

    private static List<string> DigitRuns(string? text) =>
        NumToken.Matches(text ?? "").Select(m => new string(m.Value.Where(char.IsDigit).ToArray()))
            .Where(d => d.Length >= 3)
            .ToList();

    private static string DetectLang(string s)
    {
        int ru = s.Count(c => c >= 'А' && c <= 'я' || c == 'ё' || c == 'Ё');
        return ru >= 3 ? "ru" : "en";
    }
}
