using System.ComponentModel.DataAnnotations;

namespace Webezida.Models;

/// <summary>Image history of a news item: the ORIGINAL news picture that was extracted from the
/// source article, downloaded to local storage and kept with full provenance. Nothing is
/// generated — meme search and meme generation were removed (TASK.md sections 11-14).</summary>
public class NewsImage
{
    public int Id { get; set; }
    public int NewsItemId { get; set; }
    public NewsItem? NewsItem { get; set; }
    /// <summary>Only "original" is produced now; older rows may still carry "reference".</summary>
    [MaxLength(16)] public string Kind { get; set; } = "original";
    [MaxLength(512)] public string LocalPath { get; set; } = "";
    [MaxLength(2048)] public string SourceUrl { get; set; } = "";
    // provenance: never masked, never deleted
    [MaxLength(2048)] public string SourcePageUrl { get; set; } = "";
    [MaxLength(160)] public string Author { get; set; } = "";
    [MaxLength(128)] public string License { get; set; } = "";
    public int Width { get; set; }
    public int Height { get; set; }
    [MaxLength(32)] public string Status { get; set; } = "ready"; // ready|error|unavailable|blocked
    [MaxLength(1024)] public string? Error { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public static class NewsImageKinds
{
    public const string Original = "original";
}
