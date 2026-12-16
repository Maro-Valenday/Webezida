using System.ComponentModel.DataAnnotations;

namespace Webezida.Models;

/// <summary>Durable lease held by a collector deployment.</summary>
public sealed class CollectorLease
{
    [Key, MaxLength(64)] public string LeaseKey { get; set; } = "collector";
    [Required, MaxLength(64)] public string OwnerId { get; set; } = "";
    public DateTime LeaseUntilUtc { get; set; }
    public long Version { get; set; }
}
