using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Webezida.Services;

public static class TextUtil
{
    public static string NormalizeTitle(string? s)
    {
        s = (s ?? "").Trim();
        s = WebUtilityDecode(s);
        s = Regex.Replace(s, @"\s+", " ");
        return s.ToLowerInvariant().Trim();
    }

    public static string NormalizeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        try
        {
            var u = new Uri(url.Trim(), UriKind.Absolute);
            var host = u.Host.ToLowerInvariant();
            if (host.StartsWith("www.")) host = host[4..];
            var path = u.AbsolutePath.TrimEnd('/');
            // strip tracking params, keep every other one (?tags= is how a dev-diary source declares
            // which slice of the listing it wants, so dropping "unknown" params would merge the two
            // War Thunder dev-diary rows into the news rows)
            var q = u.Query;
            if (!string.IsNullOrEmpty(q))
            {
                var filtered = q.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Where(p =>
                    {
                        var k = p.Split('=')[0].ToLowerInvariant();
                        return !(k.StartsWith("utm_") || k is "fbclid" or "gclid" or "ref" or "spm" or "rs");
                    });
                q = filtered.Any() ? "?" + string.Join("&", filtered) : "";
            }
            // The scheme is deliberately NOT part of the identity (spec section 23): the same page
            // reached over http and over https is the same page, and NormalizedUrl is UNIQUE-indexed
            // (Data/AppDbContext.cs:24). Carrying the scheme let one story become two rows whenever a
            // redirect downgraded the fetch to http, which is exactly the class of duplicate this
            // column exists to prevent. Only http(s) is ever stored as a canonical URL, so https is
            // the right canonical spelling for the scheme-less form.
            var norm = $"https://{host}{path}{q}";
            return norm.ToLowerInvariant();
        }
        catch { return (url ?? "").Trim().ToLowerInvariant(); }
    }

    public static string Sha256(string s)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(s ?? ""));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..32];
    }

    public static string Fingerprint(string title, string? url)
    {
        return Sha256(NormalizeTitle(title) + "|" + NormalizeUrl(url));
    }

    public static string StripHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var t = Regex.Replace(html, @"<script[^>]*>.*?</script>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"<style[^>]*>.*?</style>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        t = Regex.Replace(t, @"<[^>]+>", " ");
        t = WebUtilityDecode(t);
        t = Regex.Replace(t, @"\s+", " ").Trim();
        return t;
    }

    public static string Truncate(string? s, int max)
    {
        s ??= "";
        return s.Length <= max ? s : s[..max] + "…";
    }

    private static string WebUtilityDecode(string s) => System.Net.WebUtility.HtmlDecode(s);

    /// <summary>Jaccard similarity over word shingles (0..1).</summary>
    public static double TitleSimilarity(string a, string b)
    {
        var ta = Tokens(NormalizeTitle(a));
        var tb = Tokens(NormalizeTitle(b));
        if (ta.Count == 0 || tb.Count == 0) return 0;
        var sa = ta.ToHashSet(); var sb = tb.ToHashSet();
        var inter = sa.Intersect(sb).Count();
        var union = sa.Union(sb).Count();
        double jaccard = union == 0 ? 0 : (double)inter / union;
        // bonus for shared rare tokens (long words)
        var longShared = sa.Where(w => w.Length >= 6).Intersect(sb.Where(w => w.Length >= 6)).Count();
        if (longShared >= 2) jaccard = Math.Min(1, jaccard + 0.15);
        return jaccard;
    }

    private static List<string> Tokens(string s)
    {
        return Regex.Split(s.ToLowerInvariant(), @"[^a-zа-я0-9]+")
            .Where(w => w.Length >= 3).Distinct().ToList();
    }

    /// <summary><paramref name="extraStopTerms"/> carries the selected domain profile's furniture
    /// words, so tags are not made of the domain's own boilerplate — the product name, the studio,
    /// the site chrome. The list comes from configuration; nothing about a domain is compiled in.</summary>
    public static List<string> ExtractKeywords(string text, int max = 8, IReadOnlyCollection<string>? extraStopTerms = null)
    {
        var tokens = Regex.Split((text ?? "").ToLowerInvariant(), @"[^a-zа-я0-9+#.]+")
            .Where(w => w.Length >= 4).ToList();
        var stop = new HashSet<string> { "this", "that", "with", "from", "have", "will", "more", "news", "game", "games",
            "это", "как", "что", "для", "которые", "который", "было", "также", "после", "новые", "новый", "новая" };
        foreach (var t in extraStopTerms ?? [])
        {
            var w = (t ?? "").Trim().ToLowerInvariant();
            if (w.Length >= 3) stop.Add(w);
        }
        return tokens.Where(t => !stop.Contains(t))
            .GroupBy(t => t).OrderByDescending(g => g.Count())
            .Select(g => g.Key).Take(max).ToList();
    }
}
