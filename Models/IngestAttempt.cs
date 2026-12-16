using System.ComponentModel.DataAnnotations;

namespace Webezida.Models;

/// <summary>Technical retry record for a URL whose extraction/ingest failed.
/// Never shown in the news feed (spec sections 5-7); drives bounded retry with backoff.</summary>
public class IngestAttempt
{
    public int Id { get; set; }
    [MaxLength(160)] public string SourceName { get; set; } = "";
    [MaxLength(2048)] public string SourceUrl { get; set; } = "";
    [MaxLength(2048)] public string NormalizedUrl { get; set; } = "";
    public int AttemptCount { get; set; }
    [MaxLength(1024)] public string? LastError { get; set; }
    public DateTime? NextRetryAt { get; set; }
    [MaxLength(32)] public string Status { get; set; } = "deferred"; // deferred|failed|ok
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
