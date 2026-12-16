using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Webezida.Data;
using Webezida.Models;
using Webezida.Services;

namespace Webezida.Controllers;

/// <summary>
/// The PUBLIC read surface: an anonymous, read-only, cached feed of published posts. It is the only
/// part of this service that answers without a session.
///
/// WHY IT IS A SEPARATE CONTROLLER.
/// <see cref="AdminApiController"/> is one <c>[Authorize]</c> class under <c>/api/admin</c>, so
/// "public" and "authenticated" currently mean the same thing in this codebase. Adding a route
/// there would either expose the admin surface or need a per-action escape hatch inside a class whose
/// whole reason to exist is the admin surface. A second controller is the only shape where the
/// authorisation decision is visible in one place: this class declares
/// <see cref="AllowAnonymousAttribute"/> explicitly and carries no <c>[Authorize]</c>, so a future
/// global fallback policy cannot accidentally make the admin surface public and cannot accidentally
/// make this one private.
///
/// WHAT IT MAY SHOW.
/// The filter is an ALLOW-LIST of statuses, never a deny-list. A deny-list ("everything except Draft
/// and Review") is one new enum member away from leaking a draft, and the enum is exactly where new
/// members arrive. <see cref="PublicStatuses"/> names the two states that mean "this is live":
/// <see cref="NewsStatus.Published"/> (went live through the publish path) and
/// <see cref="NewsStatus.PublishedManual"/> (an operator confirmed it was published outside Webezida).
/// Everything else - New, Processing, Generated, Review, Approved, Rejected, Failed, Deferred,
/// TranslationFailed, QualityFailed, Draft, Duplicate - is unreachable from here, and
/// <c>/api/news/{id}</c> answers 404 for them rather than 403, so the feed does not even confirm that
/// an unpublished row exists.
///
/// No generation error, no extraction error, no fact-check report, no quality report, no status
/// bookkeeping and no content hash reaches this surface. The projection is an explicit field list,
/// not the entity, so a column added to <see cref="NewsItem"/> next month is not published next month
/// by accident.
/// </summary>
[ApiController]
[AllowAnonymous]
[Route("api/news")]
public class PublicNewsApiController : ControllerBase
{
    /// <summary>The only statuses this surface will ever answer with. See the class remarks.</summary>
    public static readonly NewsStatus[] PublicStatuses =
        [NewsStatus.Published, NewsStatus.PublishedManual];

    /// <summary>Page size. A public feed is a headline list, not a data export.</summary>
    public const int DefaultLimit = 20;
    public const int MaxLimit = 100;
    /// <summary>Deep paging is refused rather than served: past this point the offset scan costs more
    /// than the page is worth, and a public endpoint should fail loudly instead of degrading.</summary>
    public const int MaxOffset = 10_000;
    /// <summary>Most tags one request may filter by. The storage format, the per-page cap and this
    /// bound all come from <see cref="TagDiscovery"/> so the wire limit and the column limit cannot
    /// drift apart.</summary>
    public const int MaxTags = TagDiscovery.MaxTagsPerRequest;

    /// <summary>
    /// Characters a tag may not contain, mirroring <see cref="TagDiscovery"/>'s own set. It is
    /// duplicated here rather than exposed from <see cref="TagDiscovery"/> because this class has a
    /// stricter job: <c>Normalize</c> DELETES anything outside the set, so "https://evil.example/x"
    /// silently became "httpsevil.examplex" and "javascript:alert(1)" became "javascriptalert1".
    /// Deleting is right for a value scraped off a source page, and wrong for a value a client typed:
    /// the caller asked to filter by something and got a different thing, accepted with 200. The tag
    /// value is echoed back in the public envelope and in every item, so a caller that renders it as
    /// a link would be rendering the mangled form. Case-folding and whitespace runs are NOT
    /// deletions and stay allowed - "Development" and "dev  elopment" are still that tag.
    /// </summary>
    private static readonly Regex IllegalTagChars =
        new(@"[^0-9\p{L}\p{M}+#.\-\s]", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly AppDbContext _db;
    private readonly ILogger<PublicNewsApiController> _log;

    public PublicNewsApiController(AppDbContext db, ILogger<PublicNewsApiController> log)
    {
        _db = db;
        _log = log;
    }

    /// <summary>Published items, newest first, with a stable tiebreak.</summary>
    /// <remarks>
    /// <c>limit</c>/<c>offset</c>/<c>contentType</c>/<c>language</c>/<c>tags</c> arrive as strings and
    /// are parsed here rather than by model binding, so an out-of-range or unparseable value is
    /// refused with a body that says what was wrong and what the bounds are. A silent clamp is the
    /// failure mode that matters here: a client asking for 500 items and silently receiving 100
    /// cannot tell that its page is short, and a client asking for <c>limit=-1</c> and silently
    /// receiving the default cannot tell that its request was refused.
    /// </remarks>
    [HttpGet("")]
    public async Task<IActionResult> Feed(
        [FromQuery] string? contentType = null,
        [FromQuery] string? language = null,
        [FromQuery] string? tags = null,
        [FromQuery] string? limit = null,
        [FromQuery] string? offset = null,
        CancellationToken ct = default)
    {
        // --- contentType: strict, the same rule the admin surface uses (never a silent default) ---
        NewsContentType? typeFilter = null;
        if (!string.IsNullOrWhiteSpace(contentType) && !contentType.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            if (!NewsContentTypes.TryParse(contentType, out var parsed))
                return BadRequest(new
                {
                    ok = false,
                    error = $"unknown contentType '{contentType}'",
                    valid = NewsContentTypes.All.Select(NewsContentTypes.Slug).ToArray()
                });
            typeFilter = parsed;
        }

        // --- language: strict, and normalised the way collection routing normalises ("en-US" -> "en")
        // so a client cannot be told "no items" when it asked for a language the store spells differently.
        string? langFilter = null;
        if (!string.IsNullOrWhiteSpace(language) && !language.Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            langFilter = SourceCollectionRouter.LanguageOf(language);
            if (LangCatalog.Supported.All(p => p.Code != langFilter))
                return BadRequest(new
                {
                    ok = false,
                    error = $"unknown language '{language}'",
                    valid = LangCatalog.Supported.Select(p => p.Code).ToArray()
                });
        }

        // --- tags: strict, and normalised by the same reader that wrote the column. A filter the
        // storage format cannot hold is refused, never rounded down to "something that matched":
        // a client that asked for two tags and silently got one has a filter it does not believe it
        // wrote, and will conclude the feed is lying about its contents.
        if (!TryParseTags(tags, out var tagFilters, out var tagsError))
            return BadRequest(new { ok = false, error = tagsError, min = 1, max = MaxTags });

        if (!TryBoundedInt(limit, "limit", DefaultLimit, 1, MaxLimit, out var take, out var limitError))
            return BadRequest(new { ok = false, error = limitError, min = 1, max = MaxLimit });
        if (!TryBoundedInt(offset, "offset", 0, 0, MaxOffset, out var skip, out var offsetError))
            return BadRequest(new { ok = false, error = offsetError, min = 0, max = MaxOffset });

        var query = _db.NewsItems.AsNoTracking()
            .Where(n => PublicStatuses.Contains(n.Status));
        if (typeFilter is { } t) query = query.Where(n => n.ContentType == t);
        // Matches the projection's PublishedLanguage() rule exactly - the generated language, else the
        // source language - so a filtered result set can never contain an item whose own "language"
        // field says something else. Written inline because EF translates an expression tree and
        // would throw on a call to a helper method; PublishedLanguageBelow documents the same rule.
        if (langFilter is { Length: > 0 } l)
            query = query.Where(n => (n.GeneratedLanguage != null && n.GeneratedLanguage != "" ? n.GeneratedLanguage : n.Language) == l);

        // AND-set: an item matches only when it carries EVERY requested tag. One Where per tag, so
        // the conjunction is emitted as separate predicates rather than one clever expression.
        // The stored list is comma-joined, so the separator is padded onto BOTH sides: a bare
        // substring test would make the filter "dev" match an item tagged "devblog", and a suffix
        // match would make it match "nodedev". EF translates this pair to instr(...) > 0 in SQLite.
        foreach (var tag in tagFilters)
            query = query.Where(n => ("," + n.SourceTags + ",").Contains("," + tag + ","));

        var total = await query.CountAsync(ct);

        // Newest first, then id descending. The id tiebreak is what makes the order total: many posts
        // share a source publication timestamp, and without it two requests for the same page can
        // return the same rows in a different order.
        var rows = await query
            .OrderByDescending(n => n.PublishedAt)
            .ThenByDescending(n => n.Id)
            .Skip(skip)
            .Take(take)
            .Select(n => new PublishedRow(
                n.Id, n.GeneratedTitle, n.Title, n.GeneratedLead, n.GeneratedBody, n.GeneratedSummary,
                n.GeneratedLanguage, n.Language, n.Category, n.ContentType, n.SourceName, n.CanonicalUrl,
                n.AttributionText, n.PublishedAt, n.PublishedAtSource, n.FetchedAt, n.OriginalImageUrl, n.SelectedImagePath,
                n.LocalImagePath, n.ImageUrl, n.SourceTags))
            .ToListAsync(ct);

        var items = rows.Select(Shape).ToList();
        return Cached(new
        {
            total,
            count = items.Count,
            limit = take,
            offset = skip,
            contentType = typeFilter is { } ft ? NewsContentTypes.Slug(ft) : null,
            language = langFilter,
            // stated, not implied: the consumer can see which tags were actually applied, in the
            // normalised form they were applied in, and can therefore tell "no items carry these
            // tags" apart from "the filter was refused or quietly rewritten".
            tags = tagFilters,
            // stated, not implied: a consumer can assert what this feed is allowed to contain
            statuses = PublicStatuses.Select(s => s.ToString()).ToArray(),
            items
        });
    }

    /// <summary>One published item. 404 for anything that is not published - see the class remarks.</summary>
    [HttpGet("{id:int}")]
    public async Task<IActionResult> Get(int id, CancellationToken ct = default)
    {
        var row = await _db.NewsItems.AsNoTracking()
            .Where(n => n.Id == id && PublicStatuses.Contains(n.Status))
            .Select(n => new PublishedRow(
                n.Id, n.GeneratedTitle, n.Title, n.GeneratedLead, n.GeneratedBody, n.GeneratedSummary,
                n.GeneratedLanguage, n.Language, n.Category, n.ContentType, n.SourceName, n.CanonicalUrl,
                n.AttributionText, n.PublishedAt, n.PublishedAtSource, n.FetchedAt, n.OriginalImageUrl, n.SelectedImagePath,
                n.LocalImagePath, n.ImageUrl, n.SourceTags))
            .FirstOrDefaultAsync(ct);
        if (row == null) return NotFound(new { ok = false, error = $"published item {id} not found" });
        return Cached(Shape(row));
    }

    /// <summary>
    /// The published projection. Every name here is a CONTRACT name chosen for the consumer, not an
    /// accidental property name: the original-source link is <c>originalUrl</c> because that is the
    /// field name TASK.md fixes for the Hub Thunder site, even though the column it comes from is
    /// <see cref="NewsItem.CanonicalUrl"/>. The database keeps its historical name; the wire format
    /// is the part other code depends on.
    /// </summary>
    private static object Shape(PublishedRow r) => new
    {
        id = r.Id,
        // the post's own headline; a published row that predates the generated draft still has the
        // source title, so the feed never shows an empty headline
        title = FirstNonEmpty(r.GeneratedTitle, r.Title),
        lead = NewsPublicationText.Clean(r.GeneratedLead),
        body = NewsPublicationText.Clean(r.GeneratedBody),
        summary = NewsPublicationText.Clean(r.GeneratedSummary),
        language = PublishedLanguage(r),
        category = r.Category,
        contentType = NewsContentTypes.Slug(r.ContentType),
        contentTypeValue = r.ContentType,
        // The tags the OUTLET declared on its own listing page, as a list rather than the raw
        // comma-joined column: a consumer renders these as links, and making it re-implement the
        // split (and the empty-segment defensiveness) to draw them would put the storage format in
        // the hands of every reader of the API. Empty array, never null, for an item with no tags.
        tags = TagDiscovery.Split(r.SourceTags),
        // --- the provenance contract ---
        originalUrl = r.CanonicalUrl,
        sourceName = r.SourceName,
        // The end-of-article credit, required by TASK.md and deliberately kept OUT of the body:
        // AttributionSanitizer still owns the text and is unchanged - see AttributionStatement.
        attribution = AttributionStatement.For(new NewsItem
        {
            SourceName = r.SourceName,
            CanonicalUrl = r.CanonicalUrl,
            GeneratedLanguage = r.GeneratedLanguage,
            Language = r.Language,
            AttributionText = r.AttributionText
        }),
        // --- when ---
        publishedAt = r.PublishedAt,
        // Whether publishedAt is a date the SOURCE stated ("source") or absent because no source
        // stated one. A consumer that has to render a date must read this before falling back to
        // anything: fetchedAt below is when THIS engine read the page, which is a different event and
        // is never a substitute for publication. Empty publishedAt + empty publishedAtSource is the
        // honest "unknown", and is why this feed can serve a null date without inventing one.
        publishedAtSource = r.PublishedAtSource,
        fetchedAt = r.FetchedAt,
        // --- the original news image (TASK.md section 12); the local copy wins, because a consumer
        // must not be made to hotlink someone else's CDN ---
        image = new
        {
            localPath = FirstNonEmpty(r.SelectedImagePath, r.LocalImagePath),
            originalUrl = FirstNonEmpty(r.OriginalImageUrl, r.ImageUrl)
        }
    };

    /// <summary>
    /// The language a post is PUBLISHED in: the language the draft was written in, falling back to
    /// the source language for rows made before that column existed. The <c>Where</c> clause in
    /// <see cref="Feed"/> spells the same rule inline because EF cannot translate a method call.
    /// </summary>
    private static string PublishedLanguage(PublishedRow r) =>
        FirstNonEmpty(r.GeneratedLanguage, r.Language);

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";

    /// <summary>
    /// Short-lived public caching. The ETag is a digest of the exact bytes being returned, so it
    /// changes whenever any returned value changes - including the pagination envelope - and a client
    /// that revalidates gets a 304 with an empty body instead of the whole feed.
    ///
    /// <c>public</c> is the correct directive here and is not a leak: the payload is, by construction,
    /// content anyone may read. A shared cache storing it is the point of the header.
    /// </summary>
    private IActionResult Cached(object payload)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, Json);
        var etag = "\"" + Convert.ToHexString(SHA256.HashData(body))[..32].ToLowerInvariant() + "\"";

        Response.Headers.ETag = etag;
        Response.Headers.CacheControl = "public, max-age=60";

        if (Request.Headers.IfNoneMatch.Any(v => string.Equals(v, etag, StringComparison.Ordinal)))
        {
            _log.LogDebug("Public feed 304 for {Path}", Request.Path);
            return StatusCode(StatusCodes.Status304NotModified);
        }
        return new FileContentResult(body, "application/json; charset=utf-8");
    }

    /// <summary>
    /// Strict bound check. An absent value takes the default; a present value must parse AND sit
    /// inside the range, or the request is refused with the bounds in the message. Never clamped -
    /// see the remarks on <see cref="Feed"/>.
    /// </summary>
    private static bool TryBoundedInt(string? raw, string name, int fallback, int min, int max,
        out int value, out string? error)
    {
        value = fallback;
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;
        if (!int.TryParse(raw.Trim(), out value))
        {
            error = $"{name} must be an integer, got '{raw}'";
            return false;
        }
        if (value < min || value > max)
        {
            error = $"{name} must be {min}..{max}, got {value}";
            return false;
        }
        return true;
    }

    /// <summary>Exactly the columns <see cref="Shape"/> needs, and nothing else.</summary>
    private sealed record PublishedRow(
        int Id, string? GeneratedTitle, string Title, string? GeneratedLead, string? GeneratedBody,
        string? GeneratedSummary, string? GeneratedLanguage, string Language, string Category,
        NewsContentType ContentType, string SourceName, string CanonicalUrl, string AttributionText,
        DateTime? PublishedAt, string PublishedAtSource, DateTime FetchedAt, string? OriginalImageUrl, string? SelectedImagePath,
        string? LocalImagePath, string? ImageUrl, string SourceTags);

    /// <summary>
    /// Strict tag-list parsing, with the same contract as <see cref="TryBoundedInt"/>: an absent value
    /// means "no filter", a present value must be a list this storage format can actually hold, or the
    /// request is refused. Never clamped and never silently pruned.
    ///
    /// EVERY segment goes through <see cref="TagDiscovery.Normalize"/> — the same function that wrote
    /// the column — so the filter is compared in the identical normalised form and the match is a
    /// plain token comparison. A segment that normalises to null is refused rather than dropped: that
    /// covers the empty segment of "a,,b", a value that is pure punctuation, and anything longer than
    /// the column's per-tag bound. Duplicate tags collapse instead of being an error, but they cannot
    /// be used to smuggle past <see cref="MaxTags"/>, which is checked on the DISTINCT count.
    /// </summary>
    private static bool TryParseTags(string? raw, out string[] tags, out string? error)
    {
        tags = [];
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return true;

        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in raw.Split(',', StringSplitOptions.None))
        {
            // Refuse a segment that would have to be rewritten, rather than filtering by the rewrite.
            if (IllegalTagChars.IsMatch(part))
            {
                error = $"tags contains a value that is not a tag: '{part.Trim()}' " +
                        $"(letters or digits plus '+', '#', '.', '-', spaces; up to {TagDiscovery.MaxTagLength} characters)";
                return false;
            }
            var tag = TagDiscovery.Normalize(part);
            if (tag == null)
            {
                error = $"tags contains a value that is not a tag: '{part.Trim()}' " +
                        $"(letters or digits plus '+', '#', '.', '-', spaces; up to {TagDiscovery.MaxTagLength} characters)";
                return false;
            }
            if (seen.Add(tag)) list.Add(tag);
        }
        if (list.Count > MaxTags)
        {
            error = $"tags accepts 1..{MaxTags} tags, got {list.Count}";
            return false;
        }
        tags = list.ToArray();
        return true;
    }
}
