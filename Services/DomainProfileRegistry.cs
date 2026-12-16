using Webezida.Models;

namespace Webezida.Services;

/// <summary>
/// Config-driven registry of <see cref="DomainProfile"/> values.
///
/// Configuration shape (appsettings.json):
/// <code>
/// "DomainProfiles": {
///   "Default": "general",
///   "BySource": { "<source row name>": "<profile id>" },
///   "Profiles": [ { "Id": "general", ... }, { "Id": "some-domain", ... } ]
/// }
/// </code>
///
/// Resolution order for one item: the "BySource" entry for the item's source name, then the
/// configured "Default", then <see cref="Fallback"/>. Every one of those three can be absent —
/// a missing section, a missing default, a source that is not mapped — and the registry still
/// answers, because a startup that throws on an incomplete profile section is a worse failure than
/// a generic profile.
///
/// Registered as a singleton: the profiles are configuration, they do not change per request, and
/// the prompt builder is static and must not need a scoped service.
/// </summary>
public sealed class DomainProfileRegistry
{
    public const string SectionName = "DomainProfiles";

    /// <summary>Slug of the built-in fallback, also the slug of the "general" seed profile.</summary>
    public const string FallbackId = "general";

    /// <summary>Used when configuration names no profile at all. Deliberately empty of domain
    /// content: with no configured domain the service must not pretend to know one.</summary>
    public static DomainProfile Fallback { get; } = new()
    {
        Id = FallbackId,
        DisplayName = "General",
    };

    private readonly IReadOnlyList<DomainProfile> _profiles;
    private readonly IReadOnlyDictionary<string, string> _bySource;
    private readonly string _defaultId;

    public DomainProfileRegistry(IConfiguration cfg, ILogger<DomainProfileRegistry> log)
    {
        _profiles = Load(cfg, log);
        _defaultId = (cfg[$"{SectionName}:Default"] ?? "").Trim();
        var bySource = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in cfg.GetSection($"{SectionName}:BySource").GetChildren())
        {
            var id = (child.Value ?? "").Trim();
            if (id.Length == 0) continue;
            bySource[child.Key] = id;
            if (Find(id) == null)
                log.LogWarning("DomainProfiles:BySource maps {Source} to '{Id}', which is not a configured profile; that source falls back to the default profile",
                    child.Key, id);
        }

        _bySource = bySource;

        if (_profiles.Count == 0)
        {
            log.LogWarning("No {Section} section configured — every item is generated with the bare fallback profile (no domain vocabulary)",
                SectionName);
        }
        else if (Find(_defaultId) == null)
        {
            log.LogWarning("DomainProfiles:Default is '{Id}', which is not a configured profile — the first configured profile is used instead",
                _defaultId);
        }
        log.LogInformation("Domain profiles: {Count} loaded ({Ids}), default '{Default}', {Mapped} source mapping(s)",
            _profiles.Count, string.Join(", ", _profiles.Select(p => p.Id)),
            Find(_defaultId)?.Id ?? FallbackId, _bySource.Count);
    }

    private static IReadOnlyList<DomainProfile> Load(IConfiguration cfg, ILogger log)
    {
        var list = cfg.GetSection($"{SectionName}:Profiles").Get<List<DomainProfile>>() ?? [];
        var result = new List<DomainProfile>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in list)
        {
            p.Id = (p.Id ?? "").Trim();
            if (p.Id.Length == 0) { log.LogWarning("DomainProfiles: entry without an Id was skipped"); continue; }
            if (!seen.Add(p.Id)) { log.LogWarning("DomainProfiles: duplicate profile id '{Id}' was skipped", p.Id); continue; }
            if (!p.Enabled) { log.LogInformation("Domain profile '{Id}' is disabled in configuration and will not be selected", p.Id); continue; }
            p.KeepSpelling = Clean(p.KeepSpelling);
            p.StopTerms = Clean(p.StopTerms);
            if (string.IsNullOrWhiteSpace(p.DisplayName)) p.DisplayName = p.Id;
            result.Add(p);
        }
        return result;

        static string[] Clean(string[]? values) => (values ?? [])
            .Select(v => (v ?? "").Trim())
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private DomainProfile? Find(string? id) =>
        id is { Length: > 0 } ? _profiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) : null;

    public IReadOnlyList<DomainProfile> Profiles => _profiles;

    public string DefaultId => Find(_defaultId)?.Id ?? (_profiles.Count > 0 ? _profiles[0].Id : FallbackId);

    public DomainProfile Default => Find(_defaultId) ?? (_profiles.Count > 0 ? _profiles[0] : Fallback);

    public bool TryGet(string? id, out DomainProfile profile)
    {
        var found = Find(id);
        profile = found ?? Default;
        return found != null;
    }

    /// <summary>Profile for a source row. Unknown or unmapped source names get the default profile;
    /// this is a fallback, not a rewrite — <see cref="NewsPipeline"/> records the id it used.</summary>
    public DomainProfile ForSource(string? sourceName)
    {
        if (!string.IsNullOrWhiteSpace(sourceName)
            && _bySource.TryGetValue(sourceName.Trim(), out var id)
            && Find(id) is { } mapped)
            return mapped;
        return Default;
    }

    /// <summary>What the admin API reports: every profile plus the selection rules, so the panel can
    /// show which profile a source resolves to without guessing.</summary>
    public object ToAdmin() => new
    {
        defaultId = DefaultId,
        fallbackId = FallbackId,
        profiles = _profiles.Select(p => new
        {
            p.Id, p.DisplayName, p.Identity, p.Vocabulary, p.Tone, p.KeepSpelling, p.StopTerms
        }).ToList(),
        bySource = _bySource.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase)
    };
}
