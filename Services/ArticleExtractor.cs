using HtmlAgilityPack;
using System.Text.Json;

namespace Webezida.Services;

public record ExtractedArticle(string Text, string? ImageUrl, string? Error, string? ImageSource = null,
    string? FinalUrl = null, string? Title = null, string? CanonicalUrl = null, string? Description = null);

public class ArticleExtractor
{
    private readonly IHttpClientFactory _http;
    private readonly ILogger<ArticleExtractor> _log;

    public ArticleExtractor(IHttpClientFactory http, ILogger<ArticleExtractor> log)
    {
        _http = http; _log = log;
    }

    public async Task<ExtractedArticle> ExtractAsync(string url, CancellationToken ct)
    {
        if (!SafeHttp.IsUrlAllowed(url, out var reason))
            return new ExtractedArticle("", null, $"URL blocked: {reason}");
        try
        {
            var uri = new Uri(url);
            if (await SafeHttp.IsHostPrivateAsync(uri.Host))
                return new ExtractedArticle("", null, "SSRF blocked: private address");

            var client = _http.CreateClient("collector");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(15));
            // manual redirect follow (client has auto-redirect off): max 6 hops, SSRF-checked per hop.
            // Root cause fix (spec section 8): without this, different URLs collapsing to one
            // canonical page produce identical extracted text under different NewsItems.
            // The hop count matches the feed fetch (RssCollector.cs:58) on purpose. A shorter limit
            // here than there means a listing link that survives 5 redirects is extracted from hop 3
            // and answered with hop 4's response, so FinalUrl records a URL the reader never sees.
            var current = url;
            string? finalUrl = null;
            HttpResponseMessage? resp = null;
            try
            {
                for (var hop = 0; hop <= 6; hop++)
                {
                    if (!SafeHttp.IsUrlAllowed(current, out var hopReason))
                        return new ExtractedArticle("", null, $"URL blocked: {hopReason}", null, finalUrl);
                    var hopUri = new Uri(current);
                    if (await SafeHttp.IsHostPrivateAsync(hopUri.Host))
                        return new ExtractedArticle("", null, "SSRF blocked: private address", null, finalUrl);
                    resp?.Dispose();
                    resp = await client.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                    var code = (int)resp.StatusCode;
                    // The guard must move with the loop bound above. Leaving it at 3 while the bound
                    // says 6 silently stops the chain at hop 3 anyway, and FinalUrl then names a page
                    // the reader never reaches.
                    if ((code is 301 or 302 or 303 or 307 or 308) && resp.Headers.Location != null && hop < 6)
                    {
                        var nextUri = new Uri(hopUri, resp.Headers.Location);
                        if (hopUri.Scheme == Uri.UriSchemeHttps && nextUri.Scheme == Uri.UriSchemeHttp)
                        {
                            resp.Dispose();
                            return new ExtractedArticle("", null,
                                "URL blocked: HTTPS redirect to HTTP is not allowed", null, finalUrl);
                        }
                        var next = nextUri.ToString();
                        if (string.Equals(next, current, StringComparison.OrdinalIgnoreCase)) break;
                        current = next; uri = new Uri(current); finalUrl = current;
                        continue;
                    }
                    break;
                }
            }
            catch
            {
                resp?.Dispose();
                throw;
            }
            using var response = resp!;
            if (!response.IsSuccessStatusCode)
                return new ExtractedArticle("", null, $"HTTP {(int)response.StatusCode}", null, finalUrl);
            var len = response.Content.Headers.ContentLength;
            if (len is > 3_000_000)
                return new ExtractedArticle("", null, "page too large", null, finalUrl);
            var ct2 = response.Content.Headers.ContentType?.MediaType ?? "";
            if (ct2.Contains("pdf") || ct2.Contains("image") || ct2.Contains("video") || ct2.Contains("octet"))
                return new ExtractedArticle("", null, $"unsupported content-type {ct2}", null, finalUrl);

            await using var contentStream = await response.Content.ReadAsStreamAsync(cts.Token);
            var contentBytes = await SafeHttp.ReadLimitedAsync(contentStream, 3_000_000, cts.Token);
            if (contentBytes is null)
                return new ExtractedArticle("", null, "page too large", null, finalUrl);
            var html = SafeHttp.DecodeText(contentBytes, response.Content.Headers.ContentType?.CharSet);
            if (string.IsNullOrWhiteSpace(html))
                return new ExtractedArticle("", null, "empty page", null, finalUrl);

            var doc = new HtmlDocument();
            doc.LoadHtml(html);
            var pageTitle = ExtractPageTitle(doc);
            var pageDescription = ExtractPageDescription(doc);
            var pageCanonical = ExtractCanonicalUrl(doc, uri);
            var (text, img, imgSrc) = ParseDocument(doc, uri);
            if (text.Length < 120)
                return new ExtractedArticle(text, img, "content too short - RSS description will be used", imgSrc, finalUrl, pageTitle, pageCanonical, pageDescription);
            return new ExtractedArticle(text, img, null, imgSrc, finalUrl, pageTitle, pageCanonical, pageDescription);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ExtractedArticle("", null, "extract timeout (15s)");
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Extract failed {Url}", url);
            return new ExtractedArticle("", null, TextUtil.Truncate(ex.Message, 300));
        }
    }

    /// <summary>Best-effort page headline: og:title -> h1 -> title (site suffix trimmed).
    /// Used when no RSS title is available (manual ingest); never invents a title.</summary>
    internal static string? ExtractPageTitle(HtmlDocument doc)
    {
        string? From(string? v)
        {
            if (string.IsNullOrWhiteSpace(v)) return null;
            var t = System.Net.WebUtility.HtmlDecode(v).Replace('\n', ' ').Replace('\r', ' ').Trim();
            if (t.Length < 8) return null;
            // "Headline - Site Name" / "Headline | Site Name" -> keep the headline
            var cut = t.LastIndexOfAny(new[] { '|', '—', '–', '-' });
            if (cut > 20 && t.Length - cut < 40) t = t[..cut].Trim();
            return t.Length > 300 ? t[..300] : (t.Length == 0 ? null : t);
        }
        var meta = doc.DocumentNode.SelectSingleNode("//meta[@property='og:title']")?.GetAttributeValue("content", null);
        var h1 = doc.DocumentNode.SelectSingleNode("//h1")?.InnerText;
        var title = doc.DocumentNode.SelectSingleNode("//title")?.InnerText;
        return From(meta) ?? From(h1) ?? From(title)
            ?? From(LdJsonString(doc, "headline", "name"));
    }

    /// <summary>Reads source supplied metadata without treating it as article body. The value is
    /// retained for incomplete records and as a fallback description only; no facts are invented.</summary>
    internal static string? ExtractPageDescription(HtmlDocument doc)
    {
        var value = doc.DocumentNode.SelectSingleNode("//meta[@property='og:description']")?.GetAttributeValue("content", null)
            ?? doc.DocumentNode.SelectSingleNode("//meta[@name='description']")?.GetAttributeValue("content", null)
            ?? LdJsonString(doc, "description");
        if (string.IsNullOrWhiteSpace(value)) return null;
        var decoded = System.Net.WebUtility.HtmlDecode(value).Replace('\n', ' ').Replace('\r', ' ').Trim();
        return decoded.Length == 0 ? null : TextUtil.Truncate(decoded, 4000);
    }

    /// <summary>Resolves the page's declared canonical URL (link rel=canonical, then og:url) and
    /// keeps it only when it is an allowed absolute HTTP(S) URL.</summary>
    internal static string? ExtractCanonicalUrl(HtmlDocument doc, Uri pageUri)
    {
        var raw = doc.DocumentNode.SelectSingleNode("//link[contains(concat(' ', normalize-space(@rel), ' '), ' canonical ')]")
            ?.GetAttributeValue("href", null)
            ?? doc.DocumentNode.SelectSingleNode("//meta[@property='og:url']")?.GetAttributeValue("content", null)
            ?? LdJsonString(doc, "url", "mainEntityOfPage");
        var absolute = ToAbsoluteUrl(raw, pageUri);
        return absolute != null && SafeHttp.IsUrlAllowed(absolute, out _) ? absolute : null;
    }

    /// <summary>Parse an already-loaded document. Split out for reuse (diagnostics fixtures).
    /// Per-site strategies apply first; misses fall back to the generic roots.</summary>
    internal (string Text, string? ImageUrl, string? ImageSource) ParseDocument(HtmlDocument doc, Uri pageUri)
    {
        var strategy = ArticleStrategyRegistry.For(pageUri);
        // remove junk
        foreach (var xp in new[] { "//script", "//style", "//nav", "//header", "//footer", "//aside",
            "//*[contains(@class,'sidebar')]", "//*[contains(@class,'comment')]", "//*[contains(@class,'advert')]",
            "//*[contains(@class,'share')]", "//*[contains(@class,'related')]", "//*[contains(@id,'comment')]" }
            .Concat(strategy.RemoveSelectors()))
        {
            var nodes = doc.DocumentNode.SelectNodes(xp);
            if (nodes == null) continue;
            foreach (var n in nodes) n.Remove();
        }
        // prefer strategy roots, then article/main — see SelectContentRoot for why the first
        // match in document order is not a safe way to pick the body container
        var root = SelectContentRoot(doc.DocumentNode, strategy);
        var ps = root.SelectNodes(".//p")?.Select(p => System.Net.WebUtility.HtmlDecode(p.InnerText).Trim())
            .Where(t => t.Length >= 40).ToList() ?? [];
        string text;
        if (ps.Count >= 2)
            text = string.Join("\n\n", ps.Take(40));
        else
            text = TextUtil.StripHtml(root.InnerHtml);
        text = System.Text.RegularExpressions.Regex.Replace(text, @"[ \t]+", " ");
        text = System.Text.RegularExpressions.Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
        if (text.Length > 8000) text = text[..8000];

        // Image precedence. The order is the one this project has always shipped (docs
        // 2026-09-25-webezida-news-engine.md: "порядок: JSON-LD image → og:image → twitter:image →
        // first article img") with two tiers added at its ends, so every page that resolved to a
        // given tier before still resolves to it:
        //   * <link rel="enclosure" type="image/*"> in FRONT — a page that publishes its own asset
        //     names it there, and it beats every guess a scraper can make;
        //   * a srcset candidate BEHIND the plain img — a responsive page puts the full-size file in
        //     srcset and the smallest variant in src, so srcset is a real image and src is a
        //     placeholder. srcset was not read at all before, so on such a site the engine stored
        //     the thumbnail the markup calls a fallback.
        string? img = null;
        string? imgSrc = null;
        foreach (var candidate in ImageCandidates(doc, root))
        {
            var abs = ToAbsoluteImageUrl(candidate.Url, pageUri);
            if (abs == null) continue;                       // relative form we cannot resolve
            if (!SafeHttp.IsUrlAllowed(abs, out _)) continue; // SSRF filter, unchanged
            img = abs; imgSrc = candidate.Kind;
            break;
        }
        return (text, img, imgSrc);
    }

    /// <summary>Every image the page offers, most trustworthy first. Order and reasons live at the
    /// call site; this method only produces candidates in that order.</summary>
    private static IEnumerable<(string Url, string Kind)> ImageCandidates(HtmlDocument doc, HtmlNode root)
    {
        var enclosure = doc.DocumentNode
            .SelectSingleNode("//link[contains(concat(' ',normalize-space(@rel),' '),' enclosure ')]" +
                              "[starts-with(@type,'image/')]")?.GetAttributeValue("href", null);
        if (!string.IsNullOrWhiteSpace(enclosure)) yield return (enclosure, "enclosure");

        var ld = LdJsonImage(doc);
        if (ld != null) yield return (ld, "jsonld");

        var og = doc.DocumentNode.SelectSingleNode("//meta[@property='og:image']")?.GetAttributeValue("content", null);
        if (!string.IsNullOrWhiteSpace(og)) yield return (og, "og");

        var tw = doc.DocumentNode.SelectSingleNode("//meta[@name='twitter:image']")?.GetAttributeValue("content", null)
            ?? doc.DocumentNode.SelectSingleNode("//meta[@property='twitter:image']")?.GetAttributeValue("content", null);
        if (!string.IsNullOrWhiteSpace(tw)) yield return (tw, "twitter");

        var imgs = root.SelectNodes(".//img")?.ToList() ?? new List<HtmlNode>();
        // Responsive markup commonly puts a thumbnail in src and the article image in srcset.
        // Choose the largest declared candidate before falling back to the plain source so the
        // deterministic pipeline does not persist a low-resolution placeholder.
        var largest = LargestSrcsetCandidate(imgs, root);
        if (largest != null) yield return (largest, "srcset");

        var meaningful = imgs.FirstOrDefault(IsMeaningfulImage);
        var meaningfulUrl = meaningful == null ? null
            : meaningful.GetAttributeValue("src", null) ?? meaningful.GetAttributeValue("data-src", null);
        if (!string.IsNullOrWhiteSpace(meaningfulUrl)) yield return (meaningfulUrl, "article");

        // Last resort: the first img of any kind, exactly as the engine behaved before. Nothing above
        // it is better, and an image nobody can name beats no image at all.
        var plain = imgs.FirstOrDefault()?.GetAttributeValue("src", null);
        if (!string.IsNullOrWhiteSpace(plain)) yield return (plain, "article");
    }

    /// <summary>Class tokens and file names that mark an image as page furniture rather than the
    /// picture of the article. Measured on warthunder.com: the first &lt;img&gt; of a page is
    /// <c>class="content__background-image …" alt="War Thunder background"</c>, a full-viewport
    /// parallax backdrop. A declared width/height below the publication floor counts as furniture
    /// too, because the same floor the download gate applies is then also what the extractor reads.</summary>
    private static readonly string[] ImageFurnitureMarkers =
    {
        "background", "bg-fon", "spacer", "pixel", "1x1", "blank", "icon", "logo", "avatar", "sprite"
    };

    private static bool IsMeaningfulImage(HtmlNode img)
    {
        if (DeclaredSizeIsFurniture(img)) return false;
        var url = img.GetAttributeValue("src", null) ?? img.GetAttributeValue("data-src", null);
        if (string.IsNullOrWhiteSpace(url)) return false;
        var probe = url.ToLowerInvariant();
        foreach (var marker in ImageFurnitureMarkers)
            if (probe.Contains(marker, StringComparison.Ordinal)) return false;
        var tokens = (img.GetAttributeValue("class", "") + " " + img.GetAttributeValue("alt", ""))
            .ToLowerInvariant();
        foreach (var marker in ImageFurnitureMarkers)
            if (tokens.Contains(marker, StringComparison.Ordinal)) return false;
        return true;
    }

    /// <summary>True only when the markup declares BOTH sides and both are below the publication
    /// floor. A missing attribute is not furniture: most news pages declare none at all.</summary>
    private static bool DeclaredSizeIsFurniture(HtmlNode img)
    {
        var w = DeclaredLength(img, "width");
        var h = DeclaredLength(img, "height");
        return w is > 0 && h is > 0 && w < ImageService.MinWidth && h < ImageService.MinHeight;
    }

    private static int DeclaredLength(HtmlNode img, string name)
    {
        foreach (var attr in new[] { name, "data-" + name })
        {
            var raw = img.GetAttributeValue(attr, null);
            if (string.IsNullOrWhiteSpace(raw)) continue;
            // "100%" is a layout width, not a pixel count, and must not be read as 100.
            if (int.TryParse(raw.TrimEnd('%', 'p', 'x', 'X'), out var v) && v > 0) return v;
        }
        return 0;
    }

    /// <summary>Largest picture any responsive candidate on the page offers: the widest entry of every
    /// <c>srcset</c> on an <c>img</c> or a <c>&lt;source&gt;</c> inside the content root.
    ///
    /// srcset syntax is "url [width|descriptor], url [descriptor]"; the entry with no descriptor is
    /// the fallback, so it must lose to every real candidate. Width wins over density because a
    /// page that declares <c>640w</c> and <c>2x</c> of different files is describing one size axis
    /// and the wider file is the one a reader sees on a desktop.</summary>
    private static string? LargestSrcsetCandidate(List<HtmlNode> imgs, HtmlNode root)
    {
        string? best = null;
        var bestWidth = 0;
        var bestDensity = 0.0;
        void Consider(string? srcset)
        {
            foreach (var (url, width, density) in ParseSrcset(srcset))
            {
                if (width > bestWidth || (width == bestWidth && density > bestDensity))
                {
                    best = url; bestWidth = width; bestDensity = density;
                }
            }
        }
        foreach (var img in imgs) Consider(img.GetAttributeValue("srcset", null));
        var sources = root.SelectNodes(".//source[@srcset]");
        if (sources != null)
            foreach (var source in sources) Consider(source.GetAttributeValue("srcset", null));
        return best;
    }

    private static IEnumerable<(string Url, int Width, double Density)> ParseSrcset(string? srcset)
    {
        if (string.IsNullOrWhiteSpace(srcset)) yield break;
        foreach (var part in srcset.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bits = part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (bits.Length == 0) continue;
            var width = 0;
            var density = 0.0;
            for (var i = 1; i < bits.Length; i++)
            {
                var d = bits[i];
                if (d.EndsWith('w') && int.TryParse(d[..^1], out var pw)) width = pw;
                else if (d.EndsWith('x') && double.TryParse(d[..^1],
                           System.Globalization.NumberStyles.Float,
                           System.Globalization.CultureInfo.InvariantCulture, out var px)) density = px;
            }
            yield return (bits[0], width, density);
        }
    }

    /// <summary>Whole-class-token xpath. <c>contains(@class,'article')</c> is a substring test, so
    /// it also matches <c>article-meta</c> and <c>article-also</c>, which are not the container
    /// such a rule was written for. <c>' article '</c> inside a padded class list only matches a
    /// full class name. Generic on purpose: no site's markup is named here.</summary>
    private static string ClassTokenXPath(string token) =>
        $"//*[contains(concat(' ', normalize-space(@class), ' '), ' {token} ')]";

    /// <summary>Paragraphs this container offers under the extraction rule (decoded, trimmed,
    /// at least 40 characters). Mirrors the filter in ParseDocument so root choice and text
    /// building agree on what counts as prose.</summary>
    private static int QualifyingParagraphs(HtmlNode n) =>
        n.SelectNodes(".//p")?.Count(p => System.Net.WebUtility.HtmlDecode(p.InnerText).Trim().Length >= 40) ?? 0;

    /// <summary>Best node of one selector tier. The historical code called SelectSingleNode, which
    /// returns the FIRST match in document order, so a small chrome element could take the root
    /// before the real body: on warthunder.com &lt;div class="article-meta"&gt; (284 bytes, no
    /// paragraphs) precedes &lt;section class="section section--narrow article"&gt; (23 paragraphs,
    /// 5978 chars of body), the paragraph set came back empty, and ParseDocument fell through to
    /// StripHtml of that 284-byte div — 27 characters for a 6 000-character article. Ranking by
    /// qualifying paragraphs picks the container the selector was meant to find, on any site.</summary>
    private static HtmlNode? BestOfTier(HtmlNode scope, string xpath)
    {
        var nodes = scope.SelectNodes(xpath);
        if (nodes == null || nodes.Count == 0) return null;
        HtmlNode? best = null;
        var bestP = -1;
        var bestLen = -1;
        foreach (var n in nodes)
        {
            var p = QualifyingParagraphs(n);
            // more prose wins; equal prose -> the larger container; equal both -> document order
            if (p < bestP || (p == bestP && n.InnerText.Length <= bestLen)) continue;
            best = n; bestP = p; bestLen = n.InnerText.Length;
        }
        return best;
    }

    /// <summary>Pick the content container. Tier order is unchanged, so a page that resolved to a
    /// given tier before still resolves to that tier; what changed is the choice inside a tier and
    /// the refusal to commit to a container that holds no prose. A prose-free tier is skipped
    /// rather than accepted, which is what let a 27-character metadata div shadow a 5 978-character
    /// article. If no tier holds a qualifying paragraph, the first candidate found is used, and
    /// failing that the whole document — the same last-resort strip as before.</summary>
    private static HtmlNode SelectContentRoot(HtmlNode scope, IArticleStrategy strategy)
    {
        // explicit new[] rather than collection expressions: a nested collection expression is
        // not legal C# 12 syntax in a collection initializer (parsed as an indexer -> CS1003).
        var tiers = new List<string[]>
        {
            strategy.ContentRoots(),
            new[] { "//article" },
            new[] { "//main" },
            // class-token form first, historical substring form second: both are kept so sites
            // relying on a compound class name (article__body, entry-content) still resolve.
            new[] { ClassTokenXPath("article"), "//*[contains(@class,'article')]" },
            new[] { ClassTokenXPath("content"), "//*[contains(@class,'content')]" },
        };
        HtmlNode? fallback = null;
        foreach (var tier in tiers)
        {
            foreach (var xp in tier)
            {
                var node = BestOfTier(scope, xp);
                if (node == null) continue;
                fallback ??= node;
                if (QualifyingParagraphs(node) >= 1) return node;
            }
        }
        return fallback ?? scope;
    }

    private static string? LdJsonImage(HtmlDocument d)
    {
        try
        {
            var scripts = d.DocumentNode.SelectNodes("//script[@type='application/ld+json']");
            if (scripts == null) return null;
            foreach (var s in scripts)
            {
                var t = s.InnerText;
                if (string.IsNullOrWhiteSpace(t)) continue;
                var m = System.Text.RegularExpressions.Regex.Match(t, @"""image""\s*:\s*""(?<u>https?[^""]+)""");
                if (m.Success) return m.Groups["u"].Value;
                var m2 = System.Text.RegularExpressions.Regex.Match(t, @"""image""\s*:\s*\[\s*""(?<u>https?[^""]+)""");
                if (m2.Success) return m2.Groups["u"].Value;
            }
            return LdJsonString(d, "image");
        }
        catch { /* ignore malformed JSON-LD */ }
        return null;
    }

    /// <summary>Reads structured JSON-LD metadata without treating it as article body. JSON-LD may
    /// be an object, an array, or an <c>@graph</c>; each object is inspected with the normal JSON
    /// parser so escaped values and nested image/canonical objects are handled safely.</summary>
    private static string? LdJsonString(HtmlDocument doc, params string[] names)
    {
        foreach (var obj in LdJsonObjects(doc))
        {
            foreach (var name in names)
            {
                if (!obj.TryGetProperty(name, out var value)) continue;
                var text = JsonScalarString(value);
                if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
            }
        }
        return null;
    }

    private static IEnumerable<JsonElement> LdJsonObjects(HtmlDocument doc)
    {
        var scripts = doc.DocumentNode.SelectNodes("//script[@type='application/ld+json']");
        if (scripts == null) yield break;
        foreach (var script in scripts)
        {
            var objects = new List<JsonElement>();
            try
            {
                var raw = System.Net.WebUtility.HtmlDecode(script.InnerText);
                if (!string.IsNullOrWhiteSpace(raw))
                {
                    using var parsed = JsonDocument.Parse(raw);
                    foreach (var obj in EnumerateJsonObjects(parsed.RootElement))
                        objects.Add(obj.Clone());
                }
            }
            catch (JsonException) { /* malformed JSON-LD is optional metadata */ }
            foreach (var obj in objects)
                yield return obj;
        }
    }

    private static IEnumerable<JsonElement> EnumerateJsonObjects(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            yield return value;
            foreach (var property in value.EnumerateObject())
            {
                if (property.Name is "@graph" or "mainEntityOfPage" or "image")
                {
                    foreach (var nested in EnumerateJsonObjects(property.Value))
                        yield return nested;
                }
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in value.EnumerateArray())
                foreach (var nested in EnumerateJsonObjects(entry))
                    yield return nested;
        }
    }

    private static string? JsonScalarString(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String) return value.GetString();
        if (value.ValueKind != JsonValueKind.Object) return null;
        if (value.TryGetProperty("url", out var url)) return JsonScalarString(url);
        if (value.TryGetProperty("@id", out var id)) return JsonScalarString(id);
        return null;
    }

    private static string? ToAbsoluteImageUrl(string? img, Uri pageUri)
    {
        if (string.IsNullOrWhiteSpace(img)) return null;
        img = img.Trim();
        try
        {
            if (img.StartsWith("//"))
                return $"{pageUri.Scheme}:{img}";
            if (img.StartsWith("/"))
                return $"{pageUri.Scheme}://{pageUri.Host}{img}";
            if (Uri.TryCreate(img, UriKind.Absolute, out var abs)
                && (abs.Scheme == "http" || abs.Scheme == "https"))
                return abs.ToString();
            if (Uri.TryCreate(pageUri, img, out var rel)
                && (rel.Scheme == "http" || rel.Scheme == "https"))
                return rel.ToString();
        }
        catch { /* keep null below */ }
        return null;
    }

    private static string? ToAbsoluteUrl(string? value, Uri pageUri)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            if (!Uri.TryCreate(pageUri, value.Trim(), out var resolved)) return null;
            return resolved.Scheme is "http" or "https" ? resolved.ToString() : null;
        }
        catch { return null; }
    }
}
