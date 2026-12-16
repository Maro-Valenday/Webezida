using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Webezida.Services;

public record OpenCodeStatus(
    bool Connected,
    bool Managed,
    string? Version,
    string? Model,
    string Server,
    int? Pid,
    string? Error);

/// <summary>
/// Owns the local `opencode serve` process used as the connectivity provider.
/// Single instance: never starts a second server when the port is busy.
/// The server always listens on loopback only (TASK.md sections 1, 10, 12).
/// </summary>
public sealed class OpenCodeLifecycle : IDisposable
{
    private readonly OpenCodeOptions _opt;
    private readonly IHttpClientFactory _http;
    private readonly BackendSwitches _switches;
    private readonly ILogger<OpenCodeLifecycle> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private string? _password;
    private string? _workDir;

    public OpenCodeLifecycle(IConfiguration cfg, IHttpClientFactory http,
        BackendSwitches switches, ILogger<OpenCodeLifecycle> log, IWebHostEnvironment env)
    {
        _opt = cfg.GetSection("OpenCode").Get<OpenCodeOptions>() ?? new OpenCodeOptions();
        _http = http; _switches = switches; _log = log;
        _workDir = string.IsNullOrWhiteSpace(_opt.WorkingDirectory)
            ? Directory.GetParent(env.ContentRootPath)?.FullName ?? env.ContentRootPath
            : _opt.WorkingDirectory;
        if (string.IsNullOrWhiteSpace(_opt.ServerPassword))
            _password = GeneratePassword();
        else
            _password = _opt.ServerPassword;
    }

    public OpenCodeOptions Options => _opt;
    public string BaseUrl => _opt.BaseUrl;
    public string? Password => _password;

    public async Task<OpenCodeStatus> EnsureRunningAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // Admin switch OFF (default): OpenCode is an optional extra backend only. It is never
            // started, never probed as a dependency, and never a prerequisite for the pipeline.
            if (!_switches.OpenCodeEnabled)
            {
                if (_process is { HasExited: false })
                {
                    _log.LogInformation("OpenCode switched off in admin: stopping managed process");
                    KillOwned();
                }
                return new OpenCodeStatus(false, false, null, _opt.Model, BaseUrl, null,
                    BackendSwitches.OpenCodeOffMessage);
            }

            // 1) our managed process + healthy API -> connected
            if (_process is { HasExited: false })
            {
                var s = await ProbeAsync(_password, ct);
                if (s.Connected) return s with { Managed = true };
                _log.LogWarning("Managed OpenCode process alive but API unhealthy: {Err}", s.Error);
            }
            else _process = null;

            // 2) port busy? try to reuse with the known password (same-password external server)
            if (await IsPortOpenAsync(ct))
            {
                var s = await ProbeAsync(_password, ct);
                if (s.Connected)
                {
                    _log.LogInformation("Reusing existing OpenCode server at {Url} (unmanaged)", BaseUrl);
                    return s with { Managed = false };
                }
                return new OpenCodeStatus(false, false, null, _opt.Model, BaseUrl, null,
                    "port busy: another server occupies " + BaseUrl + " (auth failed, not starting a second instance)");
            }

            // 3) port free -> start our own, if allowed
            if (!_opt.AutoStart)
                return new OpenCodeStatus(false, false, null, _opt.Model, BaseUrl, null,
                    "opencode server not running and AutoStart=false");
            return await StartAsync(ct);
        }
        finally { _gate.Release(); }
    }

    public Task<OpenCodeStatus> GetStatusAsync(CancellationToken ct) => EnsureRunningAsync(ct);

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

    public async Task<OpenCodeStatus> RestartAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!_switches.OpenCodeEnabled)
                return new OpenCodeStatus(false, false, null, _opt.Model, BaseUrl, null,
                    BackendSwitches.OpenCodeOffMessage);
            KillOwned();
            if (await IsPortOpenAsync(ct))
                return new OpenCodeStatus(false, false, null, _opt.Model, BaseUrl, null,
                    "port still busy after stopping our instance; not starting a second one");
            if (!_opt.AutoStart)
                return new OpenCodeStatus(false, false, null, _opt.Model, BaseUrl, null,
                    "AutoStart=false");
            return await StartAsync(ct);
        }
        finally { _gate.Release(); }
    }

    private async Task<OpenCodeStatus> StartAsync(CancellationToken ct)
    {
        AssertLoopback();
        var exe = ResolveExecutable();
        var args = $"serve --hostname {_opt.Host} --port {_opt.Port}";
        var psi = BuildStartInfo(exe, args);
        psi.WorkingDirectory = _workDir;
        psi.Environment["OPENCODE_SERVER_PASSWORD"] = _password ?? "";
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var printedPw = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        p.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            const string marker = "server password ";
            var i = e.Data.IndexOf(marker, StringComparison.Ordinal);
            if (i >= 0 && !printedPw.Task.IsCompleted)
                printedPw.TrySetResult(e.Data[(i + marker.Length)..].Trim());
        };
        p.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrWhiteSpace(e.Data))
                _log.LogDebug("opencode serve stderr: {Line}", e.Data);
        };
        try
        {
            if (!p.Start())
                return Fail("failed to start `opencode serve` process");
        }
        catch (Exception ex)
        {
            // Win32 193 on Windows = tried to execute an npm shim/shell script directly.
            // Return a status instead of throwing: the API contract is {connected:false,...}.
            _log.LogWarning(ex, "Failed to start opencode executable '{Exe}'", exe);
            p.Dispose();
            return Fail(TextUtil.Truncate("failed to start opencode (" + ex.Message + ")", 200));
        }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        _process = p;
        _log.LogInformation("Started `opencode serve` pid={Pid} at {Url} (cwd={Cwd})", p.Id, BaseUrl, _workDir);

        // prefer the password printed by the server; fall back to ours
        var winner = await Task.WhenAny(printedPw.Task, Task.Delay(8000, ct));
        if (winner == printedPw.Task)
        {
            var pw = await printedPw.Task;
            if (!string.IsNullOrWhiteSpace(pw)) _password = pw;
        }

        // wait for healthy API
        var deadline = DateTime.UtcNow.AddSeconds(45);
        OpenCodeStatus last = Fail("starting");
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (_process is not { HasExited: false })
                return Fail("`opencode serve` exited during startup");
            last = await ProbeAsync(_password, ct);
            if (last.Connected) return last with { Managed = true };
            await Task.Delay(1500, ct);
        }
        return last with { Error = "opencode server did not become healthy in 45s: " + last.Error };
    }

    private void KillOwned()
    {
        try
        {
            if (_process is { HasExited: false })
            {
                _log.LogInformation("Stopping managed opencode serve pid={Pid}", _process.Id);
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(5000);
            }
        }
        catch (Exception ex) { _log.LogWarning(ex, "Kill managed opencode failed"); }
        finally { _process = null; }
    }

    internal async Task<OpenCodeStatus> ProbeAsync(string? password, CancellationToken ct)
    {
        try
        {
            var client = _http.CreateClient("opencode");
            using var req = new HttpRequestMessage(HttpMethod.Get, BaseUrl + "/api/info");
            req.Headers.Accept.ParseAdd("application/json");
            if (!string.IsNullOrEmpty(password))
            {
                var b64 = Convert.ToBase64String(Encoding.ASCII.GetBytes("opencode:" + password));
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", b64);
            }
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            using var resp = await client.SendAsync(req, cts.Token);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                return new OpenCodeStatus(false, false, null, _opt.Model, BaseUrl, null, "unauthorized (server password mismatch)");
            if (!resp.IsSuccessStatusCode)
                return Fail($"health HTTP {(int)resp.StatusCode}");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
            var root = doc.RootElement;
            var ver = root.TryGetProperty("version", out var v) ? v.GetString() : null;
            int? pid = root.TryGetProperty("pid", out var p) && p.TryGetInt32(out var pi) ? pi : null;
            return new OpenCodeStatus(true, false, ver, _opt.Model, BaseUrl, pid, null);
        }
        catch (Exception ex)
        {
            return Fail(TextUtil.Truncate(ex.Message, 200));
        }
    }

    private OpenCodeStatus Fail(string err) =>
        new(false, false, null, _opt.Model, BaseUrl, null, err);

    private async Task<bool> IsPortOpenAsync(CancellationToken ct)
    {
        try
        {
            using var c = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            await c.ConnectAsync(_opt.Host, _opt.Port, cts.Token);
            return true;
        }
        catch { return false; }
    }

    private void AssertLoopback()
    {
        var h = (_opt.Host ?? "").Trim().ToLowerInvariant();
        bool ok = h is "127.0.0.1" or "localhost" or "::1" or "[::1]";
        if (!ok && System.Net.IPAddress.TryParse(h.Trim('[', ']'), out var ip))
            ok = System.Net.IPAddress.IsLoopback(ip);
        if (!ok)
            throw new InvalidOperationException($"OpenCode:Host must be a loopback address, got '{_opt.Host}'");
    }

    private static string? _exeCache;

    /// <summary>
    /// Build a ProcessStartInfo that can launch npm shims on Windows.
    /// .cmd/.bat go through cmd.exe /c, .ps1 through powershell; real binaries run directly.
    /// </summary>
    private static ProcessStartInfo BuildStartInfo(string exe, string arguments)
    {
        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (OperatingSystem.IsWindows() &&
            (exe.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
             exe.EndsWith(".bat", StringComparison.OrdinalIgnoreCase)))
        {
            psi.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
            psi.Arguments = $"/c \"\"{exe}\" {arguments}\"";
            return psi;
        }
        if (exe.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
        {
            psi.FileName = "powershell.exe";
            psi.Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{exe}\" {arguments}";
            return psi;
        }
        psi.FileName = exe;
        psi.Arguments = arguments;
        return psi;
    }

    /// <summary>Resolve the opencode binary to an absolute path (PATH can differ per environment).</summary>
    private string ResolveExecutable()
    {
        if (_exeCache != null) return _exeCache;
        try
        {
            var finder = OperatingSystem.IsWindows() ? "where.exe" : "which";
            var psi = new ProcessStartInfo
            {
                FileName = finder, Arguments = "opencode",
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
                // Prefer a directly executable binary; on Windows npm also drops
                // extensionless/POSIX shims that CreateProcess cannot run (Win32 193),
                // so rank: .exe > .cmd > .bat > anything runnable except .ps1/extensionless.
                string? best = null;
                if (OperatingSystem.IsWindows())
                {
                    best = cands.FirstOrDefault(s => s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        ?? cands.FirstOrDefault(s => s.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
                        ?? cands.FirstOrDefault(s => s.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
                        ?? cands.FirstOrDefault(s => !s.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) && Path.HasExtension(s));
                }
                else
                {
                    best = cands.FirstOrDefault(s => !s.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase));
                }
                if (best != null && File.Exists(best))
                {
                    _log.LogInformation("Resolved opencode executable: {Exe}", best);
                    return _exeCache = best;
                }
            }
        }
        catch (Exception ex) { _log.LogWarning(ex, "opencode executable resolution failed"); }
        _log.LogWarning("Using bare 'opencode' from PATH");
        return _exeCache = "opencode";
    }

    private static string GeneratePassword()
    {
        var b = new byte[24];
        RandomNumberGenerator.Fill(b);
        return Convert.ToHexString(b).ToLowerInvariant();
    }

    public void Dispose()
    {
        // do not kill on dispose: server should survive app restarts for reuse
        _gate.Dispose();
    }
}
