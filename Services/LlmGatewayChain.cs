namespace Webezida.Services;

/// <summary>Ordered gateway chain: OmniRoute (Model + FallbackModels, each auto-resolved)
/// then direct OpenRouter if enabled. Bounded attempts, no local fallback here (pipeline decides).
/// Knows no concrete upstream providers beyond the injected gateways (spec section 6).</summary>
public sealed class LlmGatewayChain
{
    private readonly OmniRouteGateway _omni;
    private readonly OmniRouteModelResolver _resolver;
    private readonly DirectOpenRouterGateway _direct;
    private readonly BackendSwitches _switches;
    private readonly IConfiguration _cfg;
    private readonly ILogger<LlmGatewayChain> _log;
    private readonly LocalAgentGateway _local;

    /// <summary>Last call summary for the admin panel (plain reference assignment — lock-free).</summary>
    public string LastSummary { get; private set; } = "";
    public string LastError { get; private set; } = "";

    /// <summary>Kind of the last classified failure. The pipeline reads this to move a news item to
    /// TranslationFailed instead of pretending a language problem is a provider problem (spec section 8).</summary>
    public GatewayErrorKind LastKind { get; private set; } = GatewayErrorKind.None;

    public LlmGatewayChain(OmniRouteGateway omni, OmniRouteModelResolver resolver,
        DirectOpenRouterGateway direct, BackendSwitches switches, IConfiguration cfg, ILogger<LlmGatewayChain> log,
        LocalAgentAdapter localAdapter, IPromptBudgetService budget, ITranslatedContentValidator validator,
        LocalInferenceScheduler scheduler, ILogger<LocalAgentGateway> localLog)
    {
        _omni = omni; _resolver = resolver; _direct = direct; _switches = switches; _cfg = cfg; _log = log;
        _local = new LocalAgentGateway(localAdapter, budget, validator, cfg, scheduler, localLog);
    }

    /// <summary>Arbitrary prompt completion over the same ordered gateway chain (AI editor, keywords,
    /// fact check). Returns an honest failure when the backend is switched off — never a fake result.</summary>
    public async Task<(bool Ok, string Text, string Model, string Error)> CompleteAsync(
        string? system, string user, int maxTokens, CancellationToken ct, string operation = "chat")
    {
        if (!_switches.LlmEnabled)
        {
            SetSummary("", BackendSwitches.LlmOffMessage);
            return (false, "", "", BackendSwitches.LlmOffMessage);
        }
        var s = _cfg.GetSection("LlmGateway");
        var options = s.Get<OmniRouteOptions>() ?? new OmniRouteOptions();
        NewsroomRuntime.ApplyAgentOverrides(options, _cfg);
        var want = options.Model;
        var fallbacks = s.GetSection("FallbackModels").Get<string[]>() ?? [];
        var maxAttempts = Math.Clamp(s.GetValue<int?>("MaxAttempts") ?? 3, 1, 6);
        var models = new List<string> { want };
        models.AddRange(fallbacks.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()));

        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var log = new List<string>();
        var attempts = 0;
        foreach (var m in models)
        {
            if (attempts >= maxAttempts) break;
            var mid = await _resolver.ResolveAsync(m, ct);
            if (mid == "") { log.Add($"omniroute/{m} → unavailable: model list unreachable"); continue; }
            if (!tried.Add(mid)) continue;
            attempts++;
            var (ok, text, err, kind) = await _omni.CompleteAsync(system, user, mid, maxTokens, 0.3, ct, operation);
            if (ok && !string.IsNullOrWhiteSpace(text))
            {
                var line = $"omniroute/{mid} → ok";
                log.Add(line);
                SetSummary(line, "");
                return (true, text, "omniroute:" + mid, "");
            }
            log.Add($"omniroute/{mid} → {kind}: {err}");
            if (kind is GatewayErrorKind.Quota or GatewayErrorKind.RateLimit or GatewayErrorKind.Auth) break;
            // Prompt problems, not model problems: the gateway already compacted + retried once, so
            // the next model would only repeat the same failure (spec section 8).
            // LanguageValidation is NOT a prompt problem — it is this particular model answering in
            // English. Stopping there meant one flaky free model turned the whole item into
            // TranslationFailed even though the next configured model writes Russian perfectly well,
            // so a language failure now advances the chain instead of ending it.
            if (kind is GatewayErrorKind.PromptTooLong) break;
        }
        var full = string.Join("; ", log);
        SetSummary("", full);
        _log.LogWarning("LLM completion chain exhausted: {Log}", TextUtil.Truncate(full, 500));
        return (false, "", "", full.Length == 0 ? "gateway chain exhausted" : full);
    }

    public async Task<(bool Ok, GatewayDraft? Draft, string AttemptLog, bool QuotaBlocked)> GenerateNewsAsync(
        GatewayRequest req, CancellationToken ct)
    {
        // Switch OFF = the backend is not used at all. The pipeline turns this into an honest
        // "LLM unavailable" instead of falling back to a fabricated draft (spec section 10, 12).
        if (!_switches.LlmEnabled)
        {
            SetSummary("", BackendSwitches.LlmOffMessage);
            LastKind = GatewayErrorKind.Unavailable;
            _log.LogInformation("LLM chain call skipped: {Msg}", BackendSwitches.LlmOffMessage);
            return (false, null, BackendSwitches.LlmOffMessage, false);
        }

        // The local agent is an explicit operator choice. It is attempted before cloud gateways,
        // and a malformed or language-failed local response is never silently replaced. A fallback
        // is allowed only for transport unavailability when the operator opts into it.
        if (NewsroomRuntime.LocalAgentEnabled(_cfg))
        {
            var local = await _local.GenerateAsync(req, ct);
            LastKind = local.Kind;
            if (local.Ok && local.Draft != null)
            {
                var line = $"local-agent/{local.Draft.Model} → ok";
                SetSummary(line, "");
                return (true, local.Draft, line, false);
            }
            var fallback = _cfg.GetValue("Newsroom:LocalAgentFallback", false);
            var transportUnavailable = local.Kind is GatewayErrorKind.Unavailable or GatewayErrorKind.Timeout
                or GatewayErrorKind.Server;
            if (!fallback || !transportUnavailable)
            {
                var error = local.Error ?? "local-agent failed";
                SetSummary("", error);
                _log.LogWarning("Local agent newsroom generation failed ({Kind}): {Error}", local.Kind, TextUtil.Truncate(error, 300));
                return (false, local.Draft, error, false);
            }
            _log.LogWarning("Local agent unavailable; explicit Newsroom:LocalAgentFallback=true permits cloud fallback ({Kind})", local.Kind);
        }
        var s = _cfg.GetSection("LlmGateway");
        var options = s.Get<OmniRouteOptions>() ?? new OmniRouteOptions();
        NewsroomRuntime.ApplyAgentOverrides(options, _cfg);
        var want = options.Model;
        var fallbacks = s.GetSection("FallbackModels").Get<string[]>() ?? [];
        var maxAttempts = Math.Clamp(s.GetValue<int?>("MaxAttempts") ?? 3, 1, 6);

        var models = new List<string> { want };
        models.AddRange(fallbacks.Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()));
        var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var log = new List<string>();
        var attempts = 0;
        var blocked = 0;

        foreach (var m in models)
        {
            if (attempts >= maxAttempts) break;
            var mid = await _resolver.ResolveAsync(m, ct);
            if (mid == "")
            {
                log.Add($"omniroute/{m} → unavailable: model list unreachable");
                continue;
            }
            if (!tried.Add(mid)) continue; // same id already attempted (e.g. auto resolved to a fallback)
            attempts++;
            var (ok, draft, err, kind) = await _omni.GenerateAsync(req, mid, ct);
            if (ok && draft != null)
            {
                var line = $"omniroute/{mid} → ok";
                log.Add(line);
                SetSummary(line, "");
                return (true, draft, string.Join("; ", log), false);
            }
            log.Add($"omniroute/{mid} → {kind}: {err}");
            LastKind = kind;
            if (kind is GatewayErrorKind.Quota or GatewayErrorKind.RateLimit or GatewayErrorKind.Auth) blocked++;
            // Same reasoning as CompleteAsync: a model that answered in English is a model problem, so
            // the next one gets its turn; only a prompt that does not fit ends the chain.
            if (kind is GatewayErrorKind.PromptTooLong) break;
        }

        if (attempts < maxAttempts)
        {
            var (ok, draft, err, kind) = await _direct.GenerateAsync(req, "", ct);
            if (!(kind == GatewayErrorKind.Unavailable && err == "openrouter-direct disabled"))
            {
                attempts++;
                if (ok && draft != null)
                {
                    var line = $"openrouter-direct → ok";
                    log.Add(line);
                    SetSummary(line, "");
                    return (true, draft, string.Join("; ", log), false);
                }
                log.Add($"openrouter-direct → {kind}: {err}");
                if (kind is GatewayErrorKind.Quota or GatewayErrorKind.RateLimit or GatewayErrorKind.Auth) blocked++;
            }
        }

        var full = string.Join("; ", log);
        var quotaBlocked = log.Count > 0 && blocked == log.Count(l => !l.EndsWith("model list unreachable"));
        SetSummary("", full);
        if (quotaBlocked) LastKind = GatewayErrorKind.Quota;
        _log.LogWarning("LLM chain exhausted: {Log}", TextUtil.Truncate(full, 500));
        return (false, null, full, quotaBlocked);
    }

    private void SetSummary(string ok, string err)
    {
        LastSummary = ok;
        LastError = TextUtil.Truncate(err, 500);
    }
}
