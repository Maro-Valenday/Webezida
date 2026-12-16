using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace Webezida.Services;

/// <summary>
/// Reads the tags a listing page declares about itself, from the page's OWN tag links.
/// This is what makes <c>?tags=</c> on the public feed meaningful for a DEVELOPER DIARY listing:
/// the collector already fetches the page, and the tags are already in it — they were simply never
/// looked at. Nothing here fetches anything: the input is the byte array the collector already has,
/// so this adds no request, no SSRF surface and no new failure mode.
///
/// TWO SHAPES, BOTH MEASURED (not guessed).
/// <list type="number">
/// <item>A <c>tags</c>/<c>tag</c> QUERY VALUE. War Thunder's dev-diary listing and every one of its
/// articles carry <c>href="…/en/news/?tags=Development"</c>, and the article page repeats it on the
/// article's own tag chip. This is the shape that matters here.</item>
/// <item>A <c>/tag/</c> or <c>/tags/</c> PATH SEGMENT — the conventional shape on any other site.</item>
/// </list>
///
/// The value comes from the URL, never from the anchor text: a tag chip is a link, and the URL is
/// the machine-readable half of it. Anchor text on a nav menu says "Devblog" for the same
/// <c>?tags=Development</c> link, so reading text would store "devblog" and answer "no items" to a
/// client that asked for the right tag.
///
/// WHY A HARD NORMALISATION.
/// The stored form is a comma-separated list inside one VARCHAR column, so a value containing a
/// comma would silently become two tags, and a value containing anything else would travel into
/// every consumer that renders a tag as a link. Everything is therefore lower-cased, trimmed,
/// length-bounded, count-bounded, and reduced to a conservative character class.
/// </summary>
public static class TagDiscovery
{
    /// <summary>Longest single tag accepted, from the page OR from a <c>?tags=</c> query value. A tag
    /// longer than this is a sentence, not a tag, and would eat the whole 512-char column.</summary>
    public const int MaxTagLength = 48;

    /// <summary>Most tags taken from one page. The column holds 512 chars; this keeps a hostile or
    /// broken page from filling it and starving the real tags.</summary>
    public const int MaxTagsPerPage = 12;

    /// <summary>Most tags one public-feed request may ask for. Past this the query stops being a
    /// filter and becomes a scan, and the request is refused instead.</summary>
    public const int MaxTagsPerRequest = 10;

    /// <summary>Characters a tag may contain: letters and digits of any script, plus the punctuation
    /// that actually occurs in editorial tags (<c>+ # . -</c>) and a space for multi-word tags.
    /// Everything else — and above all <c>, / ? # &amp; = " ' ( )</c> and whitespace runs — is
    /// rejected or collapsed, so a tag can never be a URL, a query fragment or a second tag.</summary>
    private static readonly Regex Illegal = new(@"[^0-9\p{L}\p{M}+#.\-\s]", RegexOptions.Compiled);
    private static readonly Regex Runs = new(@"\s+", RegexOptions.Compiled);

    private static readonly Regex QueryTag = new(
        @"(?:^|[?&])(?:tags|tag)=(?<v>[^&#]*)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex PathTag = new(
        @"/(?:tags?)/(?<v>[^/?#]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Every distinct tag declared by the tag links of one already-fetched page, in the order first
    /// seen. Empty when the page declares none — an absent tag list is a fact about the page, not an
    /// error.
    /// </summary>
    public static IReadOnlyList<string> TagsFromPage(string pageUrl, byte[] raw)
    {
        if (raw == null || raw.Length == 0) return [];
        if (raw.Length > 3_000_000) return [];

        var doc = new HtmlDocument();
        try { doc.LoadHtml(Encoding.UTF8.GetString(raw)); }
        catch { return []; }

        var links = doc.DocumentNode.SelectNodes("//a[@href] | //link[@href]");
        if (links == null) return [];

        Uri? baseUri = null;
        if (!string.IsNullOrWhiteSpace(pageUrl) && Uri.TryCreate(pageUrl, UriKind.Absolute, out var b))
            baseUri = b;

        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in links)
        {
            var href = HtmlEntity.DeEntitize(node.GetAttributeValue("href", null) ?? "").Trim();
            if (href.Length == 0) continue;
            Collect(href, baseUri, found, seen);
            if (found.Count >= MaxTagsPerPage) break;
        }
        return found;
    }

    /// <summary>
    /// The tags a single URL declares about itself, with no page to read. Used for a hand-ingested
    /// article URL: <c>…/en/news/?tags=Development</c> says exactly what the collector would have read
    /// off the listing page, at zero cost and without a second request.
    /// </summary>
    public static IReadOnlyList<string> TagsFromUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return [];
        var s = url.Trim();
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri)) return [];
        var found = new List<string>();
        Collect(s, uri, found, new HashSet<string>(StringComparer.Ordinal));
        return found;
    }

    private static void Collect(string href, Uri? baseUri, List<string> found, HashSet<string> seen)
    {
        foreach (var rawTag in Candidates(href, baseUri))
        {
            var tag = Normalize(rawTag);
            if (tag == null) continue;
            if (seen.Add(tag)) found.Add(tag);
            if (found.Count >= MaxTagsPerPage) return;
        }
    }

    /// <summary>Raw tag candidates carried by ONE href, before normalisation. A tag list may hold
    /// several values ("?tags=Development,Events"), which is why this returns a sequence.</summary>
    private static IEnumerable<string> Candidates(string href, Uri? baseUri)
    {
        // Resolve relative first: "/en/news/?tags=Development" has no query of its own until it is
        // resolved against the page it was found on.
        var absolute = href;
        if (baseUri != null && !Uri.TryCreate(href, UriKind.Absolute, out _))
        {
            if (Uri.TryCreate(baseUri, href, out var rel)) absolute = rel.ToString();
        }
        if (!Uri.TryCreate(absolute, UriKind.Absolute, out var uri)) yield break;

        var query = uri.Query;
        if (query.Length > 0)
        {
            foreach (System.Text.RegularExpressions.Match m in QueryTag.Matches(query))
            {
                var value = m.Groups["v"].Value;
                if (value.Length == 0) continue;
                foreach (var part in value.Split(',', ';'))
                {
                    var decoded = Decode(part);
                    if (decoded.Length > 0) yield return decoded;
                }
            }
        }

        // Path shape. Anchored on a WHOLE segment so "/en/news/10181-development-reward…-en" — whose
        // slug merely contains the word — is not mistaken for a tag.
        foreach (System.Text.RegularExpressions.Match m in PathTag.Matches(uri.AbsolutePath))
        {
            var decoded = Decode(m.Groups["v"].Value);
            if (decoded.Length > 0) yield return decoded;
        }
    }

    /// <summary>
    /// One tag, normalised, or null when it is not a tag. Case-folding happens HERE, once, at the
    /// storage boundary: the stored list and every later comparison are then exact, which is what
    /// makes the feed's case-insensitive AND filter a plain token match instead of a per-row
    /// lower() in SQL (SQLite's built-in lower() folds ASCII only, so a Cyrillic tag would silently
    /// stop matching its own capitalised form).
    /// </summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().ToLowerInvariant();
        if (s.Length == 0) return null;
        // A comma is the separator of the storage format; a tag containing one would read back as
        // two tags. Anything with one is not a tag this format can hold.
        if (s.Contains(',')) return null;
        s = Illegal.Replace(s, "");
        s = Runs.Replace(s, " ").Trim();
        if (s.Length is 0 or > MaxTagLength) return null;
        // A tag must say something: letters or digits, not a row of punctuation.
        if (!s.Any(c => char.IsLetterOrDigit(c))) return null;
        return s;
    }

    /// <summary>The stored form: normalised, de-duplicated, comma-joined, truncated to the column.</summary>
    public static string Join(IEnumerable<string>? tags)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in tags ?? [])
        {
            var n = Normalize(t);
            if (n != null && seen.Add(n)) list.Add(n);
            if (list.Count >= MaxTagsPerPage) break;
        }
        return string.Join(",", list);
    }

    /// <summary>
    /// Splits a stored list back into tokens. Defensive against a legacy or hand-edited value with
    /// empty segments ("a,,b"), which would otherwise compare equal to a filter of "".
    /// </summary>
    public static string[] Split(string? stored) =>
        (stored ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim().ToLowerInvariant())
            .Where(t => t.Length > 0)
            .ToArray();

    private static string Decode(string s)
    {
        try { return Uri.UnescapeDataString(s.Replace('+', ' ')).Trim(); }
        catch { return s.Trim(); }
    }
}