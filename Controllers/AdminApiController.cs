using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Webezida.Data;
using Webezida.Models;
using Webezida.Services;

namespace Webezida.Controllers;

[Authorize]
[ApiController]
[Route("api/admin")]
public class AdminApiController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly NewsPipeline _pipe;
    private readonly OpenCodeLifecycle _oclc;
    private readonly OmniRouteLifecycle _orlc;
    private readonly LlmGatewayChain _chain;
    private readonly ArticleExtractor _extractor;
    private readonly TranslationService _tr;
    private readonly AiEditService _ai;
    private readonly VersionHistoryService _versions;
    private readonly ImageService _images;
    private readonly ImageFinder _imageFinder;
    private readonly BackendSwitches _switches;
    private readonly IPromptBudgetService _budget;
    private readonly ITranslatedContentValidator _validator;
    private readonly ILogger<AdminApiController> _log;
    private readonly TargetLanguageResolver _lang;
    private readonly DomainProfileRegistry _profiles;
    private readonly IConfiguration _cfg;
    private readonly CollectorRunGate _collectorGate;

    // AI routes remain disabled until the operator explicitly enables the configured local agent.
    private bool DeterministicOnly => NewsroomRuntime.DeterministicOnly(_cfg);

    private IActionResult DeterministicBlocked(string operation) => Conflict(new
    {
        ok = false,
        code = "deterministic_only",
        operation,
        error = $"{operation} is disabled while DeterministicOnly=true; no AI service is available."
    });

    public AdminApiController(AppDbContext db, NewsPipeline pipe, OpenCodeLifecycle oclc,
        OmniRouteLifecycle orlc, LlmGatewayChain chain, ArticleExtractor extractor,
        TranslationService tr, AiEditService ai, VersionHistoryService versions,
        ImageService images, ImageFinder imageFinder, BackendSwitches switches, IPromptBudgetService budget,
        ITranslatedContentValidator validator, ILogger<AdminApiController> log,
        TargetLanguageResolver lang, DomainProfileRegistry profiles, IConfiguration cfg,
        CollectorRunGate collectorGate)
    {
        _db = db; _pipe = pipe; _oclc = oclc; _orlc = orlc; _chain = chain;
        _extractor = extractor; _tr = tr; _ai = ai; _versions = versions; _images = images; _imageFinder = imageFinder;
        _switches = switches; _budget = budget; _validator = validator; _log = log; _lang = lang;
        _profiles = profiles; _cfg = cfg; _collectorGate = collectorGate;
    }

    /// <summary>Diagnostic snapshot of the centralized prompt budget (TASK.md section 10).</summary>
    private object BudgetInfo()
    {
        var last = _budget.LastReport;
        return new
        {
            budgetChars = _budget.BudgetChars,
            hardMaxChars = _budget.HardMaxChars,
            lastInputChars = last?.FinalInputChars ?? 0,
            lastOperation = last?.Operation ?? "",
            lastModel = last?.Model ?? "",
            lastReport = last?.ToString() ?? "",
            recent = _budget.Recent.Take(8).Select(r => new
            {
                r.Operation, r.Model, r.SystemChars, r.UserChars, r.SourceChars, r.FactsChars,
                r.Budget, r.HardMax, r.FinalInputChars, r.Compacted, r.Sent
            }).ToList()
        };
    }

    public record ListQuery(string? q, string? status, string? category, string? source,
        string? sort, int page = 1, int pageSize = 30, bool? dup = null, bool? errors = null);

    /// <summary>Statuses that reached the ready news feed: everything else (New, Processing,
    /// TranslationFailed, Failed, Deferred) is hidden from the feed by default (spec section 10)
    /// and stays visible in the failures block or when the operator asks for all=1.</summary>
    private static readonly NewsStatus[] ReadyStatuses =
    {
        NewsStatus.Generated, NewsStatus.Review, NewsStatus.Approved,
        NewsStatus.PublishedManual, NewsStatus.Published
    };

    /// <summary>Query flags arrive as 1/0 from the admin UI checkboxes and as true/false from
    /// hand-made calls. Model binding of bool? only accepts the latter and answers HTTP 400 for
    /// "1", so the flags are parsed here instead.</summary>
    private static bool Flag(string? v) =>
        !string.IsNullOrWhiteSpace(v)
        && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "on" || v == "yes");

    private static bool? TriFlag(string? v) =>
        string.IsNullOrWhiteSpace(v) ? null : Flag(v);

    /// <summary>Sentinel for a content-type value that is present but not recognised, so the caller
    /// can answer 400 instead of quietly applying the documented default.</summary>
    private static readonly NewsContentType BadContentType = (NewsContentType)(-1);

    /// <summary>Parses a content-type filter/request. Null means "not stated" (caller decides the
    /// default); <see cref="BadContentType"/> means "stated and wrong".</summary>
    private static NewsContentType? ParseContentTypeOrNull(string? value) =>
        string.IsNullOrWhiteSpace(value) || value == "all" ? null
        : NewsContentTypes.TryParse(value, out var t) ? t : BadContentType;

    /// <summary>Written when a request states no content type at all. Kept as a named constant because
    /// two write paths apply it and a third one reports it.</summary>
    private const NewsContentType ContentTypeUnstated = NewsContentTypes.Default;

    /// <summary>Language written for a source row that states none. Matches the pre-existing behaviour
    /// of "en" and is deliberately NOT <see cref="LangCatalog.Default"/> ("ru"): that constant is the
    /// translation TARGET language, and borrowing it here would silently retype every English feed as
    /// Russian.</summary>
    private const string SourceLanguageUnstated = "en";

    /// <summary>The codes the API will accept for a source language, for the body of a rejection.</summary>
    private static readonly string[] SupportedLanguages =
        LangCatalog.Supported.Select(p => p.Code).ToArray();

    /// <summary>Language of a source row, validated against <see cref="LangCatalog.Supported"/>.
    ///
    /// The old line was <c>(x ?? "en") == "ru" ? "ru" : "en"</c>: every code the service can actually
    /// detect and translate except ru was silently stored as en, and a typo was indistinguishable from
    /// a deliberate choice. Collection routing reads this column, so a wrong value there silently drops
    /// a feed from the cycle. Absent is still a stated default (the caller applies it); present and
    /// unrecognised is an error the caller must surface, never substitute.</summary>
    private static string? SourceLanguageOrError(string? raw, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(raw)) return null; // not stated -> caller applies the default
        var code = LangCatalog.Normalize(raw);
        if (code.Length == 0)
        {
            error = $"unknown language '{raw.Trim()}'";
            return null;
        }
        return code;
    }

    /// <summary>Domain profile slug for a write request. Absent means "resolve from configuration";
    /// present and unknown is rejected, because a row that stores a slug nothing resolves is worse than
    /// one that stores nothing.</summary>
    private string? ProfileIdOrError(string? raw, out string? error)
    {
        error = null;
        var id = (raw ?? "").Trim();
        if (id.Length == 0) return null;
        if (!_profiles.TryGet(id, out _))
        {
            error = $"unknown domainProfileId '{id}'";
            return null;
        }
        return _profiles.Profiles.First(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)).Id;
    }

    // ---------- Track W1: content axis, domain profiles, status authority, collection routing ----------

    /// <summary>Every status with its label, whether it reaches the ready feed, and what each actor may
    /// do next. The admin UI builds its status filter and its buttons from this, so a status cannot be
    /// added to the enum and left unreachable in the panel.</summary>
    [HttpGet("news/statuses")]
    public IActionResult Statuses() => Ok(NewsStatusTransitions.ToAdmin());

    /// <summary>The configured domain profiles plus the selection rules. Read-only: profiles live in
    /// configuration, so this reports what the running instance resolved, it does not edit it.</summary>
    [HttpGet("domain-profiles")]
    public IActionResult DomainProfiles() => Ok(_profiles.ToAdmin());

    /// <summary>Which sources a collection cycle would touch, by name, under the configured route and
    /// optionally under an override. The <c>languages</c>/<c>contentTypes</c> query parameters replace
    /// the two configuration keys for this answer only — that is what makes "the filtered run picks a
    /// different set" observable instead of a claim about the query builder.</summary>
    [HttpGet("collect/route")]
    public async Task<IActionResult> CollectRoute(
        [FromQuery] string? languages = null, [FromQuery] string? contentTypes = null)
    {
        var configured = SourceRouteFilter.FromConfiguration(_cfg);
        var requested = new SourceRouteFilter(
            languages is null ? configured.Languages : SourceCollectionRouter.ParseFilter(languages),
            contentTypes is null ? configured.ContentTypes : SourceCollectionRouter.ParseFilter(contentTypes),
            [], []);
        var probe = new SourceRouteFilter(requested.Languages, requested.ContentTypes,
            SourceCollectionRouter.ParseTypes(requested.ContentTypes, out var bad), bad)
        { SourceNames = configured.SourceNames };

        var all = await _db.Sources.AsNoTracking().Where(s => s.Enabled).ToListAsync();
        var selected = SourceCollectionRouter.Select(all, probe);
        object Shape(Source s) => new
        {
            // The enum and its slug cannot both be called "contentType": System.Text.Json throws
            // SerializerPropertyNameConflict on the duplicate name and the whole endpoint 500s.
            s.Id, s.Name, s.Language, contentType = NewsContentTypes.Slug(s.ContentType),
            contentTypeValue = s.ContentType, s.DomainProfileId, s.Priority
        };
        return Ok(new
        {
            filter = probe.Describe(),
            usingConfiguredFilter = languages is null && contentTypes is null,
            configuredFilter = configured.Describe(),
            configured = new
            {
                languages = configured.Languages,
                contentTypes = configured.ContentTypes,
                sourceNames = configured.SourceNames,
                unrecognizedContentTypes = configured.UnrecognizedContentTypes
            },
            enabledCount = all.Count,
            selectedCount = selected.Count,
            selected = selected.Select(Shape).ToList(),
            selectedNames = selected.Select(s => s.Name).ToArray(),
            unselectedNames = all.Where(s => selected.All(x => x.Id != s.Id)).Select(s => s.Name).ToArray(),
            everySource = all.OrderBy(s => s.Priority).ThenBy(s => s.Id).Select(Shape).ToList()
        });
    }

    /// <summary>The one endpoint that sets a status. Every other status-changing route funnels into the
    /// same authority, so the legal-move table is enforced in exactly one place and an illegal move is
    /// answered with what the operator may do instead.</summary>
    public record StatusChangeDto(string? Status, string? Note = null);

    [HttpPost("news/{id:int}/status")]
    public async Task<IActionResult> SetStatus(int id, [FromBody] StatusChangeDto dto, CancellationToken ct)
    {
        if (!Enum.TryParse<NewsStatus>(dto.Status, true, out var to) || !Enum.IsDefined(to))
            return BadRequest(new { ok = false, error = $"unknown status '{dto.Status}'",
                valid = Enum.GetNames<NewsStatus>() });
        var n = await _db.NewsItems.FindAsync([id], ct);
        if (n == null) return NotFound();
        var from = n.Status;
        if (!NewsStatusTransitions.Apply(n, to, NewsStatusActor.Operator, out var error, dto.Note))
            return BadRequest(new
            {
                ok = false, error, from = from.ToString(), requested = to.ToString(),
                allowed = NewsStatusTransitions.Allowed(from, NewsStatusActor.Operator)
                    .Select(s => s.ToString()).ToArray()
            });
        n.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Admin set #{Id} status {From} -> {To}: {Reason}", id, from, to, n.StatusReason);
        return Ok(new
        {
            ok = true, from = from.ToString(), status = n.Status.ToString(),
            n.StatusActor, n.StatusReason,
            allowed = NewsStatusTransitions.Allowed(n.Status, NewsStatusActor.Operator)
                .Select(s => s.ToString()).ToArray()
        });
    }

    [HttpGet("news")]
    public async Task<IActionResult> List([FromQuery] string? q, [FromQuery] string? status,
        [FromQuery] string? category, [FromQuery] string? source, [FromQuery] string? sort,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 30,
        [FromQuery] string? dup = null, [FromQuery] string? errors = null,
        [FromQuery] string? ready = null, [FromQuery] string? all = null,
        [FromQuery] string? quality = null, [FromQuery] string? contentType = null)
    {
        page = Math.Clamp(page, 1, 1000);
        pageSize = Math.Clamp(pageSize, 5, 100);
        var query = _db.NewsItems.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(q))
        {
            q = q.Trim();
            query = query.Where(n => n.Title.Contains(q) || (n.GeneratedTitle ?? "").Contains(q) || n.NormalizedUrl.Contains(q));
        }
        if (Enum.TryParse<NewsStatus>(status, true, out var st))
            query = query.Where(n => n.Status == st);
        // Feed visibility: an explicit status wins; otherwise only ready items are listed, and
        // all=1 (or ready=false) opens the whole table for the operator.
        var wantReady = TriFlag(ready) ?? !Flag(all);
        if (wantReady && string.IsNullOrWhiteSpace(status))
            query = query.Where(n => ReadyStatuses.Contains(n.Status));
        if (!string.IsNullOrWhiteSpace(category) && category != "all")
            query = query.Where(n => n.Category == category);
        // Content-type filter. Strict on purpose: an unrecognised value is answered with 400 and the
        // list of valid ones instead of being folded into "news", because a filter that silently
        // shows the wrong material is worse than a filter that refuses to run.
        var typeFilter = ParseContentTypeOrNull(contentType);
        if (typeFilter == BadContentType)
            return BadRequest(new { ok = false, error = $"unknown contentType '{contentType}'",
                valid = NewsContentTypes.All.Select(NewsContentTypes.Slug).ToArray() });
        if (typeFilter is { } wanted) query = query.Where(n => n.ContentType == wanted);
        if (!string.IsNullOrWhiteSpace(source) && source != "all")
            query = query.Where(n => n.SourceName == source);
        if (Flag(dup)) query = query.Where(n => n.IsDuplicate);
        if (TriFlag(dup) == false) query = query.Where(n => !n.IsDuplicate);
        if (Flag(errors))
            query = query.Where(n => n.GenerationError != null || n.ExtractionError != null);
        // post quality gate (TASK.md section 17): quality=fail opens only the items the gate blocked,
        // quality=pass only the ones that may enter the ready feed
        if (!string.IsNullOrWhiteSpace(quality) && quality != "all")
        {
            if (Flag(quality)) query = query.Where(n => n.QualityStatus == "pass");
            else query = query.Where(n => n.QualityStatus != "pass");
        }

        query = sort switch
        {
            "old" => query.OrderBy(n => n.FetchedAt),
            "published" => query.OrderByDescending(n => n.PublishedAt),
            _ => query.OrderByDescending(n => n.FetchedAt),
        };
        var total = await query.CountAsync();
        var items = await query.Skip((page - 1) * pageSize).Take(pageSize)
            .Select(n => new
            {
                n.Id, n.Title, n.SourceName, n.Category, n.CategoryReason, n.CategoryScore, n.CategoryConfidence, n.Language,
                contentType = n.ContentType.ToString(), n.DomainProfileId,
                status = n.Status.ToString(), n.StatusActor, n.StatusReason,
                n.PublishedAt, n.FetchedAt, n.GeneratedAt,
                n.IsDuplicate, n.DuplicateOfId, n.DuplicateScore,
                n.GeneratedTitle, hasDraft = n.GeneratedBody != null,
                n.GenerationError, n.ExtractionError, n.Confidence, n.ValidationStatus,
                n.ImageUrl, clusterCount = n.LinkedSources.Count,
                n.CanonicalUrl,
                n.TranslationGateResult, n.MixedLanguage,
                n.QualityStatus, n.QualityScore
            }).ToListAsync();
        var sources = await _db.NewsItems.AsNoTracking().Select(n => n.SourceName).Distinct().OrderBy(s => s).ToListAsync();
        return Ok(new
        {
            total, page, pageSize, items, sources,
            deterministicOnly = DeterministicOnly,
            readyOnly = wantReady && string.IsNullOrWhiteSpace(status),
            readyStatuses = ReadyStatuses.Select(s => s.ToString()).ToArray()
        });
    }

    [HttpGet("news/{id:int}")]
    public async Task<IActionResult> Get(int id)
    {
        var n = await _db.NewsItems.Include(x => x.LinkedSources).Include(x => x.Generations.OrderByDescending(g => g.CreatedAt))
            .AsSplitQuery().AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (n == null) return NotFound();
        object? dupOf = null;
        if (n.DuplicateOfId != null)
            dupOf = await _db.NewsItems.Where(x => x.Id == n.DuplicateOfId).Select(x => new { x.Id, x.Title }).FirstOrDefaultAsync();
        var dups = await _db.NewsItems.Where(x => x.DuplicateOfId == id).Select(x => new { x.Id, x.Title, x.SourceName }).ToListAsync();
        var images = await _db.Set<NewsImage>().Where(x => x.NewsItemId == id).OrderByDescending(x => x.CreatedAt).AsNoTracking()
            .Select(x => new { x.Id, x.Kind, x.LocalPath, x.SourceUrl, x.Width, x.Height, x.Status }).ToListAsync();
        return Ok(new
        {
            deterministicOnly = DeterministicOnly,
            n.Id, n.Title, n.SourceName, n.Category, n.CategoryReason, n.CategoryScore, n.CategoryConfidence, n.Language,
            contentType = n.ContentType.ToString(), n.DomainProfileId,
            status = n.Status.ToString(), n.StatusActor, n.StatusReason,
            n.PublishedAt, n.FetchedAt, n.GeneratedAt, n.CanonicalUrl, n.NormalizedUrl,
            n.RawDescription, n.ExtractedText, n.ImageUrl, n.Tags,
            n.GeneratedTitle, n.GeneratedLead, n.GeneratedSummary, n.GeneratedLanguage, n.GeneratedBody,
            n.OriginalImageUrl, localImage = n.LocalImagePath, n.ImageSource, n.ImageStatus,
            n.ImageWidth, n.ImageHeight, n.SelectedImagePath,
            // headline options (TASK.md sections 3/16) + post quality report (sections 17-18)
            titleVariants = ParseVariants(n.TitleVariantsJson),
            n.SelectedTitleIndex,
            quality = NewsPipeline.ReadQualityReport(n).ToAdmin(),
            n.QualityStatus, n.QualityScore,
            n.IsDuplicate, n.DuplicateOfId, dupOf, duplicates = dups, n.DuplicateScore,
            n.GenerationError, n.ExtractionError, n.GenerationModel, n.Confidence, n.ValidationStatus,
            // translation quality gate diagnostics (spec section 13/14)
            translation = new
            {
                result = string.IsNullOrWhiteSpace(n.TranslationGateResult) ? "unknown" : n.TranslationGateResult,
                language = n.GeneratedLanguage ?? "",
                mixed = n.MixedLanguage,
                titleScore = n.TitleLanguageScore,
                leadScore = n.LeadLanguageScore,
                bodyScore = n.BodyLanguageScore,
                reason = n.TranslationGateReason
            },
            n.ReviewedAt, n.ReviewNote, n.CreatedAt, n.UpdatedAt,
            factCheck = string.IsNullOrWhiteSpace(n.FactCheckJson)
                ? null : System.Text.Json.JsonSerializer.Deserialize<FactCheckReport>(n.FactCheckJson),
            linkedSources = n.LinkedSources.Select(s => new { s.SourceName, s.SourceUrl, s.Title, s.PublishedAt }),
            generations = n.Generations.Select(g => new { g.Id, g.Title, g.Model, g.PromptVersion, g.ValidationStatus, g.CreatedAt, g.IsActive, g.Error, g.Summary, g.Language }),
            // Parsed, not raw: the stored FactsJson is a JSON array, and handing that string to the UI
            // made the operator read ["TSMC \u0437\u0430\u0431\u0438\u0442\u0430..."] instead of the facts.
            activeFacts = NewsPipeline.ParseFacts(
                n.Generations.Where(g => g.IsActive).Select(g => g.FactsJson).FirstOrDefault()),
            activeImagePrompt = n.Generations.Where(g => g.IsActive).Select(g => g.ImagePromptJson).FirstOrDefault(),
            images
        });
    }

    public record UpdateDto(string? GeneratedTitle, string? GeneratedLead, string? GeneratedBody,
        string? Category, string? Tags, string? ReviewNote, string? ContentType);

    [HttpPut("news/{id:int}")]
    public async Task<IActionResult> Update(int id, [FromBody] UpdateDto dto, CancellationToken ct)
    {
        // Generations must be loaded: ApplyQuality reads the active draft's verified facts from
        // item.Generations, and lazy loading is off — without Include the gate sees zero facts and
        // fails every manual edit with "no verified facts are attached to this draft".
        var n = await _db.NewsItems.Include(x => x.Generations).FirstOrDefaultAsync(x => x.Id == id);
        if (n == null) return NotFound();
        // A manual edit is a published text too: strip attribution on the way in, so no version can
        // reintroduce it (TASK.md).
        var names = AttributionSanitizer.NamesFor(n.SourceName, n.CanonicalUrl);
        // Title and body carry the substance: a null OR blank value means "not supplied",
        // so a stray empty field can never wipe a generated draft (spec section 13/14).
        if (!string.IsNullOrWhiteSpace(dto.GeneratedTitle))
            n.GeneratedTitle = TextUtil.Truncate(AttributionSanitizer.Clean(dto.GeneratedTitle, names), 500);
        if (dto.GeneratedLead != null) n.GeneratedLead = AttributionSanitizer.Clean(dto.GeneratedLead, names);
        if (!string.IsNullOrWhiteSpace(dto.GeneratedBody)) n.GeneratedBody = AttributionSanitizer.Clean(dto.GeneratedBody, names);
        if (dto.Category != null)
        {
            n.Category = NewsCategories.Normalize(dto.Category);
            n.CategoryReason = "operator override";
            n.CategoryScore = 0;
            n.CategoryConfidence = 1;
        }
        if (dto.Tags != null) n.Tags = string.Join(",", dto.Tags.Split(',').Select(t => t.Trim().ToLowerInvariant()).Where(t => t != "").Take(10));
        if (dto.ReviewNote != null) n.ReviewNote = dto.ReviewNote.Trim()[..Math.Min(1000, dto.ReviewNote.Trim().Length)];
        // Content type is a strict enum: an unknown value is rejected rather than silently folded
        // into the default, because a mis-typed type would scope dedupe and routing wrongly.
        if (dto.ContentType is not null)
        {
            var contentType = ParseContentTypeOrNull(dto.ContentType);
            if (contentType == BadContentType)
                return BadRequest(new { error = $"unknown contentType '{dto.ContentType}'", allowed = NewsContentTypes.All.Select(t => t.ToString()).ToArray() });
            n.ContentType = contentType!.Value;
        }
        n.UpdatedAt = DateTime.UtcNow;
        if (n.Status is NewsStatus.New or NewsStatus.Processing && n.GeneratedBody != null)
            MoveTo(n, NewsStatus.Review, "operator edited the text; there is a draft to review");
        // the edited text is a new candidate: re-run the post quality gate (TASK.md section 17)
        var quality = NewsPipeline.ApplyQuality(n, NewsPipeline.TranslationGateResultFor(n), n.ValidationStatus);
        NewsPipeline.ReconcileQualityStatus(n);
        // manual edit is a version too (spec section 14): nothing is overwritten without undo
        var versionId = await _versions.AppendAsync(n, VersionHistoryService.ManualVersion, "manual", ct: default);
        // AppendAsync deliberately does not save when the text is identical to the active version.
        // Without this save a category, tag or review-note edit would answer "ok" and vanish.
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Admin edited #{Id} (version {V}, quality {Q})", id, versionId, n.QualityStatus);
        return Ok(new
        {
            ok = true, status = n.Status.ToString(), versionId,
            quality = quality.ToAdmin(), qualityStatus = n.QualityStatus
        });
    }

    public record SelectTitleDto(int Index);

    /// <summary>Pick one of the already generated headline options (TASK.md sections 3, 16).
    /// PURE DATABASE WRITE — the three variants already exist, so this never calls the LLM again
    /// (section 3: "don't send it back to the LLM if you already have three variants").
    /// The choice is recorded in version history like any other accepted change.</summary>
    [HttpPost("news/{id:int}/titles/select")]
    public async Task<IActionResult> SelectTitle(int id, [FromBody] SelectTitleDto dto, CancellationToken ct)
    {
        var n = await _db.NewsItems.Include(x => x.Generations).FirstOrDefaultAsync(x => x.Id == id, ct);
        if (n == null) return NotFound();
        var variants = ParseVariants(n.TitleVariantsJson);
        if (variants.Length == 0)
            return BadRequest(new { ok = false, error = "this item has no headline options" });
        if (dto.Index < 0 || dto.Index >= variants.Length)
            return BadRequest(new { ok = false, error = $"index must be 0..{variants.Length - 1}" });

        var names = AttributionSanitizer.NamesFor(n.SourceName, n.CanonicalUrl);
        var chosen = TextUtil.Truncate(AttributionSanitizer.Clean(variants[dto.Index], names), 500);
        if (string.IsNullOrWhiteSpace(chosen))
            return BadRequest(new { ok = false, error = "chosen headline became empty after cleanup" });

        n.GeneratedTitle = chosen;
        n.SelectedTitleIndex = dto.Index;
        n.UpdatedAt = DateTime.UtcNow;
        // keep the list consistent: the used headline is always reachable as an option
        if (!variants.Contains(chosen, StringComparer.Ordinal))
            n.TitleVariantsJson = System.Text.Json.JsonSerializer.Serialize(
                variants.Select((v, i) => i == dto.Index ? chosen : v).Take(3).ToArray());
        var quality = NewsPipeline.ApplyQuality(n, NewsPipeline.TranslationGateResultFor(n), n.ValidationStatus);
        NewsPipeline.ReconcileQualityStatus(n);
        var versionId = await _versions.AppendAsync(n, "title-select-v1", "operator", ct);
        // AppendAsync does not save when the headline is already the active one; without this the
        // choice index and the fresh quality verdict would be answered and then thrown away.
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Title option {Idx} chosen for #{Id} -> version {V}", dto.Index + 1, id, versionId);
        return Ok(new
        {
            ok = true, selectedTitleIndex = dto.Index, title = n.GeneratedTitle,
            versionId, status = n.Status.ToString(), quality = quality.ToAdmin()
        });
    }

    /// <summary>Reads the stored headline options; malformed JSON degrades to "no options" instead of
    /// throwing, so a legacy row can still be edited normally.</summary>
    private static string[] ParseVariants(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var arr = System.Text.Json.JsonSerializer.Deserialize<string[]>(json) ?? [];
            return arr.Select(v => (v ?? "").Trim()).Where(v => v.Length > 0).Take(3).ToArray();
        }
        catch { return []; }
    }

    // ---------- AI content editor (TASK.md sections 13-15) ----------

    [HttpGet("ai/operations")]
    public IActionResult AiOperations()
    {
        if (DeterministicOnly)
            return Ok(new
            {
                enabled = false,
                deterministicOnly = true,
                reason = "AI operations are disabled while DeterministicOnly=true.",
                operations = Array.Empty<object>()
            });

        return Ok(new
        {
            enabled = true,
            deterministicOnly = false,
            // ValueTuple would serialize as {} with the default field-less options, so map explicitly
            operations = AiEditOperations.All.Select(x => new { id = x.Id, label = x.Label })
        });
    }

    public record AiEditDto(string? Operation, string? Instruction, string? Title, string? Lead, string? Body,
        string? Tags, string[]? TitleVariants = null);

    /// <summary>Generate → Preview. Writes nothing: the operator inspects and then Accepts or Rejects.</summary>
    [HttpPost("news/{id:int}/ai/preview")]
    public async Task<IActionResult> AiPreview(int id, [FromBody] AiEditDto dto, CancellationToken ct)
    {
        if (DeterministicOnly) return DeterministicBlocked("AI preview");
        var n = await _db.NewsItems.Include(x => x.Generations).FirstOrDefaultAsync(x => x.Id == id, ct);
        if (n == null) return NotFound();
        if (!_switches.LlmEnabled)
            return Ok(new { ok = false, error = BackendSwitches.LlmOffMessage });
        var p = await _ai.PreviewAsync(n, dto.Operation ?? "", dto.Instruction, ct);
        if (!p.Ok) return Ok(new { ok = false, error = p.Error, operation = p.Operation });
        return Ok(new
        {
            ok = true, operation = p.Operation, label = AiEditOperations.Label(p.Operation),
            title = p.Title, lead = p.Lead, body = p.Body, tags = p.Tags,
            // headline options (TASK.md section 3): the operator picks one, no second LLM call
            titleVariants = p.TitleVariants,
            model = p.Model, note = p.Note
        });
    }

    /// <summary>Accept a preview: the accepted text becomes a NEW active version (undo = restore).</summary>
    [HttpPost("news/{id:int}/ai/accept")]
    public async Task<IActionResult> AiAccept(int id, [FromBody] AiEditDto dto, CancellationToken ct)
    {
        if (DeterministicOnly) return DeterministicBlocked("AI accept");
        var n = await _db.NewsItems.Include(x => x.Generations).FirstOrDefaultAsync(x => x.Id == id, ct);
        if (n == null) return NotFound();
        var op = dto.Operation ?? "";
        if (!AiEditOperations.IsTextOperation(op))
            return BadRequest(new { ok = false, error = "unknown operation" });
        // Accepted AI text is published text: strip attribution on the way in, so no operation
        // (rewrite, improve, translate, summary) can reintroduce it (TASK.md).
        var names = AttributionSanitizer.NamesFor(n.SourceName, n.CanonicalUrl);

        // titleOptions changes NOTHING but the headline option list: the text stays exactly as it is,
        // and the operator picks the option with [Use Title 1/2/3] — a pure database write, no LLM
        // round-trip (TASK.md section 3).
        if (op == AiEditOperations.TitleOptions)
        {
            var opts = (dto.TitleVariants ?? [])
                .Select(v => TextUtil.Truncate(AttributionSanitizer.Clean(v ?? "", names).Trim(), 200))
                .Where(v => v.Length >= 8)
                .Distinct(StringComparer.Ordinal)
                .Take(3)
                .ToArray();
            if (opts.Length == 0)
                return BadRequest(new { ok = false, error = "no headline options in the request" });
            n.TitleVariantsJson = System.Text.Json.JsonSerializer.Serialize(opts);
            n.SelectedTitleIndex = opts.ToList().IndexOf(n.GeneratedTitle ?? "");
            if (n.SelectedTitleIndex < 0)
            {
                // the current headline is not among the new options: make it the first one
                n.SelectedTitleIndex = 0;
                n.GeneratedTitle = opts[0];
            }
            n.UpdatedAt = DateTime.UtcNow;
            var q = NewsPipeline.ApplyQuality(n, NewsPipeline.TranslationGateResultFor(n), n.ValidationStatus);
            NewsPipeline.ReconcileQualityStatus(n);
            var vId = await _versions.AppendAsync(n, $"ai-{op}-v1",
                string.IsNullOrWhiteSpace(n.GenerationModel) ? "ai-editor" : n.GenerationModel!, ct);
            await _db.SaveChangesAsync(ct);
            return Ok(new
            {
                ok = true, versionId = vId, status = n.Status.ToString(),
                titleVariants = opts, selectedTitleIndex = n.SelectedTitleIndex,
                quality = q.ToAdmin(), qualityStatus = n.QualityStatus
            });
        }

        var title = AttributionSanitizer.Clean(dto.Title ?? "", names);
        var lead = dto.Lead == null ? null : AttributionSanitizer.Clean(dto.Lead, names);
        var body = AttributionSanitizer.Clean(dto.Body ?? "", names);
        if (body.Length == 0) return BadRequest(new { ok = false, error = "empty body" });

        n.GeneratedTitle = TextUtil.Truncate(title.Length > 0 ? title : n.GeneratedTitle ?? n.Title, 512);
        n.GeneratedLead = lead ?? n.GeneratedLead;
        n.GeneratedBody = body;
        if (!string.IsNullOrWhiteSpace(dto.Tags))
            n.Tags = string.Join(",", dto.Tags.Split(',').Select(t => t.Trim().ToLowerInvariant())
                .Where(t => t != "").Take(10));
        n.GeneratedAt = DateTime.UtcNow;
        n.UpdatedAt = DateTime.UtcNow;
        if (op == AiEditOperations.Translate) n.GeneratedLanguage = "ru";
        if (n.Status is NewsStatus.New or NewsStatus.Processing or NewsStatus.Generated)
            MoveTo(n, NewsStatus.Review, $"operator accepted AI edit '{op}'; there is a draft to review");
        // an accepted AI edit changes the text, so the post quality gate runs again (section 17)
        var quality = NewsPipeline.ApplyQuality(n, NewsPipeline.TranslationGateResultFor(n), n.ValidationStatus);
        NewsPipeline.ReconcileQualityStatus(n);
        var versionId = await _versions.AppendAsync(n, $"ai-{op}-v1",
            string.IsNullOrWhiteSpace(n.GenerationModel) ? "ai-editor" : n.GenerationModel!, ct);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("AI edit accepted: {Op} on #{Id} -> version {V} (quality {Q})", op, id, versionId, n.QualityStatus);
        return Ok(new
        {
            ok = true, versionId, status = n.Status.ToString(),
            quality = quality.ToAdmin(), qualityStatus = n.QualityStatus
        });
    }

    [HttpPost("news/{id:int}/ai/fact-check")]
    public async Task<IActionResult> AiFactCheck(int id, CancellationToken ct)
    {
        if (DeterministicOnly) return DeterministicBlocked("AI fact-check");
        var n = await _db.NewsItems.Include(x => x.Generations).FirstOrDefaultAsync(x => x.Id == id, ct);
        if (n == null) return NotFound();
        if (n.GeneratedBody == null)
            return Ok(new { ok = false, error = "no draft to check — generate or accept a version first" });
        var report = await _ai.FactCheckAsync(n, ct);
        n.FactCheckJson = System.Text.Json.JsonSerializer.Serialize(report);
        n.FactCheckAt = report.At;
        n.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(new
        {
            ok = true, report.At, report.Model, report.LlmUsed, report.WarningCount,
            report.Warnings, report.Disclaimer
        });
    }

    [HttpGet("news/{id:int}/versions")]
    public async Task<IActionResult> Versions(int id, CancellationToken ct)
        => Ok(new { versions = await _versions.ListAsync(id, ct) });

    [HttpPost("news/{id:int}/versions/{postId:int}/restore")]
    public async Task<IActionResult> RestoreVersion(int id, int postId, CancellationToken ct)
    {
        var (ok, err, version) = await _versions.RestoreAsync(id, postId, ct);
        if (!ok) return BadRequest(new { ok = false, error = err });
        return Ok(new { ok = true, version });
    }

    [HttpPost("news/{id:int}/generate")]
    public async Task<IActionResult> Generate(int id, CancellationToken ct)
    {
        try
        {
            var draft = await _pipe.GenerateForItemAsync(id, ct);
            // headline options + the post quality verdict travel with the answer, so a caller can
            // see the three variants and why an item was blocked without a second request
            var n = await _db.NewsItems.AsNoTracking().FirstAsync(x => x.Id == id, ct);
            return Ok(new
            {
                ok = true,
                draft = new
                {
                    draft.Title, draft.Lead, draft.Body, draft.Model, draft.ValidationStatus, draft.Error,
                    titleVariants = draft.TitleVariants
                },
                quality = NewsPipeline.ReadQualityReport(n).ToAdmin(),
                status = n.Status.ToString(),
                qualityStatus = n.QualityStatus
            });
        }
        catch (Exception ex)
        {
            return BadRequest(new { ok = false, error = ex.Message });
        }
    }

    public record StatusDto(string? Note);

    [HttpPost("news/{id:int}/approve")]
    public async Task<IActionResult> Approve(int id, [FromBody] StatusDto? dto)
    {
        var n = await _db.NewsItems.FindAsync(id);
        if (n == null) return NotFound();
        if (string.IsNullOrWhiteSpace(n.GeneratedBody)) return BadRequest(new { ok = false, error = "no draft to approve" });
        if (!Approve(n, "approved by operator")) return Refused(n, NewsStatus.Approved);
        n.ReviewedAt = DateTime.UtcNow;
        if (dto?.Note != null) n.ReviewNote = dto.Note[..Math.Min(1000, dto.Note.Length)];
        await _db.SaveChangesAsync();
        _log.LogInformation("Admin approved #{Id}", id);
        return Ok(new { ok = true, status = n.Status.ToString() });
    }

    [HttpPost("news/{id:int}/reject")]
    public async Task<IActionResult> Reject(int id, [FromBody] StatusDto? dto)
    {
        var n = await _db.NewsItems.FindAsync(id);
        if (n == null) return NotFound();
        if (!Approve(n, NewsStatus.Rejected, "rejected by operator")) return Refused(n, NewsStatus.Rejected);
        n.ReviewedAt = DateTime.UtcNow;
        if (dto?.Note != null) n.ReviewNote = dto.Note[..Math.Min(1000, dto.Note.Length)];
        await _db.SaveChangesAsync();
        return Ok(new { ok = true, status = n.Status.ToString() });
    }

    [HttpPost("news/{id:int}/publish-manual")]
    public async Task<IActionResult> PublishManual(int id)
    {
        var n = await _db.NewsItems.FindAsync(id);
        if (n == null) return NotFound();
        if (n.Status != NewsStatus.Approved)
            return BadRequest(new { ok = false, error = "approve first (manual publish mark requires Approved)" });
        if (!Approve(n, NewsStatus.PublishedManual, "operator confirmed it was published outside Webezida"))
            return Refused(n, NewsStatus.PublishedManual);
        n.ReviewedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        return Ok(new { ok = true, status = n.Status.ToString() });
    }

    [HttpPost("news/{id:int}/reopen")]
    public async Task<IActionResult> Reopen(int id)
    {
        var n = await _db.NewsItems.FindAsync(id);
        if (n == null) return NotFound();
        if (!Approve(n, n.GeneratedBody != null ? NewsStatus.Review : NewsStatus.New, "reopened by operator"))
            return Refused(n, NewsStatus.Review);
        await _db.SaveChangesAsync();
        return Ok(new { ok = true, status = n.Status.ToString() });
    }

    /// <summary>One place where the controller's own status actions are applied, so none of them can
    /// drift from the table. A refusal is returned, not thrown: the panel shows the error and the row
    /// keeps its state.</summary>
    private bool Approve(NewsItem n, NewsStatus to, string? reason = null) =>
        NewsStatusTransitions.Apply(n, to, NewsStatusActor.Operator, out var error, reason ?? "approved by operator")
            || LogRefusal(n, to, error);

    private bool Approve(NewsItem n, string reason) => Approve(n, NewsStatus.Approved, reason);

    /// <summary>Status move for a route that is NOT the status endpoint — an edit, an accepted AI
    /// rewrite, a translation, a gate recheck. These routes change the TEXT, and the text change implies
    /// a move to Review; going through the authority means the legal-move table cannot be bypassed by a
    /// second entry point. A refusal is logged, not thrown: the text change these routes made is still
    /// valid, and the item keeps the state it had.</summary>
    private bool MoveTo(NewsItem n, NewsStatus to, string reason) =>
        NewsStatusTransitions.Apply(n, to, NewsStatusActor.Operator, out var error, reason)
            || LogRefusal(n, to, error);

    private bool LogRefusal(NewsItem n, NewsStatus to, string error)
    {
        _log.LogWarning("Admin status move refused for #{Id}: {Err}", n.Id, error);
        return false;
    }

    /// <summary>400 body for a refused move: what was asked, and what is allowed instead.</summary>
    private IActionResult Refused(NewsItem n, NewsStatus to) => BadRequest(new
    {
        ok = false, from = n.Status.ToString(), requested = to.ToString(),
        error = NewsStatusTransitions.Explain(n.Status, to, NewsStatusActor.Operator),
        allowed = NewsStatusTransitions.Allowed(n.Status, NewsStatusActor.Operator)
            .Select(s => s.ToString()).ToArray()
    });

    /// <summary>Deleting the CANONICAL row of a cluster orphans every row that pointed at it. Clearing
    /// DuplicateOfId/IsDuplicate is only half the fix: a child that still sat in the
    /// <see cref="NewsStatus.Duplicate"/> status would claim to be a duplicate of nothing, in a state
    /// the pipeline may never write and cannot leave (its pipeline target list is empty), so only an
    /// operator could ever recover it. The status is reconciled here through the authority, as the
    /// operator actor, to the same destination the pipeline's own rollback uses: Review when there is a
    /// draft to review, New otherwise.</summary>
    [HttpDelete("news/{id:int}")]
    public async Task<IActionResult> Delete(int id)
    {
        var n = await _db.NewsItems.Include(x => x.LinkedSources).FirstOrDefaultAsync(x => x.Id == id);
        if (n == null) return NotFound();
        // re-link duplicates pointing here
        var children = await _db.NewsItems.Where(x => x.DuplicateOfId == id).ToListAsync();
        foreach (var c in children)
        {
            c.DuplicateOfId = null;
            c.IsDuplicate = false;
            c.UpdatedAt = DateTime.UtcNow; // the admin poll reads UpdatedAt; an unflagged change is invisible
            if (c.Status == NewsStatus.Duplicate)
                MoveTo(c, !string.IsNullOrWhiteSpace(c.GeneratedBody) ? NewsStatus.Review : NewsStatus.New,
                    $"canonical #{id} deleted; the row is no longer a duplicate");
        }
        _db.NewsItems.Remove(n);
        await _db.SaveChangesAsync();
        return Ok(new
        {
            ok = true,
            unlinked = children.Count,
            reconciled = children.Count(c => c.Status is NewsStatus.New or NewsStatus.Review)
        });
    }

    [HttpGet("diagnostics/extraction-check")]
    public IActionResult ExtractionCheck()
    {
        // regression test (spec section 8): two different articles must yield different extractions
        const string titleA = "NVIDIA delays RTX 5090 supply to gaming market";
        var htmlA = "<html><body><article>"
            + "<p>NVIDIA confirmed that RTX 5090 supply for the gaming market will be delayed by several weeks due to component shortages.</p>"
            + "<p>The company said gaming demand exceeded forecasts, and priority was temporarily given to data center orders.</p>"
            + "<p>Retailers report empty shelves, and the recommended price no longer matches street prices in many regions.</p>"
            + "<p>Analysts expect RTX 5090 availability to stabilize closer to the end of the quarter.</p>"
            + "<p>NVIDIA promised weekly restocks and urged gamers not to overpay scalpers while supply recovers.</p>"
            + "</article></body></html>";
        const string titleB = "Hollow Knight Silksong patch fixes boss difficulty";
        var htmlB = "<html><body><article>"
            + "<p>Team Cherry released a Hollow Knight Silksong patch that rebalances several difficult boss encounters.</p>"
            + "<p>Players complained that one boss fight spiked in difficulty compared to the rest of the area.</p>"
            + "<p>The patch also fixes a save-corruption bug reported after long sessions in the citadel zone.</p>"
            + "<p>Silksong fans praised the quick response, though some miss the original brutal challenge.</p>"
            + "<p>The update is available now on all platforms with a download size under one gigabyte.</p>"
            + "</article></body></html>";
        var docA = new HtmlAgilityPack.HtmlDocument(); docA.LoadHtml(htmlA);
        var docB = new HtmlAgilityPack.HtmlDocument(); docB.LoadHtml(htmlB);
        var (textA, _, _) = _extractor.ParseDocument(docA, new Uri("https://example.com/gpu-news"));
        var (textB, _, _) = _extractor.ParseDocument(docB, new Uri("https://example.com/silksong-patch"));
        var (qa, ra) = ExtractionQuality.Assess(titleA, textA, "https://example.com/gpu-news");
        var (qb, rb) = ExtractionQuality.Assess(titleB, textB, "https://example.com/silksong-patch");
        var pass = textA != textB && qa == QualityResult.Success && qb == QualityResult.Success;
        return Ok(new
        {
            aLen = textA.Length, bLen = textB.Length, equal = textA == textB,
            aQuality = qa.ToString(), aReason = ra, bQuality = qb.ToString(), bReason = rb, pass
        });
    }

    /// <summary>Shows the fact board the pipeline would hand to the model for a stored article, computed
    /// live from the extracted text. This is the answer to "why did generation fail with no verified
    /// facts?" — the board is the input, and until now it could only be seen after a draft existed.</summary>
    [HttpGet("diagnostics/fact-board/{id:int}")]
    public async Task<IActionResult> FactBoard(int id, CancellationToken ct)
    {
        var n = await _db.NewsItems.AsNoTracking().Include(x => x.Generations)
            .FirstOrDefaultAsync(x => x.Id == id, ct);
        if (n == null) return NotFound();
        var facts = FactExtractor.Extract(n.Title, n.ExtractedText);
        return Ok(new
        {
            id = n.Id,
            sourceName = n.SourceName,
            status = n.Status.ToString(),
            title = n.Title,
            textLength = (n.ExtractedText ?? "").Length,
            count = facts.Count,
            facts,
            // stored facts of the last active draft, next to the fresh board: the admin can see
            // whether the two disagree, which is the usual cause of a stale or empty provenance list.
            storedFacts = n.Generations.Count == 0 ? null : NewsPipeline.ParseFacts(n.Generations.FirstOrDefault()?.FactsJson)
        });
    }

    [HttpGet("updates")]
    public async Task<IActionResult> Updates([FromQuery] string? since, CancellationToken ct)
    {
        // light polling feed for admin auto-update (spec section 1): only rows changed since <since>
        DateTime sinceUtc = DateTime.UtcNow.AddMinutes(-1);
        if (!string.IsNullOrWhiteSpace(since) && DateTime.TryParse(since, out var parsed))
            sinceUtc = parsed.Kind == DateTimeKind.Utc ? parsed : parsed.ToUniversalTime();
        if (sinceUtc < DateTime.UtcNow.AddHours(-1)) sinceUtc = DateTime.UtcNow.AddHours(-1);
        var changed = await _db.NewsItems.AsNoTracking()
            .Where(n => n.UpdatedAt >= sinceUtc)
            .OrderByDescending(n => n.UpdatedAt).Take(100)
            .Select(n => new
            {
                n.Id, n.Title, status = n.Status.ToString(), n.Category, n.SourceName,
                contentType = n.ContentType.ToString(), n.DomainProfileId,
                n.UpdatedAt, n.GeneratedAt, hasDraft = n.GeneratedBody != null,
                hasErrors = n.GenerationError != null || n.ExtractionError != null,
                n.IsDuplicate, n.DuplicateOfId
            }).ToListAsync(ct);
        var byStatus = await _db.NewsItems.GroupBy(n => n.Status)
            .Select(g => new { status = g.Key.ToString(), count = g.Count() }).ToListAsync(ct);
        var failures = await _db.NewsItems.CountAsync(
            n => n.GenerationError != null || n.ExtractionError != null, ct);
        // root-cause breakdown of those failures (diagnostic only, no state change)
        var failureRows = await _db.NewsItems.AsNoTracking()
            .Where(n => (n.GenerationError != null && n.GenerationError != "")
                     || (n.ExtractionError != null && n.ExtractionError != ""))
            .Select(n => new { n.GenerationError, n.ExtractionError })
            .ToListAsync(ct);
        var failureGroups = FailureClassifier
            .Aggregate(failureRows.Select(r => (r.GenerationError, r.ExtractionError)))
            .Where(kv => kv.Value > 0)
            .Select(kv => new { group = kv.Key, label = FailureClassifier.Labels[kv.Key], count = kv.Value })
            .ToList();
        var lastCollection = await _db.Sources.MaxAsync(s => (DateTime?)s.LastFetchedAt, ct);
        // sources touched since the last poll (spec section 1: "new sources" must be visible)
        var sourceRows = await _db.Sources.AsNoTracking()
            .Where(s => s.LastFetchedAt != null && s.LastFetchedAt >= sinceUtc)
            .OrderByDescending(s => s.LastFetchedAt).Take(30)
            .Select(s => new { s.Id, s.Name, s.LastFetchedAt, s.LastStatus, s.LastItemCount, s.LastError })
            .ToListAsync(ct);
        var newSourceIds = sourceRows
            .Where(s => s.LastItemCount > 0)
            .Select(s => s.Id).ToList();
        return Ok(new
        {
            now = DateTime.UtcNow, changed, changedCount = changed.Count,
            byStatus, failures, failureGroups, lastCollection,
            sources = sourceRows, newSourceIds, newSourceCount = newSourceIds.Count
        });
    }

    /// <summary>Failures grouped by root cause, with a few real examples per group
    /// (TASK.md final verification item 3). Read-only.</summary>
    [HttpGet("failures")]
    public async Task<IActionResult> FailureGroups(
        [FromQuery] int? examples = 3, [FromQuery] string? group = null, CancellationToken ct = default)
    {
        var take = Math.Clamp(examples ?? 3, 1, 20);
        var rows = await _db.NewsItems.AsNoTracking()
            .Where(n => (n.GenerationError != null && n.GenerationError != "")
                     || (n.ExtractionError != null && n.ExtractionError != ""))
            .OrderByDescending(n => n.UpdatedAt)
            .Select(n => new
            {
                n.Id, n.Title, status = n.Status.ToString(), n.SourceName,
                n.GenerationError, n.ExtractionError, n.UpdatedAt
            })
            .ToListAsync(ct);

        var grouped = rows
            .GroupBy(n => FailureClassifier.Group(n.GenerationError, n.ExtractionError))
            .Where(g => group == null || g.Key == group)
            .Select(g => new
            {
                group = g.Key,
                label = FailureClassifier.Labels[g.Key],
                count = g.Count(),
                // newest first inside the group, then a few real rows as evidence
                items = g.OrderByDescending(n => n.UpdatedAt).Take(take).Select(n => new
                {
                    n.Id,
                    title = TextUtil.Truncate(n.Title ?? "", 90),
                    n.status,
                    n.SourceName,
                    field = !string.IsNullOrWhiteSpace(n.GenerationError) ? "GenerationError" : "ExtractionError",
                    error = TextUtil.Truncate((n.GenerationError ?? n.ExtractionError) ?? "", 220),
                    n.UpdatedAt
                }).ToList()
            })
            .OrderByDescending(g => g.count)
            .ToList();

        // how much of each group is still recoverable (New/Review can simply be regenerated)
        var recoverable = rows.Count(n =>
            (n.status == nameof(NewsStatus.New) || n.status == nameof(NewsStatus.Review)));
        return Ok(new
        {
            total = rows.Count,
            recoverable,
            broken = rows.Count - recoverable,
            groups = grouped
        });
    }

    [HttpGet("duplicates")]
    public async Task<IActionResult> DuplicateClusters()
    {
        var groups = await _db.NewsItems
            .Where(n => n.IsDuplicate && n.DuplicateOfId != null)
            .GroupBy(n => n.DuplicateOfId)
            .Select(g => new { canonicalId = g.Key, count = g.Count() })
            .OrderByDescending(g => g.count).Take(100).ToListAsync();
        var rows = new List<object>();
        foreach (var g in groups)
        {
            var canon = await _db.NewsItems.Include(n => n.LinkedSources)
                .AsNoTracking().FirstOrDefaultAsync(n => n.Id == g.canonicalId);
            if (canon == null) continue;
            var dupSources = await _db.NewsItems.Include(n => n.LinkedSources)
                .Where(n => n.DuplicateOfId == g.canonicalId)
                .SelectMany(n => n.LinkedSources.Select(s => s.SourceName))
                .Distinct().ToListAsync();
            var sources = canon.LinkedSources.Select(s => s.SourceName).Concat(dupSources).Distinct().ToList();
            rows.Add(new { canonicalId = canon.Id, title = canon.Title, count = g.count + 1, sources });
        }
        return Ok(new { clusters = rows });
    }

    /// <summary>Recomputes duplicate clusters. Every grouping decision is scoped by CONTENT TYPE, which is
    /// the whole point of the content axis: an authored post and a news note about the same subject are
    /// not the same item, and a devlog entry must never be collapsed into a news feed. Without the
    /// scope the text-identity pass was free to pick a canonical row from a different form whenever two
    /// forms happened to quote the same body.
    ///
    /// <c>contentType</c> restricts the run to one axis and is validated strictly; absent means "all
    /// types, each grouped on its own". Existing clusters are never dismantled: the loops skip rows that
    /// already have a canonical, so this only adds links.</summary>
    [HttpPost("duplicates/recompute")]
    public async Task<IActionResult> RecomputeDuplicates(
        [FromQuery] string? contentType = null, CancellationToken ct = default)
    {
        var typeFilter = ParseContentTypeOrNull(contentType);
        if (typeFilter == BadContentType)
            return BadRequest(new { ok = false, error = $"unknown contentType '{contentType}'",
                valid = NewsContentTypes.All.Select(NewsContentTypes.Slug).ToArray() });

        var since = DateTime.UtcNow.AddDays(-7);
        var items = await _db.NewsItems
            .Where(n => n.FetchedAt >= since)
            .OrderBy(n => n.FetchedAt)
            .Select(n => new { n.Id, n.Title, n.TitleHash, n.PublishedAt, n.CanonicalUrl, n.DuplicateOfId, n.ContentType })
            .Take(800).ToListAsync(ct);
        if (typeFilter is { } only)
            items = items.Where(x => x.ContentType == only).ToList();
        var claimed = new HashSet<int>();
        int linked = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].DuplicateOfId != null || !claimed.Add(items[i].Id)) continue;
            for (int j = i + 1; j < items.Count; j++)
            {
                if (items[j].DuplicateOfId != null || !claimed.Add(items[j].Id)) continue;
                var a = items[i]; var b = items[j];
                // Different publishing forms are different items, however identical the text.
                if (a.ContentType != b.ContentType) { claimed.Remove(b.Id); continue; }
                if (a.CanonicalUrl == b.CanonicalUrl) { claimed.Remove(b.Id); continue; }
                bool sameTitle = a.TitleHash == b.TitleHash;
                if (!sameTitle)
                {
                    // cheap prefilter before the expensive similarity
                    var la = a.Title.Length; var lb = b.Title.Length;
                    if (Math.Abs(la - lb) / (double)Math.Max(la, lb) > 0.5) { claimed.Remove(b.Id); continue; }
                }
                bool closeDate = true;
                if (a.PublishedAt != null && b.PublishedAt != null)
                    closeDate = Math.Abs((a.PublishedAt.Value - b.PublishedAt.Value).TotalHours) <= 48;
                var sim = sameTitle ? 1.0 : TextUtil.TitleSimilarity(a.Title, b.Title);
                if (!((sameTitle || sim >= 0.75) && closeDate)) { claimed.Remove(b.Id); continue; }
                var younger = await _db.NewsItems.Include(n => n.LinkedSources).FirstOrDefaultAsync(n => n.Id == b.Id, ct);
                var older = await _db.NewsItems.Include(n => n.LinkedSources).FirstOrDefaultAsync(n => n.Id == a.Id, ct);
                if (younger == null || older == null || younger.DuplicateOfId != null) continue;
                younger.IsDuplicate = true;
                younger.DuplicateOfId = older.Id;
                younger.DuplicateScore = Math.Round(sim, 3);
                foreach (var s in younger.LinkedSources.ToList())
                    if (!older.LinkedSources.Any(x => x.SourceUrl == s.SourceUrl))
                        older.LinkedSources.Add(new NewsItemSource
                        {
                            SourceName = s.SourceName, SourceUrl = s.SourceUrl, Title = s.Title, PublishedAt = s.PublishedAt
                        });
                linked++;
            }
        }
        await _db.SaveChangesAsync(ct);

        // 6) text-identity pass (spec sections 3 + 8). Title similarity never groups rows that share
        // one extracted text under different titles (the live Hacker News case: 29 URLs, one body).
        // Same normalized body == one logical story, so the extras are linked to the oldest item and
        // their source links are moved onto it. Nothing is deleted: every original URL survives.
        // The stored ContentHash is the text-identity hash written by the pipeline; rows created
        // before that fix are recomputed here so legacy pollution can be cleaned as well.
        var bodies = await _db.NewsItems.AsNoTracking()
            .Where(n => n.ExtractedText != null && n.ExtractedText != "")
            .OrderBy(n => n.FetchedAt)
            .Select(n => new { n.Id, n.ExtractedText, n.ContentHash, n.ContentType })
            .Take(5000).ToListAsync(ct);
        if (typeFilter is { } onlyText)
            bodies = bodies.Where(x => x.ContentType == onlyText).ToList();
        int rehashed = 0, textLinked = 0;
        // Keyed by (content type, hash), not by hash alone: one body may legitimately be carried by a
        // news note and by a devlog entry, and those two must stay two rows.
        var hashById = new Dictionary<int, (NewsContentType Type, string Hash)>();
        foreach (var b in bodies)
        {
            var plain = TextUtil.StripHtml(b.ExtractedText);
            var h = TextUtil.Sha256(plain[..Math.Min(500, plain.Length)]);
            hashById[b.Id] = (b.ContentType, h);
            if (h != b.ContentHash)
            {
                await _db.NewsItems.Where(n => n.Id == b.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(n => n.ContentHash, h), ct);
                rehashed++;
            }
        }
        foreach (var g in hashById.GroupBy(kv => (kv.Value.Type, kv.Value.Hash)).Where(x => x.Count() > 1).Take(200))
        {
            var ids = g.Select(x => x.Key).ToList();
            var rows = await _db.NewsItems.Include(n => n.LinkedSources)
                .Where(n => ids.Contains(n.Id)).ToListAsync(ct);
            if (rows.Count < 2) continue;
            var canon = rows.OrderBy(n => n.FetchedAt).ThenBy(n => n.Id).First();
            foreach (var d in rows)
            {
                if (d.Id == canon.Id) continue;
                d.IsDuplicate = true;
                d.DuplicateOfId = canon.Id;
                d.DuplicateScore = 1.0;
                foreach (var s in d.LinkedSources.ToList())
                    if (!canon.LinkedSources.Any(x => x.SourceUrl == s.SourceUrl))
                        canon.LinkedSources.Add(new NewsItemSource
                        {
                            SourceName = s.SourceName, SourceUrl = s.SourceUrl, Title = s.Title, PublishedAt = s.PublishedAt
                        });
                textLinked++;
            }
        }
        await _db.SaveChangesAsync(ct);
        return Ok(new
        {
            ok = true, linked, textLinked, rehashed,
            // What the run was scoped to, so "0 linked" is distinguishable from "ran on the wrong axis".
            contentType = typeFilter is null ? "all" : NewsContentTypes.Slug(typeFilter.Value),
            groupedAxes = NewsContentTypes.All.Length
        });
    }

    /// <summary>
    /// Spec sections 4/5/8/24: manual single-URL ingest. Bad extraction -> an incomplete Deferred
    /// NewsItem plus an attempt record; no generated or published content is created.
    /// commit=false -> pure diagnostic (nothing is written).
    /// </summary>
    [HttpPost("news/ingest-url")]
    public async Task<IActionResult> IngestUrl([FromBody] IngestUrlDto dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Url)) return BadRequest(new { ok = false, error = "url is required" });
        var type = ParseContentTypeOrNull(dto.ContentType);
        if (type == BadContentType)
            return BadRequest(new { ok = false, error = $"unknown contentType '{dto.ContentType}'",
                valid = NewsContentTypes.All.Select(NewsContentTypes.Slug).ToArray() });
        var profileId = ProfileIdOrError(dto.DomainProfileId, out var profileError);
        if (profileError != null)
            return BadRequest(new { ok = false, error = profileError,
                valid = _profiles.Profiles.Select(p => p.Id).ToArray() });
        // A stated slug was already proven to resolve, so TryGet cannot fail here; passing null hands the
        // decision back to the pipeline, which resolves through DomainProfiles:BySource then the default.
        DomainProfile? profile = profileId != null && _profiles.TryGet(profileId, out var got) ? got : null;
        var res = await _pipe.IngestUrlAsync(dto.Url, dto.Title, dto.Commit, ct, type, profile);
        if (!res.Ok) return BadRequest(res);
        return Ok(res);
    }

    /// <summary>
    /// Spec sections 6/24: manual rollback of rows stuck in Processing after a crash or restart.
    /// </summary>
    [HttpPost("maintenance/recover-stale")]
    public async Task<IActionResult> RecoverStale([FromQuery] int minutes = 15)
    {
        var count = await _pipe.RecoverStaleProcessingAsync(minutes);
        return Ok(new { ok = true, recovered = count });
    }

    /// <summary>
    /// Re-runs the quality gate over stored drafts without calling the model. The gate is evaluated
    /// whenever a draft changes, so a rule improvement (a new check, a wider regex) leaves older
    /// drafts carrying a verdict that was computed under the old rules — the admin would approve text
    /// the gate would now reject. This recomputes the verdict for every finished draft and moves the
    /// ones that no longer pass into QualityFailed, which is what the feed actually shows.
    /// </summary>
    [HttpPost("maintenance/recheck-quality")]
    public async Task<IActionResult> RecheckQuality(CancellationToken ct)
    {
        var rows = await _db.NewsItems
            .Include(n => n.Generations)
            .Where(n => n.GeneratedBody != null && n.GeneratedBody != "" && n.Status != NewsStatus.Rejected)
            .ToListAsync(ct);
        int failed = 0, passed = 0, unverified = 0;
        foreach (var n in rows)
        {
            // The language verdict is recomputed from the current text by ApplyQuality, so a draft
            // made before the per-field gate existed is judged, not skipped. The counter only reports
            // how many rows still carry no stored language decision for the record.
            if (NewsPipeline.TranslationGateResultFor(n) == null) unverified++;
            NewsPipeline.ApplyQuality(n, null, n.ValidationStatus);
            NewsPipeline.ReconcileQualityStatus(n);
            if (n.QualityStatus == "pass") passed++; else failed++;
        }
        await _db.SaveChangesAsync(ct);
        return Ok(new { ok = true, rechecked = rows.Count, passed, failed, unverified });
    }

    [HttpPost("news/{id:int}/merge")]
    public async Task<IActionResult> MergeDuplicates(int id, CancellationToken ct)
    {
        var canon = await _db.NewsItems.Include(n => n.LinkedSources).FirstOrDefaultAsync(n => n.Id == id, ct);
        if (canon == null) return NotFound();
        var dups = await _db.NewsItems.Include(n => n.LinkedSources).Where(n => n.DuplicateOfId == id).ToListAsync(ct);
        int moved = 0;
        foreach (var d in dups)
            foreach (var s in d.LinkedSources)
                if (!canon.LinkedSources.Any(x => x.SourceUrl == s.SourceUrl))
                {
                    canon.LinkedSources.Add(new NewsItemSource
                    {
                        SourceName = s.SourceName, SourceUrl = s.SourceUrl, Title = s.Title, PublishedAt = s.PublishedAt
                    });
                    moved++;
                }
        await _db.SaveChangesAsync(ct);
        // A merged row is no longer a duplicate of this item, so it must stop counting as one.
        // Without this the child keeps IsDuplicate/DuplicateOfId, stays in the Duplicate status it
        // was never advanced out of, keeps being listed by ?dup=true and gets re-flagged by
        // duplicates/recompute. Delete already reconciles the same way further down this file.
        foreach (var d in dups)
        {
            d.DuplicateOfId = null;
            d.IsDuplicate = false;
            d.UpdatedAt = DateTime.UtcNow;
            if (d.Status == NewsStatus.Duplicate)
                MoveTo(d, !string.IsNullOrWhiteSpace(d.GeneratedBody) ? NewsStatus.Review : NewsStatus.New,
                    $"merged into canonical #{id}");
        }
        return Ok(new { ok = true, moved, duplicates = dups.Count });
    }

    /// <summary>Clipboard payload = title + lead + body and NOTHING else (TASK.md).
    /// No outlet, no author, no source URL, no service data: the post must be copy-pasteable into a
    /// channel as a standalone Webezida item. Provenance stays in this API and in the admin UI.</summary>
    [HttpGet("copy/{id:int}")]
    public async Task<IActionResult> CopyText(int id)
    {
        var n = await _db.NewsItems.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
        if (n == null) return NotFound();
        var names = AttributionSanitizer.NamesFor(n.SourceName, n.CanonicalUrl);
        var text = AttributionSanitizer.ComposeForCopy(
            n.GeneratedTitle ?? n.Title, n.GeneratedLead, n.GeneratedBody, names);
        return Ok(new { text });
    }

    [HttpPost("collect")]
    public async Task<IActionResult> CollectAll(CancellationToken ct)
    {
        if (!await _collectorGate.TryEnterAsync(ct))
            return Conflict(new { ok = false, code = "collector_busy", error = "A collection cycle is already running." });
        try
        {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _collectorGate.LeaseLostToken);
        var runToken = runCts.Token;
        using var scope = HttpContext.RequestServices.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pipe = scope.ServiceProvider.GetRequiredService<NewsPipeline>();
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var deterministicOnly = cfg.GetValue("DeterministicOnly", false)
            || cfg.GetValue("Pipeline:DeterministicOnly", false)
            || cfg.GetValue("Collector:DeterministicOnly", false);
        var autoGenerate = deterministicOnly || cfg.GetValue("Collector:AutoGenerate", true);
        // Manual collection must use the same configured language/content-type route as the
        // background worker and the diagnostic endpoint. A flat Enabled query silently fetched
        // every source and made a button click violate the operator's explicit scope.
        var route = SourceRouteFilter.FromConfiguration(cfg);
        var allSources = await db.Sources.AsNoTracking().ToListAsync(runToken);
        var sources = SourceCollectionRouter.Select(allSources, route);
        int f = 0, ins = 0, d = 0, e = 0;
        var errs = new List<string>();
        foreach (var s in sources)
        {
            var r = await pipe.CollectSourceAsync(s,
                cfg.GetValue("Collector:ExtractFullText", true),
                autoGenerate, runToken);
            f += r.Fetched; ins += r.Inserted; d += r.Duplicates; e += r.Errors;
            errs.AddRange(r.ErrorMessages.Take(2));
        }
        return Ok(new { ok = true, fetched = f, inserted = ins, duplicates = d, errors = e, messages = errs.Take(5) });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Conflict(new { ok = false, code = "collector_lease_lost", error = "The collection lease was lost; retry the operation." });
        }
        finally
        {
            await _collectorGate.ExitAsync(CancellationToken.None);
        }
    }

    [HttpPost("collect/{sourceId:int}")]
    public async Task<IActionResult> CollectOne(int sourceId, CancellationToken ct)
    {
        if (!await _collectorGate.TryEnterAsync(ct))
            return Conflict(new { ok = false, code = "collector_busy", error = "A collection cycle is already running." });
        try
        {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _collectorGate.LeaseLostToken);
        var runToken = runCts.Token;
        var s = await _db.Sources.FirstOrDefaultAsync(x => x.Id == sourceId, runToken);
        if (s == null) return NotFound();
        var cfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var deterministicOnly = cfg.GetValue("DeterministicOnly", false)
            || cfg.GetValue("Pipeline:DeterministicOnly", false)
            || cfg.GetValue("Collector:DeterministicOnly", false);
        var autoGenerate = deterministicOnly || cfg.GetValue("Collector:AutoGenerate", true);
        var r = await _pipe.CollectSourceAsync(s,
            cfg.GetValue("Collector:ExtractFullText", true),
            autoGenerate, runToken);
        return Ok(new { ok = true, r.Fetched, r.Inserted, r.Duplicates, r.Errors, r.ErrorMessages });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Conflict(new { ok = false, code = "collector_lease_lost", error = "The collection lease was lost; retry the operation." });
        }
        finally
        {
            await _collectorGate.ExitAsync(CancellationToken.None);
        }
    }

    /// <summary>Every source row with the two routing columns the admin panel edits. Without them the
    /// operator could not see WHY a source is or is not picked up by a collection cycle.</summary>
    [HttpGet("sources")]
    public async Task<IActionResult> Sources(
        [FromQuery] string? contentType = null, [FromQuery] string? language = null)
    {
        var typeFilter = ParseContentTypeOrNull(contentType);
        if (typeFilter == BadContentType)
            return BadRequest(new { ok = false, error = $"unknown contentType '{contentType}'",
                valid = NewsContentTypes.All.Select(NewsContentTypes.Slug).ToArray() });
        // Language filter is the same normalisation the router uses ("en-US" and "en" route together),
        // so the panel shows the selection a cycle would make rather than a string comparison.
        var langFilter = string.IsNullOrWhiteSpace(language) || language == "all"
            ? null : SourceCollectionRouter.LanguageOf(language);
        var query = _db.Sources.AsNoTracking();
        if (typeFilter is { } wantedType) query = query.Where(s => s.ContentType == wantedType);
        if (langFilter is { Length: > 0 } wantedLang)
            query = query.Where(s => SourceCollectionRouter.LanguageOf(s.Language) == wantedLang);
        var list = await query.OrderBy(s => s.Priority).ToListAsync();
        var route = SourceRouteFilter.FromConfiguration(_cfg);
        return Ok(new
        {
            filter = new { contentTypes = typeFilter is null ? null : NewsContentTypes.Slug(typeFilter.Value), languages = langFilter },
            collectorRoute = route.Describe(),
            sources = list.Select(s => new
            {
                s.Id, s.Name, s.FeedUrl, s.SiteUrl, s.Type, s.CategoryHint, s.Language,
                contentType = NewsContentTypes.Slug(s.ContentType),
                contentTypeValue = s.ContentType, s.DomainProfileId,
                s.Enabled, s.Priority, s.IntervalMinutes, s.LastFetchedAt, s.LastStatus, s.LastError, s.LastItemCount
            }).ToList()
        });
    }

    [HttpPost("sources/{id:int}/toggle")]
    public async Task<IActionResult> ToggleSource(int id)
    {
        var s = await _db.Sources.FindAsync(id);
        if (s == null) return NotFound();
        s.Enabled = !s.Enabled;
        await _db.SaveChangesAsync();
        return Ok(new { ok = true, enabled = s.Enabled });
    }

    /// <summary>Language a source row states. Absent means the documented default; present and
    /// unsupported is answered with 400 and the list of codes the service can actually use, because
    /// this column drives collection routing.</summary>
    public record SourceDto(string? Name, string? FeedUrl, string? SiteUrl, string? Type,
        string? CategoryHint, string? Language, bool Enabled, int Priority, int IntervalMinutes,
        string? ContentType = null, string? DomainProfileId = null);

    /// <summary>Fields of a source write that the content/domain axis owns, resolved and validated.
    /// Returns the 400 body instead of the values when any of them is stated and wrong.</summary>
    private IActionResult? ValidateSourceAxis(SourceDto dto,
        out NewsContentType contentType, out string? language, out string? profileId)
    {
        var type = ParseContentTypeOrNull(dto.ContentType);
        if (type == BadContentType)
        {
            contentType = ContentTypeUnstated; language = null; profileId = null;
            return BadRequest(new { ok = false, error = $"unknown contentType '{dto.ContentType}'",
                valid = NewsContentTypes.All.Select(NewsContentTypes.Slug).ToArray() });
        }
        language = SourceLanguageOrError(dto.Language, out var langError);
        if (langError != null)
        {
            contentType = ContentTypeUnstated; profileId = null;
            return BadRequest(new { ok = false, error = langError, supported = SupportedLanguages });
        }
        profileId = ProfileIdOrError(dto.DomainProfileId, out var profileError);
        if (profileError != null)
        {
            contentType = ContentTypeUnstated;
            return BadRequest(new { ok = false, error = profileError,
                valid = _profiles.Profiles.Select(p => p.Id).ToArray() });
        }
        // An update that omits the field means "leave it alone", so only a value the request stated
        // is applied; a create leaves the model default, which is the documented News content type.
        contentType = type ?? ContentTypeUnstated;
        return null;
    }

    [HttpPost("sources")]
    public async Task<IActionResult> CreateSource([FromBody] SourceDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.FeedUrl))
            return BadRequest(new { ok = false, error = "name+feedUrl required" });
        var feedUrl = dto.FeedUrl.Trim();
        if (!SafeHttp.IsUrlAllowed(feedUrl, out var rs))
            return BadRequest(new { ok = false, error = "feed blocked: " + rs });
        var siteUrl = (dto.SiteUrl ?? "").Trim();
        if (siteUrl != "" && !SafeHttp.IsUrlAllowed(siteUrl, out var rs2))
            return BadRequest(new { ok = false, error = "site blocked: " + rs2 });
        if (ValidateSourceAxis(dto, out var contentType, out var language, out var profileId) is { } bad)
            return bad;
        var minimumInterval = Math.Clamp(_cfg.GetValue("Collector:MinimumIntervalMinutes", 5), 1, 1440);
        var name = dto.Name.Trim();
        var s = new Source
        {
            Name = name[..Math.Min(160, name.Length)],
            FeedUrl = feedUrl,
            SiteUrl = siteUrl,
            Type = (dto.Type ?? "rss").Trim().ToLowerInvariant() is "html" ? "html" : "rss",
            CategoryHint = NewsCategories.Normalize(dto.CategoryHint),
            Language = language ?? SourceLanguageUnstated,
            ContentType = contentType,
            DomainProfileId = profileId ?? "",
            Enabled = dto.Enabled,
            Priority = dto.Priority,
            IntervalMinutes = Math.Clamp(dto.IntervalMinutes, minimumInterval, 1440)
        };
        _db.Sources.Add(s);
        await _db.SaveChangesAsync();
        return Ok(new { ok = true, id = s.Id, contentType = NewsContentTypes.Slug(s.ContentType), domainProfileId = s.DomainProfileId });
    }

    [HttpPut("sources/{id:int}")]
    public async Task<IActionResult> UpdateSource(int id, [FromBody] SourceDto dto)
    {
        var s = await _db.Sources.FindAsync(id);
        if (s == null) return NotFound();
        if (string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.FeedUrl))
            return BadRequest(new { ok = false, error = "name+feedUrl required" });
        var feedUrl = dto.FeedUrl.Trim();
        if (!SafeHttp.IsUrlAllowed(feedUrl, out var rs))
            return BadRequest(new { ok = false, error = "feed blocked: " + rs });
        var siteUrl = (dto.SiteUrl ?? "").Trim();
        if (siteUrl != "" && !SafeHttp.IsUrlAllowed(siteUrl, out var rs2))
            return BadRequest(new { ok = false, error = "site blocked: " + rs2 });
        if (ValidateSourceAxis(dto, out var contentType, out var language, out var profileId) is { } bad)
            return bad;
        var statedType = ParseContentTypeOrNull(dto.ContentType);
        var statedProfile = (dto.DomainProfileId ?? "").Trim().Length > 0;
        var name = dto.Name.Trim();
        s.Name = name[..Math.Min(160, name.Length)];
        s.FeedUrl = feedUrl;
        s.SiteUrl = siteUrl;
        s.Type = (dto.Type ?? "rss").Trim().ToLowerInvariant() is "html" ? "html" : "rss";
        s.CategoryHint = NewsCategories.Normalize(dto.CategoryHint);
        s.Language = language ?? SourceLanguageUnstated;
        if (statedType != null) s.ContentType = contentType;
        if (statedProfile) s.DomainProfileId = profileId ?? "";
        s.Enabled = dto.Enabled;
        s.Priority = dto.Priority;
        var minimumInterval = Math.Clamp(_cfg.GetValue("Collector:MinimumIntervalMinutes", 5), 1, 1440);
        s.IntervalMinutes = Math.Clamp(dto.IntervalMinutes, minimumInterval, 1440);
        // fetch-state (LastFetchedAt/LastStatus/LastError/LastItemCount) intentionally untouched
        await _db.SaveChangesAsync();
        return Ok(new { ok = true, contentType = NewsContentTypes.Slug(s.ContentType), domainProfileId = s.DomainProfileId });
    }

    [HttpDelete("sources/{id:int}")]
    public async Task<IActionResult> DeleteSource(int id)
    {
        var s = await _db.Sources.FindAsync(id);
        if (s == null) return NotFound();
        _db.Sources.Remove(s);
        await _db.SaveChangesAsync();
        return Ok(new { ok = true });
    }

    public record ToggleDto(bool Enabled);

    /// <summary>Manual single-URL ingest. The content type and the domain profile are STATED, not guessed:
    /// both scope the dedupe window inside the pipeline, so an unstated value would silently answer
    /// "is this a duplicate?" for a different publishing form. Absent is the documented default
    /// (<see cref="NewsContentTypes.Default"/> and the registry default profile) and is reported in the
    /// answer as such; stated-and-wrong is a 400.</summary>
    public record IngestUrlDto(string Url, string? Title, bool Commit = true,
        string? ContentType = null, string? DomainProfileId = null);

    [HttpPost("llm/enabled")]
    public async Task<IActionResult> SetLlmEnabled([FromBody] ToggleDto dto, CancellationToken ct)
    {
        if (DeterministicOnly) return DeterministicBlocked("LLM enable");
        await _switches.SetAsync(_db, BackendSwitches.LlmKey, dto.Enabled, ct);
        _log.LogInformation("Admin switched LLM backend: enabled={On}", dto.Enabled);
        if (dto.Enabled)
        {
            // start/warm only on an explicit turn-on; never implicitly on a GET
            var s = await _orlc.EnsureRunningAsync(ct);
            return Ok(new { ok = true, enabled = true, connected = s.Connected, error = s.Error });
        }
        await _orlc.StopAsync(ct);
        return Ok(new { ok = true, enabled = false, connected = false, error = BackendSwitches.LlmOffMessage });
    }

    [HttpPost("opencode/enabled")]
    public async Task<IActionResult> SetOpenCodeEnabled([FromBody] ToggleDto dto, CancellationToken ct)
    {
        if (DeterministicOnly) return DeterministicBlocked("OpenCode enable");
        await _switches.SetAsync(_db, BackendSwitches.OpenCodeKey, dto.Enabled, ct);
        _log.LogInformation("Admin switched OpenCode backend: enabled={On}", dto.Enabled);
        if (dto.Enabled)
        {
            var s = await _oclc.EnsureRunningAsync(ct);
            return Ok(new { ok = true, enabled = true, connected = s.Connected, error = s.Error });
        }
        await _oclc.StopAsync(ct);
        return Ok(new { ok = true, enabled = false, connected = false, error = BackendSwitches.OpenCodeOffMessage });
    }

    [HttpGet("backends")]
    public async Task<IActionResult> Backends()
    {
        // Enabled/Disabled is a stored admin switch; Connected/Disconnected is live probe state.
        // A disabled backend is never probed into a start, so the two are reported separately.
        var settings = await _db.Settings.AsNoTracking().ToListAsync();
        var llmOn = !DeterministicOnly && _switches.LlmEnabled;
        var ocOn = !DeterministicOnly && _switches.OpenCodeEnabled;
        OmniRouteStatus llmStatus;
        OpenCodeStatus ocStatus;
        try { llmStatus = llmOn ? await _orlc.ProbeStatusAsync(HttpContext.RequestAborted) : DisabledOmni(); }
        catch (Exception ex) { llmStatus = DisabledOmni(ex.Message); }
        try { ocStatus = ocOn ? await _oclc.GetStatusAsync(HttpContext.RequestAborted) : DisabledOpenCode(); }
        catch (Exception ex) { ocStatus = DisabledOpenCode(ex.Message); }

        return Ok(new
        {
            deterministicOnly = DeterministicOnly,
            settings = settings.Select(s => new { s.Key, s.Value, s.UpdatedAt }),
            llm = new
            {
                key = BackendSwitches.LlmKey, name = "OmniRoute", enabled = llmOn,
                connected = llmStatus.Connected, managed = llmStatus.Managed,
                server = llmStatus.Server, model = llmStatus.Model, modelCount = llmStatus.ModelCount,
                lastRequest = _chain.LastSummary, lastError = _chain.LastError, error = llmStatus.Error,
                // process state is reported separately from Enabled and from Connected (section 1 of the task)
                process = _orlc.ProcessState(), portOpen = _orlc.PortOpen,
                promptBudgetChars = _budget.BudgetChars, lastInputChars = _budget.LastReport?.FinalInputChars ?? 0
            },
            opencode = new
            {
                key = BackendSwitches.OpenCodeKey, name = "OpenCode", enabled = ocOn,
                connected = ocStatus.Connected, managed = ocStatus.Managed,
                server = ocStatus.Server, model = ocStatus.Model, version = ocStatus.Version,
                lastError = ocStatus.Error, error = ocStatus.Error
            },
            promptBudget = BudgetInfo()
        });
    }

    private static OmniRouteStatus DisabledOmni(string? extra = null) =>
        new(false, false, null, "", null, null, 0,
            string.IsNullOrWhiteSpace(extra) ? BackendSwitches.LlmOffMessage : BackendSwitches.LlmOffMessage + " (" + extra + ")");

    private static OpenCodeStatus DisabledOpenCode(string? extra = null) =>
        new(false, false, null, null, "", null,
            string.IsNullOrWhiteSpace(extra) ? BackendSwitches.OpenCodeOffMessage : BackendSwitches.OpenCodeOffMessage + " (" + extra + ")");

    [HttpGet("stats")]
    public async Task<IActionResult> Stats()
    {
        var total = await _db.NewsItems.CountAsync();
        var byStatus = await _db.NewsItems.GroupBy(n => n.Status).Select(g => new { status = g.Key.ToString(), count = g.Count() }).ToListAsync();
        var byCat = await _db.NewsItems.GroupBy(n => n.Category).Select(g => new { category = g.Key, count = g.Count() }).ToListAsync();
        // Content axis, same shape as byStatus/byCat. Grouped over the whole table, not just the rows
        // that have a draft, because "how much did we ingest as a devlog" is the question this answers.
        var byContentType = await _db.NewsItems.GroupBy(n => n.ContentType)
            .Select(g => new { contentType = g.Key.ToString(), count = g.Count() }).ToListAsync();
        var byProfile = await _db.NewsItems.GroupBy(n => n.DomainProfileId)
            .Select(g => new { domainProfileId = g.Key, count = g.Count() }).ToListAsync();
        var dups = await _db.NewsItems.CountAsync(n => n.IsDuplicate);
        var failures = await _db.NewsItems.CountAsync(
            n => n.GenerationError != null || n.ExtractionError != null);
        var lastCollection = await _db.Sources.MaxAsync(s => (DateTime?)s.LastFetchedAt);
        var llmCfg = HttpContext.RequestServices.GetRequiredService<IConfiguration>();
        var gwModel = llmCfg["LlmGateway:Model"] ?? "auto";
        return Ok(new
        {
            total, byStatus, byCat, duplicates = dups, failures, lastCollection,
            // every configured content type is reported, including the ones with a count of zero:
            // "no devlog has been ingested yet" and "the devlog axis does not exist" are different
            // facts and the panel must not have to guess which one it is looking at.
            byContentType = NewsContentTypes.All.Select(t => new
            {
                contentType = NewsContentTypes.Slug(t),
                label = NewsContentTypes.Label(t),
                count = byContentType.FirstOrDefault(x => x.contentType == t.ToString())?.count ?? 0
            }).ToList(),
            byDomainProfile = _profiles.Profiles.Select(p => new
            {
                domainProfileId = p.Id,
                displayName = p.DisplayName,
                count = byProfile.FirstOrDefault(x => string.Equals(x.domainProfileId, p.Id, StringComparison.Ordinal))?.count ?? 0
            }).ToList(),
            collector = new { enabled = llmCfg.GetValue("Collector:Enabled", true), deterministicOnly = DeterministicOnly },
            llm = new
            {
                gateway = "OmniRoute",
                enabled = !DeterministicOnly && _switches.LlmEnabled,
                server = llmCfg["LlmGateway:BaseUrl"] ?? OmniRouteDefaults.BaseUrl,
                model = gwModel,
                configured = !string.IsNullOrWhiteSpace(llmCfg["Llm:ApiKey"]),
                legacyModel = string.IsNullOrWhiteSpace(llmCfg["Llm:ApiKey"]) ? "local-fallback-v1" : (llmCfg["Llm:Model"] ?? "")
            },
            opencode = new { enabled = !DeterministicOnly && _switches.OpenCodeEnabled },
            deterministicOnly = DeterministicOnly,
            promptBudget = BudgetInfo()
        });
    }

    [HttpGet("llm/status")]
    public async Task<IActionResult> LlmStatus(CancellationToken ct)
    {
        if (DeterministicOnly)
            return Ok(new
            {
                gateway = "OmniRoute", enabled = false, connected = false, managed = false,
                server = null as string, model = null as string, modelCount = 0,
                provider = "omniroute", deterministicOnly = true,
                lastRequest = _chain.LastSummary, errors = _chain.LastError,
                error = "LLM disabled by DeterministicOnly=true; no AI status probe was performed.",
                process = "disabled", portOpen = false, promptBudget = BudgetInfo()
            });
        try
        {
            var s = await _orlc.ProbeStatusAsync(ct);
            return Ok(new
            {
                gateway = "OmniRoute", enabled = _switches.LlmEnabled,
                connected = s.Connected, managed = s.Managed,
                server = s.Server, model = s.Model, modelCount = s.ModelCount,
                provider = "omniroute", lastRequest = _chain.LastSummary, errors = _chain.LastError, error = s.Error,
                process = _orlc.ProcessState(), portOpen = _orlc.PortOpen,
                promptBudget = BudgetInfo()
            });
        }
        catch (Exception ex)
        {
            return Ok(new
            {
                gateway = "OmniRoute", enabled = _switches.LlmEnabled,
                connected = false, managed = false,
                server = null as string, model = null as string, modelCount = 0,
                provider = "omniroute", lastRequest = _chain.LastSummary, errors = _chain.LastError, error = ex.Message,
                process = _orlc.ProcessState(), portOpen = _orlc.PortOpen,
                promptBudget = BudgetInfo()
            });
        }
    }

    /// <summary>Manual [Restart OmniRoute] button. It never auto-enables a disabled backend: a
    /// disabled gateway is reported as such and no process is started (section 5 of the task).</summary>
    [HttpPost("llm/restart")]
    public async Task<IActionResult> LlmRestart(CancellationToken ct)
    {
        if (DeterministicOnly) return DeterministicBlocked("LLM restart");
        if (!_switches.LlmEnabled)
            return Ok(new
            {
                ok = false, connected = false, error = BackendSwitches.LlmOffMessage,
                process = _orlc.ProcessState(), autoEnabled = false
            });
        try
        {
            var s = await _orlc.RestartAsync(ct);
            return Ok(new
            {
                ok = s.Connected, connected = s.Connected, error = s.Error,
                process = _orlc.ProcessState(), managed = s.Managed, pid = s.Pid, autoEnabled = true
            });
        }
        catch (Exception ex)
        {
            return Ok(new { ok = false, connected = false, error = ex.Message, process = _orlc.ProcessState() });
        }
    }

    [HttpGet("opencode/status")]
    public async Task<IActionResult> OpenCodeStatus(CancellationToken ct)
    {
        if (DeterministicOnly)
            return Ok(new
            {
                enabled = false, connected = false, managed = false,
                version = null as string, model = null as string, server = null as string,
                pid = null as int?, deterministicOnly = true,
                error = "OpenCode disabled by DeterministicOnly=true; no AI status probe was performed."
            });
        try
        {
            var s = await _oclc.GetStatusAsync(ct);
            return Ok(new { enabled = _switches.OpenCodeEnabled, connected = s.Connected, managed = s.Managed, version = s.Version, model = s.Model, server = s.Server, pid = s.Pid, error = s.Error });
        }
        catch (Exception ex)
        {
            return Ok(new { enabled = _switches.OpenCodeEnabled, connected = false, managed = false, version = null as string, model = null as string, server = null as string, pid = null as int?, error = ex.Message });
        }
    }

    [HttpPost("opencode/restart")]
    public async Task<IActionResult> OpenCodeRestart(CancellationToken ct)
    {
        if (DeterministicOnly) return DeterministicBlocked("OpenCode restart");
        if (!_switches.OpenCodeEnabled)
            return Ok(new { ok = false, connected = false, error = BackendSwitches.OpenCodeOffMessage });
        try
        {
            var s = await _oclc.RestartAsync(ct);
            return Ok(new { ok = s.Connected, connected = s.Connected, error = s.Error });
        }
        catch (Exception ex)
        {
            return Ok(new { ok = false, connected = false, error = ex.Message });
        }
    }

    /// <summary>Optional body of a translate request. <c>Lang</c> selects the target language;
    /// when absent the configured <c>Translation:TargetLangDefault</c> is used, and a per-source
    /// override from <c>Translation:PerSource</c> wins over the default.</summary>
    public record TranslateRequest(string? Lang = null);

    /// <summary>Re-writes a draft in the target language. Title, lead, summary and body go through
    /// the same call and are stored together: the old version returned only the body, which left the
    /// previous title and lead untouched and produced exactly the mixed-language state the quality
    /// gate is built to reject. The result is re-checked against the target before it is saved, so a
    /// failed translation moves the item out of the ready feed instead of corrupting it.</summary>
    [HttpPost("news/{id:int}/translate")]
    public async Task<IActionResult> Translate(int id, CancellationToken ct, [FromBody] TranslateRequest? req = null)
    {
        if (DeterministicOnly) return DeterministicBlocked("translation");
        var n = await _db.NewsItems.FindAsync(id);
        if (n == null) return NotFound();

        // Caller-selected language > per-source override > configured default. An unsupported code
        // falls back to the default and says so in the answer rather than silently picking Russian.
        var requested = req?.Lang;
        var target = _lang.Resolve(n.SourceName, n.Language, requested);
        if (!string.IsNullOrWhiteSpace(requested) && LangCatalog.Normalize(requested) == ""
            && _lang.LastFallback.Length > 0)
            return BadRequest(new { ok = false, error = _lang.LastFallback, targetLang = target });

        var alreadyThere = LangCatalog.Normalize(n.GeneratedLanguage);
        if (alreadyThere == target && n.GeneratedBody != null)
            return Ok(new
            {
                ok = true, title = n.GeneratedTitle, lead = n.GeneratedLead,
                body = n.GeneratedBody, backend = "noop", targetLang = target,
                note = "already " + target
            });

        var facts = FactExtractor.Extract(n.Title, n.ExtractedText);
        var tr = await _tr.TranslateAsync(n.ExtractedText, target,
            new NewsEditorInput(n.Id, n.Title, n.SourceName, n.CanonicalUrl, n.PublishedAt, n.ExtractedText, facts, n.Category, n.Tags, n.Language, null), ct);
        if (!tr.Ok) return BadRequest(new { ok = false, error = tr.Error, targetLang = target });

        var names = AttributionSanitizer.NamesFor(n.SourceName, n.CanonicalUrl);
        var clean = AttributionSanitizer.Clean(tr.Text, names);
        // All four fields, from ONE call. A partial rewrite is the bug this endpoint had.
        var newTitle = !string.IsNullOrWhiteSpace(tr.Title) ? AttributionSanitizer.Clean(tr.Title, names) : n.GeneratedTitle;
        var newLead = !string.IsNullOrWhiteSpace(tr.Lead) ? AttributionSanitizer.Clean(tr.Lead, names) : n.GeneratedLead;
        var newSummary = !string.IsNullOrWhiteSpace(tr.Summary) ? AttributionSanitizer.Clean(tr.Summary, names) : n.GeneratedSummary;

        // Re-check before storing: a translation that comes back in the source language must not be
        // written over a good draft just because the HTTP call succeeded.
        var gate = _validator.Validate(newTitle, newLead, clean,
            new TranslationGateInput(n.Title, HostOf(n.CanonicalUrl)), target);
        if (!gate.Ok)
        {
            n.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            return BadRequest(new
            {
                ok = false, error = "translation gate failed for target '" + target + "': " + gate.Reason,
                targetLang = target, gate = gate.ToAdmin()
            });
        }

        n.GeneratedBody = clean;
        n.GeneratedLead = newLead;
        n.GeneratedSummary = newSummary;
        if (!string.IsNullOrWhiteSpace(newTitle)) n.GeneratedTitle = newTitle;
        n.GeneratedLanguage = target;
        // Keep the headline options in the same language as the body they belong to.
        n.TitleVariantsJson = System.Text.Json.JsonSerializer.Serialize(
            new[] { n.GeneratedTitle ?? n.Title }.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToArray());
        n.SelectedTitleIndex = 0;
        n.MixedLanguage = gate.Mixed;
        n.TranslationGateResult = "pass";
        n.TranslationGateReason = "";
        n.TitleLanguageScore = gate.Title.Score;
        n.LeadLanguageScore = gate.Lead.Score;
        n.BodyLanguageScore = gate.Body.Score;
        n.UpdatedAt = DateTime.UtcNow;
        if (n.Status == NewsStatus.New) MoveTo(n, NewsStatus.Review, $"translated into '{target}'; there is a draft to review");
        var quality = NewsPipeline.ApplyQuality(n, gate, n.ValidationStatus);
        NewsPipeline.ReconcileQualityStatus(n);
        await _db.SaveChangesAsync();
        return Ok(new
        {
            ok = true, title = n.GeneratedTitle, lead = n.GeneratedLead, summary = n.GeneratedSummary,
            body = clean, backend = tr.Backend, targetLang = target,
            language = gate.Language, mixed = gate.Mixed, qualityStatus = n.QualityStatus
        });
    }


    // ---------- reference-image flow, MODE B (TASK.md section 22) ----------

    // ------------------------------------------------------- translation quality gate diagnostics

    public record GateProbeDto(string? Title, string? Lead, string? Body,
        string? SourceTitle = null, string? SourceHost = null);

    /// <summary>Runs the translation gate on arbitrary text without touching the database.
    /// This is the deterministic harness for the spec's TEST A-H cases.</summary>
    [HttpPost("diagnostics/translation-gate")]
    public IActionResult TranslationGate([FromBody] GateProbeDto? dto)
    {
        var r = _validator.Validate(dto?.Title, dto?.Lead, dto?.Body,
            new TranslationGateInput(dto?.SourceTitle ?? "", dto?.SourceHost ?? ""));
        return Ok(r.ToAdmin());
    }

    /// <summary>Re-runs the gate on the item's active draft and stores the diagnostics on the item.
    /// When the draft fails, the item is moved to TranslationFailed so it leaves the ready feed.</summary>
    [HttpPost("news/{id:int}/translation-recheck")]
    public async Task<IActionResult> TranslationRecheck(int id, CancellationToken ct)
    {
        var n = await _db.NewsItems.FindAsync([id], ct);
        if (n == null) return NotFound();
        var active = n.Generations.Where(g => g.IsActive).OrderByDescending(g => g.CreatedAt).FirstOrDefault();
        var title = active?.Title ?? n.GeneratedTitle;
        var lead = active?.Lead ?? n.GeneratedLead;
        var body = active?.Body ?? n.GeneratedBody;
        var r = _validator.Validate(title, lead, body, new TranslationGateInput(n.Title, HostOf(n.CanonicalUrl)));

        n.TitleLanguageScore = r.Title.Score;
        n.LeadLanguageScore = r.Lead.Score;
        n.BodyLanguageScore = r.Body.Score;
        n.MixedLanguage = r.Mixed;
        n.TranslationGateResult = r.Ok ? "pass" : "fail";
        n.TranslationGateReason = TextUtil.Truncate(r.Reason, 512);
        if (!r.Ok && n.Status is NewsStatus.Generated or NewsStatus.Review)
        {
            n.GenerationError = "translation gate: " + TextUtil.Truncate(r.Reason, 200);
            MoveTo(n, NewsStatus.TranslationFailed, "translation gate: " + TextUtil.Truncate(r.Reason, 200));
        }
        n.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(new { ok = true, itemId = id, status = n.Status.ToString(), gate = r.ToAdmin() });
    }

    private static string? HostOf(string? url) =>
        Uri.TryCreate(url ?? "", UriKind.Absolute, out var u) ? u.Host : null;

    /// <summary>Searches the explicitly enabled Wikimedia provider and stores the first candidate
    /// that passes its license and image gates. The item remains editable until an operator selects
    /// the stored image, so a search result cannot silently replace a reviewed picture.</summary>
    [HttpPost("news/{id:int}/images/find")]
    public async Task<IActionResult> FindImage(int id, CancellationToken ct)
    {
        var item = await _db.NewsItems.FirstOrDefaultAsync(x => x.Id == id, ct);
        if (item is null) return NotFound();
        var query = ImageFinder.BuildQuery(item.GeneratedTitle ?? item.Title, item.Category);
        var found = await _imageFinder.FindAsync(query, ct);
        var diagnostics = found.Diagnostics is null
            ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, int>(found.Diagnostics, StringComparer.OrdinalIgnoreCase);
        diagnostics.TryAdd("downloads", 0);
        if (!found.Enabled || found.Candidates.Count == 0)
            return Ok(new { ok = false, query, found.Enabled, found.Error, diagnostics, candidates = found.Candidates });

        var candidate = found.Candidates[0];
        var downloaded = await _images.EnsureLocalAsync(candidate.OriginalUrl, item.Id, ct);
        if (!string.Equals(downloaded.Status, "ready", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(downloaded.LocalPath))
            return Ok(new { ok = false, query, diagnostics, error = downloaded.Error ?? "candidate failed image validation", candidate });

        var image = new NewsImage
        {
            NewsItemId = item.Id,
            Kind = "finder",
            LocalPath = downloaded.LocalPath,
            SourceUrl = candidate.OriginalUrl,
            SourcePageUrl = candidate.SourcePageUrl,
            Author = candidate.Author,
            // License keeps the short, lossless label; SourcePageUrl is the durable attribution page
            // containing the complete license terms and URL returned by Wikimedia.
            License = TextUtil.Truncate(candidate.License, 128),
            Width = downloaded.W,
            Height = downloaded.H,
            Status = "ready"
        };
        _db.Set<NewsImage>().Add(image);
        item.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        diagnostics["downloads"] = 1;
        return Ok(new
        {
            ok = true, query, diagnostics, selected = false, imageId = image.Id, image.LocalPath,
            image.SourcePageUrl, image.Author, image.License, candidate
        });
    }

    /// <summary>Final manual step: pick which history row is the picture used for publication.</summary>
    [HttpPost("news/{id:int}/images/{imageId:int}/select")]
    public async Task<IActionResult> SelectImage(int id, int imageId, CancellationToken ct)
    {
        var n = await _db.NewsItems.FindAsync([id], ct);
        if (n == null) return NotFound();
        var r = await _images.SelectAsync(n, imageId, ct);
        if (!r.Ok) return Ok(new { ok = false, status = r.Status, error = r.Error, note = r.Note });
        return Ok(new { ok = true, status = r.Status, path = r.LocalPath, imageId = r.ImageId, note = r.Note });
    }

    [HttpGet("news/{id:int}/images")]
    public async Task<IActionResult> Images(int id)
    {
        var list = await _db.Set<NewsImage>().Where(x => x.NewsItemId == id)
            .OrderByDescending(x => x.CreatedAt).AsNoTracking().ToListAsync();
        return Ok(list.Select(x => new
        {
            x.Id, x.Kind, x.LocalPath, x.SourceUrl, x.Width, x.Height, x.Status, x.Error, x.CreatedAt,
            // provenance is never masked: the operator always sees where an image came from
            x.SourcePageUrl, x.Author, x.License
        }));
    }

    /// <summary>Final manual step of the image flow: the operator picks which stored image row is
    /// the picture used for the post — the original news image. Nothing is generated here, and the
    /// row itself is never modified (TASK.md section 12).</summary>
    [HttpPost("news/{id:int}/images/use-original")]
    public async Task<IActionResult> UseOriginalImage(int id, CancellationToken ct)
    {
        var n = await _db.NewsItems.FindAsync([id], ct);
        if (n == null) return NotFound();
        var original = await _db.Set<NewsImage>().AsNoTracking()
            .Where(x => x.NewsItemId == id && x.Kind == NewsImageKinds.Original && x.Status == "ready")
            .OrderBy(x => x.Id).FirstOrDefaultAsync(ct);
        var path = original?.LocalPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            path = n.LocalImagePath;
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(n.OriginalImageUrl))
                return Ok(new { ok = false, error = "this news item has no original image", path = (string?)null });
        }
        n.SelectedImagePath = path;
        n.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        return Ok(new { ok = true, path, note = "original news image selected" });
    }
}
