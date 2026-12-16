using System.ServiceModel.Syndication;
using System.Xml;
using HtmlAgilityPack;

namespace Webezida.Services;

public record FeedItem(
    string Title,
    string Url,
    string Description,
    string? ImageUrl,
    DateTime? PublishedAt,
    string? Author,
    /// <summary>
    /// Tags the page this item was listed on carried, discovered by <see cref="TagDiscovery"/>.
    /// Null means "this source type does not carry tags" (an RSS <c>&lt;category&gt;</c> is per item,
    /// not per page); an empty array means "the page was parsed and it had no tag links".
    /// </summary>
    IReadOnlyList<string>? Tags = null);

public class RssCollector
{
    private readonly IHttpClientFactory _http;
    private readonly ILogger<RssCollector> _log;

    public RssCollector(IHttpClientFactory http, ILogger<RssCollector> log)
    {
        _http = http; _log = log;
    }

    public async Task<(List<FeedItem> items, string? error)> FetchAsync(
        string feedUrl, string sourceName, int maxItems, CancellationToken ct, string sourceType = "rss")
    {
        if (!SafeHttp.IsUrlAllowed(feedUrl, out var reason))
            return ([], $"URL blocked: {reason}");
        try
        {
            var uri = new Uri(feedUrl);
            if (await SafeHttp.IsHostPrivateAsync(uri.Host))
                return ([], "URL resolves to private address (SSRF blocked)");

            bool isHtml = string.Equals(sourceType?.Trim(), "html", StringComparison.OrdinalIgnoreCase);
            int pageLimit = isHtml ? 3_000_000 : 8_000_000;
            // The URL-shape gate, built once from the listing this source declares. It is built ONLY
            // for a source whose declared type is html, i.e. one that says "this is an article
            // listing, take its links". An RSS source gets None, so neither its own parse nor the
            // two HTML fallbacks below can be changed by a verdict.
            var listingPolicy = isHtml ? ArticleUrlPolicy.ForListing(feedUrl) : ArticleUrlPolicy.None;

            var client = _http.CreateClient("collector");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(isHtml ? 15 : 20));
            // manual redirect chain (max 5): keeps SSRF checks on every hop and
            // upgrades http->https for the same host (some feeds redirect https->http)
            string current = feedUrl;
            HttpResponseMessage? resp = null;
            string? redirectError = null;
            for (int hop = 0; hop < 6; hop++)
            {
                if (!SafeHttp.IsUrlAllowed(current, out var rreason))
                { redirectError = $"redirect blocked: {rreason}"; break; }
                var u0 = new Uri(current);
                if (await SafeHttp.IsHostPrivateAsync(u0.Host))
                { redirectError = "URL resolves to private address (SSRF blocked)"; break; }
                resp?.Dispose();
                resp = await client.GetAsync(current, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                if ((int)resp.StatusCode is >= 300 and < 400)
                {
                    var loc = resp.Headers.Location?.ToString();
                    if (string.IsNullOrWhiteSpace(loc)) { redirectError = $"HTTP {(int)resp.StatusCode} without Location"; break; }
                    var next = loc.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? loc : new Uri(u0, loc).ToString();
                    // upgrade plain-http downgrade on same host back to https
                    try
                    {
                        var nu = new Uri(next);
                        if (nu.Scheme == "http" && string.Equals(nu.Host, u0.Host, StringComparison.OrdinalIgnoreCase))
                            next = "https://" + next.Substring("http://".Length);
                    }
                    catch { /* keep as-is, will fail validation next hop */ }
                    _log.LogInformation("Feed {Source} redirect {H}: {A} -> {B}", sourceName, hop, current, next);
                    current = next;
                    continue;
                }
                redirectError = null;
                break;
            }
            using (resp)
            {
                if (redirectError != null)
                    return ([], redirectError);
                if (resp == null)
                    return ([], "no response");
                if ((int)resp.StatusCode is >= 300 and < 400)
                    return ([], "too many redirects");
            if (!resp.IsSuccessStatusCode)
                return ([], $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
            var len = resp.Content.Headers.ContentLength;
            if (len > pageLimit)
                return ([], isHtml ? "page too large (>3MB)" : "feed too large (>8MB)");

            byte[] raw;
            await using (var stream = await resp.Content.ReadAsStreamAsync(cts.Token))
            using (var limited = new LimitedStream(stream, pageLimit))
            using (var ms = new MemoryStream())
            {
                await limited.CopyToAsync(ms, cts.Token);
                raw = ms.ToArray();
            }

            // type=html sources go straight to link extraction (single page, no aggressive crawling)
            if (isHtml)
            {
                // The page's own tag links are read here, from the bytes already in hand, and handed to
                // every item the page yields: a listing filtered by ?tags=Development declares that tag
                // for all of its entries, and it is the ONLY place the tag exists for an html source
                // (there is no RSS <category> to carry it).
                var pageTags = TagDiscovery.TagsFromPage(feedUrl, raw);
                if (pageTags.Count > 0)
                    _log.LogInformation("Page {Url} declares tags [{T}] ({N})", feedUrl,
                        string.Join(",", pageTags), pageTags.Count);
                return ParseHtmlLinks(raw, feedUrl, sourceName, maxItems, pageTags, listingPolicy);
            }

            List<FeedItem> items;
            try
            {
                items = ParseRss(raw, maxItems, cts.Token);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "RSS parse failed for {Source} {Url}, trying HTML fallback", sourceName, feedUrl);
                var fallbackTags = TagDiscovery.TagsFromPage(feedUrl, raw);
                return ParseHtmlLinks(raw, feedUrl, sourceName, maxItems, fallbackTags, listingPolicy);
            }
            if (items.Count == 0)
            {
                _log.LogInformation("Feed {Source} parsed empty, trying HTML fallback", sourceName);
                // An RSS document that turned out to be an HTML page (the common misconfiguration):
                // its tag links are read the same way an html source's are.
                var pageTags = TagDiscovery.TagsFromPage(feedUrl, raw);
                var (htmlItems, htmlErr) = ParseHtmlLinks(raw, feedUrl, sourceName, maxItems, pageTags, listingPolicy);
                if (htmlItems.Count == 0)
                    return ([], htmlErr ?? "feed empty, html fallback found nothing");
                return (htmlItems, null);
            }
            return (items, null);
            } // using resp
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ([], "fetch timeout (20s)");
        }
        catch (OperationCanceledException)
        {
            return ([], "cancelled");
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "RSS fetch failed for {Source} {Url}", sourceName, feedUrl);
            return ([], TextUtil.Truncate(ex.Message, 300));
        }
    }

    private static List<FeedItem> ParseRss(byte[] raw, int maxItems, CancellationToken ct)
    {
        using var ms = new MemoryStream(raw, writable: false);
        using var reader = XmlReader.Create(ms, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            MaxCharactersInDocument = 8_000_000,
            XmlResolver = null
        });
        var feed = SyndicationFeed.Load(reader);
        if (feed == null) throw new InvalidDataException("cannot parse feed");

        var items = new List<FeedItem>();
        foreach (var it in feed.Items.Take(maxItems))
        {
            ct.ThrowIfCancellationRequested();
            var link = it.Links.FirstOrDefault()?.Uri?.ToString()
                ?? it.Id ?? "";
            if (string.IsNullOrWhiteSpace(link)) continue;
            if (!SafeHttp.IsUrlAllowed(link, out _)) continue; // skip unsafe item links silently
            var title = (it.Title?.Text ?? "").Trim();
            if (string.IsNullOrWhiteSpace(title)) continue;
            var desc = TextUtil.StripHtml(it.Summary?.Text ?? it.Content?.ToString() ?? "");
            desc = TextUtil.Truncate(desc, 2000);
            string? img = null;
            foreach (var ext in it.ElementExtensions)
            {
                try
                {
                    // Covers media:content (OuterName "content" + mrss namespace),
                    // media:thumbnail, itunes:image, plain image/thumbnail, RSS enclosure element.
                    var outer = (ext.OuterName ?? "").ToLowerInvariant();
                    var ns = (ext.OuterNamespace ?? "").ToLowerInvariant();
                    bool isMediaNs = ns.Contains("search.yahoo.com/mrss") || ns.Contains("media");
                    if (outer is "image" or "thumbnail" or "enclosure"
                        || (outer is "content" && isMediaNs)
                        || (outer is "thumbnail" && isMediaNs))
                    {
                        var el = ext.GetObject<System.Xml.Linq.XElement>();
                        img = el.Attribute("url")?.Value ?? el.Attribute("href")?.Value ?? el.Value;
                        if (!string.IsNullOrWhiteSpace(img)) break;
                    }
                }
                catch { /* ignore */ }
            }
            // RSS 2.0 <enclosure> is surfaced by Syndication as a link, not an extension.
            if (string.IsNullOrWhiteSpace(img))
            {
                try
                {
                    img = it.Links
                        .Where(l => l.RelationshipType == "enclosure"
                            && (l.MediaType == null || l.MediaType.StartsWith("image", StringComparison.OrdinalIgnoreCase))
                            && l.Uri != null
                            && (l.Uri.Scheme == "http" || l.Uri.Scheme == "https"))
                        .Select(l => l.Uri!.ToString())
                        .FirstOrDefault(u => !string.IsNullOrWhiteSpace(u));
                }
                catch { /* ignore */ }
            }
            var pub = it.PublishDate.UtcDateTime == DateTime.MinValue ? it.LastUpdatedTime.UtcDateTime : it.PublishDate.UtcDateTime;
            DateTime? published = pub == DateTime.MinValue ? null : pub;
            items.Add(new FeedItem(title, link, desc, img, published, it.Authors.FirstOrDefault()?.Name));
        }
        return items;
    }

    /// <summary>Single-page HTML fallback: extracts &lt;a href&gt; links as feed items.
    /// No crawling beyond the one fetched page.
    ///
    /// <paramref name="policy"/> is the URL-shape gate for a source that DECLARES itself a scraped
    /// listing. It is threaded to every one of the three call sites, not only the html branch: a
    /// source whose feed turns out to be HTML reaches the same link extractor through the two
    /// fallbacks below, and an ungated call site is a hole. For every other source the policy is
    /// <see cref="ArticleUrlPolicy.None"/> and answers "no opinion", so this method's behaviour is
    /// byte-for-byte what it was.</summary>
    private (List<FeedItem> items, string? error) ParseHtmlLinks(
        byte[] raw, string pageUrl, string sourceName, int maxItems, IReadOnlyList<string>? pageTags = null,
        ArticleUrlPolicy? policy = null)
    {
        try
        {
            if (raw.Length > 3_000_000)
                return ([], "html fallback: page too large (>3MB)");
            var html = System.Text.Encoding.UTF8.GetString(raw);
            if (string.IsNullOrWhiteSpace(html))
                return ([], "html fallback: empty page");
            if (html.Length > 3_000_000) html = html[..3_000_000];

            var doc = new HtmlDocument();
            doc.LoadHtml(html);
            var anchors = doc.DocumentNode.SelectNodes("//a[@href]");
            if (anchors == null || anchors.Count == 0)
                return ([], "html fallback: no links found");
            var baseUri = new Uri(pageUrl);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var items = new List<FeedItem>();
            // Stage-1 gate accounting. Rejections are counted BY REASON so the summary line can say
            // what the page offered instead of only how much was dropped: a run of "host outside the
            // source's declared domains" is the page's social footer, a run of "listing pagination"
            // is the pager, and either one being non-zero on a War Thunder listing is the defect
            // this gate exists to make visible rather than to hide.
            var gated = policy is { HasRules: true };
            var rejectedByReason = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int scanned = 0, gateAccepted = 0, cardTitles = 0;

            foreach (var a in anchors)
            {
                if (items.Count >= maxItems) break;
                var href = (a.GetAttributeValue("href", null) ?? "").Trim();
                if (string.IsNullOrWhiteSpace(href)) continue;
                if (href.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
                    || href.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)
                    || href.StartsWith('#')) continue;
                string abs;
                try
                {
                    if (Uri.TryCreate(href, UriKind.Absolute, out var absUri)
                        && (absUri.Scheme == "http" || absUri.Scheme == "https"))
                        abs = absUri.ToString();
                    else if (Uri.TryCreate(baseUri, href, out var rel)
                        && (rel.Scheme == "http" || rel.Scheme == "https"))
                        abs = rel.ToString();
                    else continue;
                }
                catch { continue; }
                scanned++;
                // The gate runs BEFORE the SSRF check, the dedupe set and the title filter on purpose.
                // Deduplicating first would let the listing page, /page/2 and the tag filter consume
                // their place in `seen` and still report themselves as fresh links, and the title
                // filter would let a 30-character footer link through while an 18-character real
                // headline stayed out.
                if (gated)
                {
                    var decision = policy!.Verify(abs);
                    if (decision.Verdict == ArticleUrlVerdict.Reject)
                    {
                        rejectedByReason[decision.Reason] =
                            rejectedByReason.GetValueOrDefault(decision.Reason) + 1;
                        continue;
                    }
                    gateAccepted++;
                }
                if (!SafeHttp.IsUrlAllowed(abs, out _)) continue;
                if (!seen.Add(TextUtil.NormalizeUrl(abs))) continue;
                var title = System.Net.WebUtility.HtmlDecode(a.InnerText ?? "");
                title = System.Text.RegularExpressions.Regex.Replace(title.Trim(), @"\s+", " ");
                // A card listing links the headline's CARD, not its text: measured on
                // warthunder.com/ru/news (2026-10-02), all 18 article anchors are
                // <a class="widget__link" href="..."></a> with NO inner text, and the headline sits
                // in a sibling div. Left alone, the minimum-length filter below rejects every real
                // article and keeps only the footer's social links, so a gate that only rejected
                // would have silenced the source instead of collecting it. The fallback is scoped to
                // URLs the gate already accepted, which is what makes it safe: no RSS source reaches
                // it, and no footer or off-site link can.
                if (title.Length < 25 && gated)
                {
                    var card = CardTitle(a);
                    if (card != null) { title = card; cardTitles++; }
                }
                if (title.Length < 25) continue;
                // The listing's own publication date, when the card carries one. This is the SOURCE's
                // date, read off the page that listed the article - not the moment we fetched it, and
                // not a fallback standing in for one. See CardPublishedAt for what it refuses to accept.
                var published = CardPublishedAt(a);
                items.Add(new FeedItem(TextUtil.Truncate(title, 500), abs, "", null, published, null, pageTags));
            }
            if (gated)
            {
                int rejected = 0;
                foreach (var kv in rejectedByReason) rejected += kv.Value;
                _log.LogInformation(
                    "Stage-1 URL gate {Source} {Url}: {Scanned} anchors scanned, {Accepted} accepted, {Rejected} rejected, {Card} headlines taken from the enclosing card [{Reasons}]",
                    sourceName, pageUrl, scanned, gateAccepted, rejected, cardTitles,
                    rejectedByReason.Count == 0
                        ? "none"
                        : string.Join("; ", rejectedByReason.OrderByDescending(k => k.Value).Select(k => $"{k.Key}={k.Value}")));
            }
            if (items.Count == 0)
                return ([], $"html fallback: no usable links found ({anchors.Count} anchors scanned)");
            _log.LogInformation("HTML fallback for {Source}: {N} links from {Url}", sourceName, items.Count, pageUrl);
            return (items, null);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "HTML fallback failed for {Source} {Url}", sourceName, pageUrl);
            return ([], "html fallback: " + TextUtil.Truncate(ex.Message, 200));
        }
    }

    /// <summary>Headline of the card an empty anchor belongs to, or null when there is none.
    ///
    /// Card layouts put the headline in a SIBLING of the link, not inside it, because the whole card
    /// is usually the click target and the title is decoration inside it. This walks up from the
    /// anchor looking for the nearest container that holds exactly one element whose class or id
    /// reads as a title, and returns its text.
    ///
    /// The "exactly one" test is what keeps this from returning a whole card: a container holding
    /// several title-ish elements is a section, not a card, and guessing between them would attach
    /// one article's headline to another. Anything less than <see cref="MinLinkTitleChars"/> is
    /// refused so a stray badge or counter is never mistaken for a headline. Deliberately bounded to
    /// a few ancestors and to this one structural convention — a site that renders its headlines some
    /// other way keeps the existing rejection rather than inheriting a wrong one.</summary>
    private static string? CardTitle(HtmlNode anchor)
    {
        const int MinLinkTitleChars = 25;
        const int MaxHeadlineChars = 300;
        const int MaxAncestors = 4;

        // An explicit title attribute on the anchor is the page telling us the headline outright.
        var attr = (anchor.GetAttributeValue("title", null) ?? "").Trim();
        if (attr.Length >= MinLinkTitleChars && attr.Length <= MaxHeadlineChars) return attr;

        var node = anchor.ParentNode;
        for (int up = 0; up < MaxAncestors && node != null; up++, node = node.ParentNode)
        {
            var candidates = node.SelectNodes(
                ".//*[contains(translate(@class,'ABCDEFGHIJKLMNOPQRSTUVWXYZ','abcdefghijklmnopqrstuvwxyz'),'title') or " +
                "contains(translate(@id,'ABCDEFGHIJKLMNOPQRSTUVWXYZ','abcdefghijklmnopqrstuvwxyz'),'title')]");
            if (candidates == null || candidates.Count != 1) continue;
            var text = System.Net.WebUtility.HtmlDecode(candidates[0].InnerText ?? "").Trim();
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");
            if (text.Length >= MinLinkTitleChars && text.Length <= MaxHeadlineChars) return text;
        }
        return null;
    }

    /// <summary>
    /// The publication date the LISTING PAGE prints on this card, or null.
    ///
    /// WHY THIS EXISTS. An RSS item's pubDate is part of the feed, but a "html" source has no feed:
    /// warthunder.com publishes no working RSS (/en/rss/news and /ru/rss/news both 404, measured), so
    /// the collector reads the listing page's &lt;a href&gt; and used to build every FeedItem with a
    /// hardcoded null PublishedAt. That null flowed straight through NewsPipeline into
    /// NewsItems.PublishedAt, which is why 0 of 40 rows carried a date and why the engine's own
    /// public feed served "publishedAt": null for every article - including its published ones.
    ///
    /// WHY THE DATE IS REALLY THERE. Measured 2026-10-03 on the fetched listing HTML, the article
    /// card is:
    ///   &lt;div class="showcase__item widget"&gt;
    ///     &lt;a class="widget__link" href="/ru/news/18025-...-ru"&gt;&lt;/a&gt;
    ///     ...
    ///     &lt;div class="widget__content"&gt;
    ///       &lt;div class="widget__title"&gt;НАКЛЕЙКА, СКИДКИ ...&lt;/div&gt;
    ///       &lt;ul class="widget__meta widget-meta"&gt;
    ///         &lt;li class="widget-meta__item ..."&gt;2 октября 2026&lt;/li&gt;
    /// so the date is a sibling of the title inside the SAME card - 20 such dates on /ru/news, one
    /// per card, and "2 октября 2026" for id 18025. The article page itself carries no machine-
    /// readable date at all (no &lt;time&gt;, no meta[property=article:published_time], no JSON-LD
    /// datePublished, measured on both languages) - it is the LISTING that carries it, which is
    /// precisely the page this collector already fetches.
    ///
    /// WHAT IT REFUSES TO ACCEPT, because a wrong publication date is worse than a missing one:
    ///   * a RELATIVE string ("12 hours ago"): unresolvable to a day without knowing when it was
    ///     read, so it is never turned into a date;
    ///   * a container holding more than one candidate: walking up past a single card would reach
    ///     the whole grid and pick a NEIGHBOUR's date, so the walk stops at the first ancestor with
    ///     exactly one candidate (the same guard CardTitle uses);
    ///   * anything outside 2000-01-01 .. now + 1 day.
    /// Returning null leaves NewsItems.PublishedAt NULL, which is honest: the consumer then has no
    /// date rather than a wrong one. It is never back-filled from the fetch time, because a sync
    /// instant presented as a publication date is the one thing this must not do.
    /// </summary>
    internal static DateTime? CardPublishedAt(HtmlNode anchor)
    {
        const int MaxAncestors = 4;
        // The card's own meta list. "widget-meta" is what warthunder.com prints; "news-meta" and a
        // bare "__meta" suffix cover the same template on the other listing layouts.
        const string MetaXPath =
            ".//*[contains(translate(@class,'ABCDEFGHIJKLMNOPQRSTUVWXYZ','abcdefghijklmnopqrstuvwxyz'),'widget-meta') " +
            "or contains(translate(@class,'ABCDEFGHIJKLMNOPQRSTUVWXYZ','abcdefghijklmnopqrstuvwxyz'),'news-meta') " +
            "or contains(translate(@class,'ABCDEFGHIJKLMNOPQRSTUVWXYZ','abcdefghijklmnopqrstuvwxyz'),'__meta')]";

        var node = anchor.ParentNode;
        for (int up = 0; up < MaxAncestors && node != null; up++, node = node.ParentNode)
        {
            var candidates = node.SelectNodes(MetaXPath);
            if (candidates == null || candidates.Count == 0) continue;
            // OUTERMOST candidates only, then exactly one must survive. Both halves are load-bearing
            // and the first one cost this feature a whole round:
            //   * warthunder.com prints <ul class="widget__meta widget-meta"> wrapping
            //     <li class="widget-meta__item widget-meta__item--right">, and the CHILD repeats the
            //     class prefix the XPath matches on. A plain "candidates.Count == 1" therefore counted
            //     TWO nodes on the real card and rejected every article, which is exactly what the
            //     first measurement showed: 0 of 45 collected rows carried a date while the listing page
            //     plainly printed one. Matching the class prefix twice is not a second candidate.
            //   * if MORE THAN ONE outermost candidate survives, this ancestor is a container of
            //     several cards and its date is not necessarily ours, so the walk continues upward.
            var all = new List<HtmlNode>();
            foreach (var c in candidates) all.Add(c);
            var outermost = new List<HtmlNode>();
            foreach (var c in all)
            {
                var nested = false;
                for (var p = c.ParentNode; p != null; p = p.ParentNode)
                {
                    if (all.Contains(p)) { nested = true; break; }
                }
                if (!nested) outermost.Add(c);
            }
            if (outermost.Count != 1) continue;

            // The date lives in a CHILD <li>, not in the container's text. On the English layout the
            // <ul> ALSO holds a comment counter, so the container reads "48 25 August 2026" rather
            // than a bare "D Month YYYY". ParseListingDate is anchored at both ends on purpose (it
            // must not slide a match onto a different card's date), so that container text is
            // correctly rejected and CardPublishedAt returned null for EVERY English card - measured:
            // EN <ul> InnerText '48 25 August 2026' -> null, RU <ul> InnerText '16 сентября 2026' ->
            // parsed. Parse each list item on its own and take the first that yields a date. Safety is
            // unchanged: the walk above already proved this container belongs to exactly one card and
            // continues upward when it does not, so a neighbour's <li> is unreachable. Falls back to
            // the container text, so any layout that prints the date directly is unchanged.
            var metaItems = outermost[0].SelectNodes(".//li");
            if (metaItems != null)
            {
                foreach (var metaItem in metaItems)
                {
                    if (metaItem == null) continue;
                    var itemText = System.Net.WebUtility.HtmlDecode(metaItem.InnerText ?? "").Trim();
                    itemText = System.Text.RegularExpressions.Regex.Replace(itemText, @"\s+", " ");
                    var fromItem = ParseListingDate(itemText);
                    if (fromItem != null) return fromItem;
                }
            }

            var text = System.Net.WebUtility.HtmlDecode(outermost[0].InnerText ?? "").Trim();
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");
            var parsed = ParseListingDate(text);
            if (parsed != null) return parsed;
        }
        return null;
    }

    // "2 октября 2026" / "2 October 2026". The month name is matched against an explicit table
    // rather than handed to DateTime.TryParse with a CultureInfo: this engine must not depend on the
    // host's ICU data being present (InvariantGlobalization or a trimmed container would make a
    // culture-based parse silently return false and drop every date), and the two languages actually
    // listed here are a closed set of two.
    private static readonly (string Name, int Month)[] ListingMonths =
    [
        ("january", 1), ("february", 2), ("march", 3), ("april", 4), ("may", 5), ("june", 6),
        ("july", 7), ("august", 8), ("september", 9), ("october", 10), ("november", 11), ("december", 12),
        // Russian genitive, the form a date on a Russian page is printed in.
        ("января", 1), ("февраля", 2), ("марта", 3), ("апреля", 4), ("мая", 5), ("июня", 6),
        ("июля", 7), ("августа", 8), ("сентября", 9), ("октября", 10), ("ноября", 11), ("декабря", 12),
        // Russian nominative, in case a listing ever prints that form.
        ("январь", 1), ("февраль", 2), ("март", 3), ("апрель", 4), ("май", 5), ("июнь", 6),
        ("июль", 7), ("август", 8), ("сентябрь", 9), ("октябрь", 10), ("ноябрь", 11), ("декабрь", 12),
    ];

    /// <summary>Absolute "D Month YYYY" to a date, or null for anything else.</summary>
    internal static DateTime? ParseListingDate(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(
            text, @"^\s*(\d{1,2})\s+([A-Za-z\u0400-\u04FF\u0401\u0451]+)\s+(\d{4})\s*[,.\u2013\u2014]?\s*$");
        if (!m.Success) return null;
        if (!int.TryParse(m.Groups[1].Value, out var day)) return null;
        if (!int.TryParse(m.Groups[3].Value, out var year)) return null;
        var monthName = m.Groups[2].Value.ToLowerInvariant();
        var month = 0;
        foreach (var (name, num) in ListingMonths)
        {
            if (string.Equals(name, monthName, StringComparison.OrdinalIgnoreCase)) { month = num; break; }
        }
        if (month == 0) return null;
        if (!DateTime.TryParseExact($"{year:0000}-{month:00}-{day:00}", "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var date)) return null;
        // A listing date outside this window is a parse artefact, not a publication date.
        if (date.Year < 2000 || date > DateTime.Now.AddDays(1)) return null;
        return date;
    }

    private sealed class LimitedStream(Stream inner, long max) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] b, int o, int c)
        {
            var n = inner.Read(b, o, c);
            _read += n;
            if (_read > max) throw new InvalidDataException("stream too large");
            return n;
        }
        public override long Seek(long o, SeekOrigin org) => throw new NotSupportedException();
        public override void SetLength(long v) => throw new NotSupportedException();
        public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
    }
}
