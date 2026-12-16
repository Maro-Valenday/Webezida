using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Webezida.Models;

[Index(nameof(IdempotencyKey), IsUnique = true)]
[Index(nameof(Status), nameof(NextAttemptAt))]
public sealed class InferenceTask
{
    public long Id { get; set; }
    [Required, MaxLength(160)] public string IdempotencyKey { get; set; } = "";
    [Required, MaxLength(64)] public string Operation { get; set; } = "";
    public int? NewsItemId { get; set; }
    [Required, MaxLength(16)] public string Status { get; set; } = InferenceTaskStatuses.Pending;
    public int AttemptCount { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public DateTime? LeaseUntilUtc { get; set; }
    [MaxLength(96)] public string? ClaimOwner { get; set; }
    [MaxLength(1024)] public string? LastError { get; set; }
    public string? ResultText { get; set; }
    [MaxLength(128)] public string? ResultModel { get; set; }
    public bool ResultStructured { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public DateTime? CancelledAt { get; set; }
}

public static class InferenceTaskStatuses
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Retry = "retry";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}
