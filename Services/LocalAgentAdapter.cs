using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Webezida.Services;

public sealed record LocalAgentOptions(string BaseUrl, string Model, string ApiKey, int TimeoutSeconds, int MaxInputChars)
{
    public static LocalAgentOptions From(IConfiguration configuration)
    {
        // appsettings ships an empty AgentBaseUrl as a documented override. Empty is not a
        // configured value, so fall back to the existing gateway endpoint instead of making the
        // admin probe and the generation path disagree about which URL is active.
        var explicitBase = configuration["Newsroom:AgentBaseUrl"]?.Trim();
        var baseUrl = (string.IsNullOrWhiteSpace(explicitBase)
            ? configuration["LlmGateway:BaseUrl"] ?? ""
            : explicitBase ?? "").Trim().TrimEnd('/');
        var explicitModel = configuration["Newsroom:AgentModel"]?.Trim();
        var model = (string.IsNullOrWhiteSpace(explicitModel)
            ? configuration["LlmGateway:Model"] ?? "auto"
            : explicitModel ?? "auto").Trim();
        var key = SecretResolver.Read(configuration, "LlmGateway:ApiKey", "LLM_GATEWAY_API_KEY");
        return new LocalAgentOptions(baseUrl, model, key,
            Math.Clamp(configuration.GetValue("Newsroom:AgentTimeoutSeconds", 90), 5, 600),
            Math.Clamp(configuration.GetValue("Newsroom:AgentMaxInputChars", 12000), 1000, 100000));
    }
}

public sealed record LocalAgentProbeResult(
    bool Configured, bool Allowed, bool Connected, string BaseUrl, string? Model,
    string? Error, int? ModelCount, TimeSpan? Latency);

public sealed record LocalAgentCompletionResult(
    bool Ok, bool Structured, string Text, string Model, string? Error,
    TimeSpan Latency);

/// <summary>Small OpenAI-compatible adapter used for an explicit operator probe and test call.
/// The scheduled pipeline uses the same configured LlmGateway chain; this adapter makes the
/// discovered endpoint and structured response observable without inventing a second service.</summary>
public sealed class LocalAgentAdapter
{
    private readonly IHttpClientFactory _http;
    private readonly IConfiguration _configuration;
    private readonly ILogger<LocalAgentAdapter> _log;

    public LocalAgentAdapter(IHttpClientFactory http, IConfiguration configuration, ILogger<LocalAgentAdapter> log)
    { _http = http; _configuration = configuration; _log = log; }

    public LocalAgentOptions Options => LocalAgentOptions.From(_configuration);

    public async Task<LocalAgentProbeResult> ProbeAsync(CancellationToken ct)
    {
        var options = Options;
        if (!TryEndpoint(options, out var baseUri, out var error))
            return new(!string.IsNullOrWhiteSpace(options.BaseUrl), false, false, options.BaseUrl, options.Model, error, null, null);
        var sw = Stopwatch.StartNew();
        try
        {
            using var response = await SendAsync(HttpMethod.Get, BuildUri(baseUri, "models"), null, options, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                return new(true, true, false, options.BaseUrl, options.Model,
                    $"HTTP {(int)response.StatusCode}: {TextUtil.Truncate(body, 300)}", null, sw.Elapsed);
            using var json = JsonDocument.Parse(body);
            var count = json.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
                ? data.GetArrayLength() : (int?)null;
            return new(true, true, true, options.BaseUrl, options.Model, null, count, sw.Elapsed);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _log.LogWarning("Local agent probe failed: {Error}", ex.Message);
            return new(true, true, false, options.BaseUrl, options.Model, TextUtil.Truncate(ex.Message, 300), null, sw.Elapsed);
        }
    }

    public async Task<LocalAgentCompletionResult> CompleteAsync(string? system, string user,
        int maxTokens, CancellationToken ct)
    {
        var options = Options;
        if (!TryEndpoint(options, out var baseUri, out var error))
            return new(false, false, "", options.Model, error, TimeSpan.Zero);
        if (string.IsNullOrWhiteSpace(user)) return new(false, false, "", options.Model, "empty prompt", TimeSpan.Zero);
        var prompt = TextUtil.Truncate(user, options.MaxInputChars);
        // llama.cpp Qwen slots can spend the whole bounded completion on hidden reasoning when
        // the backend default is active. The local adapter therefore opts out by default, while
        // allowing an operator to select another llama-compatible value explicitly.
        var reasoningFormat = (_configuration["Newsroom:AgentReasoningFormat"] ?? "none").Trim();
        if (reasoningFormat.Length == 0 || reasoningFormat.Length > 32)
            reasoningFormat = "none";
        var jsonFormatEnabled = _configuration.GetValue("Newsroom:AgentResponseFormatJson", true);
        var sw = Stopwatch.StartNew();
        try
        {
            var payload = new
            {
                model = options.Model,
                messages = new[]
                {
                    new { role = "system", content = TextUtil.Truncate(system ?? "", 4000) },
                    new { role = "user", content = prompt }
                },
                max_tokens = Math.Clamp(maxTokens, 32, 8192),
                temperature = 0.2,
                reasoning_format = reasoningFormat,
                response_format = jsonFormatEnabled ? new { type = "json_object" } : null
            };
            using var response = await SendAsync(HttpMethod.Post, BuildUri(baseUri, "chat/completions"), JsonContent.Create(payload), options, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            // Some OpenAI-compatible servers reject response_format even though they support the
            // chat contract. Retry once without that optional field only when the server explicitly
            // identifies it as unsupported; all other failures remain fail-closed.
            if (!response.IsSuccessStatusCode && jsonFormatEnabled
                && IsResponseFormatRejection((int)response.StatusCode, body))
            {
                var fallbackPayload = new
                {
                    model = options.Model,
                    messages = new[]
                    {
                        new { role = "system", content = TextUtil.Truncate(system ?? "", 4000) },
                        new { role = "user", content = prompt }
                    },
                    max_tokens = Math.Clamp(maxTokens, 32, 8192),
                    temperature = 0.2,
                    reasoning_format = reasoningFormat
                };
                using var fallbackResponse = await SendAsync(HttpMethod.Post, BuildUri(baseUri, "chat/completions"), JsonContent.Create(fallbackPayload), options, ct);
                body = await fallbackResponse.Content.ReadAsStringAsync(ct);
                if (!fallbackResponse.IsSuccessStatusCode)
                    return new(false, false, "", options.Model, $"HTTP {(int)fallbackResponse.StatusCode}: {TextUtil.Truncate(body, 500)}", sw.Elapsed);
                return ParseCompletion(body, options.Model, sw.Elapsed);
            }
            if (!response.IsSuccessStatusCode)
                return new(false, false, "", options.Model, $"HTTP {(int)response.StatusCode}: {TextUtil.Truncate(body, 500)}", sw.Elapsed);
            return ParseCompletion(body, options.Model, sw.Elapsed);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException)
        {
            _log.LogWarning("Local agent completion failed: {Error}", ex.Message);
            return new(false, false, "", options.Model, TextUtil.Truncate(ex.Message, 500), sw.Elapsed);
        }
    }

    private static LocalAgentCompletionResult ParseCompletion(string body, string fallbackModel, TimeSpan latency)
    {
        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        var model = root.TryGetProperty("model", out var modelNode) ? modelNode.GetString() ?? fallbackModel : fallbackModel;
        var text = root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
        if (string.IsNullOrWhiteSpace(text)) return new(false, false, "", model, "empty completion", latency);
        var structured = false;
        try { using var ignored = JsonDocument.Parse(StripJsonFence(text)); structured = true; } catch (JsonException) { }
        return new(true, structured, text, model, null, latency);
    }

    private static bool IsResponseFormatRejection(int statusCode, string body)
    {
        if (statusCode is not (400 or 422)) return false;
        var text = body ?? "";
        return text.Contains("response_format", StringComparison.OrdinalIgnoreCase)
            && (text.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
                || text.Contains("unknown", StringComparison.OrdinalIgnoreCase)
                || text.Contains("invalid", StringComparison.OrdinalIgnoreCase)
                || text.Contains("unexpected", StringComparison.OrdinalIgnoreCase));
    }

    public static string StripJson(string value)
    {
        var t = (value ?? "").Trim();
        if (t.StartsWith("```", StringComparison.Ordinal))
        {
            var first = t.IndexOf('\n');
            var last = t.LastIndexOf("```", StringComparison.Ordinal);
            if (first >= 0 && last > first) t = t[(first + 1)..last].Trim();
        }
        var start = t.IndexOf('{');
        var end = t.LastIndexOf('}');
        return start >= 0 && end > start ? t[start..(end + 1)] : t;
    }

    private HttpClient Client(LocalAgentOptions options)
    {
        var client = _http.CreateClient("llm");
        client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        return client;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri uri, HttpContent? content,
        LocalAgentOptions options, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, uri) { Content = content };
        if (!string.IsNullOrWhiteSpace(options.ApiKey))
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", options.ApiKey);
        return await Client(options).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    private static bool TryEndpoint(LocalAgentOptions options, out Uri uri, out string error)
    {
        error = "";
        uri = null!;
        if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var parsed)
            || parsed.Scheme is not ("http" or "https") || parsed.UserInfo.Length > 0)
        { error = "local agent BaseUrl is not a valid http(s) URL"; return false; }
        uri = parsed;
        var local = uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(uri.Host, out var ip) && IPAddress.IsLoopback(ip);
        var allowRemote = string.Equals(Environment.GetEnvironmentVariable("WEBEZIDA_ALLOW_REMOTE_AGENT"), "true", StringComparison.OrdinalIgnoreCase);
        if (!local && uri.Scheme != Uri.UriSchemeHttps && !allowRemote)
        { error = "remote local-agent URL requires HTTPS"; return false; }
        return true;
    }

    private static Uri BuildUri(Uri baseUri, string path)
    {
        var prefix = baseUri.AbsolutePath.TrimEnd('/');
        if (!prefix.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) prefix += "/v1";
        return new UriBuilder(baseUri) { Path = prefix + "/" + path.TrimStart('/') }.Uri;
    }

    private static string StripJsonFence(string value)
    {
        var t = value.Trim();
        if (t.StartsWith("```", StringComparison.Ordinal))
        {
            var first = t.IndexOf('\n');
            var last = t.LastIndexOf("```", StringComparison.Ordinal);
            if (first >= 0 && last > first) return t[(first + 1)..last].Trim();
        }
        return t;
    }
}
