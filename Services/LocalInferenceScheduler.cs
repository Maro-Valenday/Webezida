using Microsoft.EntityFrameworkCore;
using Webezida.Data;
using Webezida.Models;

namespace Webezida.Services;

/// <summary>Durable, single-flight scheduler for the one-slot local llama server.</summary>
public sealed class LocalInferenceScheduler
{
    private readonly IServiceScopeFactory _scopes;
    private readonly IConfiguration _configuration;
    private readonly ILogger<LocalInferenceScheduler> _log;
    private readonly SemaphoreSlim _flight = new(1, 1);
    private readonly string _owner = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    public LocalInferenceScheduler(IServiceScopeFactory scopes, IConfiguration configuration, ILogger<LocalInferenceScheduler> log)
    { _scopes = scopes; _configuration = configuration; _log = log; }

    public async Task<LocalAgentCompletionResult> ExecuteAsync(string key, string operation, int? newsItemId,
        Func<CancellationToken, Task<LocalAgentCompletionResult>> callback, CancellationToken ct)
    {
        var maxAttempts = Math.Clamp(_configuration.GetValue("Newsroom:InferenceMaxAttempts", 3), 1, 8);
        var queueSeconds = Math.Clamp(_configuration.GetValue("Newsroom:InferenceQueueTimeoutSeconds", 180), 5, 1800);
        var requestSeconds = Math.Clamp(_configuration.GetValue("Newsroom:InferenceRequestTimeoutSeconds", 120), 10, 900);
        var task = await GetOrCreateAsync(key, operation, newsItemId, ct);
        if (task.Status == InferenceTaskStatuses.Completed && task.ResultText is not null)
            return new(true, task.ResultStructured, task.ResultText, task.ResultModel ?? "", null, TimeSpan.Zero);
        if (task.Status == InferenceTaskStatuses.Cancelled)
            return Failure("inference task cancelled");

        bool acquired;
        try { acquired = await _flight.WaitAsync(TimeSpan.FromSeconds(queueSeconds), ct); }
        catch (OperationCanceledException) { await MarkAsync(task.Id, InferenceTaskStatuses.Cancelled, "queue wait cancelled"); return Failure("inference queue wait cancelled"); }
        if (!acquired) { await MarkAsync(task.Id, InferenceTaskStatuses.Failed, "inference queue timeout"); return Failure("inference queue timeout"); }

        try
        {
            await RecoverExpiredAsync(ct);
            task = await GetOrCreateAsync(key, operation, newsItemId, ct);
            if (task.Status == InferenceTaskStatuses.Completed && task.ResultText is not null)
                return new(true, task.ResultStructured, task.ResultText, task.ResultModel ?? "", null, TimeSpan.Zero);
            if (task.NextAttemptAt is { } next && next > DateTime.UtcNow)
            {
                var remaining = next - DateTime.UtcNow;
                if (remaining > TimeSpan.FromSeconds(queueSeconds))
                {
                    return Failure("inference retry window exceeded queue limit");
                }
                await Task.Delay(remaining, ct);
            }
            for (var attempt = Math.Max(0, task.AttemptCount); attempt < maxAttempts; attempt++)
            {
                if (!await TryClaimAsync(task.Id, attempt + 1, requestSeconds, ct))
                {
                    return Failure("inference task claimed by another worker");
                }
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(requestSeconds));
                LocalAgentCompletionResult result;
                try { result = await callback(timeout.Token); }
                catch (Exception ex) { result = Failure(TextUtil.Truncate(ex.Message, 500)); }
                if (result.Ok)
                {
                    await CompleteAsync(task.Id, result);
                    return result;
                }
                var transient = IsTransient(result.Error);
                if (!transient || attempt + 1 >= maxAttempts)
                {
                    await MarkAsync(task.Id, InferenceTaskStatuses.Failed, result.Error ?? "inference failed");
                    return result;
                }
                var delay = Backoff(attempt + 1);
                await MarkRetryAsync(task.Id, result.Error ?? "transient inference failure", delay, ct);
                await Task.Delay(delay, ct);
            }
            await MarkAsync(task.Id, InferenceTaskStatuses.Failed, "inference attempts exhausted");
            return Failure("inference attempts exhausted");
        }
        finally { _flight.Release(); }
    }

    public async Task<object> SnapshotAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.InferenceTasks.AsNoTracking().OrderByDescending(x => x.UpdatedAt).Take(100).ToListAsync(ct);
        return new { owner = _owner, active = _flight.CurrentCount == 0, tasks = rows };
    }

    private async Task<InferenceTask> GetOrCreateAsync(string key, string operation, int? item, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var existing = await db.InferenceTasks.SingleOrDefaultAsync(x => x.IdempotencyKey == key, ct);
        if (existing is not null) return existing;
        var row = new InferenceTask { IdempotencyKey = key, Operation = operation, NewsItemId = item, NextAttemptAt = DateTime.UtcNow };
        db.InferenceTasks.Add(row);
        try { await db.SaveChangesAsync(ct); return row; }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            return await db.InferenceTasks.SingleAsync(x => x.IdempotencyKey == key, ct);
        }
    }

    private async Task RecoverExpiredAsync(CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var rows = await db.InferenceTasks.Where(x => x.Status == InferenceTaskStatuses.Running && x.LeaseUntilUtc < now).ToListAsync(ct);
        foreach (var row in rows) { row.Status = InferenceTaskStatuses.Retry; row.NextAttemptAt = now; row.LastError = "expired inference lease recovered"; row.UpdatedAt = now; }
        if (rows.Count > 0) await db.SaveChangesAsync(ct);
    }

    private async Task<bool> TryClaimAsync(long id, int attempt, int leaseSeconds, CancellationToken ct)
    {
        using var scope = _scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var lease = now.AddSeconds(leaseSeconds + 30);
        var changed = await db.InferenceTasks.Where(r => r.Id == id &&
            (((r.Status == InferenceTaskStatuses.Pending || r.Status == InferenceTaskStatuses.Retry) &&
              (r.NextAttemptAt == null || r.NextAttemptAt <= now)) ||
             (r.Status == InferenceTaskStatuses.Running && r.LeaseUntilUtc < now)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, InferenceTaskStatuses.Running)
                .SetProperty(r => r.AttemptCount, attempt)
                .SetProperty(r => r.StartedAt, r => r.StartedAt ?? now)
                .SetProperty(r => r.LeaseUntilUtc, lease)
                .SetProperty(r => r.ClaimOwner, _owner)
                .SetProperty(r => r.LastError, (string?)null)
                .SetProperty(r => r.UpdatedAt, now), ct);
        return changed == 1;
    }
    private async Task MarkRetryAsync(long id, string error, TimeSpan delay, CancellationToken ct)
    { await UpdateAsync(id, r => { r.Status = InferenceTaskStatuses.Retry; r.NextAttemptAt = DateTime.UtcNow.Add(delay); r.LastError = TextUtil.Truncate(error, 1000); r.LeaseUntilUtc = null; }, ct); }
    private async Task CompleteAsync(long id, LocalAgentCompletionResult result)
    { await UpdateAsync(id, r => { r.Status = InferenceTaskStatuses.Completed; r.ResultText = result.Text; r.ResultModel = result.Model; r.ResultStructured = result.Structured; r.CompletedAt = DateTime.UtcNow; r.UpdatedAt = DateTime.UtcNow; r.LeaseUntilUtc = null; r.ClaimOwner = null; }, CancellationToken.None); }
    private async Task MarkAsync(long id, string status, string error)
    { await UpdateAsync(id, r => { r.Status = status; r.LastError = TextUtil.Truncate(error, 1000); r.CancelledAt = status == InferenceTaskStatuses.Cancelled ? DateTime.UtcNow : null; r.LeaseUntilUtc = null; r.ClaimOwner = null; r.UpdatedAt = DateTime.UtcNow; }, CancellationToken.None); }
    private async Task UpdateAsync(long id, Action<InferenceTask> mutate, CancellationToken ct)
    { using var scope = _scopes.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<AppDbContext>(); var row = await db.InferenceTasks.SingleOrDefaultAsync(x => x.Id == id, ct); if (row is null) return; mutate(row); await db.SaveChangesAsync(ct); }

    private static bool IsTransient(string? error) => string.IsNullOrWhiteSpace(error) || error.Contains("timeout", StringComparison.OrdinalIgnoreCase) || error.Contains("timed out", StringComparison.OrdinalIgnoreCase) || error.Contains("HTTP 429", StringComparison.OrdinalIgnoreCase) || error.Contains("HTTP 5", StringComparison.OrdinalIgnoreCase) || error.Contains("connection", StringComparison.OrdinalIgnoreCase);
    private static TimeSpan Backoff(int attempt) => TimeSpan.FromMilliseconds(Math.Min(30000, 1000 * Math.Pow(2, attempt - 1)) + Random.Shared.Next(100, 900));
    private static LocalAgentCompletionResult Failure(string error) => new(false, false, "", "", error, TimeSpan.Zero);
}
