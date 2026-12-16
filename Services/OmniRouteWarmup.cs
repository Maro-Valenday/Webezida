namespace Webezida.Services;

/// <summary>Startup probe: ensures the OmniRoute gateway state is known early and logged. Never crashes startup.</summary>
public sealed class OmniRouteWarmup : IHostedService
{
    private readonly OmniRouteLifecycle _lc;
    private readonly ILogger<OmniRouteWarmup> _log;

    public OmniRouteWarmup(OmniRouteLifecycle lc, ILogger<OmniRouteWarmup> log)
    {
        _lc = lc; _log = log;
    }

    public Task StartAsync(CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
                var s = await _lc.EnsureRunningAsync(cts.Token);
                _log.LogInformation("OmniRoute gateway status: connected={C} managed={M} server={S} models={N} {Err}",
                    s.Connected, s.Managed, s.Server, s.ModelCount, s.Error ?? "ok");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "OmniRoute gateway warmup failed");
            }
        }, ct);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
