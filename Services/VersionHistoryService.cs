using Microsoft.EntityFrameworkCore;
using Webezida.Data;
using Webezida.Models;

namespace Webezida.Services;

public record VersionInfo(
    int Id, string Title, string Lead, string Body, string Tags, string Category,
    string PromptVersion, string Model, string ValidationStatus, string Language,
    bool IsActive, DateTime CreatedAt, string? Error, string TitleVariantsJson = "[]");

/// <summary>Version history for the final material (TASK.md section 14).
///
/// The active draft is never overwritten in place: every accepted change — AI edit, manual edit —
/// appends a new GeneratedPost version and deactivates the previous one, so the operator can
/// always see which text is live and restore any earlier version.</summary>
public class VersionHistoryService
{
    public const string ManualVersion = "manual-v1";

    private readonly AppDbContext _db;
    private readonly ILogger<VersionHistoryService> _log;

    public VersionHistoryService(AppDbContext db, ILogger<VersionHistoryService> log)
    {
        _db = db; _log = log;
    }

    public async Task<List<VersionInfo>> ListAsync(int itemId, CancellationToken ct)
    {
        var rows = await _db.GeneratedPosts.AsNoTracking()
            .Where(g => g.NewsItemId == itemId)
            .OrderByDescending(g => g.CreatedAt).ThenByDescending(g => g.Id)
            .Take(50).ToListAsync(ct);
        return rows.Select(g => new VersionInfo(g.Id, g.Title, g.Lead ?? "", g.Body, g.Tags, g.Category,
            g.PromptVersion, g.Model, g.ValidationStatus, g.Language, g.IsActive, g.CreatedAt, g.Error,
            g.TitleVariantsJson ?? "[]")).ToList();
    }

    /// <summary>Append the item's current material as a new active version. No-op when the content
    /// is identical to the already-active version, so repeated saves do not flood the history.</summary>
    public async Task<int?> AppendAsync(NewsItem item, string promptVersion, string model, CancellationToken ct)
    {
        var title = (item.GeneratedTitle ?? "").Trim();
        var body = (item.GeneratedBody ?? "").Trim();
        if (body.Length == 0 && title.Length == 0) return null;

        var current = await _db.GeneratedPosts
            .Where(g => g.NewsItemId == item.Id && g.IsActive).ToListAsync(ct);
        foreach (var g in current) g.IsActive = false;

        var variantsJson = string.IsNullOrWhiteSpace(item.TitleVariantsJson) ? "[]" : item.TitleVariantsJson;
        var variantsChanged = current.Count == 1 &&
            (current[0].TitleVariantsJson ?? "[]") != variantsJson;

        if (current.Count == 1
            && current[0].Title.Trim() == title
            && (current[0].Body ?? "").Trim() == body
            && (current[0].Lead ?? "").Trim() == (item.GeneratedLead ?? "").Trim()
            && !variantsChanged)
        {
            current[0].IsActive = true; // identical: keep the existing version active
            return null;
        }

        var row = new GeneratedPost
        {
            NewsItemId = item.Id,
            Title = TextUtil.Truncate(title, 512),
            Lead = item.GeneratedLead ?? "",
            Summary = item.GeneratedSummary ?? "",
            Body = body,
            Language = item.GeneratedLanguage ?? "",
            Category = NewsCategories.Normalize(item.Category),
            Tags = item.Tags ?? "",
            FactsJson = current.FirstOrDefault()?.FactsJson ?? "[]",
            TitleVariantsJson = variantsJson,
            PromptVersion = TextUtil.Truncate(promptVersion, 64),
            Model = TextUtil.Truncate(model, 128),
            ImagePromptJson = current.FirstOrDefault()?.ImagePromptJson ?? "{}",
            ValidationStatus = TextUtil.Truncate(item.ValidationStatus ?? "", 32),
            IsActive = true
        };
        _db.GeneratedPosts.Add(row);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Version #{Id} ({V}) recorded for item #{Item}", row.Id, row.PromptVersion, item.Id);
        return row.Id;
    }

    /// <summary>Make a previous version active again and copy it onto the item (restore = undo).</summary>
    public async Task<(bool Ok, string? Error, VersionInfo? Version)> RestoreAsync(
        int itemId, int postId, CancellationToken ct)
    {
        var item = await _db.NewsItems.FindAsync([itemId], ct);
        if (item == null) return (false, "news item not found", null);
        var post = await _db.GeneratedPosts.FirstOrDefaultAsync(g => g.Id == postId && g.NewsItemId == itemId, ct);
        if (post == null) return (false, "version not found for this item", null);

        foreach (var g in await _db.GeneratedPosts.Where(g => g.NewsItemId == itemId).ToListAsync(ct))
            g.IsActive = g.Id == postId;

        item.GeneratedTitle = post.Title;
        item.GeneratedLead = post.Lead;
        item.GeneratedBody = post.Body;
        item.GeneratedSummary = post.Summary;
        item.GeneratedLanguage = post.Language;
        item.TitleVariantsJson = string.IsNullOrWhiteSpace(post.TitleVariantsJson) ? "[]" : post.TitleVariantsJson;
        item.Category = NewsCategories.Normalize(post.Category);
        item.Tags = post.Tags;
        item.GeneratedAt = DateTime.UtcNow;
        item.GenerationModel = post.Model;
        item.ValidationStatus = post.ValidationStatus;
        item.UpdatedAt = DateTime.UtcNow;
        if (item.Status is NewsStatus.New or NewsStatus.Processing or NewsStatus.Generated)
        {
            // Same authority as every other status write: restoring text produces a draft, and the
            // legal-move table decides whether the item can enter Review. A refusal is logged and the
            // restored text is kept — undo must not silently discard the operator's restore.
            if (!NewsStatusTransitions.Apply(item, NewsStatus.Review, NewsStatusActor.Operator,
                    out var statusError, $"restored version #{postId}"))
                _log.LogWarning("Restore could not move #{Item} to Review: {Err}", itemId, statusError);
        }
        // the restored text is a new candidate: re-run the post quality gate instead of trusting the
        // score that belonged to the previous text
        NewsPipeline.ApplyQuality(item, NewsPipeline.TranslationGateResultFor(item), post.ValidationStatus);
        NewsPipeline.ReconcileQualityStatus(item);
        await _db.SaveChangesAsync(ct);
        _log.LogInformation("Restored version #{Post} for item #{Item} (quality {Q})", postId, itemId, item.QualityStatus);

        var info = new VersionInfo(post.Id, post.Title, post.Lead ?? "", post.Body, post.Tags, post.Category,
            post.PromptVersion, post.Model, post.ValidationStatus, post.Language, true, post.CreatedAt, post.Error,
            item.TitleVariantsJson);
        return (true, null, info);
    }
}
