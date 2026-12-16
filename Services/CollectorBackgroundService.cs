using Microsoft.EntityFrameworkCore;
using Webezida.Data;
using Webezida.Models;

namespace Webezida.Services;

public class CollectorBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scope;
    private readonly IConfiguration _cfg;
    private readonly ILogger<CollectorBackgroundService> _log;
    private readonly CollectorRunGate _gate;

    public CollectorBackgroundService(IServiceScopeFactory scope, IConfiguration cfg, ILogger<CollectorBackgroundService> log,
        CollectorRunGate gate)
    {
        _scope = scope; _cfg = cfg; _log = log; _gate = gate;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_cfg.GetValue("Collector:Enabled", true))
        {
            _log.LogInformation("Collector background service disabled by config");
            return;
        }
        var intervalMin = Math.Clamp(_cfg.GetValue("Collector:IntervalMinutes", 30), 1, 1440);
        // A malformed negative delay makes TimeSpan valid but Task.Delay throws before the service
        // reaches its recovery loop. Keep startup bounded and make the correction visible.
        var configuredInitialDelay = _cfg.GetValue("Collector:InitialDelaySeconds", 20);
        var initialDelaySeconds = Math.Clamp(configuredInitialDelay, 0, 3600);
        if (configuredInitialDelay != initialDelaySeconds)
            _log.LogWarning("Collector:InitialDelaySeconds={Configured} is outside 0..3600; using {Effective}.",
                configuredInitialDelay, initialDelaySeconds);
        await Task.Delay(TimeSpan.FromSeconds(initialDelaySeconds), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (OperationCanceledException)
            {
                _log.LogWarning("Collector cycle stopped after losing its durable lease");
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Collector cycle failed");
            }
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(intervalMin), stoppingToken);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        using var scope = _scope.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pipe = scope.ServiceProvider.GetRequiredService<NewsPipeline>();
        var extractFull = _cfg.GetValue("Collector:ExtractFullText", true);
        var deterministicOnly = NewsroomRuntime.DeterministicOnly(_cfg);
        // Deterministic mode always prepares a source-backed draft when collection is enabled;
        // it never routes that work through the AI generation branch.
        var autoGen = deterministicOnly || _cfg.GetValue("Collector:AutoGenerate", true);
        if (!await _gate.TryEnterAsync(ct))
        {
            _log.LogInformation("Collector cycle skipped because another cycle is still running");
            return;
        }
        try
        {
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _gate.LeaseLostToken);
        var runToken = runCts.Token;
        // every cycle starts with a rollback sweep: no NewsItem may survive in Processing (spec 6/24)
        try { await pipe.RecoverStaleProcessingAsync(_cfg.GetValue("Collector:StaleProcessingMinutes", 15), runToken); }
        catch (OperationCanceledException) when (runToken.IsCancellationRequested) { throw; }
        catch (Exception ex) { _log.LogWarning(ex, "Stale processing sweep failed"); }
        // Language + content-type routing (was a flat Where(s => s.Enabled).OrderBy(s => s.Priority),
        // which fetched every feed on every cycle and left Source.Language — a column the seeder had
        // always written — with no effect on anything). With no filter configured the selection is
        // exactly the old query, so an untouched deployment behaves identically.
        var filter = SourceRouteFilter.FromConfiguration(_cfg);
        var all = await db.Sources.Where(s => s.Enabled).ToListAsync(runToken);
        // A bundled consumer may own one domain without processing unrelated configured feeds.
        // Preserve source records and their enablement; scope only this collection schedule.
        var due = SourceCollectionRouter.Select(all, filter);
        // The selection itself is logged, by name, on every cycle: routing that only exists in a
        // query builder is indistinguishable from a filter that silently matched nothing.
        _log.LogInformation("Collection route: {Filter}; {Selected} of {Enabled} enabled source(s) -> [{Sources}]",
            filter.Describe(), due.Count, all.Count,
            string.Join(", ", due.Select(s => $"{s.Name}({SourceCollectionRouter.LanguageOf(s.Language)}/{NewsContentTypes.Slug(s.ContentType)})")));
        // incremental polling: skip sources fetched more recently than their interval
        var now = DateTime.UtcNow;
        foreach (var src in due)
        {
            runToken.ThrowIfCancellationRequested();
            var minimumInterval = Math.Clamp(_cfg.GetValue("Collector:MinimumIntervalMinutes", 5), 1, 1440);
            if (src.LastFetchedAt != null &&
                (now - src.LastFetchedAt.Value).TotalMinutes < Math.Max(minimumInterval, src.IntervalMinutes))
            {
                _log.LogDebug("Skip {Name}: fetched recently", src.Name);
                continue;
            }
            try
            {
                await pipe.CollectSourceAsync(src, extractFull, autoGen, runToken);
            }
            catch (OperationCanceledException) when (runToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Source {Name} cycle error", src.Name);
            }
            await Task.Delay(TimeSpan.FromSeconds(2), runToken); // polite gap between sources
        }
        }
        finally
        {
            await _gate.ExitAsync(CancellationToken.None);
        }
    }
}
