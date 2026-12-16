namespace Webezida.Services;

/// <summary>Startup probe: ensures the local OpenCode server state is known early and logged.</summary>
public sealed class OpenCodeWarmup : IHostedService
{
    private readonly OpenCodeLifecycle _lc;
    private readonly ILogger<OpenCodeWarmup> _log;

    public OpenCodeWarmup(OpenCodeLifecycle lc, ILogger<OpenCodeWarmup> log)
    {
        _lc = lc; _log = log;
    }

    public Task StartAsync(CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                var s = await _lc.EnsureRunningAsync(cts.Token);
                _log.LogInformation("LLM connectivity status: connected={C} managed={M} server={S} model={Mo} {Err}",
                    s.Connected, s.Managed, s.Server, s.Model, s.Error ?? "ok");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "LLM connectivity warmup failed");
            }
        }, ct);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}
