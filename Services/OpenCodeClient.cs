using System.Net;
using System.Text;
using System.Text.Json;

namespace Webezida.Services;

public record NewsEditorInput(
    int ItemId,
    string Title,
    string SourceName,
    string SourceUrl,
    DateTime? PublishedAt,
    string ExtractedText,
    List<string> Facts,
    string Category,
    string Tags,
    string Language,
    string? ImageMeta);

public record ImagePrompt(string Prompt, string NegativePrompt, string Style, string AspectRatio);

public record EditorResult(
    string Title,
    string Summary,
    string Body,
    string Category,
    string[] Tags,
    string Language,
    string[] Facts,
    string Confidence,
    ImagePrompt? ImagePrompt,
    string RawJson);

/// <summary>
/// Connectivity provider over the local OpenCode server:
/// create session -&gt; switch model -&gt; switch agent -&gt; prompt -&gt; poll -&gt; delete.
/// Sessions are always deleted (no leaks). Failures never throw away the news item (caller decides).
/// Kept for /api/admin/opencode/status + /restart and as a secondary path;
/// primary news generation goes through the OmniRoute gateway (OmniRouteGateway).
/// </summary>
public sealed class OpenCodeClient
{
    public const string PromptVersion = "webezida-oc-v1";
    private readonly OpenCodeLifecycle _lc;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<OpenCodeClient> _log;

    public OpenCodeClient(OpenCodeLifecycle lc, IHttpClientFactory http, ILogger<OpenCodeClient> log)
    {
        _lc = lc; _http = http; _log = log;
    }

    public string ModelId
    {
        get
        {
            try { return _lc.Options.ParseModel().Id; }
            catch { return "?"; }
        }
    }

    public async Task<(bool Ok, EditorResult? Result, string? Error)> GenerateNewsAsync(
        NewsEditorInput input, CancellationToken ct)
    {
        var status = await _lc.EnsureRunningAsync(ct);
        if (!status.Connected)
            return (false, null, "opencode unavailable: " + (status.Error ?? "unknown"));

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Max(60, _lc.Options.TimeoutSeconds)));
        var tok = cts.Token;
        string? session = null;
        try
        {
            session = await CreateSessionAsync($"webezida-news-{input.ItemId}", tok);
            var (provider, modelId, variant) = _lc.Options.ParseModel();
            await SwitchModelAsync(session, provider, modelId, variant, tok);
            var agent = _lc.Options.Agent;
            if (!string.IsNullOrWhiteSpace(agent))
                await SwitchAgentAsync(session, agent, tok);
            await SendPromptAsync(session, BuildPrompt(input), tok);
            var text = await WaitAssistantTextAsync(session, tok);
            var parsed = ParseResult(text, input);
            if (parsed == null)
                return (false, null, "model returned invalid JSON");
            _log.LogInformation("OpenCode generated for item {Id} ({Chars} chars)", input.ItemId, text.Length);
            return (true, parsed, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, null, "opencode timeout");
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "OpenCode generation failed for item {Id}", input.ItemId);
            return (false, null, TextUtil.Truncate(ex.Message, 300));
        }
        finally
        {
            if (session != null)
            {
                try { await DeleteSessionAsync(session, CancellationToken.None); }
                catch { /* best effort */ }
            }
        }
    }

    public static string BuildPrompt(NewsEditorInput input)
    {
        var facts = input.Facts.Count == 0
            ? "(нет выделенных фактов — опирайся только на заголовок и текст ниже)"
            : string.Join("\n", input.Facts.Select((f, i) => $"{i + 1}. {f}"));
        var src = TextUtil.Truncate(input.ExtractedText, 4000);
        var sb = new StringBuilder();
        sb.Append("Обработай новость и верни СТРОГО валидный JSON без markdown-обёртки.\n");
        sb.Append("Язык результата: русский (материал английский — переведи и переформулируй; технические названия и названия игр сохраняй в оригинальном написании).\n");
        // No outlet name and no URL on purpose: the model must not be able to attribute the post.
        sb.Append($"Заголовок материала: {input.Title}\n");
        sb.Append($"Дата события: {(input.PublishedAt?.ToString("yyyy-MM-dd") ?? "неизвестна")}\n");
        sb.Append($"Категория: {input.Category}\nСуществующие теги: {input.Tags}\n");
        if (!string.IsNullOrWhiteSpace(input.ImageMeta))
            sb.Append($"Изображение: {input.ImageMeta}\n");
        sb.Append("\nПРОВЕРЕННЫЕ ФАКТЫ (используй ТОЛЬКО их, ничего не выдумывай):\n").Append(facts).Append('\n');
        sb.Append("\nИСХОДНЫЙ ТЕКСТ (контекст, не копируй дословно, не делай sentence-by-sentence rewrite):\n").Append(src).Append('\n');
        sb.Append("\nЗАПРЕЩЕНО: выдуманные числа, даты, модели, цитаты, версии, имена; изменение технических характеристик; предположения как факты.\n");
        sb.Append(AttributionSanitizer.PromptRule).Append('\n');
        sb.Append("Верни JSON: {\"title\": \"заголовок на русском\", \"summary\": \"1-2 предложения\", ");
        sb.Append("\"body\": \"3-7 предложений своими словами\", \"category\": \"games|hardware|software|ai|tech|other\", ");
        sb.Append("\"tags\": [\"до 5 строчных тегов\"], \"language\": \"ru\", \"facts_used\": [\"использованные факты\"], ");
        sb.Append("\"confidence\": \"high|medium|low\", \"image_prompt\": {\"prompt\": \"описание сцены по фактам на английском\", ");
        sb.Append("\"negativePrompt\": \"...\", \"style\": \"...\", \"aspectRatio\": \"16:9\"}}");
        return sb.ToString();
    }

    private static EditorResult? ParseResult(string text, NewsEditorInput input)
    {
        try
        {
            var clean = text.Trim();
            if (clean.StartsWith("```"))
                clean = System.Text.RegularExpressions.Regex.Replace(clean, @"^```[a-z]*\n?|```$", "",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
            // tolerate leading/trailing prose: extract the outermost {...}
            var s = clean.IndexOf('{');
            var e = clean.LastIndexOf('}');
            if (s >= 0 && e > s) clean = clean[s..(e + 1)];
            using var d = JsonDocument.Parse(clean);
            var r = d.RootElement;
            string G(string k) => r.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";
            var title = TextUtil.Truncate(G("title").Trim(), 200);
            var summary = TextUtil.Truncate(G("summary").Trim(), 500);
            var body = TextUtil.Truncate(G("body").Trim(), 1500);
            // Deterministic net: a free model may still name the outlet despite the prompt ban.
            var names = AttributionSanitizer.NamesFor(input.SourceName, input.SourceUrl);
            title = AttributionSanitizer.Clean(title, names);
            summary = AttributionSanitizer.Clean(summary, names);
            body = AttributionSanitizer.Clean(body, names);
            if (string.IsNullOrWhiteSpace(title)) title = AttributionSanitizer.Clean(TextUtil.Truncate(input.Title, 200), names);
            if (string.IsNullOrWhiteSpace(body)) return null;
            var cat = Models.NewsCategories.Normalize(G("category"));
            if (cat == "other") cat = Models.NewsCategories.Normalize(input.Category);
            string[] tags = [];
            if (r.TryGetProperty("tags", out var tg) && tg.ValueKind == JsonValueKind.Array)
                tags = tg.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? (x.GetString() ?? "") : "")
                    .Select(x => x.Trim().ToLowerInvariant()).Where(x => x.Length is >= 2 and <= 32).Take(5).ToArray();
            if (tags.Length == 0) tags = TextUtil.ExtractKeywords(input.Title, 5).ToArray();
            string[] facts = [];
            if (r.TryGetProperty("facts_used", out var fu) && fu.ValueKind == JsonValueKind.Array)
                facts = fu.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? (x.GetString() ?? "") : "")
                    .Where(x => x != "").Take(10).ToArray();
            if (facts.Length == 0) facts = input.Facts.Take(5).ToArray();
            var lang = (G("language").Trim().ToLowerInvariant()) switch { "ru" or "en" => G("language").Trim().ToLowerInvariant(), _ => "ru" };
            var conf = (G("confidence").Trim().ToLowerInvariant()) switch { "high" or "medium" or "low" => G("confidence").Trim().ToLowerInvariant(), _ => "medium" };
            ImagePrompt? ip = null;
            if (r.TryGetProperty("image_prompt", out var ipe) && ipe.ValueKind == JsonValueKind.Object)
            {
                string IG(string k) => ipe.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "") : "";
                var p = TextUtil.Truncate(IG("prompt").Trim(), 600);
                if (p != "") ip = new ImagePrompt(p, TextUtil.Truncate(IG("negativePrompt").Trim(), 300),
                    TextUtil.Truncate(IG("style").Trim(), 100), IG("aspectRatio").Trim() is { Length: > 0 } ar ? ar : "16:9");
            }
            return new EditorResult(title, summary, body, cat, tags, lang, facts, conf, ip, TextUtil.Truncate(clean, 4000));
        }
        catch { return null; }
    }

    private async Task<string> CreateSessionAsync(string title, CancellationToken ct)
    {
        var json = await SendAsync(HttpMethod.Post, "/api/session",
            JsonSerializer.Serialize(new { title }), ct);
        using var d = JsonDocument.Parse(json);
        return d.RootElement.GetProperty("data").GetProperty("id").GetString()
            ?? throw new InvalidOperationException("session create: no id");
    }

    private async Task SwitchModelAsync(string sid, string provider, string id, string? variant, CancellationToken ct)
    {
        object model = variant == null
            ? new { providerID = provider, id }
            : new { providerID = provider, id, variant };
        await SendAsync(HttpMethod.Post, $"/api/session/{sid}/model",
            JsonSerializer.Serialize(new { model }), ct);
    }

    private async Task SwitchAgentAsync(string sid, string agent, CancellationToken ct) =>
        await SendAsync(HttpMethod.Post, $"/api/session/{sid}/agent",
            JsonSerializer.Serialize(new { agent }), ct);

    private async Task SendPromptAsync(string sid, string text, CancellationToken ct) =>
        await SendAsync(HttpMethod.Post, $"/api/session/{sid}/prompt",
            JsonSerializer.Serialize(new { text }), ct);

    private async Task DeleteSessionAsync(string sid, CancellationToken ct) =>
        await SendAsync(HttpMethod.Delete, $"/api/session/{sid}", null, ct);

    private async Task<string> WaitAssistantTextAsync(string sid, CancellationToken ct)
    {
        var delay = Math.Clamp(_lc.Options.PollIntervalMs, 1000, 10000);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(delay, ct);
            var json = await SendAsync(HttpMethod.Get, $"/api/session/{sid}/message?limit=20", null, ct);
            using var d = JsonDocument.Parse(json);
            var data = d.RootElement.GetProperty("data");
            string? lastText = null;
            foreach (var m in data.EnumerateArray())
            {
                if (m.GetProperty("type").GetString() != "assistant") continue;
                if (!m.TryGetProperty("time", out var t) || !t.TryGetProperty("completed", out _)) continue;
                if (m.TryGetProperty("error", out var err) && err.ValueKind != JsonValueKind.Null)
                    throw new InvalidOperationException("opencode error: " +
                        TextUtil.Truncate((err.TryGetProperty("message", out var em) ? em.GetString() : err.ToString()) ?? "unknown", 250));
                var sb = new StringBuilder();
                if (m.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                    foreach (var p in content.EnumerateArray())
                        if (p.TryGetProperty("type", out var pt) && pt.GetString() == "text" &&
                            p.TryGetProperty("text", out var tx))
                            sb.Append(tx.GetString());
                if (sb.Length > 0) lastText = sb.ToString();
            }
            if (lastText != null) return lastText;
        }
    }

    private async Task<string> SendAsync(HttpMethod method, string path, string? body, CancellationToken ct)
    {
        var client = _http.CreateClient("opencode");
        using var req = new HttpRequestMessage(method, _lc.BaseUrl + path);
        req.Headers.Accept.ParseAdd("application/json");
        var pw = _lc.Password;
        if (!string.IsNullOrEmpty(pw))
        {
            var b64 = Convert.ToBase64String(Encoding.ASCII.GetBytes("opencode:" + pw));
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", b64);
        }
        if (body != null)
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");
        using var resp = await client.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
            throw new InvalidOperationException("opencode unauthorized (server password mismatch)");
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException($"opencode API {path} HTTP {(int)resp.StatusCode}: {TextUtil.Truncate(text, 200)}");
        return text;
    }
}
