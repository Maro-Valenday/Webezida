using System.Diagnostics;
using System.Net.Sockets;
using System.Text.Json;

namespace Webezida.Services;

public record OmniRouteStatus(
    bool Connected,
    bool Managed,
    string? Version,
    string Server,
    int? Pid,
    string? Model,
    int ModelCount,
    string? Error);

/// <summary>Owns the LOCAL `omniroute serve` process used as the content LLM gateway.
/// Single instance: never starts a second server when the port is busy, never kills foreign processes.
///
/// The local server always listens on loopback only (spec sections 3, 10). That invariant is kept
/// unconditionally: a managed child is never bound to a routable address.
///
/// What changed for the remote-gateway deployment: the app no longer REQUIRES a loopback
/// <c>BaseUrl</c>. When the operator points at a remote OmniRoute gateway, this lifecycle stops
/// being a process manager and becomes a read-only prober of that gateway — it never spawns a local
/// child, so there is nothing to assert loopback for. <see cref="OmniRouteOptions.RequireLoopbackBaseUrl"/>
/// brings the original hard requirement back for single-box installs.
/// </summary>
public sealed class OmniRouteLifecycle : IDisposable
{
    private readonly OmniRouteOptions _opt;
    private readonly IHttpClientFactory _http;
    private readonly BackendSwitches _switches;
    private readonly ILogger<OmniRouteLifecycle> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<DateTime> _starts = new();
    private volatile bool _portOpen;
    private Process? _process;

    /// <summary>Upper bound of managed starts inside a 5-minute window (bounded recovery).</summary>
    public const int MaxStartsPerWindow = 3;

    /// <summary>Process state for the admin panel: "running-managed pid=123" / "running-external" /
    /// "stopped". Enabled/Connected say what we want and whether the API answers; this says whether
    /// the local process itself is alive, so a dead gateway is never hidden behind a green switch.</summary>
    public string ProcessState()
    {
        lock (_starts)
        {
            // A remote gateway is never ours: say so plainly instead of reporting "stopped", which
            // would read as a broken local dependency in the admin panel.
            if (_process is null && !IsLocalTarget(out var host))
                return _portOpen
                    ? $"running-remote ({host}, gateway managed outside Webezida)"
                    : $"unreachable-remote ({host}, gateway managed outside Webezida)";
            if (_process is { HasExited: false }) return _portOpen
                ? "running-managed pid=" + _process.Id
                // the launched wrapper is alive but nothing answers yet — still starting
                : "starting (pid=" + _process.Id + ", port not open yet)";
            if (_process is not null)
            {
                // OmniRoute supervises itself: killing its node child makes the wrapper spawn a new
                // one, so the pid we launched can be gone while the port still answers. Say that
                // honestly instead of claiming a dead process is running.
                return _portOpen
                    ? "running-supervised (pid=" + _process.Id + " exited, its supervisor kept the port alive)"
                    : "stopped (last managed process exited)";
            }
        }
        return _portOpen ? "running-external (port answers, process not started by Webezida)" : "stopped";
    }

    /// <summary>True when the gateway port answers right now, without starting anything.</summary>
    public bool PortOpen => _portOpen;

    public OmniRouteLifecycle(IConfiguration cfg, IHttpClientFactory http,
        BackendSwitches switches, ILogger<OmniRouteLifecycle> log)
    {
        _opt = cfg.GetSection("LlmGateway").Get<OmniRouteOptions>() ?? new OmniRouteOptions();
        NewsroomRuntime.ApplyAgentOverrides(_opt, cfg);
        // same flat-name fallback as OmniRouteGateway; see Services/SecretResolver.cs
        if (string.IsNullOrWhiteSpace(_opt.ApiKey))
            _opt.ApiKey = SecretResolver.Read(cfg, "LlmGateway:ApiKey", "LLM_GATEWAY_API_KEY");
        _http = http; _switches = switches; _log = log;
    }

    public string BaseUrl => _opt.BaseUrl;
    public string Model => _opt.Model;

    public async Task<OmniRouteStatus> EnsureRunningAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // Admin switch OFF: never start, never keep using. A process WE own is stopped;
            // a server we do not own is only left alone, it is simply not used.
            if (!_switches.LlmEnabled)
            {
                if (_process is { HasExited: false })
                {
                    _log.LogInformation("OmniRoute switched off in admin: stopping managed process");
                    KillOwned();
                }
                return Fail(BackendSwitches.LlmOffMessage);
            }

            // REMOTE gateway: this app is a client of a gateway somebody else runs. It never
            // spawns, supervises or kills anything, so the loopback assertion of a managed child
            // does not apply — but the operator can still demand it, and then the old hard failure
            // is preserved exactly, including the exception type.
            if (!IsLocalTarget(out var localHost))
            {
                if (_opt.RequireLoopbackBaseUrl)
                    throw new InvalidOperationException(
                        $"LlmGateway:BaseUrl must be a loopback address because " +
                        $"LlmGateway:RequireLoopbackBaseUrl=true, got '{localHost}'");
                if (_process is { HasExited: false })
                {
                    // A local child can only exist if the operator just changed BaseUrl at runtime.
                    // Stop owning it before talking to the remote gateway.
                    _log.LogInformation("LlmGateway:BaseUrl now points at remote {Host}; releasing the managed local process", localHost);
                    KillOwned();
                }
                if (!await IsPortOpenAsync(ct))
                    return Fail($"remote OmniRoute gateway at {_opt.BaseUrl} is not reachable from this host");
                var remote = await ProbeAsync(ct);
                if (remote.Connected) return remote with { Managed = false };
                return Fail("remote OmniRoute gateway at " + _opt.BaseUrl + " did not answer: " + remote.Error);
            }

            if (_process is { HasExited: false })
            {
                var s = await ProbeAsync(ct);
                if (s.Connected) return s with { Managed = true };
                _log.LogWarning("Managed omniroute process alive but API unhealthy: {Err}", s.Error);
            }
            else _process = null;

            if (await IsPortOpenAsync(ct))
            {
                var s = await ProbeAsync(ct);
                if (s.Connected)
                {
                    _log.LogInformation("Reusing existing OmniRoute server at {Url} (unmanaged)", _opt.BaseUrl);
                    return s with { Managed = false };
                }
                return Fail("port busy: another server occupies the OmniRoute port (probe failed, not starting a second instance)");
            }

            if (!_opt.AutoStart)
                return Fail("omniroute server not running and LlmGateway:AutoStart=false");
            return await StartAsync(ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Read-only status for the admin panel. It NEVER starts a process: a crashed gateway must
    /// be visible as Disconnected with its reason, and recovery belongs to the LLM request path
    /// (OmniRouteGateway.RawChatAsync) or to the explicit [Restart OmniRoute] button.</summary>
    public async Task<OmniRouteStatus> ProbeStatusAsync(CancellationToken ct)
    {
        if (!_switches.LlmEnabled) return Fail(BackendSwitches.LlmOffMessage);
        var open = await IsPortOpenAsync(ct);
        if (!IsLocalTarget(out var host))
            return !open
                ? Fail($"remote OmniRoute gateway at {_opt.BaseUrl} is not reachable from this host (tcp {host} closed)")
                : await ProbeAsync(ct);
        if (!open) return Fail($"omniroute is not running (nothing listens on {host})");
        return await ProbeAsync(ct);
    }

    /// <summary>Status that also makes sure the gateway is up — used by the startup warmup and by the
    /// admin switch when it is turned on, never by a plain status read.</summary>
    public Task<OmniRouteStatus> GetStatusAsync(CancellationToken ct) => EnsureRunningAsync(ct);

    /// <summary>Stop the process this app started. Never touches a server we do not own.</summary>
    public async Task<bool> StopAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_process is null) return false;
            KillOwned();
            return true;
        }
        finally { _gate.Release(); }
    }

    public async Task<OmniRouteStatus> RestartAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!_switches.LlmEnabled)
                return Fail(BackendSwitches.LlmOffMessage);
            // Restarting a gateway this app does not run is not ours to do: the process belongs to
            // whoever deployed it. Say so instead of killing nothing and starting a local child on
            // a port the remote already occupies.
            if (!IsLocalTarget(out var host))
                return Fail($"LlmGateway:BaseUrl points at remote host '{host}' — this app does not manage that " +
                            "process, so it cannot restart it. Restart the remote OmniRoute gateway yourself.");
            KillOwned();
            if (await IsPortOpenAsync(ct))
                return Fail("port still busy after stopping our instance; not starting a second one");
            if (!_opt.AutoStart)
                return Fail("LlmGateway:AutoStart=false");
            return await StartAsync(ct);
        }
        finally { _gate.Release(); }
    }

    private async Task<OmniRouteStatus> StartAsync(CancellationToken ct)
    {
        var (host, port) = HostPort();
        // Invariant of a MANAGED child, independent of RequireLoopbackBaseUrl: `omniroute serve` is
        // bound to 127.0.0.1 below, so it must never be started to serve a routable BaseUrl. The
        // remote case is already diverted in EnsureRunningAsync; this is the second, local gate.
        if (!IsLoopbackHost(host))
            return Fail($"not starting a local omniroute process for non-loopback host '{host}' " +
                        "(LlmGateway:BaseUrl points at a remote gateway; nothing to manage here)");
        // Bounded recovery (spec 7): at most a few starts inside a short window, so a process that
        // crashes on start-up can never turn into a start loop.
        var recent = _starts.Where(t => (DateTime.UtcNow - t).TotalMinutes < 5).ToList();
        if (recent.Count >= MaxStartsPerWindow)
        {
            var reason = $"not starting omniroute: {recent.Count} starts in the last 5 minutes " +
                $"(limit {MaxStartsPerWindow}) — the process is probably crashing on start";
            _log.LogError("{Reason}", reason);
            return Fail(reason);
        }
        _starts.Add(DateTime.UtcNow);

        var exe = ResolveExecutable();
        var psi = BuildStartInfo(exe, $"serve --port {port} --no-open --no-tray --no-recovery");
        psi.Environment["OMNIROUTE_SERVER_HOST"] = "127.0.0.1";
        psi.Environment["PORT"] = port.ToString();
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                _log.LogDebug("omniroute serve stderr: {Line}", e.Data);
        };
        try
        {
            if (!p.Start())
                return Fail("failed to start `omniroute serve` process");
        }
        catch (Exception ex)
        {
            return Fail("failed to start `omniroute serve`: " + TextUtil.Truncate(ex.Message, 200));
        }
        p.BeginErrorReadLine();
        _process = p;
        _log.LogInformation("Started `omniroute serve` pid={Pid} for {Url}", p.Id, _opt.BaseUrl);

        var deadline = DateTime.UtcNow.AddSeconds(60);
        OmniRouteStatus last = Fail("starting");
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (_process is not { HasExited: false })
                return Fail("`omniroute serve` exited during startup");
            last = await ProbeAsync(ct);
            if (last.Connected) return last with { Managed = true };
            await Task.Delay(1500, ct);
        }
        return last with { Error = "omniroute server did not become healthy in 60s: " + last.Error };
    }

    private void KillOwned()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _log.LogInformation("Stopping managed omniroute serve pid={Pid}", _process.Id);
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
            }
        }
        catch (Exception ex) { _log.LogWarning(ex, "Kill managed omniroute failed"); }
        finally { _process = null; }
    }

    internal async Task<OmniRouteStatus> ProbeAsync(CancellationToken ct)
    {
        try
        {
            var client = _http.CreateClient("omniroute");
            using var req = new HttpRequestMessage(HttpMethod.Get, OmniRouteGateway.Combine(_opt.BaseUrl, "models"));
            req.Headers.Accept.ParseAdd("application/json");
            if (!string.IsNullOrWhiteSpace(_opt.ApiKey))
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _opt.ApiKey.Trim());
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var resp = await client.SendAsync(req, cts.Token);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized
                || resp.StatusCode == System.Net.HttpStatusCode.Forbidden)
            {
                // server alive, but the models catalog requires an API key (install has a credential surface).
                // Chat completions may still accept anonymous local calls; generation will show the truth.
                return new OmniRouteStatus(true, false, null, _opt.BaseUrl, null, _opt.Model, 0,
                    "models catalog requires API key (set LlmGateway:ApiKey); chat may still work");
            }
            if (!resp.IsSuccessStatusCode)
                return Fail($"models HTTP {(int)resp.StatusCode}");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            var count = doc.RootElement.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Array ? d.GetArrayLength() : 0;
            var ver = doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
            return new OmniRouteStatus(true, false, ver, _opt.BaseUrl, null, _opt.Model, count, null);
        }
        catch (Exception ex)
        {
            return Fail(TextUtil.Truncate(ex.Message, 200));
        }
    }

    private OmniRouteStatus Fail(string err) =>
        new(false, false, null, _opt.BaseUrl, null, _opt.Model, 0, err);

    private async Task<bool> IsPortOpenAsync(CancellationToken ct)
    {
        try
        {
            var (host, port) = HostPort();
            using var c = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            await c.ConnectAsync(host, port, cts.Token);
            _portOpen = true;
            return true;
        }
        catch { _portOpen = false; return false; }
    }

    private (string Host, int Port) HostPort()
    {
        // The port is never a bare literal here: it comes from the options, which read
        // LlmGateway:DefaultPort and fall back to OmniRouteDefaults.Port.
        var def = _opt.DefaultPort > 0 ? _opt.DefaultPort : OmniRouteDefaults.Port;
        try
        {
            var u = new Uri(_opt.BaseUrl.TrimEnd('/') + "/");
            return (u.Host, u.Port == -1 ? def : u.Port);
        }
        catch { return ("127.0.0.1", def); }
    }

    /// <summary>True when <c>LlmGateway:BaseUrl</c> points at this machine. The out parameter is the
    /// host as written in the URL, so callers can name it in a message.</summary>
    private bool IsLocalTarget(out string host)
    {
        host = HostPort().Host;
        return IsLoopbackHost(host);
    }

    /// <summary>The SSRF-style guard, kept as the single definition of "loopback" in this class.
    /// A managed child process is never bound to a routable address; the auto-start path calls this
    /// and refuses to spawn when it is false, and the remote path calls it to decide that it has no
    /// business spawning at all.</summary>
    internal static bool IsLoopbackHost(string? host)
    {
        var h = (host ?? "").Trim().Trim('[', ']').ToLowerInvariant();
        if (h.Length == 0) return false;
        if (h is "127.0.0.1" or "localhost" or "::1" or "0:0:0:0:0:0:0:1") return true;
        if (System.Net.IPAddress.TryParse(h, out var ip))
            return System.Net.IPAddress.IsLoopback(ip);
        return false;
    }

    private static string? _exeCache;

    private string ResolveExecutable()
    {
        if (!string.IsNullOrWhiteSpace(_opt.Executable) && File.Exists(_opt.Executable.Trim()))
            return _exeCache = _opt.Executable.Trim(); // LlmGateway:Executable override
        if (_exeCache != null) return _exeCache;
        try
        {
            var finder = OperatingSystem.IsWindows() ? "where.exe" : "which";
            var psi = new ProcessStartInfo
            {
                FileName = finder, Arguments = "omniroute",
                UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p != null)
            {
                var output = p.StandardOutput.ReadToEnd();
                p.WaitForExit(10000);
                var cands = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
                var best = cands.FirstOrDefault(s => s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    ?? cands.FirstOrDefault(s => s.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
                    ?? cands.FirstOrDefault(s => s.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                    ?? cands.FirstOrDefault(s => Path.GetExtension(s) != "" && !s.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase));
                if (best != null && File.Exists(best))
                {
                    _log.LogInformation("Resolved omniroute executable: {Exe}", best);
                    return _exeCache = best;
                }
            }
        }
        catch (Exception ex) { _log.LogWarning(ex, "omniroute executable resolution failed"); }
        _log.LogWarning("Using bare 'omniroute' from PATH");
        return _exeCache = "omniroute";
    }

    private ProcessStartInfo BuildStartInfo(string exe, string arguments)
    {
        // npm shims (.cmd/.bat) are not valid PE executables: launch via the shell (same fix as OpenCodeLifecycle)
        if (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            || exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            var comspec = Environment.GetEnvironmentVariable("ComSpec");
            if (string.IsNullOrWhiteSpace(comspec)) comspec = "cmd.exe";
            return new ProcessStartInfo
            {
                FileName = comspec,
                Arguments = $"/c \"\"{exe}\" {arguments}\"",
                UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true,
            };
        }
        return new ProcessStartInfo
        {
            FileName = exe, Arguments = arguments,
            UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true,
        };
    }

    public void Dispose()
    {
        // do not kill on dispose: server should survive app restarts for reuse
        _gate.Dispose();
    }
}
