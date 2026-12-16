using System.ComponentModel.DataAnnotations;

namespace Webezida.Models;

public class Source
{
    public int Id { get; set; }
    [MaxLength(160)] public string Name { get; set; } = "";
    [MaxLength(1024)] public string FeedUrl { get; set; } = "";
    [MaxLength(1024)] public string SiteUrl { get; set; } = "";
    [MaxLength(32)] public string Type { get; set; } = "rss";
    [MaxLength(32)] public string CategoryHint { get; set; } = "other";
    [MaxLength(16)] public string Language { get; set; } = "en";
    /// <summary>Content axis every item from this source gets. This is what the language-aware
    /// collector routes on, and what keeps a devblog entry from being deduped against a news note.
    /// Sources seeded before this axis existed stay <see cref="NewsContentType.News"/>.</summary>
    public NewsContentType ContentType { get; set; } = NewsContentType.News;
    /// <summary>Slug of the configured domain profile whose vocabulary the drafts for this source are
    /// written with. Empty means "resolve from <c>DomainProfiles:BySource</c>, then the default", so a
    /// source row may name its domain explicitly or be mapped to one from configuration — both are
    /// configuration, neither is compiled in.</summary>
    [MaxLength(64)] public string DomainProfileId { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public int Priority { get; set; } = 0;
    public int IntervalMinutes { get; set; } = 30;
    public DateTime? LastFetchedAt { get; set; }
    [MaxLength(32)] public string LastStatus { get; set; } = "never";
    [MaxLength(1024)] public string? LastError { get; set; }
    public int LastItemCount { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
