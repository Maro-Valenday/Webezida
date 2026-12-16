using System.Text.Json;

namespace Webezida.Services;

/// <summary>Resolves "auto" to a concrete OmniRoute model id via GET {BaseUrl}/models.
/// Preference: duckduckgo → uncloseai → qwen → free → first non-image. Cached 10 min. Never throws.</summary>
public sealed class OmniRouteModelResolver
{
    private readonly IHttpClientFactory _http;
    private readonly IConfiguration _cfg;
    private readonly ILogger<OmniRouteModelResolver> _log;
    private string _cached = "";
    private DateTime _cachedAt = DateTime.MinValue;

    public OmniRouteModelResolver(IHttpClientFactory http, IConfiguration cfg, ILogger<OmniRouteModelResolver> log)
    {
        _http = http; _cfg = cfg; _log = log;
    }

    public async Task<string> ResolveAsync(string want, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(want) && !want.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase))
            return want.Trim();
        if (!string.IsNullOrEmpty(_cached) && DateTime.UtcNow - _cachedAt < TimeSpan.FromMinutes(10))
            return _cached;
        try
        {
            // Same key the rest of the app reads (LlmGateway:BaseUrl), same named default — an
            // operator pointing the app at a remote gateway gets the remote catalog here too.
            var options = _cfg.GetSection("LlmGateway").Get<OmniRouteOptions>() ?? new OmniRouteOptions();
            NewsroomRuntime.ApplyAgentOverrides(options, _cfg);
            var baseUrl = options.BaseUrl;
            var key = SecretResolver.Read(_cfg, "LlmGateway:ApiKey", "LLM_GATEWAY_API_KEY");
            var client = _http.CreateClient("omniroute");
            using var req = new HttpRequestMessage(HttpMethod.Get, OmniRouteGateway.Combine(baseUrl, "models"));
            if (!string.IsNullOrWhiteSpace(key))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key.Trim());
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            using var resp = await client.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return "";
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return "";
            var ids = data.EnumerateArray()
                .Select(e => e.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() ?? "" : "")
                .Where(s => s != "").ToList();
            var pick = ids.FirstOrDefault(s => s.Contains("duckduckgo", StringComparison.OrdinalIgnoreCase))
                ?? ids.FirstOrDefault(s => s.Contains("uncloseai", StringComparison.OrdinalIgnoreCase))
                ?? ids.FirstOrDefault(s => s.Contains("qwen", StringComparison.OrdinalIgnoreCase))
                ?? ids.FirstOrDefault(s => s.Contains("free", StringComparison.OrdinalIgnoreCase))
                ?? ids.FirstOrDefault(s => !s.Contains("image", StringComparison.OrdinalIgnoreCase)
                    && !s.Contains("whisper", StringComparison.OrdinalIgnoreCase)
                    && !s.Contains("tts", StringComparison.OrdinalIgnoreCase)
                    && !s.Contains("embed", StringComparison.OrdinalIgnoreCase))
                ?? "";
            if (pick != "")
            {
                _cached = pick; _cachedAt = DateTime.UtcNow;
                _log.LogInformation("Resolved OmniRoute auto model: {Model}", pick);
            }
            return pick;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "OmniRoute model auto-resolve failed");
            return "";
        }
    }
}
