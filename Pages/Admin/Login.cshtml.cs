using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using System.Collections.Concurrent;
using System.Security.Claims;
using Webezida.Services;

namespace Webezida.Pages.Admin;

[AllowAnonymous]
public class LoginModel : PageModel
{
    // No default credential here. The pair is resolved once at startup from configuration
    // (env Admin__Login / Admin__Password) and, outside Development, the process refuses to
    // start when it is missing. See Services/AdminCredentials.cs.
    private readonly AdminCredentials _credentials;
    private const int MaxFailuresPerWindow = 5;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);
    private static readonly ConcurrentDictionary<string, FailureState> Failures = new(StringComparer.Ordinal);
    private static int _failureChecks;

    private sealed class FailureState
    {
        public readonly object Gate = new();
        public DateTimeOffset WindowStarted;
        public DateTimeOffset LastAttempt;
        public int Count;
    }

    public string Error { get; set; } = "";
    public LoginModel(AdminCredentials credentials) { _credentials = credentials; }

    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync(string login, string password)
    {
        if (_credentials.Matches(login, password))
        {
            Failures.TryRemove(ClientKey(), out _);
            var claims = new List<Claim> { new(ClaimTypes.Name, login), new(ClaimTypes.Role, "admin") };
            await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme,
                new ClaimsPrincipal(new ClaimsIdentity(claims, "admin")));
            return RedirectToPage("/Admin/Index");
        }
        var throttled = RegisterFailure(ClientKey(), out var delay);
        try { await Task.Delay(delay, HttpContext.RequestAborted); }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested) { }
        if (throttled)
        {
            Response.StatusCode = StatusCodes.Status429TooManyRequests;
            Error = "Слишком много неудачных попыток. Повторите позже.";
            return Page();
        }
        Error = "Неверный логин или пароль";
        return Page();
    }

    private string ClientKey() =>
        HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";

    private static bool RegisterFailure(string key, out TimeSpan delay)
    {
        var now = DateTimeOffset.UtcNow;
        var state = Failures.GetOrAdd(key, _ => new FailureState
        {
            WindowStarted = now,
            LastAttempt = now
        });
        bool throttled;
        lock (state.Gate)
        {
            if (now - state.WindowStarted >= FailureWindow)
            {
                state.WindowStarted = now;
                state.Count = 0;
            }
            state.LastAttempt = now;
            state.Count++;
            throttled = state.Count > MaxFailuresPerWindow;
            delay = TimeSpan.FromMilliseconds(Math.Min(2000, 250 * state.Count));
        }

        // Counters are process-local and contain no credentials. Periodically discard idle entries
        // so a scan across many source addresses cannot grow this dictionary without bound.
        if (Interlocked.Increment(ref _failureChecks) % 256 == 0 || Failures.Count > 4096)
        {
            foreach (var pair in Failures)
            {
                lock (pair.Value.Gate)
                {
                    if (now - pair.Value.LastAttempt >= FailureWindow)
                        Failures.TryRemove(pair.Key, out _);
                }
            }
        }
        return throttled;
    }
}
