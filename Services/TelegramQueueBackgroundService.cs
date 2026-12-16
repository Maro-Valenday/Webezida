using Microsoft.EntityFrameworkCore;
using Webezida.Data;
using Webezida.Models;

namespace Webezida.Services;

/// <summary>Durable queue worker. Registration is intentionally owned by Program.cs.</summary>
public sealed class TelegramQueueBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scope;
    private readonly IConfiguration _cfg;
    private readonly ILogger<TelegramQueueBackgroundService> _log;
    private readonly string _owner = Guid.NewGuid().ToString("N");

    public TelegramQueueBackgroundService(IServiceScopeFactory scope, IConfiguration cfg, ILogger<TelegramQueueBackgroundService> log)
    { _scope = scope; _cfg = cfg; _log = log; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = TelegramOptions.From(_cfg);
        if (!options.Enabled || options.Mode == TelegramPublicationModes.Disabled)
        { _log.LogInformation("Telegram queue disabled"); return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(options, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _log.LogError(ex, "Telegram queue cycle failed"); }
            try { await Task.Delay(TimeSpan.FromSeconds(options.PollSeconds), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task RunOnceAsync(TelegramOptions options, CancellationToken ct)
    {
        if (!options.Enabled || options.Mode == TelegramPublicationModes.Disabled) return;
        using var scope = _scope.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await EnqueuePublishedAsync(db, options, ct);
        var publisher = scope.ServiceProvider.GetRequiredService<TelegramPublisher>();
        var now = DateTime.UtcNow;
        var rows = await db.Set<TelegramPublication>().Where(x =>
                (x.Status == TelegramPublicationStatuses.Pending || x.Status == TelegramPublicationStatuses.Retry)
                && (x.NextAttemptAt == null || x.NextAttemptAt <= now)
                && (x.ClaimedUntilUtc == null || x.ClaimedUntilUtc <= now))
            .OrderBy(x => x.CreatedAt).Take(10).ToListAsync(ct);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            var claimed = await db.Set<TelegramPublication>().Where(x => x.Id == row.Id
                && (x.Status == TelegramPublicationStatuses.Pending || x.Status == TelegramPublicationStatuses.Retry)
                && (x.ClaimedUntilUtc == null || x.ClaimedUntilUtc <= now))
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, TelegramPublicationStatuses.Sending)
                    .SetProperty(x => x.ClaimOwner, _owner)
                    .SetProperty(x => x.ClaimedUntilUtc, now.AddMinutes(5))
                    .SetProperty(x => x.AttemptCount, x => x.AttemptCount + 1)
                    .SetProperty(x => x.UpdatedAt, now), ct);
            if (claimed != 1) continue;
            // ExecuteUpdateAsync bypasses EF's change tracker. Keep the tracked row in sync before
            // applying the max-attempt decision, otherwise every retry would observe the stale zero.
            row.Status = TelegramPublicationStatuses.Sending;
            row.ClaimOwner = _owner;
            row.ClaimedUntilUtc = now.AddMinutes(5);
            row.AttemptCount++;
            row.UpdatedAt = now;
            var item = await db.NewsItems.Include(x => x.Generations)
                .FirstOrDefaultAsync(x => x.Id == row.NewsItemId && x.Status == NewsStatus.Published, ct);
            if (item == null) { row.Status = TelegramPublicationStatuses.Blocked; row.LastError = "news item is no longer published"; await db.SaveChangesAsync(ct); continue; }
            if (options.IsTest)
            {
                row.Status = TelegramPublicationStatuses.Test; row.ProviderMessageId = "test:" + row.Id;
                row.LastError = null; row.SentAt = now; row.ClaimedUntilUtc = null; row.UpdatedAt = now;
                await db.SaveChangesAsync(ct); continue;
            }
            var image = await db.Set<NewsImage>().Where(x => x.NewsItemId == item.Id && x.Status == "ready")
                .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(ct);
            var result = await publisher.SendAsync(item, image, options, ct);
            row.PayloadHash = result.PayloadHash; row.ClaimedUntilUtc = null; row.UpdatedAt = DateTime.UtcNow;
            if (result.Ok) { row.Status = TelegramPublicationStatuses.Sent; row.ProviderMessageId = result.MessageId; row.LastError = null; row.SentAt = DateTime.UtcNow; }
            else if (result.Blocked) { row.Status = TelegramPublicationStatuses.Blocked; row.LastError = result.Error; }
            else if (result.Retryable && row.AttemptCount < options.MaxAttempts)
            {
                row.Status = TelegramPublicationStatuses.Retry;
                row.LastError = result.Error;
                var retrySeconds = result.RetryAfterSeconds
                    ?? (int)Math.Min(3600, options.RetrySeconds * Math.Pow(2, Math.Max(0, row.AttemptCount - 1)));
                row.NextAttemptAt = DateTime.UtcNow.AddSeconds(Math.Clamp(retrySeconds, 1, 3600));
            }
            else { row.Status = TelegramPublicationStatuses.Failed; row.LastError = result.Error; }
            await db.SaveChangesAsync(ct);
        }
    }

    private static async Task EnqueuePublishedAsync(AppDbContext db, TelegramOptions options, CancellationToken ct)
    {
        var items = await db.NewsItems.AsNoTracking().Where(x => x.Status == NewsStatus.Published)
            .OrderByDescending(x => x.PublishedAt).Take(100).Select(x => x.Id).ToListAsync(ct);
        foreach (var id in items)
        {
            if (await db.Set<TelegramPublication>().AnyAsync(x => x.NewsItemId == id, ct)) continue;
            db.Set<TelegramPublication>().Add(new TelegramPublication
            {
                NewsItemId = id, Mode = options.Mode, Status = TelegramPublicationStatuses.Pending,
                IdempotencyKey = "news:" + id, NextAttemptAt = DateTime.UtcNow
            });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { db.ChangeTracker.Clear(); }
        }
    }
}
