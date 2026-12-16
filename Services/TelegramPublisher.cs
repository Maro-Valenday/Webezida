using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Webezida.Models;

namespace Webezida.Services;

public sealed record TelegramSendResult(
    bool Ok,
    bool Retryable,
    bool Blocked,
    string? MessageId,
    string? Error,
    string PayloadHash,
    int? RetryAfterSeconds = null);

public sealed record TelegramProbeResult(bool Configured, bool Connected, string? BotUsername, string? Error);

/// <summary>Small, fail-closed Telegram Bot API client. It never logs or returns the bot token.</summary>
public sealed class TelegramPublisher
{
    private readonly IHttpClientFactory _http;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<TelegramPublisher> _log;

    public TelegramPublisher(IHttpClientFactory http, IWebHostEnvironment env, ILogger<TelegramPublisher> log)
    {
        _http = http; _env = env; _log = log;
    }

    public async Task<TelegramSendResult> SendAsync(NewsItem item, NewsImage? image, TelegramOptions options,
        CancellationToken ct)
    {
        var (text, hash) = BuildPost(item, options);
        if (!options.Enabled || options.Mode == TelegramPublicationModes.Disabled)
            return new(false, false, true, null, "telegram publishing is disabled", hash);
        if (options.IsAutomatic && !options.HasCredentials)
            return new(false, false, true, null, "Telegram automatic mode requires BotToken and ChatId", hash);
        if (!options.IsAutomatic)
            return new(false, false, true, null, "Telegram mode is not automatic", hash);

        var usableImage = ResolveUsableImage(image);
        if (usableImage != null)
        {
            var photo = await SendPhotoAsync(usableImage, text, options, hash, ct);
            // A timeout/reset after the upload may mean Telegram accepted the photo. Never send a
            // second text message or retry the photo automatically in that ambiguous state.
            if (photo.Ok || photo.Retryable || photo.Blocked) return photo;
            _log.LogWarning("Telegram photo send failed for item {ItemId}; falling back to text: {Error}", item.Id, photo.Error);
        }
        return await SendMessageAsync(text, options, hash, ct);
    }

    public async Task<TelegramProbeResult> ProbeAsync(TelegramOptions options, CancellationToken ct)
    {
        if (!options.Enabled || options.Mode == TelegramPublicationModes.Disabled)
            return new(false, false, null, "telegram publishing is disabled");
        if (!options.HasCredentials)
            return new(false, false, null, "Telegram BotToken and ChatId are not configured");
        try
        {
            using var me = await CallAsync("getMe", null, options, ct);
            if (!IsOk(me, out var meError)) return new(true, false, null, meError);
            var username = me.RootElement.TryGetProperty("result", out var r)
                && r.TryGetProperty("username", out var u) ? u.GetString() : null;
            using var chat = await CallAsync("getChat", new Dictionary<string, string> { ["chat_id"] = options.ChatId }, options, ct);
            return IsOk(chat, out var chatError)
                ? new(true, true, username, null)
                : new(true, false, username, chatError);
        }
        catch (Exception ex)
        {
            var error = SafeError(ex, options);
            _log.LogWarning("Telegram probe failed: {Error}", error);
            return new(true, false, null, "Telegram probe failed: " + error);
        }
    }

    private async Task<TelegramSendResult> SendMessageAsync(string text, TelegramOptions options, string hash, CancellationToken ct)
    {
        var data = new Dictionary<string, string> { ["chat_id"] = options.ChatId, ["text"] = text, ["parse_mode"] = "HTML", ["disable_web_page_preview"] = "false" };
        try
        {
            using var response = await CallAsync("sendMessage", data, options, ct);
            return Result(response, hash);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Ambiguous(hash, "Telegram sendMessage outcome ambiguous; reconcile before retry");
        }
        catch (HttpRequestException)
        {
            return Ambiguous(hash, "Telegram sendMessage outcome ambiguous; reconcile before retry");
        }
    }

    private async Task<TelegramSendResult> SendPhotoAsync(string path, string text, TelegramOptions options, string hash, CancellationToken ct)
    {
        try
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(options.ChatId), "chat_id");
            form.Add(new StringContent(text.Length > 1024 ? text[..1021] + "..." : text), "caption");
            form.Add(new StringContent("HTML"), "parse_mode");
            await using var stream = File.OpenRead(path);
            form.Add(new StreamContent(stream), "photo", Path.GetFileName(path));
            using var response = await SendHttpAsync("sendPhoto", form, options, ct);
            return Result(response, hash);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Ambiguous(hash, "Telegram sendPhoto outcome ambiguous; reconcile before retry");
        }
        catch (HttpRequestException)
        {
            return Ambiguous(hash, "Telegram sendPhoto outcome ambiguous; reconcile before retry");
        }
        catch (Exception ex)
        {
            // Local file/serialization failures happen before a request is accepted and may safely
            // fall back to a text-only publication.
            return new(false, false, false, null, "Telegram photo request failed: " + SafeError(ex, options), hash);
        }
    }

    private async Task<JsonDocument> CallAsync(string method, IDictionary<string, string>? fields,
        TelegramOptions options, CancellationToken ct)
    {
        using var content = fields == null ? null : new FormUrlEncodedContent(fields);
        return await SendHttpAsync(method, content, options, ct);
    }

    private async Task<JsonDocument> SendHttpAsync(string method, HttpContent? content, TelegramOptions options,
        CancellationToken ct)
    {
        if (!Uri.TryCreate($"https://api.telegram.org/bot{options.BotToken}/{method}", UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Telegram API URL is invalid");
        var client = _http.CreateClient("telegram");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content };
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        var body = await response.Content.ReadAsStringAsync(timeout.Token);
        try
        {
            using var parsed = JsonDocument.Parse(body);
            if ((int)response.StatusCode < 400 || parsed.RootElement.TryGetProperty("error_code", out _))
                return JsonDocument.Parse(body);
            var description = parsed.RootElement.TryGetProperty("description", out var d)
                ? d.GetString() ?? ""
                : body;
            return JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                ok = false,
                error_code = (int)response.StatusCode,
                description = TextUtil.Truncate($"HTTP {(int)response.StatusCode}: {description}", 900)
            }));
        }
        catch
        {
            return JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                ok = false,
                error_code = (int)response.StatusCode,
                description = $"HTTP {(int)response.StatusCode}"
            }));
        }
    }

    private static TelegramSendResult Result(JsonDocument response, string hash)
    {
        var root = response.RootElement;
        if (root.TryGetProperty("ok", out var ok) && ok.GetBoolean())
        {
            string? id = null;
            if (root.TryGetProperty("result", out var result) && result.TryGetProperty("message_id", out var mid))
                id = mid.ToString();
            return new(true, false, false, id, null, hash);
        }
        var error = root.TryGetProperty("description", out var d) ? d.GetString() : "Telegram API returned an error";
        var code = root.TryGetProperty("error_code", out var ec) && ec.TryGetInt32(out var parsedCode) ? parsedCode : 0;
        int? retryAfter = null;
        if (root.TryGetProperty("parameters", out var parameters)
            && parameters.TryGetProperty("retry_after", out var retryValue)
            && retryValue.TryGetInt32(out var seconds))
            retryAfter = Math.Clamp(seconds, 1, 3600);
        var retry = code is 408 or 429 || code >= 500 || retryAfter.HasValue
            || error?.Contains("retry", StringComparison.OrdinalIgnoreCase) == true
            || error?.Contains("timeout", StringComparison.OrdinalIgnoreCase) == true
            || error?.Contains("429", StringComparison.OrdinalIgnoreCase) == true;
        return new(false, retry, false, null, TextUtil.Truncate(error ?? "Telegram API error", 900), hash, retryAfter);
    }

    private static TelegramSendResult Ambiguous(string hash, string error) =>
        new(false, false, true, null, error, hash);

    /// <summary>Exception text must never echo the bot token embedded in the API URL.</summary>
    private static string SafeError(Exception ex, TelegramOptions options)
    {
        var message = ex.GetBaseException().Message ?? "Telegram request failed";
        if (!string.IsNullOrWhiteSpace(options.BotToken))
            message = message.Replace(options.BotToken, "<redacted>", StringComparison.Ordinal);
        return TextUtil.Truncate(message, 500);
    }

    private static bool IsOk(JsonDocument response, out string error)
    {
        var root = response.RootElement;
        if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
        { error = ""; return true; }
        error = root.TryGetProperty("description", out var d) ? d.GetString() ?? "Telegram API error" : "Telegram API error";
        return false;
    }

    private string? ResolveUsableImage(NewsImage? image)
    {
        if (image is null || !string.Equals(image.Status, "ready", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(image.LocalPath) || string.IsNullOrWhiteSpace(image.License)) return null;
        var root = Path.GetFullPath(_env.WebRootPath ?? "wwwroot");
        var relative = image.LocalPath.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(root, relative));
        return full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && File.Exists(full) ? full : null;
    }

    private static (string Text, string Hash) BuildPost(NewsItem item, TelegramOptions options)
    {
        var title = Escape(item.GeneratedTitle ?? item.Title);
        var lead = Escape(item.GeneratedLead ?? item.GeneratedSummary ?? "");
        var body = Escape(item.GeneratedBody ?? "");
        var sb = new StringBuilder().Append("<b>").Append(title).Append("</b>");
        if (lead.Length > 0) sb.Append("\n\n").Append(lead);
        if (body.Length > 0) sb.Append("\n\n").Append(body);
        if (!string.IsNullOrWhiteSpace(options.PublicBaseUrl))
        {
            var lang = string.IsNullOrWhiteSpace(item.GeneratedLanguage) ? item.Language : item.GeneratedLanguage;
            sb.Append("\n\n<a href=\"").Append(Escape(options.PublicBaseUrl + "/news/" + Uri.EscapeDataString(lang ?? "en") + "/" + item.Id)).Append("\">Webezida</a>");
        }
        var text = sb.ToString();
        if (text.Length > 4096) text = text[..4093] + "...";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..64].ToLowerInvariant();
        return (text, hash);
    }

    private static string Escape(string value) =>
        WebUtility.HtmlEncode(value ?? "").Replace("\r\n", "\n", StringComparison.Ordinal);
}
