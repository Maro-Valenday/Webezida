using System.Net;
using System.Text;
using System.Text.Json;

namespace Webezida.Services;

/// <summary>Optional direct OpenRouter fallback (spec section 12). Disabled by default.
/// Key: OpenRouter:ApiKey else env OPENROUTER_API_KEY else env LLM_API_KEY. Never throws.
/// HTTP-Referer: OpenRouter:Referer (omit the header entirely when unset); X-Title:
/// OpenRouter:Title, default "Webezida".</summary>
public sealed class DirectOpenRouterGateway : ILlmGateway
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly IConfiguration _cfg;
    private readonly IHttpClientFactory _http;
    private readonly IPromptBudgetService _budget;
    private readonly ILogger<DirectOpenRouterGateway> _log;

    public string Name => "openrouter-direct";

    public DirectOpenRouterGateway(IConfiguration cfg, IHttpClientFactory http, IPromptBudgetService budget, ILogger<DirectOpenRouterGateway> log)
    {
        _cfg = cfg; _http = http; _budget = budget; _log = log;
    }

    public bool IsEnabled(out string model, out string key)
    {
        var s = _cfg.GetSection("OpenRouter");
        model = s.GetValue<string>("Model") ?? "openrouter/free";
        key = SecretResolver.Read(_cfg, "OpenRouter:ApiKey", "OPENROUTER_API_KEY", "LLM_API_KEY");
        return (s.GetValue<bool?>("Enabled") ?? false) && !string.IsNullOrWhiteSpace(key);
    }

    public async Task<(bool Ok, GatewayDraft? Draft, string? Error, GatewayErrorKind Kind)> GenerateAsync(
        GatewayRequest req, string model, CancellationToken ct)
    {
        if (!IsEnabled(out var cfgModel, out var key))
            return (false, null, "openrouter-direct disabled", GatewayErrorKind.Unavailable);
        var mid = string.IsNullOrWhiteSpace(model) ? cfgModel : model.Trim();
        var s = _cfg.GetSection("OpenRouter");
        var baseUrl = (s.GetValue<string>("BaseUrl") ?? "https://openrouter.ai/api/v1").Trim().TrimEnd('/');
        var useRf = s.GetValue<bool?>("UseResponseFormat") ?? false;
        // centralized budget applies to the direct-OpenRouter fallback too (spec section 4)
        var (sys, user, _ctx, _report) = NewsPromptBuilder.BuildFitted(req, _budget, mid);
        try
        {
            var client = _http.CreateClient("llm");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(90));
            var payload = new Dictionary<string, object?>
            {
                ["model"] = mid,
                ["messages"] = new[]
                {
                    new { role = "system", content = sys },
                    new { role = "user", content = user }
                },
                ["temperature"] = 0.3,
                ["max_tokens"] = 900
            };
            if (useRf) payload["response_format"] = new { type = "json_object" };
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, baseUrl + "/chat/completions")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, Json), Encoding.UTF8, "application/json")
            };
            httpReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            // OpenRouter attributes traffic by the HTTP-Referer/X-Title pair. The referer used to
            // be the literal http://127.0.0.1/, which identifies the app as a throwaway local
            // caller and is meaningless behind a VPS deployment. It is now operator supplied and
            // omitted entirely when unset, rather than advertising a loopback address.
            var referer = (s.GetValue<string>("Referer") ?? "").Trim();
            if (referer.Length > 0)
                httpReq.Headers.TryAddWithoutValidation("HTTP-Referer", referer);
            var title = (s.GetValue<string>("Title") ?? "Webezida").Trim();
            if (title.Length > 0)
                httpReq.Headers.TryAddWithoutValidation("X-Title", title);
            using var resp = await client.SendAsync(httpReq, cts.Token);
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                return (false, null, Trunc(body, "openrouter auth rejected"), GatewayErrorKind.Auth);
            if (resp.StatusCode == (HttpStatusCode)429)
            {
                var kind = body.Contains("quota", StringComparison.OrdinalIgnoreCase) ? GatewayErrorKind.Quota : GatewayErrorKind.RateLimit;
                return (false, null, Trunc(body, "openrouter rate-limited"), kind);
            }
            if (!resp.IsSuccessStatusCode)
            {
                var kind = body.Contains("quota", StringComparison.OrdinalIgnoreCase) ? GatewayErrorKind.Quota : GatewayErrorKind.Server;
                return (false, null, $"openrouter HTTP {(int)resp.StatusCode}: {Trunc(body, null)}", kind);
            }
            using var doc = JsonDocument.Parse(body);
            var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            var sliced = OmniRouteGateway.ExtractJson(content ?? "");
            DraftParts parts;
            try
            {
                using var d2 = JsonDocument.Parse(sliced);
                parts = ReadParts(d2.RootElement);
            }
            catch
            {
                return (false, null, "openrouter malformed draft JSON", GatewayErrorKind.Malformed);
            }
            if (string.IsNullOrWhiteSpace(parts.Body))
                return (false, null, "openrouter empty draft body", GatewayErrorKind.Empty);
            return (true, new GatewayDraft(
                string.IsNullOrWhiteSpace(parts.Title) ? TextUtil.Truncate(req.Title, 160) : parts.Title.Trim(),
                parts.Lead?.Trim() ?? "", parts.Summary?.Trim() ?? "", parts.Body.Trim(),
                Webezida.Models.NewsCategories.Normalize(parts.Category),
                parts.Tags, parts.Facts, "ru", "medium", "llm",
                "openrouter:" + mid, "openrouter-direct", null, GatewayErrorKind.None), null, GatewayErrorKind.None);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, null, "openrouter timeout", GatewayErrorKind.Timeout);
        }
        catch (HttpRequestException ex)
        {
            return (false, null, "openrouter unreachable: " + TextUtil.Truncate(ex.Message, 200), GatewayErrorKind.Unavailable);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "openrouter-direct failed");
            return (false, null, "openrouter error: " + TextUtil.Truncate(ex.Message, 200), GatewayErrorKind.Server);
        }
    }

    private record DraftParts(string Title, string? Lead, string? Summary, string Body, string Category, string[] Tags, string[] Facts);

    private static DraftParts ReadParts(JsonElement r)
    {
        static string G(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        string[] Arr(JsonElement e, string n)
        {
            if (!e.TryGetProperty(n, out var v) || v.ValueKind != JsonValueKind.Array) return [];
            return v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString()!.Trim().ToLowerInvariant()).Where(st => st != "").Take(10).ToArray();
        }
        var facts = r.TryGetProperty("facts_used", out var f) && f.ValueKind == JsonValueKind.Array
            ? f.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString()!.Trim()).Where(st => st != "").Take(20).ToArray()
            : [];
        return new DraftParts(G(r, "title"), G(r, "lead"), G(r, "summary"), G(r, "body"), G(r, "category"), Arr(r, "tags"), facts);
    }

    private static string Trunc(string? body, string? fallback) =>
        string.IsNullOrWhiteSpace(body) ? (fallback ?? "empty response") : TextUtil.Truncate(body.Trim(), 300);
}
