using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace Webezida.Models;

/// <summary>Durable, idempotent Telegram delivery ledger for a published news item.</summary>
[Index(nameof(NewsItemId), IsUnique = true)]
[Index(nameof(Status), nameof(NextAttemptAt))]
public sealed class TelegramPublication
{
    public int Id { get; set; }
    public int NewsItemId { get; set; }
    public NewsItem? NewsItem { get; set; }

    [MaxLength(96)] public string IdempotencyKey { get; set; } = "";
    [MaxLength(16)] public string Mode { get; set; } = TelegramPublicationModes.Test;
    [MaxLength(16)] public string Status { get; set; } = TelegramPublicationStatuses.Pending;
    public int AttemptCount { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public DateTime? ClaimedUntilUtc { get; set; }
    [MaxLength(96)] public string? ClaimOwner { get; set; }
    [MaxLength(128)] public string? ProviderMessageId { get; set; }
    [MaxLength(1024)] public string? LastError { get; set; }
    [MaxLength(64)] public string? PayloadHash { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? SentAt { get; set; }
}

public static class TelegramPublicationStatuses
{
    public const string Pending = "pending";
    public const string Sending = "sending";
    public const string Sent = "sent";
    public const string Test = "test";
    public const string Retry = "retry";
    public const string Failed = "failed";
    public const string Blocked = "blocked";
}

public static class TelegramPublicationModes
{
    public const string Disabled = "disabled";
    public const string Test = "test";
    public const string Automatic = "automatic";
}
