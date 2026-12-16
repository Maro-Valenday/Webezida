using Webezida.Models;

namespace Webezida.Services;

/// <summary>
/// Chooses which enabled sources a collection cycle touches.
///
/// The old query was a flat <c>Where(s =&gt; s.Enabled).OrderBy(s =&gt; s.Priority)</c>: every enabled
/// feed was fetched on every cycle, and <c>Source.Language</c> — a column the seeder had always
/// written and nothing had ever read — had no effect on anything.
///
/// Routing is by language AND content type, both of which the source row already carries. Ordering
/// stays deterministic — priority, then insertion id — so a cycle is reproducible and the
/// incremental "fetched recently" skip cannot be starved by an unstable sort.
///
/// An empty filter means "no filter", which is what keeps an existing deployment unchanged: with
/// nothing configured, the selection is exactly the old query.
/// </summary>
public static class SourceCollectionRouter
{
    /// <summary>Splits a configured filter ("en, ru" / "en;ru") into comparable tokens.</summary>
    public static IReadOnlyList<string> ParseFilter(string? configured) =>
        (configured ?? "").Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim().ToLowerInvariant())
            .Where(t => t.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    /// <summary>Language of a source row reduced to its primary subtag, so "en-US" and "en" route
    /// together. Never rewrites the stored value — the column keeps whatever the operator typed.</summary>
    public static string LanguageOf(string? language) =>
        (language ?? "").Trim().ToLowerInvariant().Split('-', '_')[0];

    /// <summary>Parses a content-type filter. Unrecognised tokens are dropped and reported through
    /// <paramref name="unrecognized"/> instead of being turned into a silent "all".</summary>
    public static IReadOnlyList<NewsContentType> ParseTypes(
        IReadOnlyList<string>? tokens, out IReadOnlyList<string> unrecognized)
    {
        var bad = new List<string>();
        var good = new List<NewsContentType>();
        foreach (var t in tokens ?? [])
        {
            if (NewsContentTypes.TryParse(t, out var parsed)) good.Add(parsed);
            else bad.Add(t);
        }
        unrecognized = bad;
        return good.Distinct().ToArray();
    }

    public static IReadOnlyList<Source> Select(
        IEnumerable<Source> enabled, IReadOnlyList<string>? languages, IReadOnlyList<string>? contentTypes)
    {
        var langs = (languages ?? []).Select(LanguageOf).Where(l => l.Length > 0)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var types = ParseTypes(contentTypes, out _).ToHashSet();
        return enabled
            .Where(s => s.Enabled)
            .OrderBy(s => s.Priority)
            .ThenBy(s => s.Id)
            .Where(s => langs.Count == 0 || langs.Contains(LanguageOf(s.Language)))
            .Where(s => types.Count == 0 || types.Contains(s.ContentType))
            .ToList();
    }

    public static IReadOnlyList<Source> Select(IEnumerable<Source> enabled, SourceRouteFilter filter) =>
        Select(enabled, filter.Languages, filter.ContentTypes)
            .Where(s => filter.SourceNames.Count == 0 || filter.SourceNames.Contains(s.Name, StringComparer.OrdinalIgnoreCase))
            .ToList();
}

/// <summary>
/// The routing filter one collection cycle runs with, parsed from configuration exactly once.
///
/// It exists so the background collector and the <c>GET /api/admin/collect/route</c> diagnostic cannot
/// disagree: both read the same two keys through this type, so "which sources did the last run touch"
/// and "which sources would a run touch now" are answered by the same code path rather than by two
/// hand-parsed copies of the same strings. Unrecognised content-type tokens are carried, not dropped:
/// a typo in configuration must be visible instead of quietly widening the selection to everything.
/// </summary>
public sealed record SourceRouteFilter(
    IReadOnlyList<string> Languages,
    IReadOnlyList<string> ContentTypes,
    IReadOnlyList<NewsContentType> ParsedContentTypes,
    IReadOnlyList<string> UnrecognizedContentTypes)
{
    public IReadOnlyList<string> SourceNames { get; init; } = [];
    /// <summary>No filter at all — "every enabled source", which is exactly the pre-routing behaviour.</summary>
    public static SourceRouteFilter None { get; } =
        new([], [], [], []);

    public bool IsEmpty => Languages.Count == 0 && ContentTypes.Count == 0 && SourceNames.Count == 0;

    public static SourceRouteFilter FromConfiguration(IConfiguration cfg)
    {
        var langs = SourceCollectionRouter.ParseFilter(cfg["Collector:Languages"]);
        var types = SourceCollectionRouter.ParseFilter(cfg["Collector:ContentTypes"]);
        var parsed = SourceCollectionRouter.ParseTypes(types, out var bad);
        return new SourceRouteFilter(langs, types, parsed, bad)
        {
            SourceNames = (cfg["Collector:SourceNames"] ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };
    }

    /// <summary>One-line form used in the collector's startup log and in the API answer, so both
    /// surfaces describe the same cycle in the same words.</summary>
    public string Describe() => IsEmpty
        ? "all enabled sources (no Collector:Languages / Collector:ContentTypes filter)"
        : $"languages=[{string.Join(",", Languages)}] contentTypes=[{string.Join(",", ContentTypes)}] sources=[{string.Join(",", SourceNames)}]"
            + (UnrecognizedContentTypes.Count > 0
                ? $" (unrecognized, ignored: {string.Join(",", UnrecognizedContentTypes)})" : "");
}
