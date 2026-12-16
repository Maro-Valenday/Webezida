using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Webezida.Data;
using Webezida.Services;

var builder = WebApplication.CreateBuilder(args);
// Existing deployments remain deterministic by default. An operator must explicitly set
// Newsroom__LocalAgentEnabled=true after configuring an OpenAI-compatible local gateway.
var deterministicOnly = NewsroomRuntime.DeterministicOnly(builder.Configuration);

// ---------------------------------------------------------------------------------------
// Runtime data location. Resolved BEFORE any service is registered, because the SQLite
// connection string and the DataProtection key ring both depend on it. The directory is
// created on demand, so a fresh volume works on first start.
// Env: Storage__DataDirectory (default: <content root>/data-dir; container: /var/lib/webezida)
// ---------------------------------------------------------------------------------------
var dataDirectory = DataDirectory.Resolve(builder.Configuration, builder.Environment.ContentRootPath);
var sqliteConnectionString = DataDirectory.ResolveSqliteConnectionString(
    builder.Configuration.GetConnectionString("Default"), dataDirectory);
builder.Services.AddSingleton(new AppStorage(dataDirectory));

// The key ring sits next to the database so one volume persists both the content and the admin
// cookie keys. Without this the keys are regenerated on every container start and every operator
// is thrown back to the login page after each deploy.
builder.Services.AddDataProtection()
    .SetApplicationName("Webezida")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "keys")));

// Reverse proxy. Registered as options so the first middleware in the pipeline can consume them.
// Nothing is trusted unless the operator names a proxy; see ForwardedProxyOptions.
builder.Services.Configure<ForwardedHeadersOptions>(
    o => ForwardedProxyOptions.Configure(o, builder.Configuration, NullLogger.Instance));

// NOTE: the host allow-list is resolved AFTER builder.Build() and republished under the exact
// configuration key, next to the pipeline wiring below. See the block above app.UseForwardedHeaders().

builder.Services.AddRazorPages(o =>
{
    o.Conventions.AuthorizeFolder("/Admin");
    o.Conventions.AllowAnonymousToPage("/Admin/Login");
});
builder.Services.AddControllers();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.LoginPath = "/Admin/Login";
        o.LogoutPath = "/Admin/Logout";
        o.Cookie.Name = "webezida_admin";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.ExpireTimeSpan = TimeSpan.FromHours(12);
        o.SlidingExpiration = true;
    });
builder.Services.AddAuthorization();

builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite(sqliteConnectionString));

builder.Services.AddHttpClient("collector", c =>
{
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Webezida/1.0 (+news aggregator; polite; contact: admin)");
    c.DefaultRequestHeaders.Accept.ParseAdd("application/rss+xml, application/xml, text/xml, */*");
    c.Timeout = TimeSpan.FromSeconds(25);
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false, // redirects are followed manually with SSRF checks (incl. https->http downgrade upgrade)
    MaxConnectionsPerServer = 4
});
builder.Services.AddHttpClient("llm", c =>
{
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Webezida/1.0");
    c.Timeout = TimeSpan.FromSeconds(65);
});

builder.Services.AddHttpClient("opencode", c =>
{
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Webezida/1.0 (local OpenCode client)");
    c.Timeout = TimeSpan.FromSeconds(200);
});
builder.Services.AddHttpClient("images", c =>
{
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Webezida/1.0 (images)");
    c.Timeout = TimeSpan.FromSeconds(20);
}).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    MaxConnectionsPerServer = 4
});
builder.Services.AddHttpClient("telegram", c =>
{
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Webezida/1.0 (Telegram publisher)");
    c.Timeout = TimeSpan.FromSeconds(120);
});

// OmniRoute gateway client. The gateway asks the factory for this exact name and bounds each call
// itself with CancelAfter(LlmGateway:TimeoutSeconds), but the name was never registered here. An
// unknown name is not an error: the factory returns a default client whose Timeout is .NET's 100 s,
// that timer fires first, and the configured timeout is inert above 100 s. The options are read
// from the SAME IConfiguration with the SAME section precedence the gateway uses, so an operator
// override moves the client's ceiling and the gateway's CancelAfter together.
builder.Services.AddHttpClient("omniroute", c =>
{
    var opt = ReadOmniRouteOptions(builder.Configuration);
    c.DefaultRequestHeaders.UserAgent.ParseAdd("Webezida/1.0 (OmniRoute gateway)");
    c.Timeout = TimeSpan.FromSeconds(Math.Clamp(opt.TimeoutSeconds, 10, 600));
});
// LLM gateway: budget + switches must be registered before the lifecycles that read them
builder.Services.AddSingleton<IPromptBudgetService, PromptBudgetService>();
builder.Services.AddSingleton<BackendSwitches>();
builder.Services.AddSingleton<OmniRouteLifecycle>();
if (!deterministicOnly) builder.Services.AddHostedService<OmniRouteWarmup>();
builder.Services.AddScoped<OmniRouteModelResolver>();
builder.Services.AddScoped<OmniRouteGateway>();
builder.Services.AddScoped<DirectOpenRouterGateway>();
builder.Services.AddScoped<LlmGatewayChain>();
// image flow = the ORIGINAL news image only: download, local storage, provenance, preview.
// Meme search and meme generation were removed (TASK.md sections 11-14).
builder.Services.AddScoped<ImageService>();
builder.Services.AddScoped<ImageFinder>();
builder.Services.AddScoped<LocalAgentAdapter>();
builder.Services.AddSingleton<LocalInferenceScheduler>();
builder.Services.AddScoped<TelegramPublisher>();
// Translation quality gate (TASK.md sections 2-14): title, lead and body are validated separately.
builder.Services.AddScoped<ITranslatedContentValidator, TranslationQualityGate>();

builder.Services.AddSingleton<OpenCodeLifecycle>();
builder.Services.AddScoped<OpenCodeClient>();
builder.Services.AddScoped<TranslationService>();
builder.Services.AddScoped<AiEditService>();
builder.Services.AddScoped<VersionHistoryService>();
if (!deterministicOnly) builder.Services.AddHostedService<OpenCodeWarmup>();
builder.Services.AddScoped<RssCollector>();
builder.Services.AddScoped<ArticleExtractor>();
builder.Services.AddScoped<ResearchEngine>();
builder.Services.AddScoped<LlmService>();
builder.Services.AddScoped<NewsPipeline>();
builder.Services.AddSingleton<TargetLanguageResolver>();
    builder.Services.AddSingleton<DomainProfileRegistry>();
builder.Services.AddSingleton(sp => new CollectorRunGate(
    sp.GetRequiredService<AppStorage>(), sqliteConnectionString));
builder.Services.AddHostedService<CollectorBackgroundService>();
builder.Services.AddHostedService<TelegramQueueBackgroundService>();

// The admin credential has no default. Outside Development a missing Admin__Login /
// Admin__Password must stop the process here, before the database is opened.
builder.Services.AddSingleton(sp => AdminCredentials.FromConfiguration(
    sp.GetRequiredService<IConfiguration>(),
    sp.GetRequiredService<IHostEnvironment>(),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger("Webezida.AdminCredentials")));

// Resolves the gateway options the SAME way OmniRouteGateway's constructor does, so the named
// client's Timeout and the gateway's own CancelAfter can never be derived from different numbers.
static OmniRouteOptions ReadOmniRouteOptions(IConfiguration cfg)
{
    var opt = cfg.GetSection("LlmGateway").Get<OmniRouteOptions>() ?? new OmniRouteOptions();
    if (cfg.GetSection("LlmGateway").GetValue<string>("BaseUrl") == null
        && cfg.GetSection("OmniRoute").GetValue<string>("BaseUrl") != null)
    {
        var legacy = cfg.GetSection("OmniRoute").Get<OmniRouteOptions>();
        if (legacy != null) opt = legacy;
    }
    NewsroomRuntime.ApplyAgentOverrides(opt, cfg);
    return opt;
}

var app = builder.Build();

// TRIPWIRE (never fatal). IHttpClientFactory.CreateClient does NOT throw for an unregistered name -
// that silence IS the defect the tripwire watches for - so the two numbers are compared here. On a
// mismatch this logs an ERROR with both numbers and startup CONTINUES on purpose: under a VPS
// service manager with auto-restart a throw here converts a recoverable timeout mismatch into a
// crash-loop that takes the whole site down, and a slow generation is a smaller blast radius than
// an unavailable site. The invariant itself is carried by the AddHttpClient("omniroute") read of
// IConfiguration above; this block only makes a future divergence loud.
var omnirouteConfigured = TimeSpan.FromSeconds(
    Math.Clamp(ReadOmniRouteOptions(app.Configuration).TimeoutSeconds, 10, 600));
using (var omnirouteProbe = app.Services.GetRequiredService<IHttpClientFactory>()
           .CreateClient("omniroute"))
{
    if (omnirouteProbe.Timeout != omnirouteConfigured)
    {
        app.Logger.LogError(
            "named HttpClient 'omniroute' is NOT carrying LlmGateway:TimeoutSeconds: client Timeout "
            + "{ClientTimeout} != configured {ConfiguredTimeout}. OmniRouteGateway will silently use "
            + "HttpClient's own default and truncate generations below the configured timeout. "
            + "Startup is deliberately NOT aborted (service-manager crash-loop risk); treat this "
            + "line as the signal.",
            omnirouteProbe.Timeout, omnirouteConfigured);
    }

    app.Logger.LogInformation(
        "named HttpClient 'omniroute' registered; client Timeout={ClientTimeout}, configured "
        + "LlmGateway:TimeoutSeconds={ConfiguredTimeout}, match={Match}",
        omnirouteProbe.Timeout, omnirouteConfigured, omnirouteProbe.Timeout == omnirouteConfigured);
}

// Fail fast: resolve the credentials before seeding/upgrading anything, so an
// unconfigured deployment never touches the database and never opens the listening socket.
var credentials = app.Services.GetRequiredService<AdminCredentials>();
app.Logger.LogInformation("Admin login is {Login}; password came from configuration: {Configured}",
    credentials.Login, !credentials.PasswordGenerated);

// Host filtering. It used to be the literal "*" in appsettings.json, which silently accepts any
// Host header and makes host-header poisoning and cache poisoning possible.
//
// The value is read tolerantly and republished under the exact key "AllowedHosts", which is the
// only key the framework's HostFilteringOptionsSetup binds. A single mechanism is deliberate:
// two writers for one option, with no ordering guarantee between them, is how a security control
// silently ends up back at "*".
var allowedHosts = ResolveAllowedHosts(app.Configuration);
app.Configuration["AllowedHosts"] = allowedHosts;

var allowedHostEntries = allowedHosts.Split(';', StringSplitOptions.RemoveEmptyEntries)
    .Select(h => h.Trim())
    .ToList();
if (allowedHostEntries.Count == 0 || allowedHostEntries.Contains("*"))
{
    app.Logger.LogWarning(
        "AllowedHosts is unset or '*', so any Host header is accepted. Set AllowedHosts (or the " +
        "ALLOWED_HOSTS env var) to the hostnames this instance answers for, semicolon separated, " +
        "e.g. AllowedHosts=\"news.example.com;localhost\".");
}
else
{
    app.Logger.LogInformation(
        "Host filtering is ON: only these Host headers are answered ({Hosts}); anything else gets 400. " +
        "Change the allow-list with the ALLOWED_HOSTS environment variable.",
        allowedHosts);
}

// Schema first, seeding second. SourceSeeder selects the routing columns that DbInitializer adds
// (Sources.ContentType, Sources.DomainProfileId), so an existing database that predates them was
// queried before its own upgrade ran and the process died with "no such column: s.ContentType".
await DbInitializer.EnsureUpgradedAsync(app.Services);
await SourceSeeder.EnsureSeededAsync(app.Services);
// runtime backend switches (LLM on / OpenCode off by default) must be known before warmups run
await app.Services.GetRequiredService<BackendSwitches>().LoadAsync(app.Services);

// MUST be first in the pipeline: it rewrites scheme/host/client before routing, so redirects,
// generated links and the cookie Secure policy are decided from what the proxy actually saw.
app.UseForwardedHeaders();

// Host filtering runs explicitly, ahead of routing, instead of being left to the implicit
// HostFilteringStartupFilter. The startup filter's middleware is built from HostFilteringOptions,
// and that options object binds the framework key "AllowedHosts" - which the documented
// ALLOWED_HOSTS environment variable never reaches (measured, see ResolveAllowedHosts below). Left
// alone, HostFilteringOptions held its default ["*"] and the filter matched every Host header.
//
// It sits AFTER UseForwardedHeaders on purpose: behind a declared proxy the Host header the app
// should answer for is the one in X-Forwarded-Host, and that rewrite happens above.
//
// Being explicit here is defence in depth, not the thing that made it work: measured on this
// runtime, deleting this one line still answers 400 for a bad Host, because the startup filter
// inserts its middleware at the FRONT of the pipeline (app.UseHostFiltering(); next(app);) and
// therefore ahead of UseRouting. The republish in ResolveAllowedHosts, which must happen before
// the first IOptions<HostFilteringOptions> resolution, is what actually binds the allow-list.
app.UseHostFiltering();

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Error");
// NOTE: there is deliberately NO UseHttpsRedirection() here. Webezida speaks plain HTTP and
// expects a reverse proxy (nginx/Caddy) in front of it to terminate TLS and forward over
// http://. Redirecting to https:// inside the container would bounce every request into a
// loop, because nothing in the container answers on 443. TLS belongs to the proxy.
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
// Cookie-authenticated admin mutations must originate from this site. Browser
// fetches/forms send Origin (or Referer as a fallback); rejecting cross-origin
// requests closes the CSRF gap without changing existing admin API payloads.
app.Use(async (context, next) =>
{
    var mutating = HttpMethods.IsPost(context.Request.Method)
        || HttpMethods.IsPut(context.Request.Method)
        || HttpMethods.IsPatch(context.Request.Method)
        || HttpMethods.IsDelete(context.Request.Method);
    var protectedPath = context.Request.Path.StartsWithSegments("/api/admin", StringComparison.OrdinalIgnoreCase)
        || context.Request.Path.StartsWithSegments("/Admin/Logout", StringComparison.OrdinalIgnoreCase);
    if (mutating && protectedPath && context.User.Identity?.IsAuthenticated == true
        && !IsSameOriginRequest(context.Request))
    {
        if (context.Request.Path.StartsWithSegments("/api/admin", StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { ok = false, error = "cross_origin_request" });
        }
        else context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next();
});
app.MapRazorPages();
app.MapControllers();

app.MapGet("/", () => Results.Redirect("/Admin"));
app.MapGet("/health", () => Results.Ok(new { ok = true, time = DateTime.UtcNow }));

app.Run();

// Accepts the allow-list from any of the spellings an operator or a hosting platform is likely to
// use, and returns a trimmed value or "" when nothing is configured.
//
// BOTH config shapes are honoured, because IConfiguration["AllowedHosts"] returns null for the
// array shape while the indexer is non-null for the scalar shape:
//   "AllowedHosts": "a.com;b.com"   -> scalar, read by the indexer
//   "AllowedHosts": ["a.com","b.com"] -> array, only reachable through GetSection().GetChildren()
// The result is always republished as a semicolon-joined scalar under the key "AllowedHosts",
// which is the only key HostFilteringOptionsSetup binds, so the framework's own setup runs and
// no hand-rolled options override is needed.
//
// Env-var spelling matters because the documented switch is ALLOWED_HOSTS (.env.example,
// docker-compose.yml) and EnvironmentVariablesConfigurationProvider matches names
// CASE-SENSITIVELY on .NET 8. Measured on this runtime: with ALLOWED_HOSTS=news.example.com,
// IConfiguration["AllowedHosts"] is null and a request with `Host: evil.example.com` is answered
// 200. Same value under the "AllowedHosts" key -> 400. That gap is host-header poisoning.
static string ResolveAllowedHosts(IConfiguration configuration)
{
    var fromArray = new List<string>();
    foreach (var child in configuration.GetSection("AllowedHosts").GetChildren())
    {
        var value = child.Value;
        if (!string.IsNullOrWhiteSpace(value)) fromArray.Add(value.Trim());
    }
    if (fromArray.Count > 0) return NormalizeHostList(fromArray);

    foreach (var key in new[] { "AllowedHosts", "ALLOWED_HOSTS", "Allowed_Hosts", "ALLOWEDHOSTS" })
    {
        var value = configuration[key];
        if (!string.IsNullOrWhiteSpace(value)) return NormalizeHostList(new[] { value });
    }
    return "";
}

// HostFilteringOptions.AllowedHostsSeparator is ';', so ONLY ';' separates entries - a ',' is
// swallowed as part of a hostname. That made a perfectly ordinary operator spelling fail silently
// and in the worst possible direction: ALLOWED_HOSTS="a.com,b.com" left a single literal entry
// "a.com,b.com", so the allow-list matched no host, every request 400'd, and the startup line still
// reported "Host filtering is ON: only these Host headers are answered (a.com,b.com)". A control
// that says ON while locking out its own operator is worse than no control, so both separators are
// accepted and the value is republished semicolon-joined for HostFilteringOptionsSetup.
static string NormalizeHostList(IEnumerable<string> values) => string.Join(";",
    values.SelectMany(v => v.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
          .Select(h => h.Trim())
          .Where(h => h.Length > 0));

static bool IsSameOriginRequest(HttpRequest request)
{
    var origin = request.Headers.Origin.ToString();
    if (!string.IsNullOrWhiteSpace(origin))
        return Uri.TryCreate(origin, UriKind.Absolute, out var originUri)
            && string.Equals(originUri.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(originUri.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase)
            && originUri.Port == request.Host.Port;

    var referer = request.Headers.Referer.ToString();
    return Uri.TryCreate(referer, UriKind.Absolute, out var refererUri)
        && string.Equals(refererUri.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(refererUri.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase)
        && refererUri.Port == request.Host.Port;
}
