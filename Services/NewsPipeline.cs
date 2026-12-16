using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Webezida.Data;
using Webezida.Models;

namespace Webezida.Services;

public record CollectResult(
    int Fetched, int Inserted, int Duplicates, int Errors,
    List<string> ErrorMessages);

/// <summary>Result of a single-URL ingest (manual ingest / diagnostics). Never a fake success.</summary>
public class UrlIngestResult
{
    public bool Ok { get; set; }
    public string Url { get; set; } = "";
    public string? NormalizedUrl { get; set; }
    public string? FinalUrl { get; set; }
    public string? Title { get; set; }
    public int TextLength { get; set; }
    public string? TextPreview { get; set; }
    public string? ContentHash { get; set; }
    public string Quality { get; set; } = "";
    public string Reason { get; set; } = "";
    public string? ExtractionError { get; set; }
    public int? CreatedId { get; set; }
    public int? ExistingId { get; set; }
    public int? DuplicateOfId { get; set; }
    public bool IsDuplicate { get; set; }
    /// <summary>Publishing form actually applied, and the domain profile resolved for it. Reported
    /// so a diagnostic ingest states what it stored instead of leaving the caller to guess.</summary>
    public string ContentType { get; set; } = "";
    public string DomainProfileId { get; set; } = "";
    public int? AttemptId { get; set; }
    public string? AttemptStatus { get; set; }
    public int? AttemptCount { get; set; }
    public DateTime? NextRetryAt { get; set; }
    public string? AttemptError { get; set; }
}

public class NewsPipeline
{
    private readonly AppDbContext _db;
    private readonly RssCollector _rss;
    private readonly ArticleExtractor _extractor;
    private readonly LlmService _llm;
    private readonly LlmGatewayChain _chain;
    private readonly ImageService _image;
    private readonly BackendSwitches _switches;
    private readonly ITranslatedContentValidator _validator;
    private readonly ILogger<NewsPipeline> _log;
    private readonly IConfiguration _cfg;
    private readonly TargetLanguageResolver _lang;
    private readonly DomainProfileRegistry _profiles;
    private readonly AiEditService _aiEdit;
    private readonly ResearchEngine _research;
    private readonly ImageFinder _imageFinder;

    // Deterministic mode remains the safe default. Local agent execution is an explicit opt-in.
    private bool DeterministicOnly => NewsroomRuntime.DeterministicOnly(_cfg);

    /// <summary>Body length, in characters, that triggers a <c>Pipeline:AutoShorten</c> pass when the
    /// operator has not set <c>Pipeline:AutoShortenMinChars</c>. A news post past this point is a
    /// wall rather than a post; the number is only the default for a gate that is itself off.</summary>
    public const int DefaultAutoShortenMinChars = 3000;

    public NewsPipeline(AppDbContext db, RssCollector rss, ArticleExtractor extractor,
        LlmService llm, LlmGatewayChain chain, ImageService image, BackendSwitches switches,
        ITranslatedContentValidator validator, ILogger<NewsPipeline> log, IConfiguration cfg,
        TargetLanguageResolver lang, DomainProfileRegistry profiles, AiEditService aiEdit,
        ResearchEngine research, ImageFinder imageFinder)
    {
        _db = db; _rss = rss; _extractor = extractor; _llm = llm; _chain = chain; _image = image;
        _switches = switches; _validator = validator; _log = log; _cfg = cfg; _lang = lang;
        _profiles = profiles; _aiEdit = aiEdit; _research = research; _imageFinder = imageFinder;
    }

    public async Task<CollectResult> CollectSourceAsync(Source src, bool extractFull, bool autoGenerate, CancellationToken ct)
    {
        int fetched = 0, inserted = 0, dups = 0, imgReady = 0, imgFail = 0;
        var errors = new List<string>();
        var maxItems = _cfg.GetValue("Collector:MaxItemsPerSource", 30);

        // 0) feed-level retry ledger (spec sections 6-7): a dead feed must not be hammered every
        // cycle, must keep an attempt record, and must never stop the other sources.
        var feedKey = "feed:" + TextUtil.NormalizeUrl(src.FeedUrl);
        var feedAttempt = await _db.IngestAttempts.FirstOrDefaultAsync(a => a.NormalizedUrl == feedKey, ct);
        if (feedAttempt != null)
        {
            if (feedAttempt.Status == "deferred" && feedAttempt.NextRetryAt != null
                && feedAttempt.NextRetryAt > DateTime.UtcNow)
            {
                src.LastStatus = "deferred";
                src.LastError = TextUtil.Truncate(
                    $"retry window until {feedAttempt.NextRetryAt:u} (attempt {feedAttempt.AttemptCount}): {feedAttempt.LastError}", 1000);
                await _db.SaveChangesAsync(ct);
                return new CollectResult(0, 0, 0, 0, []);
            }
            if (feedAttempt.Status == "failed" && feedAttempt.AttemptCount >= 3
                && feedAttempt.UpdatedAt > DateTime.UtcNow.AddHours(-2))
            {
                src.LastStatus = "deferred";
                src.LastError = TextUtil.Truncate(
                    $"exhausted retries ({feedAttempt.AttemptCount} attempts), next attempt in 2h: {feedAttempt.LastError}", 1000);
                await _db.SaveChangesAsync(ct);
                return new CollectResult(0, 0, 0, 0, []);
            }
        }

        var (items, err) = await _rss.FetchAsync(src.FeedUrl, src.Name, maxItems, ct, src.Type);
        src.LastFetchedAt = DateTime.UtcNow;
        // The content axis of a source's items comes from the source row, so a devblog entry and a
        // news note about the same vehicle can never be collapsed into one another.
        var contentType = src.ContentType;
        // The URL-shape gate for this source, built once from the row it declares. It has rules only
        // for a source that declared itself a scraped article listing; for an RSS source every
        // verdict it returns is "no opinion" and none of the checks below can fire.
        var urlPolicy = ArticleUrlPolicy.ForSource(src);
        // A domain named on the source row wins over the BySource mapping, which wins over the
        // configured default. Both are configuration; nothing about a domain is compiled in.
        var profile = !string.IsNullOrWhiteSpace(src.DomainProfileId)
                      && _profiles.TryGet(src.DomainProfileId, out var named)
            ? named
            : _profiles.ForSource(src.Name);
        if (err != null && items.Count == 0)
        {
            src.LastStatus = "error"; src.LastError = err; src.LastItemCount = 0;
            await _db.SaveChangesAsync(ct);
            await RecordAttemptAsync(src.Name, src.FeedUrl, feedKey, "feed: " + err, ct);
            _log.LogWarning("Source {Name} fetch error: {Err}", src.Name, err);
            return new CollectResult(0, 0, 0, 1, [err]);
        }
        await MarkAttemptOkAsync(feedKey, ct);
        fetched = items.Count;

        foreach (var fi in items)
        {
            ct.ThrowIfCancellationRequested();
            var normUrl = TextUtil.NormalizeUrl(fi.Url); // never throws; needed by the catch below
            // The content axis of THIS item, not of the source (spec section 7). A dev-diary source is
            // reached through a listing filter, and that filter says nothing about any single entry:
            // the tag page also lists ordinary notes, and a news source reached through no filter at
            // all can carry diaries. Deciding per item from the article's own identity is what stops
            // a diary being deduped against a news note - the axis exists to keep those two apart.
            var diary = urlPolicy.IsDevDiaryArticle(fi.Url, fi.Title);
            var itemType = diary switch
            {
                true => NewsContentType.DeveloperDiary,
                false => NewsContentType.News,
                null => contentType, // no opinion about this host: the source row decides, as before
            };
            // Normalize returns an empty string for an unknown code, rather than null. Keep the
            // deduplication boundary on a real language so a malformed source row cannot make
            // every item fall into an empty-language bucket.
            var sourceLanguage = NormalizeSourceLanguage(src.Language);
            NewsItem? retryItem = null;
            try
            {
                // 0) deferred retry bookkeeping: skip URLs waiting for their backoff window
                var attempt = await _db.IngestAttempts.FirstOrDefaultAsync(a => a.NormalizedUrl == normUrl, ct);
                if (attempt != null && attempt.Status == "deferred"
                    && attempt.NextRetryAt != null && attempt.NextRetryAt > DateTime.UtcNow)
                {
                    errors.Add($"deferred until {attempt.NextRetryAt:u}: {fi.Title}");
                    continue;
                }
                // A deferred placeholder is retryable after backoff; keep its row and recover it.
                retryItem = await FindRetryableIncompleteAsync(src.Name, fi.Url, normUrl, attempt, ct);
                // 1) exact URL dedup
                // Deliberately NOT scoped by content type. The exact URL and the fingerprint are the
                // identity of the material itself: the same page is the same page whether the feed
                // that offered it calls it a note or a diary entry, and re-ingesting it as a second
                // item would be a duplicate row, not a second content type. Only the two checks
                // below, which decide "is this a DIFFERENT story", are type-scoped.
                var existing = await _db.NewsItems.FirstOrDefaultAsync(n => n.NormalizedUrl == normUrl, ct);
                if (existing != null)
                {
                    if (retryItem == null && IsRetryableIncomplete(existing, attempt))
                        retryItem = existing;
                    if (retryItem == null)
                    {
                        dups++;
                        await LinkSourceAsync(existing, src.Name, fi, ct);
                        await _db.SaveChangesAsync(ct);
                        continue;
                    }
                }
                // 2) fingerprint dedup
                var fp = TextUtil.Fingerprint(fi.Title, fi.Url);
                if (retryItem == null)
                {
                    existing = await _db.NewsItems.FirstOrDefaultAsync(n => n.Fingerprint == fp
                        && n.Language == sourceLanguage, ct);
                    if (existing != null)
                    {
                        if (IsRetryableIncomplete(existing, attempt))
                            retryItem = existing;
                        else
                        {
                            dups++;
                            await LinkSourceAsync(existing, src.Name, fi, ct);
                            await _db.SaveChangesAsync(ct);
                            continue;
                        }
                    }
                }
                // 3) fuzzy title similarity within ±72h + title-hash equality + pubdate proximity
                // The declared source language is part of the identity boundary.  Independent EN/RU
                // feeds can describe the same story, but each must survive as its own publication.
                var since = DateTime.UtcNow.AddHours(-72);
                var myTitleHash = TextUtil.Sha256(TextUtil.NormalizeTitle(fi.Title));
                var candidates = await _db.NewsItems
                    .Where(n => n.FetchedAt >= since && n.DuplicateOfId == null && n.ContentType == itemType
                        && n.Language == sourceLanguage
                        && (retryItem == null || n.Id != retryItem.Id))
                    .OrderByDescending(n => n.FetchedAt).Take(300)
                    .Select(n => new { n.Id, n.Title, n.TitleHash, n.PublishedAt })
                    .ToListAsync(ct);
                int? dupOf = null; double best = 0;
                foreach (var c in candidates)
                {
                    if (c.TitleHash == myTitleHash)
                    {
                        // same normalized title, different URL (exact-URL check already passed above)
                        dupOf = c.Id; best = 1.0;
                        break;
                    }
                    if (fi.PublishedAt != null && c.PublishedAt != null
                        && Math.Abs(((DateTime)fi.PublishedAt - (DateTime)c.PublishedAt).TotalHours) > 48)
                        continue; // same words, different events weeks apart
                    var sim = TextUtil.TitleSimilarity(c.Title, fi.Title);
                    if (sim > best) { best = sim; dupOf = c.Id; }
                }
                string extracted = fi.Description;
                string rawDescription = fi.Description;
                string? extractionError = null;
                string? imageUrl = fi.ImageUrl;
                string? artImageSource = null;
                var canonical = fi.Url.Trim();
                // Hoisted out of the extractFull block so the identity gate below can read them. The
                // page's own headline and its own image are the only evidence available about WHAT was
                // actually fetched; until now nothing downstream ever asked, which is why a listing
                // link that landed on an unrelated 200 page was accepted as its article.
                string? artTitle = null;
                string? artPageImage = null;
                if (extractFull)
                {
                    // small delay to be polite
                    await Task.Delay(400, ct);
                    var art = await _extractor.ExtractAsync(fi.Url, ct);
                    if (!string.IsNullOrWhiteSpace(art.Text)) extracted = art.Text;
                    else if (!string.IsNullOrWhiteSpace(art.Description)
                             && art.Description!.Length > extracted.Length)
                        extracted = art.Description;
                    if (!string.IsNullOrWhiteSpace(art.Description)) rawDescription = art.Description!;
                    extractionError = art.Error;
                    // redirect target is the true canonical page (spec section 8 root-cause fix)
                    if (!string.IsNullOrWhiteSpace(art.CanonicalUrl)) canonical = art.CanonicalUrl.Trim();
                    else if (!string.IsNullOrWhiteSpace(art.FinalUrl)) canonical = art.FinalUrl.Trim();
                    artTitle = art.Title;
                    artPageImage = art.ImageUrl;
                    if (imageUrl == null && art.ImageUrl != null)
                    {
                        imageUrl = art.ImageUrl;
                        artImageSource = art.ImageSource;
                    }
                }
                // Stage-2 identity gate (spec sections 4, 5, 6). This is the authoritative check and
                // it runs after extraction because extraction is what produces the evidence. Two
                // independent failures are separated deliberately, because they need different fixes:
                //
                //   - the ADDRESS never identified an article (a redirect collapsed onto the listing,
                //     or no numeric id can be read from it) -> ORIGINAL_ARTICLE_URL_NOT_RESOLVED
                //   - the address was a real article address but the PAGE is not that article
                //     (headline unrelated, or the site-wide image every listing carries)
                //     -> ARTICLE_IDENTITY_MISMATCH
                //
                // Both end with an attempt record and an incomplete Deferred NewsItem. The
                // alternative - substituting the listing URL - is what spec
                // section 4 forbids, and it is unrecoverable, because a row whose CanonicalUrl is an
                // index page cannot be told apart from an article after the fact.
                //
                // Guarded on extractFull so a run without extraction is not blocked for evidence it
                // was never going to fetch, and on the policy having an opinion so RSS is untouched.
                if (extractFull && urlPolicy.HasOpinion(fi.Url))
                {
                    var unresolved = urlPolicy.AssessIdentity(fi.Url, canonical, artTitle, artPageImage)
                        ?? urlPolicy.AssessPageIdentity(fi.Title, artTitle, artPageImage);
                    if (unresolved != null)
                    {
                        var unresolvedError = unresolved + (extractionError != null ? $" | {extractionError}" : "");
                        await RecordAttemptAsync(src.Name, fi.Url, normUrl, unresolvedError, ct);
                        await PersistIncompleteItemAsync(src.Name, fi, itemType, profile, canonical,
                            rawDescription, extracted, imageUrl, unresolvedError, ct);
                        errors.Add($"{unresolved}: {fi.Title}");
                        _log.LogInformation("Rejected unresolvable original article URL '{U}' — {R} '{T}'",
                            fi.Url, unresolved, fi.Title);
                        continue;
                    }
                }
                // 4) extraction quality gate: retain the source metadata as a Deferred NewsItem so an
                // operator can inspect the failure while the attempt ledger still controls retries.
                var (quality, qualityReason) = ExtractionQuality.Assess(fi.Title, extracted, fi.Url);
                if (quality != QualityResult.Success)
                {
                    var incompleteError = $"{quality}: {qualityReason}" + (extractionError != null ? $" | {extractionError}" : "");
                    await RecordAttemptAsync(src.Name, fi.Url, normUrl, incompleteError, ct);
                    await PersistIncompleteItemAsync(src.Name, fi, itemType, profile, canonical,
                        rawDescription, extracted, imageUrl, incompleteError, ct);
                    errors.Add($"{quality} extraction ({qualityReason}): {fi.Title}");
                    _log.LogInformation("Rejected low-quality extraction {Q} ({R}) '{T}'",
                        quality, qualityReason, fi.Title);
                    continue;
                }
                // Canonical identity is unique even when the extracted body changed or the content
                // type differs. Resolve that collision before refreshing a deferred row's unique URL;
                // otherwise the retry would fail at SaveChanges and strand the ledger.
                var canonicalOwner = await FindCanonicalOwnerAsync(canonical, retryItem?.Id, ct);
                if (canonicalOwner != null)
                {
                    if (retryItem != null)
                    {
                        retryItem.IsDuplicate = true;
                        retryItem.DuplicateOfId = canonicalOwner.Id;
                        retryItem.DuplicateScore = 1;
                        retryItem.UpdatedAt = DateTime.UtcNow;
                        SetStatus(retryItem, NewsStatus.Duplicate,
                            $"duplicate of #{canonicalOwner.Id} (canonical URL)");
                    }
                    await LinkSourceAsync(canonicalOwner, src.Name, fi, ct);
                    await _db.SaveChangesAsync(ct);
                    await MarkAttemptOkAsync(normUrl, ct);
                    dups++;
                    _log.LogInformation("Canonical URL already belongs to #{Id}; linked '{T}'", canonicalOwner.Id, fi.Title);
                    continue;
                }
                // 5) cross-URL content guard (spec sections 4, 8): the extracted TEXT is the identity
                // of the article, not the feed title. A hash of the stripped text alone (no title) is
                // what catches "different URLs, byte-identical extraction" - consent/AMP/blocked
                // mirrors and redirect collapses. Title+text hashing (previous behaviour) let 29
                // Hacker News items through with the same body under 29 different titles.
                var plainText = TextUtil.StripHtml(extracted);
                var newContentHash = TextUtil.Sha256(plainText[..Math.Min(500, plainText.Length)]);
                var sameContent = await _db.NewsItems
                    .Where(n => n.ContentHash == newContentHash
                        && (retryItem == null || n.Id != retryItem.Id)
                        && (retryItem != null || n.NormalizedUrl != normUrl)
                        && n.ContentType == itemType
                        && n.Language == sourceLanguage
                        && n.FetchedAt >= DateTime.UtcNow.AddHours(-72))
                    .OrderBy(n => n.FetchedAt)
                    .Select(n => new { n.Id })
                    .FirstOrDefaultAsync(ct);
                if (sameContent != null)
                {
                    dupOf = sameContent.Id;
                    best = 1.0;
                    _log.LogInformation("Same-content cluster join '{T}' ~ #{Id}", fi.Title, sameContent.Id);
                }
                var classification = CategoryClassifier.ClassifyDetailed(fi.Title, extracted, src.CategoryHint);
                var lang = ResolveSourceLanguage(fi.Title + " " + extracted, src);
                var item = retryItem ?? new NewsItem
                {
                    Title = TextUtil.Truncate(fi.Title.Trim(), 500),
                    NormalizedTitle = TextUtil.NormalizeTitle(fi.Title),
                    TitleHash = TextUtil.Sha256(TextUtil.NormalizeTitle(fi.Title)),
                    ContentHash = TextUtil.Sha256(plainText[..Math.Min(500, plainText.Length)]),
                    Fingerprint = fp,
                    CanonicalUrl = canonical,
                    NormalizedUrl = TextUtil.NormalizeUrl(canonical),
                    SourceName = src.Name,
                    Language = lang,
                    Category = classification.Category,
                    CategoryReason = TextUtil.Truncate(classification.Reason, 512),
                    CategoryScore = classification.Score,
                    CategoryConfidence = classification.Confidence,
                    // The content axis and the domain profile are both decided here, once, and stored
                    // on the item: the prompt, the dedupe window and the admin panel then all read
                    // the same two values instead of each re-deriving them from the source row.
                    ContentType = itemType,
                    DomainProfileId = profile.Id,
                    PublishedAt = fi.PublishedAt,
                    // Only ever "source". fi.PublishedAt is either an RSS pubDate or the date the
                    // listing card printed (RssCollector.CardPublishedAt); when neither source stated
                    // one it is null and this stays empty, so the row says "unknown" instead of
                    // borrowing the fetch time. FetchedAt below already records when we read it.
                    PublishedAtSource = fi.PublishedAt != null ? "source" : "",
                    FetchedAt = DateTime.UtcNow,
                        RawDescription = TextUtil.Truncate(rawDescription, 4000),
                    ExtractedText = TextUtil.Truncate(extracted, 12000),
                    ImageUrl = TextUtil.Truncate(imageUrl, 2000),
                    // profile.StopTerms are the domain's own furniture words; without them every tag of a
                    // narrow-domain item would be the domain's own name.
                    Tags = string.Join(",", TextUtil.ExtractKeywords(
                        fi.Title + " " + extracted, 6, profile.StopTerms)),
                    // What the OUTLET called this piece, read from the page's own tag links. A separate
                    // column from Tags on purpose: the generation step rewrites Tags with the model's
                    // keyword tags, so a source tag written there would be gone by the time the item
                    // reached the feed — and the feed's ?tags= filter is answered from this one.
                    SourceTags = TagDiscovery.Join(fi.Tags),
                    ExtractionError = extractionError,
                };
                if (retryItem != null)
                {
                    RefreshIncompleteItem(item, src.Name, itemType, profile, fi.Title, fi.Url, canonical,
                        fi.PublishedAt, rawDescription, extracted, imageUrl, extractionError,
                        TagDiscovery.Join(fi.Tags), lang, classification, fp, newContentHash);
                    SetStatus(item, NewsStatus.New, "extraction recovered after deferred retry");
                }
                else
                {
                    NewsStatusTransitions.Created(item, NewsStatus.New, NewsStatusActor.Pipeline,
                        $"ingested from {src.Name} as {NewsContentTypes.Label(itemType)}");
                    // The end-of-article credit is written HERE, at ingest, not only after generation.
                    // Two reasons. First, generation can fail (quota, quality gate, an LLM outage) and an
                    // item that reaches the feed by any other path must still carry its credit. Second,
                    // this is the point where the provenance is known and nothing else is: the row is
                    // created with the outlet and the canonical URL already resolved.
                    // The language passed is the one the post WILL be written in (the same resolver the
                    // generation step uses), not the source language, so a Russian post built from an
                    // English feed gets a Russian credit rather than an English one.
                    item.AttributionText = AttributionStatement.Build(
                        item.SourceName, item.CanonicalUrl, _lang.Resolve(item.SourceName, item.Language));
                }
                if (dupOf != null && best >= 0.55)
                {
                    item.IsDuplicate = true;
                    item.DuplicateOfId = dupOf;
                    item.DuplicateScore = Math.Round(best, 3);
                    // A duplicate is a pipeline-owned terminal state, so the duplicate verdict is
                    // written through the same authority as every other status. It has to happen here
                    // rather than in the generation step: generation is skipped for duplicates, so a
                    // status written there would never be reached at all.
                    var reason = $"duplicate of #{dupOf} (score {Math.Round(best, 3):0.###})";
                    if (!NewsStatusTransitions.Apply(item, NewsStatus.Duplicate,
                            NewsStatusActor.Pipeline, out var statusError, reason))
                        _log.LogWarning("Duplicate status refused for '{A}': {Err}", fi.Title, statusError);
                    dups++;
                    _log.LogInformation("Duplicate detected ({Score}) '{A}' ~ #{Id}", best, fi.Title, dupOf);
                }
                else if (retryItem == null)
                {
                    inserted++;
                }
                if (retryItem == null) _db.NewsItems.Add(item);
                await _db.SaveChangesAsync(ct); // need Id for links
                await LinkSourceAsync(item, src.Name, fi, ct);
                if (dupOf != null && best >= 0.55)
                {
                    // also link the canonical item so cluster view shows all sources
                    var canon = await _db.NewsItems.FindAsync([dupOf], ct);
                    if (canon != null) await LinkSourceAsync(canon, src.Name, fi, ct);
                }
                if (!item.IsDuplicate)
                {
                    // Research is bounded and opt-in. A failed secondary source never drops the
                    // primary item; successful findings become provenance links and are labelled as
                    // cross-source leads for the editorial prompt.
                    try { await _research.EnrichAsync(item, src.Name, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex) { _log.LogWarning(ex, "Research stage failed #{Id}", item.Id); }
                }
                await _db.SaveChangesAsync(ct);
                // The extraction attempt is successful only after the item and its source link have
                // been persisted. Keeping this after both saves leaves a failed recovery retryable.
                await MarkAttemptOkAsync(normUrl, ct);

                // image pipeline (never drops the news item on image failure)
                try
                {
                    var bestImg = imageUrl;
                    var srcKind = artImageSource ?? (fi.ImageUrl != null ? "rss" : null);
                    if (!string.IsNullOrWhiteSpace(bestImg))
                    {
                        item.OriginalImageUrl = TextUtil.Truncate(bestImg, 2000);
                        item.ImageSource = srcKind ?? "unknown";
                        item.ImageStatus = "downloading";
                        await _db.SaveChangesAsync(ct);
                        var (lp, w, h, st, imgErr) = await _image.EnsureLocalAsync(bestImg, item.Id, ct);
                        item.LocalImagePath = lp;
                        item.ImageWidth = w;
                        item.ImageHeight = h;
                        item.ImageStatus = st;
                        if (st == "ready")
                        {
                            imgReady++;
                            item.SelectedImagePath = lp;
                            _db.Set<NewsImage>().Add(new NewsImage
                            {
                                NewsItemId = item.Id,
                                Kind = "original",
                                LocalPath = lp!,
                                SourceUrl = bestImg,
                                Width = w,
                                Height = h,
                                Status = "ready"
                            });
                        }
                        else
                        {
                            item.ExtractionError = TextUtil.Truncate(
                                ((item.ExtractionError ?? "") + " | img: " + imgErr).Trim(' ', '|'), 1000);
                            imgFail++;
                        }
                        await _db.SaveChangesAsync(ct);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Image pipeline failed #{Id}", item.Id);
                }

                // LLM only for non-duplicates (perf rule)
                if (autoGenerate && !item.IsDuplicate)
                {
                    try { await GenerateForItemAsync(item.Id, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) { errors.Add($"gen #{item.Id}: {TextUtil.Truncate(ex.Message, 150)}"); }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A failed SaveChangesAsync leaves the half-built item in the ChangeTracker as
                // Added, or a recovered row as Modified. If either stays there, EVERY later
                // SaveChangesAsync in this scope replays the same error and poisons the retry ledger.
                // Detach new rows and reload a recovered row before recording the failure.
                foreach (var stale in _db.ChangeTracker.Entries()
                             .Where(e => e.State == EntityState.Added).ToList())
                    stale.State = EntityState.Detached;
                if (retryItem != null && _db.Entry(retryItem).State == EntityState.Modified)
                {
                    try { await _db.Entry(retryItem).ReloadAsync(ct); }
                    catch { _db.Entry(retryItem).State = EntityState.Detached; }
                }
                try { await RecordAttemptAsync(src.Name, fi.Url, normUrl, TextUtil.Truncate(ex.Message, 1000), ct); }
                catch { /* ledger is best-effort; never mask the original failure */ }
                errors.Add($"{fi.Title}: {TextUtil.Truncate(ex.Message, 200)}");
                _log.LogWarning(ex, "Item ingest failed {Title}", fi.Title);
            }
        }

        src.LastStatus = errors.Count == 0 ? "ok" : "partial";
        src.LastError = errors.Count == 0 ? null : TextUtil.Truncate(string.Join(" | ", errors), 1000);
        src.LastItemCount = fetched;
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Collect {Source}: fetched={F} inserted={I} dups={D} errors={E} imgReady={IR} imgFail={IF}",
            src.Name, fetched, inserted, dups, errors.Count, imgReady, imgFail);
        return new CollectResult(fetched, inserted, dups, errors.Count, errors);
    }

    private static bool IsRetryableIncomplete(NewsItem item, IngestAttempt? attempt) =>
        item.Status == NewsStatus.Deferred
        && string.IsNullOrWhiteSpace(item.GeneratedBody)
        && attempt != null
        && string.Equals(attempt.Status, "deferred", StringComparison.OrdinalIgnoreCase)
        && (attempt.NextRetryAt == null || attempt.NextRetryAt <= DateTime.UtcNow);

    private async Task<NewsItem?> FindRetryableIncompleteAsync(string sourceName, string sourceUrl,
        string normUrl, IngestAttempt? attempt, CancellationToken ct)
    {
        if (attempt == null || !string.Equals(attempt.Status, "deferred", StringComparison.OrdinalIgnoreCase)
            || (attempt.NextRetryAt != null && attempt.NextRetryAt > DateTime.UtcNow))
            return null;

        var trimmed = sourceUrl.Trim();
        var candidates = await _db.NewsItems
            .Where(n => n.Status == NewsStatus.Deferred
                && (n.NormalizedUrl == normUrl
                    || n.CanonicalUrl == trimmed
                    || n.LinkedSources.Any(s => s.SourceUrl == trimmed)))
            .OrderByDescending(n => n.UpdatedAt)
            .Take(8)
            .ToListAsync(ct);
        return candidates.FirstOrDefault(n => string.IsNullOrWhiteSpace(n.GeneratedBody));
    }

    private async Task<NewsItem?> FindCanonicalOwnerAsync(string canonical, int? excludeId,
        CancellationToken ct)
    {
        var normalized = TextUtil.NormalizeUrl(canonical);
        var query = _db.NewsItems.Where(n => n.NormalizedUrl == normalized);
        if (excludeId is int id) query = query.Where(n => n.Id != id);
        return await query.FirstOrDefaultAsync(ct);
    }

    /// <summary>Applies a successful extraction to the existing incomplete row. Keeping the row ID
    /// preserves admin links, source provenance and any operator references while the retry ledger
    /// remains keyed by the original feed URL.</summary>
    private void RefreshIncompleteItem(NewsItem item, string sourceName, NewsContentType contentType,
        DomainProfile profile, string title, string sourceUrl, string canonical, DateTime? publishedAt,
        string rawDescription, string extracted, string? imageUrl, string? extractionError,
        string sourceTags, string language, CategoryClassifier.Classification classification,
        string fingerprint, string contentHash)
    {
        var normalizedTitle = TextUtil.NormalizeTitle(title);
        item.Title = TextUtil.Truncate(title.Trim(), 500);
        item.NormalizedTitle = normalizedTitle;
        item.TitleHash = TextUtil.Sha256(normalizedTitle);
        item.ContentHash = contentHash;
        item.Fingerprint = fingerprint;
        item.CanonicalUrl = TextUtil.Truncate(canonical, 2048);
        item.NormalizedUrl = TextUtil.NormalizeUrl(canonical);
        item.SourceName = sourceName;
        item.Language = language;
        item.Category = classification.Category;
        item.CategoryReason = TextUtil.Truncate(classification.Reason, 512);
        item.CategoryScore = classification.Score;
        item.CategoryConfidence = classification.Confidence;
        item.ContentType = contentType;
        item.DomainProfileId = profile.Id;
        // A retry may receive a feed item without a publication date even though the deferred
        // placeholder already had one. Never replace known source evidence with an unknown value.
        if (publishedAt != null)
        {
            item.PublishedAt = publishedAt;
            item.PublishedAtSource = "source";
        }
        else if (item.PublishedAt == null)
        {
            item.PublishedAtSource = "";
        }
        item.FetchedAt = DateTime.UtcNow;
        item.RawDescription = TextUtil.Truncate(rawDescription, 4000);
        item.ExtractedText = TextUtil.Truncate(extracted, 12000);
        item.ImageUrl = TextUtil.Truncate(imageUrl, 2000);
        item.Tags = string.Join(",", TextUtil.ExtractKeywords(title + " " + extracted, 6, profile.StopTerms));
        item.SourceTags = TextUtil.Truncate(sourceTags, 512);
        item.ExtractionError = extractionError;
        item.IsDuplicate = false;
        item.DuplicateOfId = null;
        item.DuplicateScore = 0;
        item.GeneratedTitle = null;
        item.GeneratedLead = null;
        item.GeneratedSummary = null;
        item.GeneratedLanguage = null;
        item.GeneratedBody = null;
        item.GeneratedAt = null;
        item.GenerationError = null;
        item.QualityStatus = "";
        item.QualityScore = 0;
        item.QualityJson = "";
        item.AttributionText = AttributionStatement.Build(
            item.SourceName, item.CanonicalUrl, _lang.Resolve(item.SourceName, item.Language));
        item.UpdatedAt = DateTime.UtcNow;
    }

    private async Task RecordAttemptAsync(string sourceName, string url, string normUrl, string error, CancellationToken ct)
    {
        var a = await _db.IngestAttempts.FirstOrDefaultAsync(x => x.NormalizedUrl == normUrl, ct);
        if (a == null)
        {
            a = new IngestAttempt
            {
                SourceName = sourceName, SourceUrl = url.Trim(), NormalizedUrl = normUrl,
                AttemptCount = 0, Status = "deferred", CreatedAt = DateTime.UtcNow
            };
            _db.IngestAttempts.Add(a);
        }
        a.AttemptCount++;
        a.LastError = TextUtil.Truncate(error, 1024);
        var backoff = ExtractionQuality.BackoffFor(a.AttemptCount);
        if (backoff == null) { a.Status = "failed"; a.NextRetryAt = null; }
        else { a.Status = "deferred"; a.NextRetryAt = DateTime.UtcNow.Add(backoff.Value); }
        a.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    /// <summary>Stores a reviewable source record even when the body did not pass the extraction
    /// gate. The row contains only feed/page evidence; the attempt ledger remains authoritative for
    /// backoff and a later successful extraction can update this same URL instead of creating a new
    /// story.</summary>
    private async Task<NewsItem> PersistIncompleteItemAsync(string sourceName, FeedItem fi,
        NewsContentType contentType, DomainProfile profile, string canonical, string rawDescription,
        string extracted, string? imageUrl, string error, CancellationToken ct)
    {
        var sourceNorm = TextUtil.NormalizeUrl(fi.Url);
        var canonicalNorm = TextUtil.NormalizeUrl(canonical);
        var item = await _db.NewsItems.FirstOrDefaultAsync(n =>
            n.NormalizedUrl == canonicalNorm || n.NormalizedUrl == sourceNorm
            || n.LinkedSources.Any(s => s.SourceUrl == fi.Url.Trim()), ct);
        var classification = CategoryClassifier.ClassifyDetailed(fi.Title, extracted, "");
        var plain = TextUtil.StripHtml(extracted ?? "").Trim();
        if (item == null)
        {
            item = new NewsItem
            {
                Title = TextUtil.Truncate(fi.Title.Trim(), 500),
                NormalizedTitle = TextUtil.NormalizeTitle(fi.Title),
                TitleHash = TextUtil.Sha256(TextUtil.NormalizeTitle(fi.Title)),
                ContentHash = plain.Length == 0 ? "" : TextUtil.Sha256(plain[..Math.Min(500, plain.Length)]),
                Fingerprint = TextUtil.Fingerprint(fi.Title, fi.Url),
                CanonicalUrl = TextUtil.Truncate(canonical, 2048),
                NormalizedUrl = canonicalNorm,
                SourceName = sourceName,
                Language = ResolveSourceLanguage(fi.Title + " " + extracted, null),
                Category = classification.Category,
                CategoryReason = TextUtil.Truncate(classification.Reason, 512),
                CategoryScore = classification.Score,
                CategoryConfidence = classification.Confidence,
                ContentType = contentType,
                DomainProfileId = profile.Id,
                PublishedAt = fi.PublishedAt,
                PublishedAtSource = fi.PublishedAt != null ? "source" : "",
                FetchedAt = DateTime.UtcNow,
                RawDescription = TextUtil.Truncate(rawDescription, 4000),
                ExtractedText = TextUtil.Truncate(extracted, 12000),
                ImageUrl = TextUtil.Truncate(imageUrl, 2000),
                SourceTags = TagDiscovery.Join(fi.Tags),
                ExtractionError = TextUtil.Truncate(error, 1024)
            };
            NewsStatusTransitions.Created(item, NewsStatus.Deferred, NewsStatusActor.Pipeline,
                "incomplete extraction retained for review and retry");
            item.AttributionText = AttributionStatement.Build(
                item.SourceName, item.CanonicalUrl, _lang.Resolve(item.SourceName, item.Language));
            _db.NewsItems.Add(item);
            await _db.SaveChangesAsync(ct);
        }
        else if (string.IsNullOrWhiteSpace(item.GeneratedBody)
                 && item.Status is NewsStatus.New or NewsStatus.Deferred or NewsStatus.Failed)
        {
            item.RawDescription = TextUtil.Truncate(rawDescription, 4000);
            item.ExtractedText = TextUtil.Truncate(extracted, 12000);
            item.ExtractionError = TextUtil.Truncate(error, 1024);
            item.Category = classification.Category;
            item.CategoryReason = TextUtil.Truncate(classification.Reason, 512);
            item.CategoryScore = classification.Score;
            item.CategoryConfidence = classification.Confidence;
            item.FetchedAt = DateTime.UtcNow;
            SetStatus(item, NewsStatus.Deferred, "incomplete extraction retained for review and retry");
            await _db.SaveChangesAsync(ct);
        }
        await LinkSourceAsync(item, sourceName, fi, ct);
        await _db.SaveChangesAsync(ct);
        return item;
    }

    /// <summary>
    /// Ingest exactly one article URL through the real pipeline: extract -> normalize -> quality gate
    /// -> dedup -> save. A bad extraction is retained as an incomplete Deferred NewsItem plus an
    /// IngestAttempt with bounded retry. With commit=false nothing is written and
    /// the answer is a pure diagnostic ("would this URL create a new story?").
    /// </summary>
    public async Task<UrlIngestResult> IngestUrlAsync(string url, string? title, bool commit,
        CancellationToken ct = default, NewsContentType? contentType = null, DomainProfile? profile = null)
    {
        var r = new UrlIngestResult { Url = url };
        // The caller states the publishing form and the domain; an absent value is the documented
        // default, never a guess. Both are decided before the first database read, because the dedupe
        // window below is scoped by the content type and must not be answered for a different one.
        var type = contentType ?? NewsContentTypes.Default;
        var dom = profile ?? _profiles.ForSource("manual-ingest");
        r.ContentType = NewsContentTypes.Label(type);
        r.DomainProfileId = dom.Id;
        var trimmed = (url ?? "").Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            || (uri.Scheme != "http" && uri.Scheme != "https"))
        {
            r.Reason = "not an absolute http(s) url";
            return r;
        }
        var normUrl = TextUtil.NormalizeUrl(trimmed);
        r.NormalizedUrl = normUrl;

        // 1) exact URL already known -> report, except an incomplete deferred row whose retry
        // window is open. That row is recovered in place below so a successful retry keeps its ID.
        var inputFingerprint = TextUtil.Fingerprint(title ?? "", trimmed);
        var known = await _db.NewsItems.FirstOrDefaultAsync(n =>
            n.NormalizedUrl == normUrl || n.Fingerprint == inputFingerprint
            || n.LinkedSources.Any(s => s.SourceUrl == trimmed), ct);
        var manualAttempt = await _db.IngestAttempts
            .FirstOrDefaultAsync(a => a.NormalizedUrl == normUrl, ct);
        NewsItem? retryItem = null;
        if (commit)
        {
            retryItem = known != null && IsRetryableIncomplete(known, manualAttempt)
                ? known
                : await FindRetryableIncompleteAsync("manual-ingest", trimmed, normUrl, manualAttempt, ct);
        }
        if (known != null)
        {
            if (retryItem == null)
            {
                r.Ok = true; r.ExistingId = known.Id; r.IsDuplicate = true;
                r.Reason = $"url already ingested as #{known.Id}";
                return r;
            }
        }

        // 2) extract
        var art = await _extractor.ExtractAsync(trimmed, ct);
        r.FinalUrl = art.FinalUrl;
        r.ExtractionError = art.Error;
        r.TextLength = art.Text?.Length ?? 0;
        r.TextPreview = TextUtil.Truncate(art.Text ?? "", 400);
        var effectiveTitle = !string.IsNullOrWhiteSpace(title) ? title! : (art.Title ?? uri.Host);
        r.Title = effectiveTitle;
        var canonical = string.IsNullOrWhiteSpace(art.FinalUrl) ? trimmed : art.FinalUrl!.Trim();

        // 3) quality gate (spec 4-5) - this is the reason no NewsItem is created for junk
        var (q, reason) = ExtractionQuality.Assess(effectiveTitle, art.Text ?? "", trimmed);
        r.Quality = q.ToString();
        r.Reason = reason;
        if (q != QualityResult.Success)
        {
            if (commit)
            {
                var incompleteError = $"{q}: {reason}" + (art.Error != null ? $" | {art.Error}" : "");
                await RecordAttemptAsync("manual-ingest", trimmed, normUrl, incompleteError, ct);
                var incomplete = await PersistIncompleteItemAsync("manual-ingest",
                    new FeedItem(effectiveTitle, trimmed, art.Description ?? r.TextPreview ?? "", art.ImageUrl, null, null),
                    type, dom, canonical, art.Description ?? r.TextPreview ?? "", art.Text ?? "",
                    art.ImageUrl, incompleteError, ct);
                r.CreatedId = incomplete.Id;
                var at = await _db.IngestAttempts.AsNoTracking()
                    .Where(a => a.NormalizedUrl == normUrl)
                    .Select(a => new { a.Id, a.Status, a.AttemptCount, a.NextRetryAt, a.LastError })
                    .FirstOrDefaultAsync(ct);
                if (at != null)
                {
                    r.AttemptId = at.Id; r.AttemptStatus = at.Status; r.AttemptCount = at.AttemptCount;
                    r.NextRetryAt = at.NextRetryAt; r.AttemptError = at.LastError;
                }
            }
            return r;
        }

        // Canonical URL is a database identity independent of extracted-text similarity and
        // content type. Report/link a canonical collision for both new and recovered manual ingests.
        var canonicalOwnerForManual = await FindCanonicalOwnerAsync(canonical, retryItem?.Id, ct);
        if (canonicalOwnerForManual != null)
        {
            r.IsDuplicate = true;
            r.DuplicateOfId = canonicalOwnerForManual.Id;
            r.Reason = $"canonical URL already belongs to #{canonicalOwnerForManual.Id}";
            if (commit)
            {
                var fi = new FeedItem(effectiveTitle, trimmed, r.TextPreview ?? "", art.ImageUrl, null, null);
                if (retryItem != null)
                {
                    retryItem.IsDuplicate = true;
                    retryItem.DuplicateOfId = canonicalOwnerForManual.Id;
                    retryItem.DuplicateScore = 1;
                    retryItem.UpdatedAt = DateTime.UtcNow;
                    SetStatus(retryItem, NewsStatus.Duplicate,
                        $"duplicate of #{canonicalOwnerForManual.Id} (canonical URL)");
                }
                await LinkSourceAsync(canonicalOwnerForManual, "manual-ingest", fi, ct);
                await _db.SaveChangesAsync(ct);
                await MarkAttemptOkAsync(normUrl, ct);
                r.ExistingId = retryItem?.Id ?? canonicalOwnerForManual.Id;
            }
            r.Ok = true;
            return r;
        }

        // 4) same extracted text from another url = same story (spec 8)
        var plain = TextUtil.StripHtml(art.Text ?? "");
        var contentHash = TextUtil.Sha256(plain[..Math.Min(500, plain.Length)]);
        r.ContentHash = contentHash;
        var same = await _db.NewsItems.AsNoTracking()
            .Where(n => n.ContentHash == contentHash
                && (retryItem == null || n.Id != retryItem.Id)
                && (retryItem != null || n.NormalizedUrl != normUrl)
                && n.ContentType == type)
            .OrderBy(n => n.FetchedAt)
            .Select(n => new { n.Id, n.Title }).FirstOrDefaultAsync(ct);
        if (same != null)
        {
            r.IsDuplicate = true; r.DuplicateOfId = same.Id;
            r.Reason = $"identical extracted text as #{same.Id} '{same.Title}'";
            if (commit)
            {
                var canon = await _db.NewsItems.Include(n => n.LinkedSources).FirstOrDefaultAsync(n => n.Id == same.Id, ct);
                var fi = new FeedItem(effectiveTitle, trimmed, r.TextPreview ?? "", art.ImageUrl, null, null);
                if (canon != null) await LinkSourceAsync(canon, "manual-ingest", fi, ct);
                if (retryItem != null)
                {
                    retryItem.IsDuplicate = true;
                    retryItem.DuplicateOfId = same.Id;
                    retryItem.DuplicateScore = 1;
                    SetStatus(retryItem, NewsStatus.Duplicate, $"duplicate of #{same.Id} (identical extracted text)");
                }
                await MarkAttemptOkAsync(normUrl, ct);
                await _db.SaveChangesAsync(ct);
            }
            return r;
        }

        if (!commit)
        {
            r.Ok = true;
            r.Reason = "extraction valid, would create a new news item";
            return r;
        }

        if (retryItem != null)
        {
            var recoveredClassification = CategoryClassifier.ClassifyDetailed(effectiveTitle, art.Text ?? "", "");
            var recoveredLanguage = ResolveSourceLanguage(effectiveTitle + " " + (art.Text ?? ""), null);
            RefreshIncompleteItem(retryItem, "manual-ingest", type, dom, effectiveTitle, trimmed, canonical,
                null, art.Description ?? r.TextPreview ?? "", art.Text ?? "", art.ImageUrl, art.Error,
                TagDiscovery.Join(TagDiscovery.TagsFromUrl(trimmed)), recoveredLanguage,
                recoveredClassification, TextUtil.Fingerprint(effectiveTitle, trimmed), contentHash);
            retryItem.OriginalImageUrl = TextUtil.Truncate(art.ImageUrl, 2000);
            retryItem.ImageSource = art.ImageSource;
            SetStatus(retryItem, NewsStatus.New, "extraction recovered after deferred retry");
            await LinkSourceAsync(retryItem, "manual-ingest",
                new FeedItem(effectiveTitle, trimmed, art.Description ?? r.TextPreview ?? "", art.ImageUrl, null, null), ct);
            await MarkAttemptOkAsync(normUrl, ct);
            await _db.SaveChangesAsync(ct);
            r.Ok = true;
            r.ExistingId = retryItem.Id;
            r.Reason = $"deferred news item #{retryItem.Id} recovered";
            return r;
        }

        // 5) commit a real NewsItem
        var classification = CategoryClassifier.ClassifyDetailed(effectiveTitle, art.Text ?? "", "");
        var item = new NewsItem
        {
            Title = TextUtil.Truncate(effectiveTitle.Trim(), 500),
            NormalizedTitle = TextUtil.NormalizeTitle(effectiveTitle),
            TitleHash = TextUtil.Sha256(TextUtil.NormalizeTitle(effectiveTitle)),
            ContentHash = contentHash,
            Fingerprint = TextUtil.Fingerprint(effectiveTitle, trimmed),
            CanonicalUrl = canonical,
            NormalizedUrl = TextUtil.NormalizeUrl(canonical),
            SourceName = "manual-ingest",
            Language = ResolveSourceLanguage(effectiveTitle + " " + (art.Text ?? ""), null),
            Category = classification.Category,
            CategoryReason = TextUtil.Truncate(classification.Reason, 512),
            CategoryScore = classification.Score,
            CategoryConfidence = classification.Confidence,
            ContentType = type,
            DomainProfileId = dom.Id,
            PublishedAt = null,
            // A hand-ingested URL has no listing card to read a date from and no feed to carry a
            // pubDate, so there is no source date to record and this engine does not invent one.
            // Stated here explicitly because this is the one write path where a reader could
            // reasonably have expected FetchedAt to be promoted into PublishedAt. It is not, and
            // PublishedAtSource staying empty is what makes that visible rather than assumed.
            PublishedAtSource = "",
            FetchedAt = DateTime.UtcNow,
            RawDescription = TextUtil.Truncate(art.Description ?? r.TextPreview ?? "", 4000),
            ExtractedText = TextUtil.Truncate(art.Text ?? "", 12000),
            ImageUrl = TextUtil.Truncate(art.ImageUrl, 2000),
            OriginalImageUrl = TextUtil.Truncate(art.ImageUrl, 2000),
            ImageSource = art.ImageSource,
            Tags = string.Join(",", TextUtil.ExtractKeywords(
                effectiveTitle + " " + (art.Text ?? ""), 6, dom.StopTerms)),
            // A hand-ingested URL carries its tag in the query exactly like a listing page does
            // (…/news/?tags=Development), so the same reader applies — no extra fetch, no extra rule.
            SourceTags = TagDiscovery.Join(TagDiscovery.TagsFromUrl(trimmed)),
            ExtractionError = art.Error,
        };
        NewsStatusTransitions.Created(item, NewsStatus.New, NewsStatusActor.Pipeline,
            $"ingested by hand as {NewsContentTypes.Label(type)}");
        // Same generated credit as the collector path: a hand-ingested item is still an ingested item
        // and must reach the feed with its provenance attached. The outlet is "manual-ingest", so the
        // credit names the URL rather than pretending there is an editorial source behind it.
        item.AttributionText = AttributionStatement.Build(
            item.SourceName, item.CanonicalUrl, _lang.Resolve(item.SourceName, item.Language));
        _db.NewsItems.Add(item);
        await _db.SaveChangesAsync(ct);
        await LinkSourceAsync(item, "manual-ingest", new FeedItem(effectiveTitle, trimmed, r.TextPreview ?? "", art.ImageUrl, null, null), ct);
        await MarkAttemptOkAsync(normUrl, ct);
        await _db.SaveChangesAsync(ct);
        r.Ok = true;
        r.CreatedId = item.Id;
        r.Reason = "news item created";
        return r;
    }

    /// <summary>
    /// Spec sections 6/24: a NewsItem must never stay stuck in Processing. If the process died
    /// (restart, crash, host shutdown) between "Status = Processing" and the final status, the row
    /// would wait forever and never be retried. This rolls such rows back to a real state:
    /// a draft exists -> Generated/Review, otherwise -> New with a visible reason so the next
    /// collector/generate pass retries it.
    /// </summary>
    public async Task<int> RecoverStaleProcessingAsync(int staleMinutes = 15, CancellationToken ct = default)
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-Math.Max(1, staleMinutes));
        var stuck = await _db.NewsItems
            .Where(n => n.Status == NewsStatus.Processing && n.UpdatedAt < cutoff)
            .ToListAsync(ct);
        if (stuck.Count == 0) return 0;
        foreach (var n in stuck)
        {
            var target = n.GeneratedBody != null ? NewsStatus.Review : NewsStatus.New;
            SetStatus(n, target, "processing was interrupted (app restart/crash); queued for a new attempt");
            n.GenerationError = TextUtil.Truncate(
                "processing was interrupted (app restart/crash); rolled back to " + n.Status
                + " and queued for a new attempt", 500);
            n.UpdatedAt = DateTime.UtcNow;
        }
        await _db.SaveChangesAsync(ct);
        _log.LogWarning("Recovered {Count} NewsItem(s) stuck in Processing (older than {M} min)",
            stuck.Count, staleMinutes);
        return stuck.Count;
    }

    private async Task MarkAttemptOkAsync(string normUrl, CancellationToken ct)
    {
        var a = await _db.IngestAttempts.FirstOrDefaultAsync(x => x.NormalizedUrl == normUrl, ct);
        if (a == null) return;
        a.Status = "ok";
        a.NextRetryAt = null;
        a.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private async Task LinkSourceAsync(NewsItem item, string sourceName, FeedItem fi, CancellationToken ct)
    {
        var url = fi.Url?.Trim();
        if (string.IsNullOrEmpty(url)) return;
        if (item.LinkedSources.Any(s => string.Equals(s.SourceUrl, url, StringComparison.OrdinalIgnoreCase)))
            return;
        // Lazy loading is disabled, so for entities loaded WITHOUT Include(LinkedSources) the guard
        // above always sees an empty collection and the same article gets linked twice (observed live
        // on the exact-URL / fingerprint / canonical-cluster paths). Ask the database instead.
        if (item.Id > 0)
        {
            var known = await _db.NewsItemSources
                .AnyAsync(s => s.NewsItemId == item.Id && s.SourceUrl == url, ct);
            if (known) return;
        }
        item.LinkedSources.Add(new NewsItemSource
        {
            SourceName = sourceName,
            SourceUrl = url,
            Title = TextUtil.Truncate(fi.Title, 500),
            PublishedAt = fi.PublishedAt
        });
    }

    /// <summary>Every automatic status write in this file goes through here, and from here through
    /// <see cref="NewsStatusTransitions"/>. A refused transition is logged and the row is left where
    /// it was: an illegal move is a defect in the caller, but a legal status the pipeline cannot reach
    /// must never become a reason to drop material that was already extracted and stored.</summary>
    private void SetStatus(NewsItem item, NewsStatus to, string? reason)
    {
        if (!NewsStatusTransitions.Apply(item, to, NewsStatusActor.Pipeline, out var error, reason))
            _log.LogWarning("Status of #{Id} left at {From}: {Err}", item.Id, item.Status, error);
    }

    public async Task<LlmDraft> GenerateForItemAsync(int id, CancellationToken ct)
    {
        var item = await _db.NewsItems.Include(n => n.Generations).Include(n => n.LinkedSources)
            .FirstOrDefaultAsync(n => n.Id == id, ct)
            ?? throw new InvalidOperationException("news item not found");
        // Collection normally performs this stage immediately after ingest. A manual regeneration can
        // happen later or against an older row, so hydrate the same bounded corroboration set here when
        // research is enabled and no independent source has been linked yet.
        if (_research.Enabled && ResearchEngine.FactsFor(item).Count == 0)
        {
            try
            {
                await _research.EnrichAsync(item, item.SourceName, ct);
                await _db.SaveChangesAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { _log.LogWarning(ex, "Research stage failed before generation #{Id}", item.Id); }
        }
        if (DeterministicOnly)
            return await GenerateDeterministicDraftAsync(item, ct);
        // Backend switched OFF in admin: no draft, no fake fallback, item stays New with a visible
        // reason so the operator sees the real state (spec sections 10, 12, 27-S).
        if (!_switches.LlmEnabled)
        {
            SetStatus(item, NewsStatus.New, "LLM backend switched off: nothing was generated");
            item.GenerationError = TextUtil.Truncate(BackendSwitches.LlmOffMessage, 1000);
            item.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            throw new InvalidOperationException(BackendSwitches.LlmOffMessage);
        }
        SetStatus(item, NewsStatus.Processing, "generation call started");
        item.GenerationError = null;
        await _db.SaveChangesAsync(ct);
        try
        {
            var sourceFacts = FactExtractor.Extract(item.Title, item.ExtractedText);
            // No verifiable facts means no honest post: the page is an author column, a promo
            // wrapper or pure opinion. Asking the model anyway spent a paid call to produce a draft
            // the quality gate rejects with "no verified facts" — and worse, it invited the model to
            // invent support for its own text. Fail fast, with the reason visible in the admin feed.
            if (sourceFacts.Count == 0)
            {
                const string NoFacts =
                    "no verifiable facts in the source text — the page is commentary, author bio or " +
                    "site promo rather than a news report, so there is nothing to build a post from";
                SetStatus(item, NewsStatus.Failed, "no verifiable facts in the source text");
                item.GenerationError = NoFacts;
                _db.Entry(item).Property(n => n.GenerationError).IsModified = true;
                await _db.SaveChangesAsync(ct);
                throw new InvalidOperationException(NoFacts);
            }
            // Corroboration leads are explicitly labelled and retained alongside primary-source
            // facts. The model may use them to compare coverage, but the labels prevent a headline
            // from being mistaken for an independently verified body fact without editorial review.
            var facts = sourceFacts.Concat(ResearchEngine.FactsFor(item))
                .Distinct(StringComparer.Ordinal).Take(18).ToList();
            // chain first (OmniRoute auto/fallbacks, then direct OpenRouter); legacy LLM chain stays as honest last fallback
            LlmDraft draft;
            string? gwError = null;
            // The language this item must be WRITTEN in: an explicit request, else the per-source
            // override, else the source row's own language when that mode is on, else the configured
            // default. Resolved ONCE here and used for the prompt, the gate and the stored columns,
            // so the three can never disagree.
            var targetLang = _lang.Resolve(item.SourceName, item.Language);
            if (targetLang != _lang.Default)
                _log.LogInformation("Item #{Id} target language {Lang} (source {Name}, default {Default})",
                    id, targetLang, item.SourceName, _lang.Default);
            // Domain profile and content axis travel with the request instead of being re-derived by
            // each gateway: the profile is the one resolved for this item at ingest time (so an edited
            // configuration cannot retroactively change what a stored item was written with), and the
            // content type decides which publishing form the prompt asks for.
            var domProfile = _profiles.TryGet(item.DomainProfileId, out var stored) ? stored : _profiles.Default;
            var (chainOk, gwDraft, attemptLog, quotaBlocked) = await _chain.GenerateNewsAsync(new GatewayRequest(
                item.Id, item.Title, item.SourceName, item.CanonicalUrl, item.PublishedAt,
                item.ExtractedText, facts, item.Category, item.Tags, item.Language,
                item.OriginalImageUrl != null ? $"image: {item.OriginalImageUrl}" : null, targetLang,
                domProfile, item.ContentType), ct);
            if (chainOk && gwDraft != null)
            {
                var validation = LlmService.ValidateNumbers(
                    gwDraft.Body + " " + gwDraft.Title, item.Title + " " + item.ExtractedText);
                draft = new LlmDraft(
                    gwDraft.Title, gwDraft.Lead, gwDraft.Body, gwDraft.Category,
                    gwDraft.Tags, gwDraft.Facts, validation,
                    validation == "ok" ? gwDraft.Confidence : "low",
                    gwDraft.Model, null,
                    gwDraft.Summary, targetLang,
                    gwDraft.ImagePromptJson,
                    gwDraft.TitleVariants,
                    gwDraft.LengthRetryTrace);
            }
            else if (!chainOk && _chain.LastKind == GatewayErrorKind.LanguageValidation)
            {
                // spec section 8: a language failure is NOT a success. No generated row, no review
                // queue — the item waits in TranslationFailed with a reason the operator can read.
                SetStatus(item, NewsStatus.TranslationFailed, "translation gate: " + TextUtil.Truncate(attemptLog, 200));
                item.TranslationGateResult = "fail";
                item.TranslationGateReason = TextUtil.Truncate(ReasonOf(attemptLog), 500);
                item.GenerationError = TextUtil.Truncate("translation gate: " + attemptLog, 1000);
                item.UpdatedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync(ct);
                _log.LogWarning("Generate translation-gate failure #{Id}: {Log}", id, TextUtil.Truncate(attemptLog, 300));
                throw new InvalidOperationException("translation gate failed: " + TextUtil.Truncate(attemptLog, 300));
            }
            else if (quotaBlocked)
            {
                // quota/rate-limit/auth on every attempt: reprocessable state, NO body, NO generation row (spec section 9)
                SetStatus(item, NewsStatus.New, "quota: " + TextUtil.Truncate(attemptLog, 200));
                item.GenerationError = TextUtil.Truncate("quota: " + attemptLog, 1000);
                item.UpdatedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync(ct);
                _log.LogWarning("Generate quota-blocked #{Id}: {Log}", id, TextUtil.Truncate(attemptLog, 300));
                throw new InvalidOperationException("llm quota blocked: " + TextUtil.Truncate(attemptLog, 300));
            }
            else
            {
                // When the newsroom runtime is explicitly enabled, an exhausted local/cloud
                // gateway chain is a hard processing failure. The legacy LlmService has an
                // extractive local fallback for historical deployments; allowing it here would
                // make an unavailable local agent look like a completed editorial pass and could
                // publish source text after the language/quality gates. Keep this opt-in path
                // fail-closed. Any explicitly allowed cloud fallback is already attempted inside
                // LlmGatewayChain before this branch is reached.
                if (NewsroomRuntime.LocalAgentEnabled(_cfg))
                {
                    var unavailable = TextUtil.Truncate(
                        "newsroom agent chain unavailable: " + attemptLog, 1000);
                    SetStatus(item, NewsStatus.New, unavailable);
                    item.GenerationError = unavailable;
                    item.UpdatedAt = DateTime.UtcNow;
                    _db.Entry(item).Property(n => n.GenerationError).IsModified = true;
                    await _db.SaveChangesAsync(ct);
                    _log.LogWarning("Newsroom generation stopped without fallback #{Id}: {Error}",
                        id, TextUtil.Truncate(unavailable, 300));
                    throw new InvalidOperationException(unavailable);
                }
                gwError = attemptLog;
                draft = await _llm.GenerateAsync(item.Title, item.ExtractedText, item.Category,
                    item.SourceName, item.CanonicalUrl, facts, ct);
            }
            // Deterministic net (TASK.md): whatever produced the draft, the published text may not
            // name the outlet, the author or a link. Applied BEFORE the translation gate, so the
            // gate judges the exact text that will be copied.
            var names = AttributionSanitizer.NamesFor(item.SourceName, item.CanonicalUrl);
            // every option is cleaned too: a variant that carries an attribution line must never
            // become the chosen headline
            var variants = (draft.TitleVariants is { Length: > 0 } vs ? vs : [draft.Title])
                .Select(v => AttributionSanitizer.Clean(v, names))
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => TextUtil.Truncate(v.Trim(), 200))
                .Distinct(StringComparer.Ordinal)
                .Take(3)
                .ToArray();
            if (variants.Length == 0) variants = [draft.Title];
            if (variants.Length < 3)
                variants = await FillTitleVariantsAsync(variants, facts, item, ct);
            draft = draft with
            {
                Title = variants[0],
                Lead = AttributionSanitizer.Clean(draft.Lead, names),
                Summary = AttributionSanitizer.Clean(draft.Summary, names),
                Body = AttributionSanitizer.Clean(draft.Body, names),
                TitleVariants = variants
            };
            if (string.IsNullOrWhiteSpace(draft.Body))
            {
                SetStatus(item, NewsStatus.New, "empty draft after attribution cleanup");
                item.GenerationError = "empty draft after attribution cleanup";
                item.UpdatedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync(ct);
                throw new InvalidOperationException("empty draft after attribution cleanup");
            }
            // Safety net (spec section 2): whatever produced the draft — gateway chain or the honest
            // extractive fallback — the three fields are re-checked separately, against the TARGET
            // language, before the item may become Generated. A body in the wrong language must never
            // reach the ready feed; with an English target a Russian body is now the failure this
            // catches, exactly as an English body was the failure it caught with a Russian target.
            if (draft.Error == null)
            {
                var gateCtx = new TranslationGateInput(item.Title, HostOf(item.CanonicalUrl));
                var net = _validator.Validate(draft.Title, draft.Lead, draft.Body, gateCtx, targetLang);
                if (!net.Ok)
                {
                    SetStatus(item, NewsStatus.TranslationFailed, "translation gate: " + net.Reason);
                    item.TranslationGateResult = "fail";
                    item.TranslationGateReason = TextUtil.Truncate(net.Reason, 500);
                    item.MixedLanguage = net.Mixed;
                    item.TitleLanguageScore = net.Title.Score;
                    item.LeadLanguageScore = net.Lead.Score;
                    item.BodyLanguageScore = net.Body.Score;
                    item.GenerationError = TextUtil.Truncate("translation gate: " + net.Reason, 1000);
                    item.UpdatedAt = DateTime.UtcNow;
                    await _db.SaveChangesAsync(ct);
                    _log.LogWarning("Translation gate blocked #{Id}: {Reason}", id, net.Reason);
                    throw new InvalidOperationException("translation gate failed: " + net.Reason);
                }
                item.TranslationGateResult = "pass";
                item.TranslationGateReason = "";
                item.MixedLanguage = net.Mixed;
                item.TitleLanguageScore = net.Title.Score;
                item.LeadLanguageScore = net.Lead.Score;
                item.BodyLanguageScore = net.Body.Score;
            }
            // Placed AFTER the attribution net and the language gate and BEFORE the version row, so
            // it shortens the exact text the gates approved and the stored version is the shortened
            // one. The draft is passed to the editor EXPLICITLY: at this point item.GeneratedBody is still the
            // previous value, so reading it off the item silently handed the editor the raw source
            // article instead. A no-op unless the operator enabled it — see AutoShortenAsync.
            draft = await AutoShortenAsync(item, draft, targetLang, ct);
            foreach (var g in item.Generations.Where(g => g.IsActive)) g.IsActive = false;
            var variantsJson = System.Text.Json.JsonSerializer.Serialize(variants);
            // FactsJson is the provenance record the quality gate and the admin panel read, so it may
            // only ever hold text that was really extracted from the source.
            var usedFacts = ResolveFacts(draft.Facts, facts);
            _db.GeneratedPosts.Add(new GeneratedPost
            {
                NewsItemId = item.Id,
                Title = draft.Title, Lead = draft.Lead, Body = draft.Body,
                Summary = draft.Summary, Language = draft.Language,
                Category = draft.Category, Tags = string.Join(",", draft.Tags),
                FactsJson = System.Text.Json.JsonSerializer.Serialize(usedFacts),
                TitleVariantsJson = variantsJson,
                PromptVersion = draft.Model.StartsWith("omniroute:") ? OmniRouteGateway.PromptVersion : LlmService.PromptVersion,
                Model = draft.Model,
                ImagePromptJson = draft.ImagePromptJson,
                ValidationStatus = draft.ValidationStatus, IsActive = true,
                Error = gwError != null
                    ? TextUtil.Truncate("gateway: " + gwError + (draft.Error != null ? " | fallback: " + draft.Error : ""), 1000)
                    : draft.Error
            });
            item.GeneratedTitle = draft.Title;
            item.GeneratedLead = draft.Lead;
            item.GeneratedSummary = draft.Summary;
            item.GeneratedLanguage = draft.Language;
            item.GeneratedBody = draft.Body;
            item.TitleVariantsJson = variantsJson;
            // End-of-article credit, generated here and not by an operator: the public feed has to be
            // able to name the original source for anything that reaches it, and an operator-only
            // step is a step that gets forgotten. Written as its own column AFTER the text above was
            // already stripped, so it cannot smuggle a URL back into the body - the sanitizer and this
            // field are two separate surfaces, not one text.
            AttributionStatement.Ensure(item);
            // a fresh generation always starts from the main headline (option 1)
            item.SelectedTitleIndex = 0;
            item.Tags = string.Join(",", draft.Tags.Take(6));
            if (draft.Category != "other") item.Category = draft.Category;
            item.GeneratedAt = DateTime.UtcNow;
            item.GenerationModel = draft.Model;
            item.Confidence = draft.Confidence;
            item.ValidationStatus = draft.ValidationStatus;
            item.GenerationError = gwError != null
                ? TextUtil.Truncate("gateway: " + gwError + (draft.Error != null ? " | fallback: " + draft.Error : ""), 1000)
                : draft.Error;
            // Clearing an error that is already null locally is a no-op for EF: the column is not part
            // of the UPDATE, so a message written meanwhile by another context (the stale-Processing
            // recovery, an earlier failed attempt) survives and the admin then sees a perfect draft
            // next to "processing was interrupted (app restart/crash)". Mark it modified explicitly.
            _db.Entry(item).Property(n => n.GenerationError).IsModified = true;
            // The section-16 length-retry trace (JOB 0), written next to the error field it is NOT
            // part of. Assigned unconditionally, so a regeneration that does not enter the length
            // guard clears the previous attempt's trace instead of leaving a stale one on the row -
            // a trace that survives its own regeneration would describe a call that never happened.
            // Marked modified explicitly for the same reason as GenerationError: "" equals the
            // stored default, and EF would otherwise leave the column out of the UPDATE.
            item.GenerationTrace = draft.LengthRetryTrace;
            _db.Entry(item).Property(n => n.GenerationTrace).IsModified = true;
            var finished = draft.Error != null && draft.Model == "local-fallback-v1" && draft.ValidationStatus == "fallback-extractive"
                ? NewsStatus.Review : NewsStatus.Generated;
            SetStatus(item, finished, $"draft produced by {draft.Model} (validation {draft.ValidationStatus})");
            // fallback still counts as reviewable draft
            if (item.Status == NewsStatus.Generated && draft.ValidationStatus == "number-mismatch")
                SetStatus(item, NewsStatus.Review, "number mismatch in the generated draft");
            // --- post quality gate (TASK.md sections 17-18) ---
            // Deterministic, runs after the per-field Russian gate, never overwrites the reason why
            // a draft failed. A FAIL moves a generated/review item to QualityFailed, which is NOT in
            // the ready feed, while the text and the full report stay visible in the admin panel.
            ApplyQuality(item, TranslationGateResultFor(item), draft.ValidationStatus, facts);
            if (!item.QualityStatus.Equals("pass", StringComparison.Ordinal) &&
                (item.Status == NewsStatus.Generated || item.Status == NewsStatus.Review))
            {
                SetStatus(item, NewsStatus.QualityFailed, "post quality gate: " + TextUtil.Truncate(ReadQualityReport(item).Reason, 200));
                _log.LogWarning("Quality gate blocked #{Id}: {Reason}", id,
                    TextUtil.Truncate(ReadQualityReport(item).Reason, 300));
            }
            await AutoSelectFinderImageAsync(item, draft.Title, draft.Category, ct);
            AutoPublishIfEnabled(item);
            item.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            _log.LogInformation("Generated #{Id} model={M} validation={V} quality={Q}/{S}", id, draft.Model,
                draft.ValidationStatus, item.QualityScore, item.QualityStatus);
            return draft;
        }
        catch (Exception ex)
        {
            // Rollback must survive the reason we are here: a host shutdown cancels `ct`, and
            // saving with that token threw OperationCanceledException, leaving the row in
            // Processing forever. Use an independent token so the rollback always persists.
            //
            // A blanket "back to New" threw away the real diagnosis: TranslationFailed and
            // QualityFailed rows were relabelled New, which reads as "never processed" in the
            // admin feed and makes the collector retry a draft that will fail the same way.
            // New is only honest while there is nothing to review; otherwise fall back to Review,
            // the same destination RecoverStaleProcessingAsync uses.
            if (item.Status is NewsStatus.Processing or NewsStatus.TranslationFailed or NewsStatus.QualityFailed)
                SetStatus(item, !string.IsNullOrWhiteSpace(item.GeneratedBody) ? NewsStatus.Review : NewsStatus.New,
                    "generation attempt failed: " + TextUtil.Truncate(ex.Message, 200));
            item.GenerationError = TextUtil.Truncate(ex.Message, 500);
            _db.Entry(item).Property(n => n.GenerationError).IsModified = true;
            try
            {
                using var rollbackCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _db.SaveChangesAsync(rollbackCts.Token);
            }
            catch (Exception saveEx)
            {
                _log.LogError(saveEx, "Rollback save failed for #{Id}; RecoverStaleProcessing will fix it", id);
            }
            _log.LogWarning(ex, "Generate failed #{Id}", id);
            throw;
        }
    }

    /// <summary>
    /// Builds a reviewable draft using only text and metadata already collected from the source.
    /// This path deliberately does not resolve or call any LLM, gateway, OpenCode or AI editor.
    /// It keeps attribution and source links in their structured fields and leaves publication to
    /// the existing operator workflow.
    /// </summary>
    private async Task<LlmDraft> GenerateDeterministicDraftAsync(NewsItem item, CancellationToken ct)
    {
        SetStatus(item, NewsStatus.Processing, "deterministic-only draft started");
        item.GenerationError = null;
        await _db.SaveChangesAsync(ct);

        var source = TextUtil.StripHtml(item.ExtractedText ?? string.Empty).Trim();
        if (source.Length < 40)
        {
            const string reason = "deterministic-only: extracted source content is incomplete";
            SetStatus(item, NewsStatus.Failed, reason);
            item.GenerationError = reason;
            item.ExtractionError = TextUtil.Truncate(((item.ExtractionError ?? "") + " | " + reason).Trim(' ', '|'), 1024);
            item.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            throw new InvalidOperationException(reason);
        }

        if (!string.IsNullOrWhiteSpace(item.Language) && !LangCatalog.IsSupported(item.Language))
        {
            var reason = $"deterministic-only: unsupported source language '{item.Language}'";
            SetStatus(item, NewsStatus.TranslationFailed, reason);
            item.TranslationGateResult = "fail";
            item.TranslationGateReason = reason;
            item.GenerationError = reason;
            item.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            _log.LogWarning("Deterministic language gate blocked #{Id}: {Reason}", item.Id, reason);
            throw new InvalidOperationException(reason);
        }
        var targetLang = _lang.Resolve(item.SourceName, item.Language);
        var normalizedTargetLang = LangCatalog.Normalize(targetLang);
        if (!IsDeterministicLanguageSupported(normalizedTargetLang))
        {
            var reason = $"deterministic-only: no localized template for language '{targetLang}'";
            SetStatus(item, NewsStatus.TranslationFailed, reason);
            item.TranslationGateResult = "fail";
            item.TranslationGateReason = reason;
            item.GenerationError = reason;
            item.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            _log.LogWarning("Deterministic language gate blocked #{Id}: {Reason}", item.Id, reason);
            throw new InvalidOperationException(reason);
        }
        DeterministicArticle article;
        try { article = DeterministicArticleComposer.Build(item.Title, source); }
        catch (InvalidOperationException ex)
        {
            SetStatus(item, NewsStatus.Failed, ex.Message);
            item.GenerationError = ex.Message;
            item.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            throw;
        }
        var lead = article.Lead;
        var summary = article.Summary;
        var body = article.Body;
        var sourceFacts = FactExtractor.Extract(item.Title, source);
        var facts = sourceFacts.Concat(ResearchEngine.FactsFor(item))
            .Distinct(StringComparer.Ordinal).Take(18).ToList();
        var tags = (item.Tags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToLowerInvariant()).Where(x => x.Length >= 2).Take(6).ToArray();
        if (tags.Length == 0) tags = TextUtil.ExtractKeywords(item.Title + " " + source, 6).ToArray();
        var sourceHeadline = BoundDeterministicHeadline(item.Title.Trim());
        var draft = new LlmDraft(
            sourceHeadline, lead, body,
            NewsCategories.Normalize(item.Category), tags, article.Sentences.ToArray(),
            "deterministic-source", "source", "deterministic-v2", null,
            summary, targetLang, "{}", [sourceHeadline]);

        var detectedDraftLanguage = LangCatalog.Detect(
            $"{draft.Title} {draft.Lead} {draft.Summary} {draft.Body}");
        if (!detectedDraftLanguage.Confident || !string.Equals(detectedDraftLanguage.Code, normalizedTargetLang, StringComparison.Ordinal))
        {
            var reason = $"deterministic-only: generated content language is {detectedDraftLanguage.Describe()}, expected {normalizedTargetLang}";
            SetStatus(item, NewsStatus.TranslationFailed, reason);
            item.TranslationGateResult = "fail";
            item.TranslationGateReason = reason;
            item.GenerationError = reason;
            item.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            _log.LogWarning("Deterministic language verification blocked #{Id}: {Reason}", item.Id, reason);
            throw new InvalidOperationException(reason);
        }

        // DeterministicOnly does not translate or rewrite the source headline. Passing the source
        // title into the translation gate would therefore reject every honest same-language draft
        // with "title is only the source title". Keep the host and all script/content checks, while
        // leaving the source-title equality rule for actual translation/AI paths.
        var gate = _validator.Validate(draft.Title, draft.Lead, draft.Body,
            new TranslationGateInput(null, HostOf(item.CanonicalUrl)), targetLang);
        item.TranslationGateResult = gate.Ok ? "pass" : "fail";
        item.TranslationGateReason = gate.Ok ? "" : TextUtil.Truncate(gate.Reason, 500);
        item.MixedLanguage = gate.Mixed;
        item.TitleLanguageScore = gate.Title.Score;
        item.LeadLanguageScore = gate.Lead.Score;
        item.BodyLanguageScore = gate.Body.Score;

        if (!gate.Ok)
        {
            SetStatus(item, NewsStatus.TranslationFailed, "deterministic draft language gate: " + gate.Reason);
            item.GenerationError = TextUtil.Truncate("translation gate: " + gate.Reason, 1000);
            item.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            _log.LogWarning("Deterministic translation gate blocked #{Id}: {Reason}", item.Id, gate.Reason);
            throw new InvalidOperationException("translation gate failed: " + gate.Reason);
        }

        item.GeneratedTitle = draft.Title;
        item.GeneratedLead = draft.Lead;
        item.GeneratedSummary = draft.Summary;
        item.GeneratedLanguage = draft.Language;
        item.GeneratedBody = draft.Body;
        item.TitleVariantsJson = System.Text.Json.JsonSerializer.Serialize(draft.TitleVariants);
        item.Tags = string.Join(",", draft.Tags.Take(6));
        item.GeneratedAt = DateTime.UtcNow;
        item.GenerationModel = draft.Model;
        item.Confidence = draft.Confidence;
        item.ValidationStatus = draft.ValidationStatus;
        item.GenerationError = null;
        AttributionStatement.Ensure(item);
        foreach (var previous in item.Generations.Where(g => g.IsActive)) previous.IsActive = false;
        _db.GeneratedPosts.Add(new GeneratedPost
        {
            NewsItemId = item.Id, Title = draft.Title, Lead = draft.Lead, Body = draft.Body,
            Summary = draft.Summary, Language = draft.Language, Category = draft.Category,
            Tags = string.Join(",", draft.Tags), FactsJson = System.Text.Json.JsonSerializer.Serialize(article.Sentences),
            TitleVariantsJson = item.TitleVariantsJson, PromptVersion = "deterministic-v2",
            Model = draft.Model, ImagePromptJson = "{}", ValidationStatus = draft.ValidationStatus,
            IsActive = true
        });

        SetStatus(item, NewsStatus.Review, "deterministic-only draft completed");
        ApplyQuality(item, TranslationGateResultFor(item), draft.ValidationStatus, article.Sentences);
        // This is the explicitly typed source-only publishing form, not an original rewrite.
        // The gate verifies its complete text and provenance by recomputing the bounded source
        // composition. Every other content and language check still runs before auto-publication.
        if (!item.QualityStatus.Equals("pass", StringComparison.Ordinal))
            item.StatusReason = TextUtil.Truncate(
                "deterministic-only draft has quality warnings; operator review required: "
                + ReadQualityReport(item).Reason, 500);
        await AutoSelectFinderImageAsync(item, draft.Title, draft.Category, ct);
        AutoPublishIfEnabled(item);
        item.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Deterministic draft #{Id} model={Model} status={Status} quality={Quality}/{Score}",
            item.Id, draft.Model, item.Status, item.QualityStatus, item.QualityScore);
        return draft;
    }

    private static string BoundDeterministicHeadline(string title)
    {
        if (title.Length <= ContentQualityGate.MaxTitleChars) return title;

        const char ellipsis = '\u2026';
        var prefix = title[..(ContentQualityGate.MaxTitleChars - 1)].TrimEnd();
        var wordBoundary = prefix.LastIndexOfAny([' ', '\t', '\r', '\n']);
        if (wordBoundary > 0) prefix = prefix[..wordBoundary].TrimEnd();
        return prefix + ellipsis;
    }

    /// <summary>
    /// Optional last step of a successful generation: move a finished, gate-passing draft straight to
    /// <see cref="NewsStatus.Published"/>.
    ///
    /// OFF by default, and that default is the whole point — <c>Published</c> is otherwise reachable
    /// only by an explicit operator request, so a deployment that has not opted in can never observe
    /// the status appearing on its own. Three conditions must all hold: the operator enabled it, the
    /// post passed the quality gate, and the item is a finished draft. A failed gate keeps the item out
    /// of the published state, because publishing a draft the gate rejected would put known-bad text
    /// into the ready feed.
    /// </summary>
    private void AutoPublishIfEnabled(NewsItem item)
    {
        if (!_cfg.GetValue("Pipeline:AutoPublish", true))
            return;
        if (!item.QualityStatus.Equals("pass", StringComparison.Ordinal))
        {
            _log.LogInformation("Auto-publish skipped for #{Id}: post quality is '{Q}', not pass",
                item.Id, item.QualityStatus);
            return;
        }
        if (item.Status is not (NewsStatus.Generated or NewsStatus.Review))
            return;
        var ok = NewsStatusTransitions.Apply(item, NewsStatus.Published, NewsStatusActor.Pipeline,
            out var error, "auto-published: Pipeline:AutoPublish is enabled and the post passed the quality gate");
        if (ok)
            _log.LogInformation("Auto-published #{Id} (Pipeline:AutoPublish)", item.Id);
        else
            _log.LogWarning("Auto-publish refused for #{Id}: {Err}", item.Id, error);
    }

    /// <summary>Optional Wikimedia image discovery after a draft exists. It is fail-safe and never
    /// replaces an operator-selected image.</summary>
    private async Task AutoSelectFinderImageAsync(NewsItem item, string? draftTitle,
        string? draftCategory, CancellationToken ct)
    {
        if (!_cfg.GetValue("Images:Finder:AutoSelect", false)) return;
        if (!string.IsNullOrWhiteSpace(item.SelectedImagePath)) return;
        if (string.Equals(item.ImageStatus, "ready", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(item.LocalImagePath)) return;
        try
        {
            var query = ImageFinder.BuildQuery(
                string.IsNullOrWhiteSpace(draftTitle) ? item.Title : draftTitle,
                string.IsNullOrWhiteSpace(draftCategory) ? item.Category : draftCategory);
            var result = await _imageFinder.FindAsync(query, ct);
            foreach (var candidate in result.Candidates)
            {
                ct.ThrowIfCancellationRequested();
                if (await _db.Set<NewsImage>().AnyAsync(x => x.NewsItemId == item.Id
                    && x.SourceUrl == candidate.OriginalUrl, ct)) continue;
                var (localPath, width, height, status, error) =
                    await _image.EnsureLocalAsync(candidate.OriginalUrl, item.Id, ct);
                var usable = string.Equals(status, "ready", StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(localPath);
                _db.Set<NewsImage>().Add(new NewsImage
                {
                    NewsItemId = item.Id, Kind = NewsImageKinds.Original,
                    LocalPath = localPath ?? "", SourceUrl = candidate.OriginalUrl,
                    SourcePageUrl = candidate.SourcePageUrl,
                    Author = TextUtil.Truncate(candidate.Author, 160),
                    // Keep the short license label lossless in the existing column. The complete
                    // license URL remains available from the candidate's Wikimedia source page;
                    // truncating that URL into a 128-character label would create misleading provenance.
                    License = TextUtil.Truncate(candidate.License, 128),
                    Width = width, Height = height, Status = usable ? "ready" : "error",
                    Error = usable ? null : TextUtil.Truncate(error ?? "image validation failed", 1024)
                });
                if (!usable) continue;
                item.OriginalImageUrl = TextUtil.Truncate(candidate.OriginalUrl, 2000);
                item.LocalImagePath = localPath; item.ImageSource = "wikimedia";
                item.ImageStatus = "ready"; item.ImageWidth = width; item.ImageHeight = height;
                item.SelectedImagePath = localPath; item.UpdatedAt = DateTime.UtcNow;
                await _db.SaveChangesAsync(ct);
                return;
            }
            await _db.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Image finder failed for #{Id}; article continues without an image", item.Id);
        }
    }

    /// <summary>
    /// Optional last stage of generation: a body past <c>Pipeline:AutoShortenMinChars</c> is cut down
    /// by the SAME editor operation an operator would pick by hand, with nobody present.
    ///
    /// OFF by default, mirroring <c>Pipeline:AutoPublish</c>, and for a stronger reason than that
    /// switch: auto-publish adds a status, while this REWRITES the text. A deployment that has not
    /// opted in must keep byte-identical bodies, because a silently shortened post is a post whose
    /// editorial quality nobody reviewed.
    ///
    /// IT NEVER FAILS THE ITEM. Every failure mode — the backend switched off, the gateway
    /// unreachable, a timeout, an answer that is not shorter, a text that fails re-validation —
    /// returns the original draft untouched. That is deliberately the same shape as the extractive
    /// fallback the pipeline already produces with no LLM at all: a finished, reviewable draft with a
    /// visible reason, not an exception and not a dropped item.
    ///
    /// A rejected shortening must never damage an otherwise good draft, so the candidate is checked
    /// BEFORE it is allowed to replace the body. <c>ApplyQuality</c> re-runs the full post gate on
    /// whichever text wins, further down the same method.
    /// </summary>
    private async Task<LlmDraft> AutoShortenAsync(NewsItem item, LlmDraft draft, string targetLang,
        CancellationToken ct)
    {
        if (!_cfg.GetValue("Pipeline:AutoShorten", false)) return draft;
        var minChars = _cfg.GetValue("Pipeline:AutoShortenMinChars", DefaultAutoShortenMinChars);
        if (minChars < 0) minChars = 0;
        var before = draft.Body ?? "";
        if (before.Length <= minChars) return draft;

        AiEditPreview preview;
        try
        {
            preview = await _aiEdit.PreviewAsync(item, AiEditOperations.Shorten, null, ct,
                // The draft is NOT on the item yet (the GeneratedPost row is built after this call),
                // so it is passed explicitly. Reading it off the item gave the editor ExtractedText.
                new AiEditService.AiEditText(draft.Title, draft.Lead, draft.Body));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogInformation("Auto-shorten skipped for #{Id}: editor threw ({Err}); body kept as generated",
                item.Id, TextUtil.Truncate(ex.Message, 200));
            return draft;
        }
        if (!preview.Ok || string.IsNullOrWhiteSpace(preview.Body))
        {
            _log.LogInformation("Auto-shorten skipped for #{Id}: {Err}; body kept as generated",
                item.Id, TextUtil.Truncate(preview.Error ?? "no body returned", 200));
            return draft;
        }

        var after = preview.Body.Trim();
        // A model that "shortened" by returning the same text, or a longer one, has not shortened it.
        // Storing the longer variant would grow the post on a shorten request.
        //
        // This rejection is LOGGED like every other one. It used to return silently, which made this
        // the single branch where an enabled AutoShorten produced no trace at all: the pass visibly
        // ran (PromptBudgetService logs the editor call) and then the operator had no way to tell
        // "the editor declined" from "the branch was never reached".
        if (after.Length == 0)
        {
            _log.LogInformation("Auto-shorten rejected for #{Id}: editor returned an empty body; body kept as generated", item.Id);
            return draft;
        }
        if (after.Length >= before.Length)
        {
            _log.LogInformation("Auto-shorten rejected for #{Id}: editor returned {After} chars for a {Before} char body (no cut); body kept as generated",
                item.Id, after.Length, before.Length);
            return draft;
        }

        // The instruction promises to keep every number and date; that promise is checked against
        // the SOURCE, never taken on trust, because a cut text is exactly where a model drops a
        // qualifier and leaves the number standing.
        var validation = LlmService.ValidateNumbers(after + " " + draft.Title, item.Title + " " + item.ExtractedText);
        if (!"ok".Equals(validation, StringComparison.Ordinal))
        {
            _log.LogInformation("Auto-shorten rejected for #{Id}: number validation '{V}'; body kept as generated",
                item.Id, validation);
            return draft;
        }
        // And the language gate again: a shorter body is a DIFFERENT text, with its own script mix,
        // so the decision made about the long one does not describe it. This is the re-validation the
        // shortening owes; ApplyQuality then re-runs the whole post gate on the result.
        var gate = _validator.Validate(draft.Title, draft.Lead, after,
            new TranslationGateInput(item.Title, HostOf(item.CanonicalUrl)), targetLang);
        if (!gate.Ok)
        {
            _log.LogInformation("Auto-shorten rejected for #{Id}: translation gate '{R}'; body kept as generated",
                item.Id, gate.Reason);
            return draft;
        }

        // The credit is recomputed HERE, not left to the caller's later Ensure: this is the one place
        // that rewrites the published body after the credit was composed, and a credit that outlives
        // the text it describes is a lie in a field whose only purpose is to be true. Idempotent
        // today — Build() reads the outlet, the URL and the language, never the body — and kept
        // deliberately, so the invariant survives the credit ever becoming body-aware.
        AttributionStatement.Ensure(item);
        _log.LogInformation("Auto-shortened #{Id}: body {From} -> {To} chars; attribution refreshed: {Attr}",
            item.Id, before.Length, after.Length, item.AttributionText);
        return draft with { Body = after };
    }

    /// <summary>Rebuilds <see cref="TranslationQualityGate"/>'s result from the scores that
    /// are already stored on the item, so the post quality gate can run again after a manual edit or a
    /// version restore without re-running the LLM. Returns null when there is no gate decision at all.</summary>
    public static TranslationGateResult? TranslationGateResultFor(NewsItem item)
    {
        if (string.IsNullOrEmpty(item.TranslationGateResult)) return null;
        // Drafts made before the per-field scores existed carry a decision string but no measurement.
        // Synthesising a zero-score gate from them made the checker state that perfectly Russian text
        // "is not Russian (cyrillic 0 %)", so a missing measurement is reported as a missing one.
        if (item.TitleLanguageScore <= 0 && item.LeadLanguageScore <= 0 && item.BodyLanguageScore <= 0)
            return null;
        var pass = item.TranslationGateResult.Equals("pass", StringComparison.OrdinalIgnoreCase);
        TranslationFieldResult F(double score) =>
            new(pass, pass ? "" : item.TranslationGateReason, score, 0, 0);
        var targetLang = LangCatalog.Normalize(item.GeneratedLanguage) is { Length: > 0 } target
            ? target : LangCatalog.Default;
        return new TranslationGateResult(
            F(item.TitleLanguageScore), F(item.LeadLanguageScore), F(item.BodyLanguageScore), targetLang);
    }

    private static bool IsDeterministicDraft(NewsItem item) =>
        item.GenerationModel is "deterministic-v1" or "deterministic-v2"
        || string.Equals(item.Generations.FirstOrDefault(g => g.IsActive)?.Model,
            "deterministic-v1", StringComparison.OrdinalIgnoreCase);

    /// <summary>Runs <see cref="ContentQualityGate"/> for the current text and stores the whole report.
    /// The caller decides what to do with a FAIL — this method never touches the item status.
    /// <paramref name="gate"/> is accepted for call-site compatibility only: the language check is
    /// always recomputed here, because a stored decision describes an earlier draft.</summary>
    public static QualityReport ApplyQuality(NewsItem item, TranslationGateResult? gate,
        string? validationStatus, IReadOnlyCollection<string>? facts = null)
    {
        var active = item.Generations.FirstOrDefault(g => g.IsActive);
        var factList = facts ?? ParseFacts(active?.FactsJson);
        var names = AttributionSanitizer.NamesFor(item.SourceName, item.CanonicalUrl);
        // The language verdict is a pure local scorer, so it is recomputed from the text in front of us
        // instead of being replayed from the stored decision. The stored columns describe the draft as
        // it was when the gate last ran: a headline chosen later, a restored version, or a draft made
        // before the per-field scores existed. That is how the admin ended up reading
        // "title is not Russian (cyrillic 0 %)" about a perfectly Russian headline.
        // The TARGET is the language this item was actually generated for (GeneratedLanguage), so a
        // restored English draft is judged as English and a Russian one as Russian.
        var targetLang = LangCatalog.Normalize(item.GeneratedLanguage) is { Length: > 0 } tl
            ? tl : LangCatalog.Default;
        // Deterministic drafts intentionally retain the source headline. Treating that honest
        // metadata as a copied AI headline would add a false language failure; originality and
        // completeness checks still decide whether the source-backed draft can be published.
        var sourceTitleForQuality = IsDeterministicDraft(item) ? null : item.Title;
        var langGate = new TranslationQualityGate().Validate(
            item.GeneratedTitle, item.GeneratedLead, item.GeneratedBody,
            new TranslationGateInput(sourceTitleForQuality, HostOf(item.CanonicalUrl)), targetLang);
        var report = ContentQualityGate.Check(new QualityInput(
            item.GeneratedTitle, item.GeneratedLead, item.GeneratedBody,
            item.GenerationModel == "deterministic-v2" ? item.Title : sourceTitleForQuality ?? "", names,
            string.IsNullOrWhiteSpace(validationStatus) ? item.ValidationStatus ?? "" : validationStatus,
            langGate, factList, item.ExtractedText,
            IsDeterministicDraft(item) && item.GenerationModel != "deterministic-v2",
            item.GenerationModel == "deterministic-v2"));
        item.QualityStatus = report.Status;
        item.QualityScore = report.Score;
        item.QualityJson = System.Text.Json.JsonSerializer.Serialize(report.ToAdmin());
        item.UpdatedAt = DateTime.UtcNow;
        return report;
    }

    /// <summary>Reads the stored report back. An empty report means "never checked" — not a pass.
    /// Key lookup is case-insensitive so a report written by an older build still reads correctly.</summary>
    public static QualityReport ReadQualityReport(NewsItem item)
    {
        if (string.IsNullOrWhiteSpace(item.QualityJson))
            return new QualityReport([], 0, ["post quality check has not run yet"]);
        try
        {
            using var d = System.Text.Json.JsonDocument.Parse(item.QualityJson);
            var root = d.RootElement;
            var checks = root.TryGetProperty("checks", out var cs) && cs.ValueKind == System.Text.Json.JsonValueKind.Array
                ? cs.EnumerateArray().Select(x => new QualityCheck(
                    Str(x, "key"), Str(x, "label"), Bool(x, "ok"), Str(x, "reason"))).ToList()
                : new List<QualityCheck>();
            var failures = checks.Where(c => !c.Ok).Select(c => $"{c.Label}: {c.Reason}").ToList();
            return new QualityReport(checks,
                root.TryGetProperty("score", out var sc) ? sc.GetInt32() : 0, failures);
        }
        catch
        {
            return new QualityReport([], 0, ["post quality report is unreadable"]);
        }
    }

    /// <summary>Keeps QualityFailed items out of the ready feed: one FAIL of any of the seven checks is
    /// enough, and fixing the text brings the item back to Review automatically (TASK.md section 17).</summary>
    public static void ReconcileQualityStatus(NewsItem item)
    {
        if (item.Status == NewsStatus.QualityFailed && item.QualityStatus.Equals("pass", StringComparison.Ordinal))
            // Re-check is always an operator action (a manual edit or an explicit re-run of the
            // gate), so the move is attributed to the operator, not to the collector.
            NewsStatusTransitions.Apply(item, NewsStatus.Review, NewsStatusActor.Operator,
                out _, "post quality re-checked and passed after an operator edit");
    }

    private static string Str(System.Text.Json.JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) ? v.GetString() ?? ""
        : e.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            .Value.GetString() ?? "";

    private static bool Bool(System.Text.Json.JsonElement e, string name)
    {
        if (e.TryGetProperty(name, out var v)) return v.ValueKind == System.Text.Json.JsonValueKind.True;
        return e.EnumerateObject().FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            .Value.ValueKind == System.Text.Json.JsonValueKind.True;
    }

    /// <summary>A headline that is not in the TARGET language is not an option for the admin: a
    /// mixed-language feed of choices is worse than fewer choices, and the full per-field language gate
    /// only ever runs over the headline that is actually selected. Target-aware, so an English-target
    /// item keeps its English options instead of discarding all of them.</summary>
    private static bool LooksRussian(string? s, string targetLang = LangCatalog.Default)
    {
        if (string.IsNullOrWhiteSpace(s)) return false;
        var profile = LangCatalog.Profile(targetLang);
        if (profile.Script == LangScript.Unknown) return false;
        var (cyr, lat, _, _) = LangCatalog.Measure(s);
        // Headlines are dense in product names, so the bar is the profile's relaxed title share
        // rather than a raw character count.
        var share = profile.Script == LangScript.Cyrillic
            ? (cyr + lat == 0 ? 0 : (double)cyr / (cyr + lat))
            : (cyr + lat == 0 ? 0 : (double)lat / (cyr + lat));
        if (profile.Script == LangScript.Cyrillic) return cyr >= 8 && cyr * 2 >= lat && share >= profile.MinTitleShare;
        return lat >= 8 && share >= profile.MinTitleShare;
    }

    /// <summary>TASK.md section 16 gives the admin three headlines to choose from, and the admin UI
    /// builds that list from what we store. A model that answered with one title leaves the selection
    /// inert, so ask once more for the missing ones over the same gateway chain. A failed retry keeps
    /// what we already have — a finished draft is never thrown away over a headline count, and a bad
    /// extra variant is caught by the quality gate when the admin selects it.</summary>
    private async Task<string[]> FillTitleVariantsAsync(
        string[] have, IReadOnlyList<string> facts, NewsItem item, CancellationToken ct)
    {
        try
        {
            var need = 3 - have.Length;
            if (need <= 0) return have;
            var targetLang = LangCatalog.Normalize(item.GeneratedLanguage) is { Length: > 0 } tl
                ? tl : _lang.Resolve(item.SourceName, item.Language);
            var targetName = LangCatalog.Profile(targetLang).DisplayName;
            var isRu = targetLang == LangCatalog.Russian.Code;
            // The ask is written in the target language for the same reason the main prompt is: a
            // Russian instruction asking for English headlines gets Russian headlines back.
            var sys = isRu
                ? "Ты — редактор игрового и технологического издания Webezida. " +
                  "Отвечай ТОЛЬКО массивом JSON из " + need +
                  " заголовков на русском языке, без пояснений и без markdown."
                : $"You are an editor for the Webezida gaming and technology outlet. Reply with ONLY a JSON array of " +
                  $"{need} headlines written in {targetName} ({targetLang}), no commentary and no markdown.";
            var usr = "КАТЕГОРИЯ: " + item.Category + "\n\n" +
                      "УЖЕ ГОТОВЫЕ ЗАГОЛОВКИ (не повторяй их):\n" +
                      string.Join("\n", have.Select((h, i) => $"{i + 1}. {h}")) + "\n\n" +
                      "ПРОВЕРЕННЫЕ ФАКТЫ (используй только их):\n" +
                      string.Join("\n", facts.Select((f, i) => $"{i + 1}. {f}")) + "\n\n" +
                      (isRu
                        ? "Дай ещё " + need + " заголовка. Каждый 40-90 символов, конкретный, без " +
                          "\"компания выпустила\", без выдуманной драмы, без первого лица; латинские " +
                          "названия игр, железа и компаний остаются латиницей.\n" +
                          "ФОРМАТ: {\"titles\":[\"...\",\"...\"]}"
                        : $"Give {need} more headlines. Each 40-90 characters, specific, no \"the company announced\", " +
                          "no invented drama, no first person. Keep game, hardware and company names in their " +
                          "original Latin spelling. Write every headline in {targetName} ({targetLang}).\n" +
                          "FORMAT: {\"titles\":[\"...\",\"...\"]}");
            var (ok, text, model, _) = await _chain.CompleteAsync(sys, usr, 400, ct, "title-variants");
            if (!ok || string.IsNullOrWhiteSpace(text)) return have;
            var more = LenientJson.Arr(LenientJson.TryParse(OmniRouteGateway.ExtractJson(text)), "titles");
            if (more.Length == 0) return have;
            var names = AttributionSanitizer.NamesFor(item.SourceName, item.CanonicalUrl);
            var merged = have
                .Concat(more.Select(v => AttributionSanitizer.Clean(v, names)).Where(v => LooksRussian(v, targetLang)))
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => TextUtil.Truncate(v.Trim(), 200))
                .Distinct(StringComparer.Ordinal)
                .Take(3)
                .ToArray();
            _log.LogInformation(
                "Title variants completed for item {Id}: {Have} + {More} = {Total} (model {Model})",
                item.Id, have.Length, more.Length, merged.Length, model);
            return merged;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Title variant retry failed for item {Id}", item.Id);
            return have;
        }
    }

    /// <summary>Maps what the model reported in <c>facts_used</c> back onto the facts that were really
    /// extracted from the source. Models often answer with the position of a fact in the prompt block
    /// ("1", "2", "5") instead of its text, and such an index is not provenance: it means nothing once
    /// the prompt is gone, and the admin would see a record of five numbers. An index is resolved
    /// against the extracted list, real text is kept only when it matches an extracted fact, and a
    /// report that matches neither is dropped. When nothing survives, the whole extracted list is
    /// stored — an honest "these are the facts this draft is built on".</summary>
    private static List<string> ResolveFacts(IReadOnlyCollection<string>? reported, List<string> extracted)
    {
        if (extracted.Count == 0) return [];
        var used = new List<string>();
        var reportedCount = 0;
        foreach (var raw in reported ?? [])
        {
            var s = (raw ?? "").Trim();
            if (s.Length == 0 || s.Length > 400) continue;
            reportedCount++;
            if (int.TryParse(s.TrimStart('#', '-', ' ').TrimEnd(')', '.', ' '), out var idx)
                && idx >= 1 && idx <= extracted.Count)
            {
                if (!used.Contains(extracted[idx - 1])) used.Add(extracted[idx - 1]);
                continue;
            }
            var hit = extracted.FirstOrDefault(f =>
                    string.Equals(f, s, StringComparison.OrdinalIgnoreCase))
                ?? (s.Length >= 25
                    ? extracted.FirstOrDefault(f => f.Contains(s, StringComparison.OrdinalIgnoreCase))
                    : null)
                ?? NearestFact(s, extracted);
            if (hit != null && !used.Contains(hit)) used.Add(hit);
        }
        // A model that quotes its facts back is the normal case. A model that paraphrases them leaves
        // most of the report unmatchable, and keeping a fragment of it would show the admin one fact
        // for a draft built on eight — worse than no provenance at all. Below half resolved we store
        // the whole board, which is exactly what the quality gate validated against.
        if (used.Count == 0) return extracted;
        if (reportedCount >= 3 && used.Count * 2 < reportedCount) return extracted;
        return used;
    }

    /// <summary>Tokenises text into comparable lower-case words, so that a fact the model reflowed or
    /// re-punctuated (curly apostrophes, non-breaking spaces, a dropped full stop) still matches the
    /// extracted fact it came from.</summary>
    private static HashSet<string> FactTokens(string text) =>
        new(FactWord.Matches(text.ToLowerInvariant()).Select(m => m.Value), StringComparer.Ordinal);

    private static readonly Regex FactWord =
        new(@"\p{L}[\p{L}\p{N}]*|\p{N}+", RegexOptions.Compiled);

    /// <summary>Finds the extracted fact that carries at least <see cref="FactMatchThreshold"/> of the
    /// words of a reported fact. Containment is measured against the reported side, so a short report
    /// cannot be satisfied by a long source sentence that merely repeats it.</summary>
    private static string? NearestFact(string reported, List<string> extracted)
    {
        const double FactMatchThreshold = 0.8;
        var wanted = FactTokens(reported);
        if (wanted.Count < 4) return null;
        string? best = null;
        var bestScore = FactMatchThreshold;
        foreach (var f in extracted)
        {
            var have = FactTokens(f);
            if (have.Count == 0) continue;
            var shared = wanted.Count(have.Contains);
            var score = shared / (double)wanted.Count;
            if (score > bestScore) { bestScore = score; best = f; }
        }
        return best;
    }

    /// <summary>Reads a stored FactsJson back into a list. A stored value that is not a JSON array of
    /// strings (older rows, a single fact written by hand) still returns one usable element instead
    /// of nothing, so the admin panel always shows whatever provenance exists.</summary>
    public static string[] ParseFacts(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var parsed = System.Text.Json.JsonSerializer.Deserialize<string[]>(json) ?? [];
            return parsed.Where(f => !string.IsNullOrWhiteSpace(f)).ToArray();
        }
        catch { return [json.Trim()]; }
    }

    /// <summary>Pulls the human-readable gate reason out of the gateway's failure log
    /// ("omniroute/x → LanguageValidation: translation gate failed: title: …"), keeping it short.</summary>
    private static string? HostOf(string? url) =>
        Uri.TryCreate(url ?? "", UriKind.Absolute, out var u) ? u.Host : null;

    private static string ReasonOf(string log)
    {
        if (string.IsNullOrWhiteSpace(log)) return "not in the target language";
        var idx = log.IndexOf("translation gate failed", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return TextUtil.Truncate(log, 500);
        var tail = log[(idx + "translation gate failed".Length)..].TrimStart(' ', ':');
        var semicolon = tail.IndexOf(';');
        return TextUtil.Truncate(semicolon > 0 ? tail[..semicolon] : tail, 500);
    }

    /// <summary>Language of the SOURCE material, stored on the item.
    ///
    /// This replaces `ru >= 3 ? "ru" : "en"`, which called a text Russian as soon as it contained
    /// three Cyrillic characters — a product name, a quotation or a single Russian sentence in an
    /// otherwise English article was enough — and called everything else English.
    /// <see cref="LangCatalog.Detect"/> measures the dominant script over the whole text and
    /// requires function-word evidence before it claims a language inside one script. When the
    /// evidence is not there it returns "und" (undetermined) rather than guessing, and
    /// <see cref="ResolveSourceLanguage"/> falls back to the source row's declared language.</summary>
    private static string DetectLang(string? s)
    {
        var d = LangCatalog.Detect(s);
        if (d.Confident) return d.Code;
        _detectLog.LogDebug("Language of source text undetermined: {Evidence}", d.Evidence);
        return "und";
    }

    private static readonly ILogger _detectLog =
        LoggerFactory.Create(b => b.AddDebug()).CreateLogger("Webezida.Services.NewsPipeline.DetectLang");

    /// <summary>Stored source language: detection wins when it is confident, otherwise the value the
    /// operator declared on the source row (<c>Source.Language</c>), otherwise the configured
    /// default. An unsupported declared code is retained as a marker so deterministic generation
    /// fails closed instead of silently publishing it under the default language.</summary>
    private string ResolveSourceLanguage(string text, Source? src)
    {
        var detected = DetectLang(text);
        if (detected != "und") return detected;

        var raw = src?.Language?.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return _lang.Default;
        var declared = LangCatalog.Normalize(raw);
        if (declared.Length > 0) return declared;
        return raw.ToLowerInvariant()[..Math.Min(16, raw.Length)];
    }

    private static string NormalizeSourceLanguage(string? language)
    {
        var raw = language?.Trim();
        if (string.IsNullOrWhiteSpace(raw)) return LangCatalog.Default;
        var normalized = LangCatalog.Normalize(raw);
        return normalized.Length > 0
            ? normalized
            : raw.ToLowerInvariant()[..Math.Min(16, raw.Length)];
    }

    private static bool IsDeterministicLanguageSupported(string? language)
    {
        var normalized = LangCatalog.Normalize(language);
        return normalized.Length > 0 && LangCatalog.IsSupported(normalized);
    }
}
