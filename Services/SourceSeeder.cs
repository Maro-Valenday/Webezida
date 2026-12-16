using Microsoft.EntityFrameworkCore;
using Webezida.Data;
using Webezida.Models;

namespace Webezida.Services;

public static class SourceSeeder
{
    public static async Task EnsureSeededAsync(IServiceProvider sp)
    {
        using var scope = sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cfg = scope.ServiceProvider.GetRequiredService<IConfiguration>();
        await db.Database.EnsureCreatedAsync();
        var sources = cfg.GetSection("Sources").Get<List<SourceSeed>>() ?? [];
        if (!await db.Sources.AnyAsync())
        {
            foreach (var s in sources) db.Sources.Add(Build(s));
            await db.SaveChangesAsync();
            return;
        }
        // Idempotent config sync: routing and enablement, never fetch state.
        //
        // Synced: Language, ContentType, DomainProfileId, Priority, FeedUrl, SiteUrl, Enabled. These
        // are the inputs of collection routing, so a configuration fix must take effect without the
        // operator having to re-touch every row.
        //
        // Enabled IS synced (spec section 1). It was deliberately not synced before, on the grounds
        // that the admin panel owns it and a stale appsettings.json must not switch off a source the
        // operator just turned on. That reasoning only holds while the panel and the file agree, and
        // they cannot: appsettings.json is the only copy that travels with a deployment, so a source
        // disabled in the file stayed enabled in the database and kept being collected against the
        // operator's written intent. Configuration is now authoritative for BOTH directions - the
        // file and the panel must be treated as one setting with two editors, and a deployment is
        // the editor of record.
        //
        // NEVER synced, on purpose: every fetch-state field (LastFetchedAt, LastStatus, LastError,
        // LastItemCount). Fetch state describes what happened, not what was configured; re-syncing it
        // would reset the retry ledger of a feed that is currently backing off and wipe the record a
        // failing source's operator needs to see.
        var configuredNames = sources
            .Select(s => s.Name.Trim())
            .Where(name => name.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var s in sources)
        {
            var existing = await db.Sources.FirstOrDefaultAsync(x => x.Name == s.Name);
            if (existing == null)
            {
                db.Sources.Add(Build(s));
                continue;
            }
            var urlChanged = existing.FeedUrl != s.FeedUrl || existing.SiteUrl != (s.SiteUrl ?? "");
            var route = (s.Language ?? "en").Trim().ToLowerInvariant();
            var type = NewsContentTypes.Resolve(s.ContentType).Type;
            var profile = (s.DomainProfileId ?? "").Trim();
            var sourceType = string.IsNullOrWhiteSpace(s.Type) ? "rss" : s.Type.Trim().ToLowerInvariant();
            var category = NewsCategories.Normalize(s.CategoryHint);
            if (urlChanged)
            {
                existing.FeedUrl = s.FeedUrl;
                existing.SiteUrl = s.SiteUrl ?? "";
                existing.LastStatus = "never"; // re-fetch with corrected URL
                existing.LastError = null;
            }
            if (!string.Equals(existing.Language, route, StringComparison.OrdinalIgnoreCase))
                existing.Language = route;
            if (existing.ContentType != type) existing.ContentType = type;
            if (!string.Equals(existing.DomainProfileId, profile, StringComparison.Ordinal))
                existing.DomainProfileId = profile;
            if (!string.Equals(existing.Type, sourceType, StringComparison.OrdinalIgnoreCase))
                existing.Type = sourceType;
            if (!string.Equals(existing.CategoryHint, category, StringComparison.OrdinalIgnoreCase))
                existing.CategoryHint = category;
            if (existing.Priority != s.Priority) existing.Priority = s.Priority;
            if (existing.Enabled != s.Enabled) existing.Enabled = s.Enabled;
            var interval = s.IntervalMinutes <= 0 ? 30 : s.IntervalMinutes;
            if (existing.IntervalMinutes != interval) existing.IntervalMinutes = interval;
        }
        // A deployment's source list is authoritative.  Keep removed rows for history and retry
        // diagnostics, but stop collecting them so stale feeds cannot continue after configuration
        // removal.  An empty list remains a no-op to preserve an intentionally database-managed setup.
        if (configuredNames.Count > 0)
        {
            var removed = await db.Sources.Where(x => x.Enabled && !configuredNames.Contains(x.Name)).ToListAsync();
            foreach (var source in removed) source.Enabled = false;
        }
        await db.SaveChangesAsync();
    }

    private static Source Build(SourceSeed s) => new()
    {
        Name = s.Name, FeedUrl = s.FeedUrl, SiteUrl = s.SiteUrl ?? "",
        Type = s.Type ?? "rss", CategoryHint = NewsCategories.Normalize(s.CategoryHint),
        Language = (s.Language ?? "en").Trim().ToLowerInvariant(), Enabled = s.Enabled,
        ContentType = NewsContentTypes.Resolve(s.ContentType).Type,
        DomainProfileId = (s.DomainProfileId ?? "").Trim(),
        Priority = s.Priority, IntervalMinutes = s.IntervalMinutes <= 0 ? 30 : s.IntervalMinutes
    };

    private sealed class SourceSeed
    {
        public string Name { get; set; } = "";
        public string FeedUrl { get; set; } = "";
        public string? SiteUrl { get; set; }
        public string? Type { get; set; }
        public string? CategoryHint { get; set; }
        public string? Language { get; set; }
        /// <summary>Publishing form of everything this source offers ("news" / "post" /
        /// "developerdiary"). Absent means the documented default, News.</summary>
        public string? ContentType { get; set; }
        /// <summary>Slug of the configured domain profile whose vocabulary the drafts for this source
        /// are written with. Optional: an empty value resolves to the registry default at ingest.</summary>
        public string? DomainProfileId { get; set; }
        public bool Enabled { get; set; } = true;
        public int Priority { get; set; }
        public int IntervalMinutes { get; set; } = 30;
    }
}
