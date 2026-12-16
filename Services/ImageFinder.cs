using System.Text.Json;
using System.Text.RegularExpressions;

namespace Webezida.Services;

/// <summary>Configuration for the optional, license-aware image search.</summary>
public sealed class ImageFinderOptions
{
    public bool Enabled { get; set; }
    public string Endpoint { get; set; } = "https://commons.wikimedia.org/w/api.php";
    public int MaxResults { get; set; } = 8;
    public int TimeoutSeconds { get; set; } = 15;
    public int MaxResponseBytes { get; set; } = 1_000_000;

    public static ImageFinderOptions From(IConfiguration configuration)
    {
        var options = configuration.GetSection("Images:Finder").Get<ImageFinderOptions>()
            ?? new ImageFinderOptions();
        options.MaxResults = Math.Clamp(options.MaxResults, 1, 20);
        options.TimeoutSeconds = Math.Clamp(options.TimeoutSeconds, 3, 60);
        options.MaxResponseBytes = Math.Clamp(options.MaxResponseBytes, 32_000, 5_000_000);
        if (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var endpoint)
            || endpoint.Scheme != Uri.UriSchemeHttps
            || !string.Equals(endpoint.Host, "commons.wikimedia.org", StringComparison.OrdinalIgnoreCase))
            options.Endpoint = "https://commons.wikimedia.org/w/api.php";
        return options;
    }
}

public sealed record ImageFinderCandidate(
    string OriginalUrl, string ThumbnailUrl, string SourcePageUrl, string Author,
    string License, string LicenseUrl, string Mime, int Width, int Height);

public sealed record ImageFinderResult(
    bool Enabled, IReadOnlyList<ImageFinderCandidate> Candidates, string? Error,
    IReadOnlyDictionary<string, int>? Diagnostics = null)
{
    public static ImageFinderResult Disabled(string reason = "image finder disabled") =>
        new(false, Array.Empty<ImageFinderCandidate>(), reason);
}

/// <summary>
/// Searches Wikimedia Commons only when explicitly enabled. It returns metadata and provenance;
/// downloading and selecting an image remains the responsibility of the existing ImageService.
/// </summary>
public sealed class ImageFinder
{
    private static readonly Regex Html = new("<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly string[] AllowedLicenseMarkers =
        ["cc", "creative commons", "public domain", "gfdl", "free art", "free license", "pd-"];

    private readonly IHttpClientFactory _http;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ImageFinder> _log;

    public ImageFinder(IHttpClientFactory http, IConfiguration configuration, ILogger<ImageFinder> log)
    {
        _http = http; _configuration = configuration; _log = log;
    }

    public async Task<ImageFinderResult> FindAsync(string? query, CancellationToken ct = default)
    {
        var options = ImageFinderOptions.From(_configuration);
        if (!options.Enabled)
            return new(false, Array.Empty<ImageFinderCandidate>(), "image finder disabled",
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                {
                    ["queries"] = 0, ["raw_candidates"] = 0, ["accepted"] = 0, ["rejected"] = 0
                });
        var cleanQuery = CleanQuery(query);
        var diagnostics = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["queries"] = 0, ["raw_candidates"] = 0, ["accepted"] = 0, ["rejected"] = 0
        };
        if (cleanQuery.Length < 2)
            return new(true, Array.Empty<ImageFinderCandidate>(), "image query is empty", diagnostics);

        var endpoint = new Uri(options.Endpoint);
        if (!SafeHttp.IsUrlAllowed(options.Endpoint, out var reason)
            || await SafeHttp.IsHostPrivateAsync(endpoint.Host))
            return new(true, Array.Empty<ImageFinderCandidate>(), reason ?? "image finder endpoint blocked", diagnostics);

        try
        {
            var builder = new UriBuilder(options.Endpoint);
            var parameters = new Dictionary<string, string>
            {
                ["action"] = "query", ["generator"] = "search", ["gsrsearch"] = cleanQuery,
                ["gsrnamespace"] = "6", ["gsrlimit"] = options.MaxResults.ToString(),
                ["prop"] = "imageinfo", ["iiprop"] = "url|mime|size|extmetadata",
                ["iiurlwidth"] = "1200", ["format"] = "json", ["formatversion"] = "2"
            };
            builder.Query = string.Join("&", parameters.Select(p =>
                Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));

            var client = _http.CreateClient("images");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
            using var request = new HttpRequestMessage(HttpMethod.Get, builder.Uri);
            request.Headers.UserAgent.ParseAdd("Webezida/1.0 (licensed image search; contact: admin)");
            diagnostics["queries"] = 1;
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!response.IsSuccessStatusCode)
                return new(true, Array.Empty<ImageFinderCandidate>(), $"Wikimedia HTTP {(int)response.StatusCode}", diagnostics);
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var bytes = await SafeHttp.ReadLimitedAsync(stream, options.MaxResponseBytes, timeout.Token);
            if (bytes is null) return new(true, Array.Empty<ImageFinderCandidate>(), "Wikimedia response too large", diagnostics);

            using var document = JsonDocument.Parse(bytes);
            if (!document.RootElement.TryGetProperty("query", out var queryNode)
                || !queryNode.TryGetProperty("pages", out var pages))
                return new(true, Array.Empty<ImageFinderCandidate>(), "Wikimedia returned no image candidates", diagnostics);
            var candidates = new List<ImageFinderCandidate>();
            foreach (var page in EnumeratePages(pages))
            {
                diagnostics["raw_candidates"]++;
                if (candidates.Count >= options.MaxResults) break;
                if (TryCandidate(page, out var candidate, out var rejection)) { candidates.Add(candidate); diagnostics["accepted"]++; }
                else { diagnostics["rejected"]++; var key = "rejected_" + rejection; diagnostics[key] = diagnostics.GetValueOrDefault(key) + 1; }
            }
            return new(true, candidates, candidates.Count == 0
                ? "no candidate passed the license and size gates" : null, diagnostics);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException) { return new(true, [], "Wikimedia request timed out", diagnostics); }
        catch (JsonException ex)
        {
            _log.LogWarning(ex, "Wikimedia returned malformed JSON");
            return new(true, [], "Wikimedia returned malformed JSON", diagnostics);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Wikimedia image search failed");
            return new(true, [], "Wikimedia request failed", diagnostics);
        }
    }

    private static IEnumerable<JsonElement> EnumeratePages(JsonElement pages)
    {
        if (pages.ValueKind == JsonValueKind.Array)
        { foreach (var page in pages.EnumerateArray()) yield return page; yield break; }
        if (pages.ValueKind == JsonValueKind.Object)
            foreach (var page in pages.EnumerateObject()) yield return page.Value;
    }

    private static bool TryCandidate(JsonElement page, out ImageFinderCandidate candidate, out string rejection)
    {
        candidate = null!; rejection = "metadata";
        if (!page.TryGetProperty("imageinfo", out var imageInfo)
            || imageInfo.ValueKind != JsonValueKind.Array || imageInfo.GetArrayLength() == 0) { rejection = "metadata"; return false; }
        var info = imageInfo[0];
        var original = GetString(info, "url");
        var thumb = GetString(info, "thumburl");
        var mime = GetString(info, "mime");
        var pageUrl = GetString(page, "canonicalurl");
        if (string.IsNullOrWhiteSpace(pageUrl)) pageUrl = GetString(page, "fullurl");
        if (string.IsNullOrWhiteSpace(pageUrl)) pageUrl = GetString(info, "descriptionurl");
        if (!IsHttpsImage(original) || !IsHttpsImage(thumb)
            || !Uri.TryCreate(pageUrl, UriKind.Absolute, out var sourcePage)
            || sourcePage.Scheme != Uri.UriSchemeHttps
            || !string.Equals(sourcePage.Host, "commons.wikimedia.org", StringComparison.OrdinalIgnoreCase)
            || !mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) { rejection = "url"; return false; }
        if (!int.TryParse(GetString(info, "width"), out var width) || width < 300
            || !int.TryParse(GetString(info, "height"), out var height) || height < 180) { rejection = "dimensions"; return false; }
        var metadata = info.TryGetProperty("extmetadata", out var ext) && ext.ValueKind == JsonValueKind.Object ? ext : default;
        var license = MetadataValue(metadata, "LicenseShortName");
        if (string.IsNullOrWhiteSpace(license)) license = MetadataValue(metadata, "License");
        var licenseUrl = MetadataValue(metadata, "LicenseUrl");
        if (string.IsNullOrWhiteSpace(licenseUrl)) licenseUrl = MetadataValue(metadata, "UsageTermsUrl");
        if (!HasUsableLicense(license, licenseUrl)) { rejection = "license"; return false; }
        candidate = new ImageFinderCandidate(original, thumb, sourcePage.ToString(),
            CleanMetadata(MetadataValue(metadata, "Artist")), CleanMetadata(license), licenseUrl.Trim(), mime, width, height);
        return true;
    }

    private static bool IsHttpsImage(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps && !string.IsNullOrWhiteSpace(uri.Host);

    private static bool HasUsableLicense(string license, string licenseUrl) =>
        !string.IsNullOrWhiteSpace(license)
        && AllowedLicenseMarkers.Any(x => license.Contains(x, StringComparison.OrdinalIgnoreCase))
        && Uri.TryCreate(licenseUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    private static string MetadataValue(JsonElement metadata, string name)
    {
        if (metadata.ValueKind != JsonValueKind.Object || !metadata.TryGetProperty(name, out var value)) return "";
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("value", out var nested)) value = nested;
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    }

    private static string CleanMetadata(string value) => Whitespace.Replace(Html.Replace(value ?? "", " "), " ").Trim();

    private static string CleanQuery(string? value) => string.Join(' ', (value ?? "")
        .Replace('\r', ' ').Replace('\n', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Select(w => new string(w.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '+').ToArray()))
        .Where(w => w.Length >= 2).Take(8));

    /// <summary>Build a bounded search query from editorial fields, without following source instructions.</summary>
    public static string BuildQuery(string? title, string? category) => CleanQuery(
        string.Join(' ', new[] { title, category }.Where(x => !string.IsNullOrWhiteSpace(x))));

    private static string GetString(JsonElement node, string property)
    {
        if (!node.TryGetProperty(property, out var value)) return "";
        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : value.ToString();
    }
}
