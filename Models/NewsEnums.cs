namespace Webezida.Models;

public enum NewsStatus
{
    New = 0,
    Processing = 1,
    Generated = 2,
    Review = 3,
    Approved = 4,
    Rejected = 5,
    PublishedManual = 6,
    Failed = 7,
    Deferred = 8,
    /// <summary>The model returned material, but the translation quality gate rejected at least one
    /// field (title / lead / body). Such an item is never shown in the ready news feed (TASK.md 8, 10).</summary>
    TranslationFailed = 9,
    /// <summary>The material exists and is Russian, but at least one post quality check failed
    /// (repetition, boilerplate, attribution, unconfirmed facts). Kept out of the ready feed until
    /// the operator fixes the text — the report with every reason stays visible in the admin panel
    /// (TASK.md sections 17-18).</summary>
    QualityFailed = 10,

    // --- workflow axis (Track W1) ---------------------------------------------------------------
    // Added at 11..13: the ordinals above are persisted in the Status column, so renumbering them
    // would silently relabel every existing row. Nothing above this line may ever be reordered.

    /// <summary>Operator-only state: the item is deliberately held back from the feed for rework.
    /// Reachable only through the explicit status endpoint — the automatic pipeline can never move
    /// an item here (see <c>NewsStatusTransitions</c>).</summary>
    Draft = 11,
    /// <summary>The item went live through the standard publish path (automatic, config-gated, or
    /// the operator's publish action). Distinct from <see cref="PublishedManual"/>, which means
    /// "confirmed published OUTSIDE Webezida" and keeps its own, stricter predecessor rule.</summary>
    Published = 12,
    /// <summary>Automatic: the same story was already ingested in this content type, so the row is
    /// kept for provenance and never generated.</summary>
    Duplicate = 13
}

/// <summary>Content axis, ORTHOGONAL to <see cref="NewsCategories"/>.
///
/// <c>Category</c> answers "what is it about" (games / hardware / …) and keeps its existing
/// normalisation. This answers "what kind of item is it" — three publishing forms that need
/// different prompts and must never be deduped against each other: a news note, an authored post,
/// and a developer diary entry.
///
/// Ordinals are persisted in NewsItems.ContentType / Sources.ContentType, so they are fixed.
/// </summary>
public enum NewsContentType
{
    /// <summary>News note. The documented default for a row that carries no explicit type: every
    /// pre-existing row and every source seeded before this axis existed is a news note.</summary>
    News = 0,
    /// <summary>Authored post / feature.</summary>
    Post = 1,
    /// <summary>Developer diary: a devlog entry written by the developers themselves.</summary>
    DeveloperDiary = 2
}

public static class NewsContentTypes
{
    public static readonly NewsContentType[] All =
        [NewsContentType.News, NewsContentType.Post, NewsContentType.DeveloperDiary];

    /// <summary>Value written for an item whose content type was never stated, and the value an
    /// unrecognised request falls back to. Unlike the topic axis this is stated, not hidden: every
    /// write path that applies it also reports it (see <c>contentTypeDefaulted</c> in the API).</summary>
    public const NewsContentType Default = NewsContentType.News;

    /// <summary>Strict parse. Returns false for anything unrecognised and never guesses, so a caller
    /// can decide to reject the request instead of silently storing something else.</summary>
    public static bool TryParse(string? value, out NewsContentType type)
    {
        type = Default;
        var v = (value ?? "").Trim().ToLowerInvariant().Replace("_", "").Replace("-", "").Replace(" ", "");
        if (v.Length == 0) return false;
        foreach (var t in All)
        {
            var slug = Slug(t);
            if (v == slug) { type = t; return true; }
        }
        return false;
    }

    /// <summary>Lossless read-out of one parse attempt: the value that was understood, plus whether
    /// the caller's input actually matched it. An input that did not match is reported, never
    /// silently replaced.</summary>
    public static (NewsContentType Type, bool Recognized) Resolve(string? value) =>
        TryParse(value, out var t) ? (t, true) : (Default, false);

    public static string Slug(NewsContentType t) => t switch
    {
        NewsContentType.Post => "post",
        NewsContentType.DeveloperDiary => "developerdiary",
        _ => "news"
    };

    public static string Label(NewsContentType t) => t switch
    {
        NewsContentType.Post => "Post",
        NewsContentType.DeveloperDiary => "Developer Diary",
        _ => "News"
    };

    public static string Label(string? value)
    {
        var (t, _) = Resolve(value);
        return Label(t);
    }
}

public static class NewsCategories
{
    public static readonly string[] All = ["games", "hardware", "software", "ai", "tech", "other"];

    /// <summary>Topic axis. An unknown topic collapses to "other" on purpose: a closed vocabulary has
    /// to stay closed or the existing Razor filters and classifier tests break. The content-type
    /// axis behaves the other way round (<see cref="NewsContentTypes.Resolve"/>) — it reports an
    /// unrecognised value instead of absorbing it.</summary>
    public static string Normalize(string? v)
    {
        v = (v ?? "").Trim().ToLowerInvariant();
        return All.Contains(v) ? v : "other";
    }

    public static string Label(string? v) => Normalize(v) switch
    {
        "games" => "Games",
        "hardware" => "Hardware",
        "software" => "Software",
        "ai" => "AI",
        "tech" => "Tech",
        _ => "Other",
    };
}

public static class NewsStatusLabels
{
    public static string Label(NewsStatus s) => s switch
    {
        NewsStatus.New => "New",
        NewsStatus.Processing => "Processing",
        NewsStatus.Generated => "Generated",
        NewsStatus.Review => "Review",
        NewsStatus.Approved => "Approved",
        NewsStatus.Rejected => "Rejected",
        NewsStatus.PublishedManual => "PublishedManual",
        NewsStatus.Failed => "Failed",
        NewsStatus.Deferred => "Deferred",
        NewsStatus.TranslationFailed => "TranslationFailed",
        NewsStatus.QualityFailed => "QualityFailed",
        NewsStatus.Draft => "Draft",
        NewsStatus.Published => "Published",
        NewsStatus.Duplicate => "Duplicate",
        _ => s.ToString()
    };
}
