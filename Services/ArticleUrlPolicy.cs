using Webezida.Models;

namespace Webezida.Services;

/// <summary>What the URL-shape gate decided about one candidate link.</summary>
public enum ArticleUrlVerdict
{
    /// <summary>A concrete article on a host this policy rules about.</summary>
    Accept,
    /// <summary>On a host this policy rules about, but NOT a concrete article. Reject.</summary>
    Reject,
    /// <summary>This policy has no rule for the URL's host. The caller keeps its own behaviour —
    /// this is what leaves every non-scraping (RSS) source exactly as it was.</summary>
    NoOpinion
}

/// <summary>Outcome of one gate call. <paramref name="Reason"/> is a stable lower-case token, not a
/// sentence: it is logged and counted, so it has to aggregate cleanly and survive copy-paste into a
/// support ticket unchanged.</summary>
public readonly record struct ArticleUrlDecision(ArticleUrlVerdict Verdict, string Reason, string? ArticleId)
{
    public static readonly ArticleUrlDecision NoOpinion = new(ArticleUrlVerdict.NoOpinion, "no opinion", null);
}

/// <summary>The measured Dev Diary vocabulary, kept as one named table so the classifier contains no
/// inline string comparisons.
///
/// Measured on warthunder.com (2026-10-02): the slug marker and the title marker are INDEPENDENT.
/// Article 18010 carries the title marker with an ordinary slug; articles 18003/18006/18007 carry
/// the slug marker with the title marker <c>[В разработке]</c> instead of <c>[Разработка]</c>. A
/// classifier that checked only one of the two would miss half of the diaries, so both are checked
/// and either one is enough.</summary>
public static class DevDiaryVocabulary
{
    public static readonly IReadOnlyList<string> SlugPrefixes = ["v-razrabotke", "development"];
    public static readonly IReadOnlyList<string> TitlePrefixes = ["[разработка]", "[в разработке]", "[development]"];
}

/// <summary>Decides whether a scraped listing link is a concrete original article.
///
/// This type is deliberately PURE: no HTTP, no database, no configuration, no clock. Everything it
/// needs arrives as a named policy input, so the same instance always answers the same way for the
/// same URL and the gate can be exercised without a network.
///
/// WHY this exists: a listing scraper takes every &lt;a href&gt; off an index page, and an index page
/// links to itself, to its own pagination, to its tag filters, to its language switcher and to the
/// social/legal furniture in the footer. Measured on https://warthunder.com/ru/news (2026-10-02,
/// 151 distinct absolute links): 4 of them were <c>/ru/news/page/{n}</c>, 3 were the listing itself,
/// 1 was <c>/ru/news/?tags=…</c>, 9 were the bare homepage and 1 was a locale root — while only 18
/// were real articles. Storing any of the rest under CanonicalUrl is a lie about where the material
/// came from, and it is unrecoverable downstream because nothing later can tell an index page from an
/// article once the text has been extracted.
///
/// The gate is OPT-IN per source and is switched on by the source's own declared shape, not by a
/// hardcoded host test buried in a branch. That is what lets an RSS source keep its exact behaviour:
/// it declares Type "rss", no rule is built for it, and every verdict it asks for is
/// <see cref="ArticleUrlVerdict.NoOpinion"/>.</summary>
public sealed class ArticleUrlPolicy
{
    /// <summary>A policy with no rules. Every verdict is <see cref="ArticleUrlVerdict.NoOpinion"/>.</summary>
    public static readonly ArticleUrlPolicy None = new("none", [], "", "", false);

    /// <summary>Minimum word-shingle similarity between the listing's headline and the page's own
    /// headline before the page is considered to BE that article. Measured pairs score 0.86+ (the
    /// page adds a bracketed section prefix the listing lacks, which only ever ADDS tokens and
    /// therefore lowers Jaccard); unrelated titles score below 0.2. 0.45 sits in the empty band.</summary>
    public const double MinTitleSimilarity = 0.45;

    /// <summary>Name of this rule set, for the log line. Never a URL, never user input.</summary>
    public string Name { get; }

    /// <summary>§2: the domains this source declares it collects from. The host allowlist is a
    /// policy INPUT, not a constant in a condition — a second listing domain can be added by
    /// configuration without touching the rules.</summary>
    public IReadOnlyList<string> AllowedHosts { get; }

    /// <summary>§2: the path of the source's own listing, which names the section its articles live
    /// in. For <c>/ru/news</c> this is <c>news</c>.</summary>
    public string Section { get; }

    /// <summary>The listing path this policy was built from, kept for logging and diagnostics.</summary>
    public string ListingPath { get; }

    /// <summary>Whether a link leaving the allowed hosts is itself a rejection. True for a scraped
    /// listing (its articles are always its own; the off-site links are the social/legal furniture),
    /// which is what stops an Instagram or a terms-of-service page from being stored as an article.</summary>
    public bool RejectForeignHosts { get; }

    private ArticleUrlPolicy(string name, IReadOnlyList<string> allowedHosts, string section,
        string listingPath, bool rejectForeignHosts)
    {
        Name = name; AllowedHosts = allowedHosts; Section = section;
        ListingPath = listingPath; RejectForeignHosts = rejectForeignHosts;
    }

    /// <summary>Build the policy a source row declares. Returns <see cref="None"/> for every source
    /// that is not a scraped article listing — which is every RSS source, including an RSS feed that
    /// turns out to serve HTML and falls back to link extraction. That fallback keeps its old
    /// behaviour because a policy was never built for it.</summary>
    public static ArticleUrlPolicy ForSource(Source? source)
    {
        if (source == null) return None;
        // Only a source that DECLARES itself a scraped listing gets article-shape rules. An RSS feed
        // that answers with HTML is a misconfiguration, and gating it by a shape it never promised
        // would reject every link it offers.
        if (!string.Equals((source.Type ?? "").Trim(), "html", StringComparison.OrdinalIgnoreCase))
            return None;

        var hosts = new List<string>();
        foreach (var h in new[] { HostOf(source.FeedUrl), HostOf(source.SiteUrl) })
        {
            if (h.Length > 0 && !hosts.Contains(h, StringComparer.OrdinalIgnoreCase)) hosts.Add(h);
        }
        var policy = ForListing(source.FeedUrl, hosts);
        return policy.Name == "none"
            ? None
            : new ArticleUrlPolicy(source.Name ?? "listing", hosts, policy.Section,
                policy.ListingPath, rejectForeignHosts: true);
    }

    /// <summary>Build the policy for one listing URL, optionally with extra allowed domains. Returns
    /// <see cref="None"/> when the path is not a section listing one level below a locale root.</summary>
    public static ArticleUrlPolicy ForListing(string? listingUrl, IEnumerable<string>? extraAllowedHosts = null)
    {
        if (!TryUri(listingUrl, out var u)) return None;
        var hosts = new List<string>();
        foreach (var h in new[] { NormalizeHost(u.Host) }.Concat(extraAllowedHosts ?? []))
        {
            if (h.Length > 0 && !hosts.Contains(h, StringComparer.OrdinalIgnoreCase)) hosts.Add(h);
        }
        if (hosts.Count == 0) return None;

        var path = u.AbsolutePath.TrimEnd('/');
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // A section listing sits one level below its locale root (/ru/news). Anything shallower has
        // no locale to be a sibling of, and anything deeper is a different page kind entirely.
        if (segments.Length < 2) return None;
        var section = segments[^1];
        // A section is a name, not a filename: "rss_news.xml" is a feed, not a section, and treating
        // it as one would gate a misconfigured RSS feed's HTML fallback into rejecting everything.
        if (!System.Text.RegularExpressions.Regex.IsMatch(section, @"^[A-Za-z0-9_-]+$")) return None;
        return new ArticleUrlPolicy("listing", hosts, section, path, rejectForeignHosts: true);
    }

    /// <summary>Does this policy hold any rule at all?</summary>
    public bool HasRules => AllowedHosts.Count > 0;

    /// <summary>Does this policy rule about the given URL's host? The single question that decides
    /// whether a caller must act on a verdict.</summary>
    public bool HasOpinion(string? url) => TryUri(url, out var u)
        && AllowedHosts.Contains(NormalizeHost(u.Host), StringComparer.OrdinalIgnoreCase);

    /// <summary>Stage 1: classify one scraped listing link.</summary>
    public ArticleUrlDecision Verify(string? url)
    {
        if (!HasRules) return ArticleUrlDecision.NoOpinion;
        if (!TryUri(url, out var u)) return new(ArticleUrlVerdict.Reject, "unparsable url", null);
        var host = NormalizeHost(u.Host);
        if (!AllowedHosts.Contains(host, StringComparer.OrdinalIgnoreCase))
            return RejectForeignHosts
                ? new(ArticleUrlVerdict.Reject, "host outside the source's declared domains", null)
                : ArticleUrlDecision.NoOpinion;
        if (TryReadArticle(u, out var id, out _))
            return new(ArticleUrlVerdict.Accept, "article", id);
        return new(ArticleUrlVerdict.Reject, IndexReason(u), null);
    }

    /// <summary>§4: the numeric article id — the stable identity of the material. The slug after it
    /// is decorative and is never read: measured, a corrupted slug still answers 200 with the same
    /// headline, so nothing can be concluded from it. Null whenever the URL is not a concrete
    /// article.</summary>
    public string? ExtractArticleId(string? url)
        => HasRules && TryUri(url, out var u) && IsAllowedHost(u)
            && TryReadArticle(u, out var id, out _) ? id : null;

    /// <summary>§5: did this URL collapse onto the listing, a pagination page, a tag filter, a locale
    /// root or the homepage? True for every non-article on an allowed host, which is exactly the set
    /// of addresses that must never be stored as an original article URL.</summary>
    public bool IsIndexUrl(string? url)
        => HasRules && TryUri(url, out var u) && IsAllowedHost(u) && !TryReadArticle(u, out _, out _);

    /// <summary>§7: is this article a developer diary? Null when the policy has no opinion, so the
    /// caller can keep its own content type instead of guessing.</summary>
    public bool? IsDevDiaryArticle(string? url, string? title)
    {
        if (ExtractArticleId(url) == null) return null;
        var t = TextUtil.NormalizeTitle(title).Trim();
        // The bracketed tag is the strongest signal, so it is tested on its own: it is what the
        // outlet prints on the page itself.
        foreach (var p in DevDiaryVocabulary.TitlePrefixes)
            if (t.StartsWith(p, StringComparison.Ordinal)) return true;
        // The slug marker catches the diaries whose headline carries no tag.
        if (TryUri(url, out var u) && TryReadArticle(u, out _, out var slug))
        {
            var s = TextUtil.NormalizeTitle(slug).Trim();
            foreach (var p in DevDiaryVocabulary.SlugPrefixes)
                if (s.StartsWith(p, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>§6: does this page carry a marker that only a real article carries?
    ///
    /// The marker is the page's own image living on a host that is NOT one of the source's declared
    /// domains. Measured on warthunder.com (2026-10-02): every real article's og:image sits on
    /// staticfiles.warthunder.com, while the listing, its pagination and the <c>?newsid=</c> trap
    /// all carry the one site-wide asset warthunder.com/i/opengraph-wt.jpg on the site host itself.
    /// It is derived from <see cref="AllowedHosts"/>, so no domain is named here.</summary>
    public bool IsPerArticleImage(string? imageUrl)
    {
        if (!TryUri(imageUrl, out var img) || !HasRules) return false;
        return !AllowedHosts.Contains(NormalizeHost(img.Host), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Stage 2 (§4, §5, §6): establish that the material actually fetched is the material the
    /// listing offered. Returns null when identity is established, otherwise the reason to record —
    /// which is written to the retry ledger and retained as an incomplete <c>NewsItem</c>.</summary>
    ///
    /// <paramref name="resolvedUrl"/> is the URL the page was actually served from after redirects;
    /// it is the input URL when nothing redirected, because a 200 is not evidence of identity (the
    /// <c>?newsid=</c> trap answers 200 for ids that do not exist).</summary>
    public string? AssessIdentity(string? originalUrl, string? resolvedUrl, string? pageTitle, string? pageImage)
    {
        if (!HasOpinion(originalUrl)) return null;
        if (!TryUri(resolvedUrl, out var r))
            return Unresolved($"final url '{resolvedUrl}' is not a usable address");
        if (TryReadArticle(r, out _, out _)) return null;
        return Unresolved(IsIndexUrl(resolvedUrl)
            ? $"redirected to the listing/index page '{resolvedUrl}'"
            : $"no numeric article id in '{resolvedUrl}'");
    }

    /// <summary>The identity reason for a page whose URL is a real article address but whose CONTENT
    /// does not correspond to the listing entry. Kept separate from the URL verdict so the ledger
    /// distinguishes "this link was never an article" from "this link led somewhere else".</summary>
    public string? AssessPageIdentity(string? listingTitle, string? pageTitle, string? pageImage)
    {
        if (string.IsNullOrWhiteSpace(pageTitle))
            return "ARTICLE_IDENTITY_MISMATCH: the page carries no headline to match against the listing";
        var sim = TextUtil.TitleSimilarity(listingTitle ?? "", pageTitle);
        if (sim < MinTitleSimilarity)
            return $"ARTICLE_IDENTITY_MISMATCH: page headline '{TextUtil.Truncate(pageTitle.Trim(), 120)}' " +
                   // invariant culture: this string is persisted to IngestAttempts.LastError and read
                   // by operators and by grep, so it must not carry the server's decimal separator.
                   $"is not the listed story (similarity {sim.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)} " +
                   $"< {MinTitleSimilarity.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)})";
        if (!IsPerArticleImage(pageImage))
            return "ARTICLE_IDENTITY_MISMATCH: the page carries the site-wide image, not a per-article one";
        return null;
    }

    private static string Unresolved(string detail) => "ORIGINAL_ARTICLE_URL_NOT_RESOLVED: " + detail;

    private bool IsAllowedHost(Uri u)
        => AllowedHosts.Contains(NormalizeHost(u.Host), StringComparer.OrdinalIgnoreCase);

    /// <summary>The one shape test the whole policy rests on: the path must END with
    /// <c>/{section}/{digits}[-slug]</c>.
    ///
    /// Ending (not starting) is what makes a sibling locale pass: RU's listing accepts EN's
    /// <c>/en/news/10229-…</c> without ever enumerating the site's languages, because both paths end
    /// in the same section followed by the same id-bearing segment.
    ///
    /// A query disqualifies the URL outright. The tag filter, the pagination and the dead
    /// <c>?newsid=</c> trap are all query- or segment-shaped listings that answer 200 for values that
    /// identify nothing.</summary>
    private bool TryReadArticle(Uri u, out string id, out string slug)
    {
        id = ""; slug = "";
        if (Section.Length == 0 || u.Query.Length > 0) return false;
        var segments = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3) return false;
        if (!string.Equals(segments[^2], Section, StringComparison.OrdinalIgnoreCase)) return false;
        var last = segments[^1];
        var digits = 0;
        while (digits < last.Length && char.IsAsciiDigit(last[digits])) digits++;
        if (digits == 0) return false;
        id = last[..digits];
        slug = last.Length > digits && last[digits] == '-' ? last[(digits + 1)..] : "";
        return true;
    }

    /// <summary>Why a non-article on an allowed host is not an article. Distinguishing the cases is
    /// what makes the gate observable: a count of "query-bearing url" on a War Thunder listing is a
    /// defect report, and a count of "host outside the source's declared domains" is the footer.</summary>
    private string IndexReason(Uri u)
    {
        if (u.Query.Length > 0)
            return u.Query.Contains("newsid=", StringComparison.OrdinalIgnoreCase)
                ? "dead ?newsid= filter (answers 200 for ids that do not exist)"
                : "query-bearing listing url";
        var segments = u.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return "site homepage";
        if (segments.Length < 2) return "locale root";
        if (string.Equals(segments[^2], Section, StringComparison.OrdinalIgnoreCase))
            return $"the {Section} listing itself";
        if (string.Equals(segments[^1], "page", StringComparison.OrdinalIgnoreCase) && segments.Length > 2
            && uint.TryParse(segments[^2], out _))
            return "listing pagination";
        return $"not a {Section} article path";
    }

    private static bool TryUri(string? s, out Uri u)
    {
        u = null!;
        if (string.IsNullOrWhiteSpace(s)) return false;
        if (!Uri.TryCreate(s.Trim(), UriKind.Absolute, out var parsed)) return false;
        if (parsed.Scheme is not ("http" or "https")) return false;
        u = parsed;
        return true;
    }

    private static string HostOf(string? url) => TryUri(url, out var u) ? NormalizeHost(u.Host) : "";

    private static string NormalizeHost(string host)
    {
        host = (host ?? "").Trim().ToLowerInvariant();
        return host.StartsWith("www.", StringComparison.Ordinal) ? host[4..] : host;
    }
}
