using Microsoft.EntityFrameworkCore;
using Webezida.Data;
using Webezida.Models;

namespace Webezida.Services;

/// <summary>
/// Bounded cross-source research stage. It reuses the configured RSS/HTML sources and the existing
/// SSRF-safe collector, looking for independent items whose titles/descriptions overlap the current
/// story. It stores provenance as NewsItemSource links; a finding is a lead for editorial checking,
/// never an unconditional fact. The stage is opt-in so existing deployments keep their network and
/// cost profile until an operator enables it.
/// </summary>
public sealed class ResearchEngine
{
    private readonly AppDbContext _db;
    private readonly RssCollector _collector;
    private readonly IConfiguration _configuration;
    private readonly ILogger<ResearchEngine> _log;

    public ResearchEngine(AppDbContext db, RssCollector collector, IConfiguration configuration,
        ILogger<ResearchEngine> log)
    {
        _db = db;
        _collector = collector;
        _configuration = configuration;
        _log = log;
    }

    public bool Enabled => _configuration.GetValue("Newsroom:ResearchEnabled", false);

    public async Task<IReadOnlyList<ResearchFinding>> EnrichAsync(
        NewsItem item, string primarySourceName, CancellationToken ct)
    {
        if (!Enabled || item.Id <= 0) return [];

        var terms = Terms(item.Title + " " + item.Category);
        if (terms.Count < 1) return [];
        var maxSources = Math.Clamp(_configuration.GetValue("Newsroom:ResearchMaxSources", 4), 1, 8);
        var maxItems = Math.Clamp(_configuration.GetValue("Newsroom:ResearchMaxItemsPerSource", 8), 2, 20);
        var maxFindings = Math.Clamp(_configuration.GetValue("Newsroom:ResearchMaxFindings", 4), 1, 12);

        var sources = await _db.Sources.AsNoTracking()
            .Where(x => x.Enabled && x.Name != primarySourceName)
            .OrderBy(x => x.Priority).ThenBy(x => x.Id)
            .Take(maxSources).ToListAsync(ct);
        var findings = new List<ResearchFinding>();
        foreach (var source in sources)
        {
            ct.ThrowIfCancellationRequested();
            var (items, error) = await _collector.FetchAsync(source.FeedUrl, source.Name, maxItems, ct, source.Type);
            if (error != null)
            {
                _log.LogDebug("Research source {Source} skipped: {Error}", source.Name, error);
                continue;
            }
            foreach (var candidate in items)
            {
                if (findings.Count >= maxFindings) break;
                if (string.IsNullOrWhiteSpace(candidate.Url)
                    || string.Equals(TextUtil.NormalizeUrl(candidate.Url), item.NormalizedUrl,
                        StringComparison.OrdinalIgnoreCase)) continue;
                var haystack = (candidate.Title + " " + candidate.Description).ToLowerInvariant();
                var matched = terms.Where(haystack.Contains).Distinct(StringComparer.Ordinal).ToArray();
                if (matched.Length == 0) continue;
                var score = Math.Round((double)matched.Length / terms.Count, 3);
                if (score < 0.2 && matched.Length < 2) continue;
                var candidateUrl = TextUtil.Truncate(candidate.Url.Trim(), 2048);
                if (item.LinkedSources.Any(x => string.Equals(
                            TextUtil.NormalizeUrl(x.SourceUrl), TextUtil.NormalizeUrl(candidateUrl),
                            StringComparison.OrdinalIgnoreCase))
                    || await _db.NewsItemSources.AnyAsync(x => x.NewsItemId == item.Id
                        && x.SourceUrl == candidateUrl, ct)) continue;
                item.LinkedSources.Add(new NewsItemSource
                {
                    NewsItemId = item.Id,
                    SourceName = TextUtil.Truncate(source.Name, 160),
                    SourceUrl = candidateUrl,
                    Title = TextUtil.Truncate(candidate.Title, 512),
                    PublishedAt = candidate.PublishedAt,
                    FetchedAt = DateTime.UtcNow
                });
                findings.Add(new ResearchFinding(source.Name, candidate.Url, candidate.Title,
                    TextUtil.Truncate(candidate.Description, 600), candidate.PublishedAt, score, matched));
            }
        }
        return findings;
    }

    /// <summary>Turns stored, independently sourced headlines into explicitly labelled prompt facts.</summary>
    public static IReadOnlyList<string> FactsFor(NewsItem item)
    {
        var primary = TextUtil.NormalizeUrl(item.CanonicalUrl);
        return item.LinkedSources
            .Where(x => !string.Equals(TextUtil.NormalizeUrl(x.SourceUrl), primary,
                StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(x.Title))
            .Take(8)
            .Select(x => $"Дополнительный источник для сверки ({x.SourceName}): {x.Title}")
            .ToArray();
    }

    private static List<string> Terms(string value)
    {
        var stop = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "the", "and", "for", "with", "from", "this", "that", "news", "новости", "для", "как", "это", "из"
        };
        return value.Split([' ', '\t', '\r', '\n', ',', '.', ':', ';', '!', '?', '—', '-', '/', '\\'],
                StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim().ToLowerInvariant())
            .Where(x => x.Length >= 4 && !stop.Contains(x))
            .Distinct(StringComparer.Ordinal)
            .Take(10)
            .ToList();
    }
}

public sealed record ResearchFinding(string SourceName, string Url, string Title, string Description,
    DateTime? PublishedAt, double Score, IReadOnlyList<string> MatchedTerms);
