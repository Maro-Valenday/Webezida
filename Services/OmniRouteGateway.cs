using System.Net;
using System.Text;
using System.Text.Json;
using Webezida.Models;

namespace Webezida.Services;

/// <summary>Default port of the locally managed OmniRoute server, and the default base URL built from
/// it. Named constants so the port is defined once instead of being repeated as a bare literal in
/// five files. An operator running the gateway on another port overrides
/// <c>LlmGateway:BaseUrl</c> (or <c>LlmGateway:DefaultPort</c>); the literal is never hardcoded
/// into behaviour any more.</summary>
public static class OmniRouteDefaults
{
    public const int Port = 20128;
    /// <summary>Built from <see cref="Port"/> so the number is stated exactly once in the whole
    /// source tree and cannot drift away from it.</summary>
    public static readonly string BaseUrl = $"http://127.0.0.1:{Port}/v1";
}

/// <summary>Options for the OmniRoute OpenAI-compatible gateway (spec: REFACTOR LLM PIPELINE TO OMNIROUTE).
/// Section "LlmGateway". Model may be a concrete id or "auto" (resolved via OmniRouteModelResolver).</summary>
public sealed class OmniRouteOptions
{
    public string Provider { get; set; } = "OmniRoute";
    public string BaseUrl { get; set; } = OmniRouteDefaults.BaseUrl;
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "auto";
    public List<string> FallbackModels { get; set; } = [];
    public bool UseResponseFormat { get; set; } = false;
    public int TimeoutSeconds { get; set; } = 90;
    public int MaxTokens { get; set; } = 900;

    /// <summary>
    /// Whether a news generation call scales its OUTPUT budget with the body length the quality gate
    /// will demand (<see cref="ContentQualityGate.MaxTokensFor"/>), or uses <see cref="MaxTokens"/>
    /// verbatim.
    ///
    /// DEFAULT TRUE, and the reason is a measured conflict rather than a preference: the section 16
    /// length bar is derived from the source volume (a 5 978-character source demands a
    /// 3 288-character body), while a fixed 900-token budget carries only ~2 500 Russian characters.
    /// The model was therefore cut off mid-JSON and every long item failed for a reason unrelated to
    /// its content. With this on, <see cref="MaxTokens"/> is still honoured and still an override —
    /// the budget sent is <c>max(MaxTokens, MaxTokensFor(sourceChars))</c>, so raising the configured
    /// value raises the request, and no operator can lower the request below what the engine already
    /// sent before. Set it to FALSE to pin every call to <see cref="MaxTokens"/> exactly — that is the
    /// full stop-level override, and it restores the truncation described above for long sources.
    /// </summary>
    public bool MaxTokensAuto { get; set; } = true;
    public double Temperature { get; set; } = 0.3;
    public int MaxAttempts { get; set; } = 3;
    public bool AutoStart { get; set; } = true;
    public string Executable { get; set; } = "";

    /// <summary>SSRF guard for the managed local process. When true, `LlmGateway:BaseUrl` MUST be a
    /// loopback address, because the lifecycle would then bind and supervise an `omniroute serve`
    /// child on the operator's behalf.
    ///
    /// Defaults to FALSE on purpose: the primary deployment is a remote OmniRoute gateway that the
    /// app must use but never manage. Setting it back to true restores the original
    /// throw-on-non-loopback behaviour for a single-box installation, where the app does run and
    /// supervise its own gateway. The guard is not removed in either mode — see
    /// <see cref="OmniRouteLifecycle"/>, where a remote target is refused by the auto-start path
    /// itself rather than by an exception thrown from deep inside a start attempt.</summary>
    public bool RequireLoopbackBaseUrl { get; set; } = false;

    /// <summary>Port used when <see cref="BaseUrl"/> carries no explicit port, and the port the
    /// managed child is told to listen on. Read from <c>LlmGateway:DefaultPort</c>; defaults to
    /// <see cref="OmniRouteDefaults.Port"/>.</summary>
    public int DefaultPort { get; set; } = OmniRouteDefaults.Port;
}

/// <summary>ILlmGateway over an OmniRoute OpenAI-compatible gateway (spec: REFACTOR LLM PIPELINE TO OMNIROUTE).
/// Section "LlmGateway". Model may be a concrete id or "auto" (resolved via OmniRouteModelResolver).
/// The gateway may be the locally managed `omniroute serve` or a REMOTE one the operator already
/// runs; which one it is comes from <see cref="OmniRouteOptions.BaseUrl"/> plus
/// <see cref="OmniRouteOptions.RequireLoopbackBaseUrl"/>.</summary>
public sealed class OmniRouteGateway : ILlmGateway
{
    public const string PromptVersion = "webezida-or-v1";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private readonly OmniRouteOptions _opt;
    private readonly IHttpClientFactory _http;
    private readonly IPromptBudgetService _budget;
    private readonly ITranslatedContentValidator _validator;
    private readonly OmniRouteLifecycle _lifecycle;
    private readonly ILogger<OmniRouteGateway> _log;

    public string Name => "omniroute";

    public OmniRouteGateway(IConfiguration cfg, IHttpClientFactory http, IPromptBudgetService budget,
        OmniRouteLifecycle lifecycle, ITranslatedContentValidator validator,
        ILogger<OmniRouteGateway> log)
    {
        _opt = cfg.GetSection("LlmGateway").Get<OmniRouteOptions>() ?? new OmniRouteOptions();
        // legacy section name (pre-chain builds); LlmGateway wins when present
        if (cfg.GetSection("LlmGateway").GetValue<string>("BaseUrl") == null
            && cfg.GetSection("OmniRoute").GetValue<string>("BaseUrl") != null)
        {
            var legacy = cfg.GetSection("OmniRoute").Get<OmniRouteOptions>();
            if (legacy != null) _opt = legacy;
        }
        NewsroomRuntime.ApplyAgentOverrides(_opt, cfg);
        // Configuration binding already honours LlmGateway__ApiKey. The flat name is a fallback for
        // hosts that inject secrets as LLM_GATEWAY_API_KEY (systemd EnvironmentFile, CI secret
        // stores). appsettings.json ships an empty key, so there is no committed default to leak.
        if (string.IsNullOrWhiteSpace(_opt.ApiKey))
            _opt.ApiKey = SecretResolver.Read(cfg, "LlmGateway:ApiKey", "LLM_GATEWAY_API_KEY");
        _http = http;
        _budget = budget;
        _lifecycle = lifecycle;
        _validator = validator;
        _log = log;
    }

    /// <summary>Bounded self-healing: the local OmniRoute process is a managed dependency, so a
    /// refused connection or a timeout means the process is gone, not that the request was bad.
    /// We let the lifecycle start it (it never starts a second instance) and repeat the SAME request
    /// exactly once. Everything else (auth, quota, 4xx/5xx answers, malformed output) is reported
    /// as is — a provider error must never be retried into a fake success.</summary>
    private async Task<(bool Ok, string? Content, string? Error, GatewayErrorKind Kind)> RawChatAsync(
        string? system, string user, string mid, bool withResponseFormat,
        int maxTokens, double temperature, CancellationToken ct, string operation = "chat")
    {
        var first = await RawChatOnceAsync(system, user, mid, withResponseFormat, maxTokens, temperature, ct, operation);
        if (first.Ok || first.Kind is not (GatewayErrorKind.Unavailable or GatewayErrorKind.Timeout))
            return first;

        _log.LogWarning("omniroute {Operation} failed ({Kind}: {Err}) — asking the lifecycle to recover the process",
            operation, first.Kind, first.Error);
        var recovered = await _lifecycle.EnsureRunningAsync(ct);
        if (!recovered.Connected)
        {
            _log.LogError("omniroute recovery failed for {Operation}: {Reason}", operation, recovered.Error);
            return (false, null, first.Error + " | recovery: " + recovered.Error, first.Kind);
        }
        return await RawChatOnceAsync(system, user, mid, withResponseFormat, maxTokens, temperature, ct, operation + "-after-recovery");
    }

    /// <summary>Diagnostics for the admin panel (spec section 10): budget + last input size.</summary>
    public IPromptBudgetService Budget => _budget;

    /// <summary>The output-token budget for one news item.
    ///
    /// THE anti-drift rule: the number comes from <see cref="ContentQualityGate.MaxTokensFor"/>, which
    /// calls the very same <see cref="ContentQualityGate.MinBodyCharsFor"/> the length check applies.
    /// There is no second formula and no second literal anywhere between the prompt's demand and the
    /// transport's capacity, so raising the bar can no longer produce a request that cannot hold the
    /// answer. <see cref="OmniRouteOptions.MaxTokens"/> stays an override in both directions:
    /// <c>max()</c> lets an operator raise the request above the derivation, and
    /// <see cref="OmniRouteOptions.MaxTokensAuto"/> = false pins it to the configured value.</summary>
    private int OutputBudgetFor(GatewayRequest? req)
    {
        if (!_opt.MaxTokensAuto) return _opt.MaxTokens;
        var derived = ContentQualityGate.MaxTokensFor(req?.ExtractedText?.Length);
        return Math.Max(_opt.MaxTokens, derived);
    }

    public Task<(bool Ok, GatewayDraft? Draft, string? Error, GatewayErrorKind Kind)> GenerateAsync(
        GatewayRequest req, string model, CancellationToken ct)
        => ChatOnceAsync(req, string.IsNullOrWhiteSpace(model) ? _opt.Model : model.Trim(), withResponseFormat: _opt.UseResponseFormat, ct);

    /// <summary>Raw chat completion with an arbitrary system/user prompt. Used by the AI content
    /// editor, the title-option generator and the fact checker (spec sections 13-16): same gateway,
    /// same classified failures, but no news-shaped prompt and no draft JSON contract.</summary>
    public async Task<(bool Ok, string? Content, string? Error, GatewayErrorKind Kind)> CompleteAsync(
        string? system, string user, string model, int? maxTokens, double? temperature, CancellationToken ct,
        string operation = "chat")
        => await RawChatAsync(system, user, string.IsNullOrWhiteSpace(model) ? _opt.Model : model.Trim(),
            withResponseFormat: false, maxTokens: maxTokens ?? _opt.MaxTokens,
            temperature: temperature ?? _opt.Temperature, ct,
            string.IsNullOrWhiteSpace(operation) ? "chat" : operation);

    private async Task<(bool Ok, GatewayDraft? Draft, string? Error, GatewayErrorKind Kind)> ChatOnceAsync(
        GatewayRequest req, string mid, bool withResponseFormat, CancellationToken ct)
    {
        // Prompt budget is applied ONCE here and re-checked at the RawChatAsync choke point.
        // The source context is compacted a second time when upstream still says "too long".
        var (sys, user, ctx, report) = NewsPromptBuilder.BuildFitted(req, _budget, mid);
        // One budget for the item, computed from the same length bar the prompt stated and the quality
        // gate will apply. The two corrective retries below reuse it: a repair and a language retry
        // re-emit the WHOLE draft, so a budget sized for a short fragment would truncate them exactly
        // like it truncated the first answer.
        var maxTokens = OutputBudgetFor(req);
        var (ok, content, err, kind) = await RawChatAsync(
            sys, user, mid, withResponseFormat, maxTokens, _opt.Temperature, ct, "generate-news");

        if (!ok && kind == GatewayErrorKind.PromptTooLong)
        {
            // spec section 8: never resend the same prompt — compact harder, then ONE retry
            var smaller = Math.Max(1200, (int)(_budget.BudgetChars * 0.6));
            var retry = NewsPromptBuilder.BuildFitted(req, _budget, mid, Math.Max(900, smaller - 400));
            _log.LogWarning("prompt too long for {Model}: compacting to {Budget} and retrying once", mid, smaller);
            (ok, content, err, kind) = await RawChatAsync(
                retry.System, retry.User, mid, withResponseFormat, maxTokens, _opt.Temperature, ct, "generate-news-compact-retry");
        }
        else if (!ok && withResponseFormat && kind == GatewayErrorKind.Server
            && err != null && err.Contains("response_format", StringComparison.OrdinalIgnoreCase))
        {
            // free models commonly reject response_format: retry once without it
            (ok, content, err, kind) = await RawChatAsync(sys, user, mid, false, maxTokens, _opt.Temperature, ct, "generate-news-norf");
        }
        if (!ok || content == null) return (false, null, err, kind);

        var parts = TryReadParts(content);
        if (parts == null || string.IsNullOrWhiteSpace(parts.Body))
        {
            // one repair retry with a strict instruction + the invalid output attached
            parts = await RepairOnceAsync(content, maxTokens, mid, ct);
            if (parts == null || string.IsNullOrWhiteSpace(parts.Body))
                return (false, null, "gateway malformed draft JSON (repair failed)", GatewayErrorKind.Malformed);
        }

        // TASK.md section 2-12: title, lead and body are validated SEPARATELY against the TARGET
        // language, so a target-language title with a source-language or mixed body is a FAIL and
        // never becomes a "successful" draft. The target comes from the request, not from a
        // hard-coded "ru": an English body now legitimately passes an English gate.
        var target = LangCatalog.Normalize(req.TargetLang) is { Length: > 0 } tl ? tl : LangCatalog.Default;
        var gateInput = new TranslationGateInput(req.Title, HostOf(req.SourceUrl));
        var gate = _validator.Validate(parts.Title, parts.Lead, parts.Body, gateInput, target);
        if (!gate.Ok)
        {
            _log.LogWarning("translation gate failed for {Model} (target {Lang}): {Reason}", mid, target, gate.Reason);
            // spec section 9: exactly ONE corrective attempt, itself budget-fitted
            var retryParts = await LanguageRetryOnceAsync(parts, maxTokens, mid, target, ct);
            if (retryParts == null || string.IsNullOrWhiteSpace(retryParts.Body))
                return (false, null,
                    $"translation gate failed: {gate.Reason} (corrective retry returned nothing)",
                    GatewayErrorKind.LanguageValidation);
            var gate2 = _validator.Validate(retryParts.Title, retryParts.Lead, retryParts.Body, gateInput, target);
            if (!gate2.Ok)
                return (false, null,
                    $"translation gate failed after one corrective retry: {gate2.Reason}",
                    GatewayErrorKind.LanguageValidation);
            parts = retryParts;
            gate = gate2;
        }

        // --- section 16: ONE length retry, and only for a draft that failed the length bar ALONE.
        //
        // MEASURED: 13 of 15 executed drafts (rows 612-626) passed every other check - language gate
        // pass, 0-8 % overlap, no invented narrator, no attribution, all numbers confirmed - and
        // failed only "body is too short". A draft that is clean and merely SHORT is a request for
        // expansion, not a rewrite.
        //
        // The retry carries the model's OWN achieved length and the EXACT required length, because
        // "make it longer" is the instruction a model answers with the length it already wrote; the
        // two numbers are what let it aim. ONE attempt and no loop: a second identical attempt costs
        // another paid call and, on a model that ignored the instruction once, ignores it again.
        //
        // The expanded draft is adopted only when it is BOTH longer AND still passes the language
        // gate for the same target. An expansion that breaks the title or drifts out of the target
        // language is worse than a short draft, so the original is kept. The bar is read from
        // ContentQualityGate.MinBodyCharsFor - the same function MaxTokensFor budgets from - so the
        // retry asks for exactly what the quality gate will apply and no second magic number exists.
        var requiredBodyChars = ContentQualityGate.MinBodyCharsFor(req.ExtractedText?.Length);
        // The persistent half of the section-16 retry (JOB 0). ILogger does not reach a redirected
        // stdout, so before this line the retry left NO durable trace at all: an operator reading the
        // row could see a short body and its QualityJson verdict but could not tell whether the
        // expansion retry had run, what it produced, or whether it was adopted. One line, written
        // unconditionally once the guard below is entered, so a row is either "" (not attempted) or
        // carries the attempt with both lengths and the adopt decision.
        var lengthRetryTrace = "";
        if (ContentQualityGate.LengthOnlyFailure(parts.Body, requiredBodyChars))
        {
            _log.LogWarning(
                "draft from {Model} is {Got} chars, bar for this source is {Need} ({Tier} tier): one expansion retry",
                mid, parts.Body.Length, requiredBodyChars,
                ContentQualityGate.IsSourceThin(req.ExtractedText?.Length) ? "source-thin" : "substantive");
            var beforeChars = parts.Body.Length;
            var longer = await LengthRetryOnceAsync(parts, maxTokens, mid, target,
                parts.Body.Length, requiredBodyChars, req.ExtractedText, ct);
            var expanded = longer is null
                ? null
                : _validator.Validate(longer.Title, longer.Lead, longer.Body, gateInput, target);
            var adopted = longer is not null && expanded!.Ok && longer.Body.Length > parts.Body.Length
                && !IsRunawayRepetition(longer.Body);
            // after=-1 means the retry call itself produced no usable draft (transport failure,
            // unparsable JSON or an empty body). -1 is recorded rather than 0 so "no answer" is not
            // confused with "an answer of zero characters".
            lengthRetryTrace =
                $"length_retry_attempted before={beforeChars} bar={requiredBodyChars} " +
                $"after={longer?.Body.Length ?? -1} adopted={(adopted ? "true" : "false")}" +
                (longer is not null && IsRunawayRepetition(longer.Body) ? " runaway=yes" : "");
            if (adopted)
            {
                _log.LogInformation("length retry reached {Got} chars (needed {Need})",
                    longer!.Body.Length, requiredBodyChars);
                parts = longer!;
                gate = expanded!;
            }
            else
            {
                _log.LogWarning(
                    "length retry kept the original: {Got} chars, gate ok = {Ok}",
                    longer?.Body.Length, expanded?.Ok);
            }
        }

        // --- the SYMMETRIC repair: one attempt when the gate fails on a numeral the source lacks.
        //
        // MEASURED 2026-10-03 on row 655 (RU). Once the length retry worked, the row grew to 3 430
        // chars and passed eight of nine gates - then failed on facts:
        //   facts ok=False numbers in the text are not confirmed by the material
        // because the expansion added "с 1990 года". A factuality failure had no corrective path at
        // all, exactly as the length failure had none before section 16: the draft was simply stored
        // with quality=fail and no attempt to fix it. This is that attempt, and it is deliberately the
        // mirror image of the block above - same one-shot budget, same adopt-only-if-better rule, same
        // fit-to-ceiling discipline.
        //
        // IT IS A REPAIR, NOT A RELAXATION. The gate is untouched, the reason string is untouched, and
        // adoption requires BOTH that the repaired text passes the gate AND that it carries zero
        // non-source numerals of its own. A repair that still invents leaves the row failing, which is
        // the correct outcome. Option 3 of the three offered was declined: a numeral absent from the
        // source is an invented fact for this article even when it is true in the world.
        var factsRepairTrace = "";
        // The trigger is the AUTHORITATIVE number check run against THIS gateway's own output, not
        // gate.Reason.
        //
        // MEASURED 2026-10-03 on row 664 (RU), the defect this replaces. The length retry returned
        // 37 436 chars for a 3 412-char source (1097 %) and fell into a repetition loop: the tail is
        // "В 2335 году были проведены финальные испытания ... В 2344 году были проведены", 365
        // four-digit years where the source has 5. NewsPipeline set validation=number-mismatch and
        // QualityFailed - but NO repair ran, and the trace was
        //     length_retry_attempted before=1637 bar=3412 after=37436 adopted=true |
        // with the facts half empty. The cause is ordering, not the gate: NewsPipeline.cs:761 computes
        // ValidateNumbers AFTER this gateway returns, so the gate input's ValidationStatus still said
        // "ok" and `gate.Reason` never contained the facts string. Keying the repair on gate.Reason
        // therefore made it structurally unreachable for precisely the case it was written for - it
        // could only ever fire on a factuality failure detected upstream, before generation.
        //
        // LlmService.ValidateNumbers is the same function the pipeline trusts for the stored verdict, so
        // running it here decides the repair on the same evidence, one step earlier. The verdict itself
        // is NOT relaxed: a draft that still invents after the repair is stored failing, exactly as
        // NewsPipeline would have done.
        var selfValidation = LlmService.ValidateNumbers(
            parts.Body + " " + parts.Title, req.Title + " " + req.ExtractedText);
        var offenders = selfValidation == "number-mismatch"
            ? NonSourceNumerals(req.ExtractedText, parts.Body)
            : (IReadOnlyList<string>)Array.Empty<string>();
        if (offenders.Count > 0)
        {
            _log.LogWarning(
                "draft from {Model} failed the facts gate with {Count} numeral(s) absent from the source "
                + "({Offenders}): one factuality repair",
                mid, offenders.Count, string.Join(", ", offenders));
            var beforeCharsF = parts.Body.Length;
            var repaired = await FactsRepairOnceAsync(parts, maxTokens, mid, target,
                req.ExtractedText, offenders, ct);
            var repairedGate = repaired is null
                ? null
                : _validator.Validate(repaired.Title, repaired.Lead, repaired.Body, gateInput, target);
            var stillBad = repaired is null
                ? (IReadOnlyList<string>)Array.Empty<string>()
                : NonSourceNumerals(req.ExtractedText, repaired.Body);
            var factsAdopted = repaired is not null && repairedGate!.Ok && stillBad.Count == 0;
            factsRepairTrace =
                $"facts_repair_attempted offenders={offenders.Count} before={beforeCharsF} "
                + $"after={repaired?.Body.Length ?? -1} stillNonSource={stillBad.Count} "
                + $"adopted={(factsAdopted ? "true" : "false")}";
            if (factsAdopted)
            {
                _log.LogInformation(
                    "facts repair removed every unsourced numeral (was {Count}, body now {Got} chars)",
                    offenders.Count, repaired!.Body.Length);
                parts = repaired!;
                gate = repairedGate!;
            }
            else
            {
                _log.LogWarning(
                    "facts repair kept the original: gate ok = {Ok}, still non-source numerals = {Still}",
                    repairedGate?.Ok, string.Join(", ", stillBad));
            }
        }

        // The main headline is titles[0] when the model produced variants; a variant that differs from
        // it only replaces the option list, never the language-gated title.
        var variants = parts.Titles.Length > 0 ? parts.Titles : [];
        var mainTitle = string.IsNullOrWhiteSpace(parts.Title) ? req.Title : parts.Title.Trim();
        if (variants.Length == 0) variants = [TextUtil.Truncate(mainTitle, 200)];
        else if (!variants.Contains(mainTitle, StringComparer.Ordinal)) mainTitle = variants[0];

        var draft = new GatewayDraft(
            TextUtil.Truncate(mainTitle, 200),
            parts.Lead?.Trim() ?? "",
            parts.Summary?.Trim() ?? "",
            parts.Body.Trim(),
            NewsCategories.Normalize(parts.Category),
            parts.Tags, parts.Facts, target,
            "medium", "llm",
            "omniroute:" + mid, "omniroute",
            null, GatewayErrorKind.None,
            GateResult: gate.Ok ? "pass" : "fail",
            GateReason: TextUtil.Truncate(gate.Reason, 512),
            TitleScore: gate.Title.Score,
            LeadScore: gate.Lead.Score,
            BodyScore: gate.Body.Score,
            Mixed: gate.Mixed,
            TitleVariants: variants,
            LengthRetryTrace: (lengthRetryTrace.Length > 0 ? lengthRetryTrace + " | " : "") + factsRepairTrace);
        return (true, draft, null, GatewayErrorKind.None);
    }

    private static string? HostOf(string? url) =>
        Uri.TryCreate(url ?? "", UriKind.Absolute, out var u) ? u.Host : null;

    /// <summary>One POST {BaseUrl}/chat/completions round-trip. Never throws outward: every failure
    /// comes back classified (Timeout/RateLimit/Quota/Auth/Server/Empty/Malformed/Unavailable/
    /// PromptTooLong/LanguageValidation). The prompt budget is enforced HERE, so no operation —
    /// generate, rewrite, translate, fact check, headline options — can ever send an over-budget request.</summary>
    private async Task<(bool Ok, string? Content, string? Error, GatewayErrorKind Kind)> RawChatOnceAsync(
        string? system, string user, string mid, bool withResponseFormat,
        int maxTokens, double temperature, CancellationToken ct, string operation = "chat")
    {
        string? rawBody = null;
        var (fitSystem, fitUser, budgetReport) = _budget.Fit(system, user, mid, operation: operation);
        if (!budgetReport.Sent)
        {
            _log.LogError("prompt budget: refusing to send an over-budget request ({Report})", budgetReport.ToString());
            return (false, null,
                $"prompt too long: {budgetReport.FinalInputChars} chars input exceeds hard max {budgetReport.HardMax}",
                GatewayErrorKind.PromptTooLong);
        }
        system = fitSystem;
        user = fitUser;
        try
        {
            var client = _http.CreateClient("omniroute");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(_opt.TimeoutSeconds, 10, 600)));
            var url = Combine(_opt.BaseUrl, "chat/completions");
            object[] messages = string.IsNullOrWhiteSpace(system)
                ? [new { role = "user", content = user }]
                : [new { role = "system", content = system }, new { role = "user", content = user }];
            var payload = new Dictionary<string, object?>
            {
                ["model"] = mid,
                ["messages"] = messages,
                ["temperature"] = temperature,
                ["max_tokens"] = maxTokens
            };
            if (withResponseFormat) payload["response_format"] = new { type = "json_object" };
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(JsonSerializer.Serialize(payload, Json), Encoding.UTF8, "application/json")
            };
            if (!string.IsNullOrWhiteSpace(_opt.ApiKey))
                httpReq.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _opt.ApiKey.Trim());
            using var resp = await client.SendAsync(httpReq, cts.Token);
            rawBody = await resp.Content.ReadAsStringAsync(cts.Token);
            // DIAGNOSTIC, added 2026-10-03 after measuring that LengthRetryOnceAsync returned no usable
            // draft on EVERY invocation (after=-1, 3 for 3, across three builds). Its two null-return
            // paths - "the call failed" and "the call succeeded but the answer did not parse" - were
            // indistinguishable from outside, because the caller discarded the error string and the
            // error kind as (_, _). The raw payload is the only thing that separates them, and this is
            // the one place where rawBody, the HTTP status and (inside the JSON) finish_reason and usage
            // are all in scope. Dumped for the retry operation only, so nothing else is captured.
            if (operation.StartsWith("length-retry", StringComparison.OrdinalIgnoreCase)
                || operation.StartsWith("facts-repair", StringComparison.OrdinalIgnoreCase))
                WriteLengthRetryDiag(operation, (int)resp.StatusCode, rawBody);
            if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                return (false, null, Trunc(rawBody, "gateway auth rejected (401/403)"), GatewayErrorKind.Auth);
            if (resp.StatusCode == (HttpStatusCode)429)
            {
                var kind = rawBody.Contains("quota", StringComparison.OrdinalIgnoreCase)
                    || rawBody.Contains("insufficient", StringComparison.OrdinalIgnoreCase)
                    ? GatewayErrorKind.Quota : GatewayErrorKind.RateLimit;
                return (false, null, Trunc(rawBody, "gateway rate-limited (429)"), kind);
            }
            if (!resp.IsSuccessStatusCode)
            {
                if (LooksTooLong(rawBody, (int)resp.StatusCode))
                    return (false, null, $"prompt too long: gateway HTTP {(int)resp.StatusCode}: {Trunc(rawBody, null)}",
                        GatewayErrorKind.PromptTooLong);
                var kind = rawBody.Contains("quota", StringComparison.OrdinalIgnoreCase) ? GatewayErrorKind.Quota : GatewayErrorKind.Server;
                return (false, null, $"gateway HTTP {(int)resp.StatusCode}: {Trunc(rawBody, null)}", kind);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (false, null, "gateway timeout", GatewayErrorKind.Timeout);
        }
        catch (HttpRequestException ex)
        {
            return (false, null, "gateway unreachable: " + TextUtil.Truncate(ex.Message, 200), GatewayErrorKind.Unavailable);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "OmniRoute gateway unexpected error");
            return (false, null, "gateway error: " + TextUtil.Truncate(ex.Message, 200), GatewayErrorKind.Server);
        }

        try
        {
            using var doc = JsonDocument.Parse(rawBody!);
            var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            if (string.IsNullOrWhiteSpace(content))
                return (false, null, "gateway empty content", GatewayErrorKind.Empty);
            return (true, content, null, GatewayErrorKind.None);
        }
        catch (Exception ex)
        {
            return (false, null, "gateway malformed response: " + TextUtil.Truncate(ex.Message, 160), GatewayErrorKind.Malformed);
        }
    }

    private async Task<DraftParts?> RepairOnceAsync(string invalidContent, int maxTokens, string mid, CancellationToken ct)
    {
        var instruction = NewsPromptBuilder.ToStrictJsonInstruction()
            + "\nPrevious invalid response: " + TextUtil.Truncate(invalidContent, 1500);
        var (ok, content, _, _) = await RawChatAsync(null, instruction, mid,
            withResponseFormat: false, maxTokens: maxTokens, temperature: 0.0, ct, "repair-json");
        return ok ? TryReadParts(content ?? "") : null;
    }

    /// <summary>System prompt of the single corrective language retry. The retry used to go out with no
    /// system prompt at all, so the model had neither the JSON contract nor the headline length rule
    /// and kept answering in English or with a three-word title. The corrective call now carries the
    /// same contract as the main call, only in a compressed form that fits the budget.</summary>
    private const string LanguageRetrySystem =
        "Ты редактор русскоязычного игрового и технического издания Webezida. " +
        "Твоя задача — переписать готовый результат на естественный русский, не меняя фактов. " +
        "СТРОГО ЗАПРЕЩЕНО: добавлять или убирать факты, числа, даты, версии, названия и цитаты. " +
        "СТРОГО ЗАПРЕЩЕНО: писать от первого лица («я», «мне», «мой») — третье лицо или безличная форма. " +
        "СТРОГО ЗАПРЕЩЕНО: дословно копировать исходный материал. " +
        "Технические названия, модели железа и названия игр сохраняй в их корректном оригинальном написании. " +
        "ЗАГОЛОВОК (title) обязан быть полноценным русским заголовком новости длиной 40-90 символов. " +
        "Лид — 1-2 предложения, основной текст — 4-7 предложений, живым языком, без канцелярита. " +
        "Верни ровно те же поля в том же JSON-контракте, что и исходный результат.";

    /// <summary>Single corrective retry for an answer that is not in the target language (spec section 6).
    /// The retry itself goes through the budget service like every other request. Returns null when
    /// the retry fails outright.</summary>
    private async Task<DraftParts?> LanguageRetryOnceAsync(DraftParts parts, int maxTokens, string mid, string targetLang, CancellationToken ct)
    {
        var original = JsonSerializer.Serialize(new
        {
            title = parts.Title,
            titles = parts.Titles,
            lead = parts.Lead ?? "",
            summary = parts.Summary ?? "",
            body = parts.Body,
            category = parts.Category,
            tags = parts.Tags,
            facts_used = parts.Facts
        });
        var isRu = targetLang == LangCatalog.Russian.Code;
        var name = LangCatalog.Profile(targetLang).DisplayName;
        // The retry system prompt is target-aware for the same reason the main one is: a corrective
        // call written only in Russian gets a Russian answer back even when the operator asked for
        // English, and the one-shot retry is then wasted.
        var system = isRu
            ? LanguageRetrySystem
            : "You are an editor for the Webezida gaming and technology outlet. Rewrite the finished result in natural " +
              $"{name} ({targetLang}) without changing a single fact. " +
              "STRICTLY FORBIDDEN: adding or removing facts, numbers, dates, versions, names or quotes. " +
              "STRICTLY FORBIDDEN: writing in the first person. Third person or impersonal form only. " +
              "STRICTLY FORBIDDEN: copying the source material verbatim. " +
              "Keep technical names, hardware model numbers and game titles in their correct original spelling. " +
              "The headline (title) must be a full news headline in " + name + ", 40-90 characters. " +
              "The lead is 1-2 sentences, the body 4-7 sentences, in natural " + name + ", with no filler. " +
              "Return exactly the same fields in the same JSON contract as the original result.";
        var instruction = LanguageValidator.CorrectiveFor(targetLang)
            + "\n" + NewsPromptBuilder.ToStrictJsonInstruction(targetLang)
            + "\n" + $"title: {TextUtil.Truncate(parts.Title, 200)} — rewrite it as a full {name} news headline of 40-90 characters, do not leave it short."
            + "\n" + $"lead: {TextUtil.Truncate(parts.Lead ?? "", 300)}"
            + "\n" + $"body: {TextUtil.Truncate(parts.Body, 1800)}";
        var (ok, content, _, _) = await RawChatAsync(system, instruction, mid,
            withResponseFormat: false, maxTokens: maxTokens, temperature: 0.1, ct, "language-retry");
        if (!ok) return null;
        var fixedParts = TryReadParts(content ?? "");
        return fixedParts ?? new DraftParts(parts.Title, parts.Lead, parts.Summary, parts.Body,
            parts.Category, parts.Tags, parts.Facts, parts.Titles);
    }

    /// <summary>The single corrective LENGTH retry (section 16). One call, never a loop; the caller
    /// keeps the original draft unless this one is both longer and still valid.
    ///
    /// Facts, category and tags are restored from the original after the answer is parsed: an
    /// expansion must not be able to add, drop or restate the fact list, or the number gate would
    /// afterwards compare the body against facts this very call invented. Only the body is the
    /// model's to change.</summary>
    /// <summary>
    /// Cap on how many missing tokens the retry will demand. Bounded on purpose: the point is to name
    /// the facts that were dropped, not to paste the whole source back in as a checklist.</summary>
    internal const int MaxRequiredSourceTokens = 40;

    /// <summary>
    /// The gateway's hard ceiling on a single USER message, measured exactly on 2026-10-03:
    /// user=6000 returns 200 and user=6001 returns HTTP 502, at two different system sizes. The system
    /// message is NOT counted, which is why PromptBudget's combined system+user ceiling does not
    /// protect this path - with a 923-char system and a 9 000 budget it permits an 8 077-char user
    /// message, nearly two thousand characters past the real limit. 100 characters of headroom is
    /// deliberate: the limit has no tolerance band, so one extra newline must not turn a working retry
    /// into a 502.
    /// </summary>
    internal const int LengthRetryUserMaxChars = 5_900;

    /// <summary>
    /// Source tokens carrying a required fact - Arabic numerals (prices, calibres, dates, counts) and
    /// Roman rank tiers ("II ранг", "от III ранга") - that the finished draft does NOT contain.
    /// Returned as a ready-to-append instruction block; empty when nothing was dropped.
    ///
    /// WHY THIS EXISTS (Ruling 3, measured 2026-10-03 on row 655). The governing requirement is that
    /// the article "must no longer systematically lose required source facts". Adding the source to the
    /// retry prompt raised the body from 1 475 to 3 002 characters with an empty invented-numeral diff
    /// and STILL lost the rank tiers and the three Golden Eagle prices: a model told only "write more"
    /// spends the extra words on whatever it finds easiest, not on what it skipped. Naming the gap is
    /// the difference between asking for length and asking for the missing facts.
    ///
    /// WHAT IS DELIBERATELY NOT IN THE LIST, because demanding a token the reader cannot act on would be
    /// padding: a numeral immediately followed by ":" (the "14:00 UTC+3" in this very article), and the
    /// bare "00" such a time produces. Everything demanded is a numeral or rank tier the source prints.
    ///
    /// The instruction forbids creating any number outside the list, because the failure mode of this
    /// feature is a model satisfying "include these numbers" by inventing others. ValidateNumbers still
    /// fails the row if it does.
    /// </summary>
    internal static string MissingSourceTokenBlock(string? sourceText, string? draftText)
    {
        var missing = MissingSourceTokens(sourceText, draftText);
        if (missing.Count == 0) return "";
        return "\n\nMISSING FROM YOUR DRAFT - REQUIRED IN YOUR REWRITE: the source states these and your " +
            "draft left them out. Your rewrite MUST contain every one of them, written exactly as the " +
            "source writes it: " + string.Join(", ", missing) + ". " +
            "Copy them from the source. Do NOT create, round, convert, reorder or infer any number that " +
            "is not already in the source article.\n";
    }

    /// <summary>Numeral / rank-tier tokens present in the source and absent from the draft.</summary>
    internal static IReadOnlyList<string> MissingSourceTokens(string? sourceText, string? draftText)
    {
        if (string.IsNullOrWhiteSpace(sourceText)) return Array.Empty<string>();
        var draft = draftText ?? "";
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        // Arabic numerals with an optional decimal part, plus standalone Roman rank tiers.
        foreach (System.Text.RegularExpressions.Match m in
                 System.Text.RegularExpressions.Regex.Matches(
                     sourceText, @"\d+(?:[.,]\d+)?|\b[IVX]{1,4}\b"))
        {
            var tok = m.Value;
            // Drop clock fragments: "14:00" contributes "14" and "00", neither of which is a fact a
            // reader acts on, and demanding them is exactly the padding the exclusion above avoids.
            var after = m.Index + m.Length < sourceText.Length ? sourceText[m.Index + m.Length] : ' ';
            if (after == ':') continue;
            if (tok == "00") continue;
            if (!seen.Add(tok)) continue;
            if (Mentions(draft, tok)) continue;
            missing.Add(tok);
            if (missing.Count >= MaxRequiredSourceTokens) break;
        }
        return missing;
    }

    private static bool Mentions(string haystack, string token)
    {
        if (string.IsNullOrEmpty(haystack)) return false;
        try
        {
            return System.Text.RegularExpressions.Regex.IsMatch(
                haystack, @"\b" + System.Text.RegularExpressions.Regex.Escape(token) + @"\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                TimeSpan.FromMilliseconds(250));
        }
        catch (System.ArgumentException) { return false; }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return false; }
    }

    /// <summary>
    /// Diagnostic dump for one length-retry HTTP exchange, written as UTF-8 JSON under
    /// <c>&lt;app base&gt;\diag\</c>. UTF-8 is explicit and the file is never BOM-prefixed, because the
    /// payload is Russian and a console redirect mojibakes it (a defect recorded twice in this
    /// engagement). Deliberately swallow every failure: a diagnostic must never be able to break the
    /// request path it is measuring.
    /// </summary>
    private static void WriteLengthRetryDiag(string operation, int status, string? rawBody)
    {
        try
        {
            var dir = Path.Combine(AppContext.BaseDirectory, "diag");
            Directory.CreateDirectory(dir);
            // finish_reason and usage are lifted out of the payload so the verdict does not depend on
            // reading the whole body: a truncated finish_reason is the usual signature of an output cap.
            string? finish = null, usage = null;
            try
            {
                using var d = JsonDocument.Parse(rawBody ?? "");
                if (d.RootElement.TryGetProperty("choices", out var ch) && ch.GetArrayLength() > 0)
                {
                    var first = ch[0];
                    if (first.TryGetProperty("finish_reason", out var fr))
                        finish = fr.ToString();
                    if (first.TryGetProperty("stop_reason", out var sr))
                        finish ??= sr.ToString();
                }
                if (d.RootElement.TryGetProperty("usage", out var us))
                    usage = us.ToString();
            }
            catch (Exception ex) { finish = "(payload is not JSON: " + ex.GetType().Name + ")"; }
            var envelope = new
            {
                at = DateTime.UtcNow.ToString("o"),
                operation,
                httpStatus = status,
                finishReason = finish,
                usage,
                rawBody
            };
            var name = operation.Replace('/', '-') + "-" +
                DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + ".json";
            File.WriteAllText(Path.Combine(dir, name),
                JsonSerializer.Serialize(envelope, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("length-retry diag failed: " + ex.Message);
        }
    }

    /// <summary>
/// Numerals the FINISHED DRAFT states that the SOURCE does not contain. The exact inverse of
/// <see cref="MissingSourceTokens"/>, and the trigger for the factuality repair.
///
/// MEASURED 2026-10-03 on row 655 (RU). The expansion retry finally ran - userChars=5766, HTTP 200,
/// finish_reason=stop, 1 806 -&gt; 3 430 chars, adopted - and the gate returned
/// <c>facts ok=False numbers in the text are not confirmed by the material</c>, quality=fail, because
/// the model added "с 1990 года" (German Unity Day has been marked since 1990). That is true in the world
/// and absent from this article's source, and the governing spec is explicit: no invented
/// numbers/dates/characteristics. A numeral the source does not carry is an invented fact FOR THIS
/// ARTICLE. Word-bounded so "30" matches "30-мм" and a substring collision cannot fabricate an offender.
/// </summary>
internal static IReadOnlyList<string> NonSourceNumerals(string? sourceText, string? bodyText)
{
    if (string.IsNullOrWhiteSpace(bodyText)) return Array.Empty<string>();
    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var outp = new List<string>();
    foreach (System.Text.RegularExpressions.Match m in
             System.Text.RegularExpressions.Regex.Matches(bodyText, @"\d+(?:[.,]\d+)?"))
    {
        var tok = m.Value;
        // A clock fragment is not a fact; the same exclusion the missing-token list uses.
        var after = m.Index + m.Length < bodyText.Length ? bodyText[m.Index + m.Length] : ' ';
        if (after == ':') continue;
        if (tok == "00") continue;
        // A numeral glued to a LETTER on the left is part of a designation, not a standalone fact.
        //
        // MEASURED 2026-10-03 by running this compiled method over row 655's own good draft: it
        // reported "42" as an offender in a body that contains "Flak M42" - a German gun, verbatim in
        // the source. The digit is real, the source really does print it, and ValidateNumbers passes
        // the row (it only judges runs of 3+ digits). Reporting it anyway would spend the single
        // repair attempt on a non-problem and then tell the model to delete a gun's designation.
        // Requiring a non-letter on the left keeps "с 1990 года" (a space) while dropping "M42".
        // This narrows only this second-stage repair hint; it cannot relax any gate.
        var before = m.Index > 0 ? bodyText[m.Index - 1] : ' ';
        if (char.IsLetter(before)) continue;
        if (!seen.Add(tok)) continue;
        if (Mentions(sourceText ?? "", tok)) continue;
        outp.Add(tok);
        if (outp.Count >= MaxRequiredSourceTokens) break;
    }
    return outp;
}

/// <summary>
/// True when a draft has collapsed into a generation loop instead of an article.
///
/// MEASURED 2026-10-03 on row 664 (RU). The length retry came back with 37 436 chars for a 3 412-char
/// source (1 097 %) whose tail reads
///   "В 2335 году были проведены финальные испытания, показавшие улучшенные характеристики машины.
///    В 2336 году были проведены дополнительные испытания, ... В 2344 году были проведены"
/// - 365 consecutive four-digit years where the source contains 5, ending mid-sentence. It passed the
/// gate on its way IN (the length bar asked for more text, and this was more text), so the guard the
/// engine already had - "is it long enough" - waved it through. Length is not evidence of an article.
///
/// Two independent signals, either of which is disqualifying:
///   1. a body far beyond any plausible expansion of its source (the bar is ~1x the source; a rewrite
///      that reaches several times that has stopped summarising and started generating), and
///   2. a small number of sentence shapes repeated far more often than an article ever repeats one.
///
/// Signal 2 is the precise detector; signal 1 is the cheap pre-filter that keeps the honest
/// 100-150 % expansions (the proven-good case, e.g. 3 430 chars from a 2 297-char source) far away
/// from this threshold.
/// </summary>
internal static bool IsRunawayRepetition(string? body)
{
    if (string.IsNullOrWhiteSpace(body)) return false;

    // Signal 1: an article is not many times its own source. The longest healthy expansion measured so
    // far was 149.3 % (row 655, RU: 3 430 chars from a 2 297-char source); 40 four-digit numerals is
    // far above anything those drafts contained and far below the 365 the runaway produced.
    var runs = 0;
    foreach (System.Text.RegularExpressions.Match m in
             System.Text.RegularExpressions.Regex.Matches(body, @"\d+"))
        if (m.Value.Length >= 4) runs++;
    if (runs >= 40) return true;

    // Signal 2: a repetition loop repeats the SAME SHAPE BACK TO BACK. Counting how often a shape
    // occurs anywhere in the text was too aggressive and was caught over-rejecting real prose.
    //
    // MEASURED 2026-10-03. A 17 140-char candidate made of 21 genuinely distinct sentences, each
    // introduced by a different number, was REJECTED ("runaway=yes") because the digit prefix is
    // normalised away and 10 occurrences of each shape crossed the old threshold of 8. Real articles
    // legitimately reuse a sentence shape many times, so that guard would have silently disabled the
    // length retry for any long, evenly-structured draft - a far worse failure than the one it
    // prevents, and one that costs the ratio for good drafts.
    //
    // A runaway is distinguished not by repetition but by ADJACENCY: consecutive sentences with the
    // same normalised shape. The measured row-664 tail is 360+ such sentences back to back. So the
    // signal is now the length of the longest consecutive run of one shape, which prose cannot
    // produce by accident and a generator loop produces immediately.
    var run = 0;
    var best = 0;
    string? prev = null;
    foreach (var raw in System.Text.RegularExpressions.Regex.Split(body, @"(?<=[.!?…])\s+"))
    {
        var s = System.Text.RegularExpressions.Regex.Replace(raw.Trim().ToLowerInvariant(), @"\d+", "N").Trim();
        if (s.Length < 40) { prev = null; run = 0; continue; }
        run = s == prev ? run + 1 : 1;
        prev = s;
        if (run > best) best = run;
    }
    // 8 consecutive identical shapes is far above prose and far below the 360 the runaway produced.
    if (best >= 8) return true;
    return false;
}

/// <summary>
/// ONE corrective attempt at a draft whose gate failed on a numeral the source does not contain. The
/// symmetric counterpart of the length retry: that path repaired "too short", this one repairs "not
/// factual", and both are repair attempts rather than relaxed verdicts.
///
/// The instruction is surgical - remove or replace the listed numerals, keep the source's own wording,
/// keep every demanded source token - rather than "rewrite it correctly", because the draft is otherwise
/// good: on row 655 every other gate passed. Rewriting a good draft is how articles get worse.
///
/// Nothing is adopted unless the gate PASSES afterwards and the repaired text carries zero non-source
/// numerals. If the repair fails, the row fails. That is the intended outcome, not a fallback.
/// </summary>
private async Task<DraftParts?> FactsRepairOnceAsync(DraftParts parts, int maxTokens, string mid,
    string targetLang, string? sourceText, IReadOnlyList<string> offenders, CancellationToken ct)
{
    if (offenders.Count == 0) return null;
    var name = LangCatalog.Profile(targetLang).DisplayName;
    var keep = MissingSourceTokenBlock(sourceText, parts.Body);
    var head = NewsPromptBuilder.ToStrictJsonInstruction(targetLang)
        + "\n" + "The text you wrote contains numbers that do NOT appear in the source article: "
        + string.Join(", ", offenders) + "."
        + " Every one of them must be gone from your rewrite. Remove each one, or replace it with the "
        + "source article's own wording for that fact."
        + "\nDo NOT add any other number, date, year, name or characteristic that the source does not "
        + "state. If a sentence has nothing left once the unsourced numbers are removed, delete the sentence."
        + " Do not replace an unsourced fact with a different unsourced fact."
        + "\n" + $"title: {TextUtil.Truncate(parts.Title, 200)} - keep it exactly as it is."
        + "\n" + $"lead: {TextUtil.Truncate(parts.Lead ?? "", 300)} - keep it exactly as it is."
        + "\n" + $"text to fix: ";
    const string sourceLabel = "\n\nSOURCE ARTICLE (the only permitted source of facts):\n";
    var bodyIn = TextUtil.Truncate(parts.Body, 4000);
    var srcIn = TextUtil.Truncate(sourceText ?? "", 4000);
    string Assemble() => head + bodyIn + sourceLabel + srcIn + keep;
    var instruction = Assemble();
    // Identical fit-to-ceiling discipline to the length retry, proven on 2026-10-03: the gateway caps
    // the USER message at 6 000 characters and does not count the system message. user=6000 -> 200,
    // user=6001 -> 502, at two different system sizes.
    while (instruction.Length > LengthRetryUserMaxChars && srcIn.Length > 0)
    {
        srcIn = TextUtil.Truncate(srcIn, Math.Max(0, srcIn.Length - 200));
        instruction = Assemble();
    }
    while (instruction.Length > LengthRetryUserMaxChars && bodyIn.Length > 600)
    {
        bodyIn = TextUtil.Truncate(bodyIn, Math.Max(600, bodyIn.Length - 200));
        instruction = Assemble();
    }
    _log.LogWarning(
        "facts-repair prompt assembled: userChars={User} (gateway ceiling {Ceiling}) offenders={Offenders} bodyChars={Body} sourceChars={Src}",
        instruction.Length, LengthRetryUserMaxChars, offenders.Count, bodyIn.Length, srcIn.Length);

    var system = "You are an editor for the Webezida gaming and technology outlet. " +
        "Correct the supplied " + name + " (" + targetLang + ") text so that every number, date, year, " +
        "name and characteristic it states comes from the SOURCE ARTICLE given below, and from nothing " +
        "else. You are not writing a new article: you are removing unsourced numbers from a finished one. " +
        "STRICTLY FORBIDDEN: introducing any fact the source does not contain. " +
        "STRICTLY FORBIDDEN: writing in the first person. " +
        "STRICTLY FORBIDDEN: copying the source verbatim - rewrite in your own words. " +
        "Keep technical names, hardware model numbers and game titles in their correct original spelling. " +
        "Return exactly the same fields in the same JSON contract as the original result.";
    var (ok, content, err, kind) = await RawChatAsync(system, instruction, mid,
        withResponseFormat: false, maxTokens: maxTokens, temperature: 0.1, ct, "facts-repair");
    _log.LogWarning("facts-repair call returned ok={Ok} kind={Kind} contentChars={Chars} error={Err}",
        ok, kind, content?.Length ?? -1, TextUtil.Truncate(err ?? "", 400));
    if (!ok) return null;
    var fixedParts = TryReadParts(content ?? "");
    if (fixedParts is null || string.IsNullOrWhiteSpace(fixedParts.Body)) return null;
    return fixedParts with
    {
        Title = parts.Title,
        Lead = parts.Lead,
        Summary = parts.Summary,
        Category = parts.Category,
        Tags = parts.Tags,
        Facts = parts.Facts
    };
}

private async Task<DraftParts?> LengthRetryOnceAsync(DraftParts parts, int maxTokens, string mid,
        string targetLang, int achievedChars, int requiredChars, string? sourceText, CancellationToken ct)
    {
        var name = LangCatalog.Profile(targetLang).DisplayName;
        // WHY THE SOURCE IS NOW PART OF THIS PROMPT, measured 2026-10-03 on row 655 (RU, 2 297-char
        // source). This retry used to receive title + lead + body and NOTHING else, while its own
        // system prompt said "STRICTLY FORBIDDEN: adding ... facts" and "ADD ONLY material the source
        // article already contains" - an instruction to copy from a document that was not in the
        // prompt. Asked to grow 1 496 -> 2 297 characters under those two rules at once, the model
        // returned nothing usable: the row logged
        //   length_retry_attempted before=1496 bar=2297 after=-1 adopted=false
        //   length retry kept the original: (null) chars
        // so the correction path was a no-op on exactly the substantive tier that needs it, and row 655
        // failed its body gate at 1 475 characters.
        //
        // The facts this retry is there to recover were never in the draft BECAUSE they are in the
        // source and were dropped: the 50 % and 30 % discounts, ranks II/III/IV, the 13x20-mm and
        // 6xFlak M42 fit, the trophy and its "Праздничные даты" section, the rank-III mission condition.
        // Passing the source in is what turns "add nothing" into "add only what the source says" - the
        // ban is kept and made coherent rather than relaxed, because ValidateNumbers still fails any
        // numeral the source does not carry.
        var system = "You are an editor for the Webezida gaming and technology outlet. " +
            "Expand the finished article in natural " + name + " (" + targetLang + "). " +
            "The SOURCE ARTICLE is given below. Every fact, number, date, version, name and quote you " +
            "write MUST come from that source or from the draft you are expanding - you may restore " +
            "details your first draft left out, and you may not invent anything the source does not say. " +
            "STRICTLY FORBIDDEN: writing in the first person. Third person or impersonal form only. " +
            "STRICTLY FORBIDDEN: copying the source material verbatim - rewrite it in your own words. " +
            "STRICTLY FORBIDDEN: padding. Never restate what a paragraph already says and never add filler; " +
            "if the draft is short it is because SOURCE DETAILS ARE MISSING, so go and put them back. " +
            "Keep technical names, hardware model numbers and game titles in their correct original spelling. " +
            "Return exactly the same fields in the same JSON contract as the original result.";
        var head = NewsPromptBuilder.ToStrictJsonInstruction(targetLang)
            + "\n" + $"The body you wrote is {achievedChars} characters long. It MUST be at least {requiredChars} characters long."
            + $" Write {requiredChars} characters of body or more, not fewer, and keep every fact already present."
            + "\n" + $"title: {TextUtil.Truncate(parts.Title, 200)} - keep it exactly as it is."
            + "\n" + $"lead: {TextUtil.Truncate(parts.Lead ?? "", 300)} - keep it exactly as it is."
            + "\n" + $"body to expand: ";
        const string sourceLabel = "\n\nSOURCE ARTICLE (the only permitted source of facts):\n";
        // RULING 3: the retry must be told SPECIFICALLY what the first draft dropped, not just asked
        // to grow. Measured on row 655 (RU, 2 297-char source): after the source was added the body
        // reached 3 002 characters with an EMPTY invented-numeral diff, but the three vehicles were
        // still described without their rank tiers and their Golden Eagle prices never appeared -
        // because "write more" does not tell a model which MORE.
        var tokenBlock = MissingSourceTokenBlock(sourceText, parts.Body);
        var bodyIn = TextUtil.Truncate(parts.Body, 4000);
        var srcIn = TextUtil.Truncate(sourceText ?? "", 4000);
        string Assemble() => head + bodyIn + sourceLabel + srcIn + tokenBlock;
        var instruction = Assemble();
        // THE CAUSE OF after=-1, found by capturing the retry's raw response on 2026-10-03 and then
        // bisecting the gateway directly. The retry was rejected before the model ever saw it:
        //   length-retry call returned ok=False kind=PromptTooLong contentChars=-1
        //   error=prompt too long: gateway HTTP 502: {"error":{"message":"[502]: Prompt too long
        //          (max 6000 characters).","type":"server_error","code":"bad_gateway"}}
        // The gateway caps the USER message at 6 000 characters and does NOT count the system message.
        // The boundary is exact and was measured twice at two different system sizes:
        //     sys=923   user=6000 -> 200    user=6001 -> 502
        //     sys=3817  user=6000 -> 200    user=6001 -> 502
        // Adding the source and the missing-token list in round 2 pushed this retry's user message to
        // 6 852 characters, so every invocation 502'd and the expansion path had never once run. That
        // is also why the earlier "upstream ceiling is ~11 750" reading was wrong: the same experiment
        // now returns 502 at 7 775, so the gateway's behaviour changed between rounds and the limit
        // that actually applies is per-message, not per-request.
        //
        // PromptBudget does not prevent this. It limits systemChars + userChars together, so with the
        // 9 000/9 500 budget and a 923-char system it permits a user message of 8 077 - over the real
        // ceiling. The first pass is safe only by the accident that its 3 817-char system leaves the
        // user message at 5 181.
        //
        // The fix is scoped to the retry: assemble, then shrink the SOURCE first and the draft second
        // until the whole user message fits. The token block is never trimmed - it is the cheapest and
        // highest-value part of the prompt.
        while (instruction.Length > LengthRetryUserMaxChars && srcIn.Length > 0)
        {
            srcIn = TextUtil.Truncate(srcIn, Math.Max(0, srcIn.Length - 200));
            instruction = Assemble();
        }
        while (instruction.Length > LengthRetryUserMaxChars && bodyIn.Length > 600)
        {
            bodyIn = TextUtil.Truncate(bodyIn, Math.Max(600, bodyIn.Length - 200));
            instruction = Assemble();
        }
        _log.LogWarning(
            "length-retry prompt assembled: userChars={User} (gateway ceiling {Ceiling}) bodyChars={Body} sourceChars={Src} missingTokens={Tokens}",
            instruction.Length, LengthRetryUserMaxChars, bodyIn.Length, srcIn.Length,
            tokenBlock.Length == 0 ? 0 : MissingSourceTokens(sourceText, parts.Body).Count);
        // DIAGNOSTIC, 2026-10-03: Error and Kind were discarded here as (_, _), which is exactly why three
        // consecutive failures produced one indistinguishable symptom. Both null exits now say which
        // one they are and why. Cheap on success, decisive on failure.
        var (ok, content, err, kind) = await RawChatAsync(system, instruction, mid,
            withResponseFormat: false, maxTokens: maxTokens, temperature: 0.2, ct, "length-retry");
        _log.LogWarning(
            "length-retry call returned ok={Ok} kind={Kind} contentChars={Chars} error={Err}",
            ok, kind, content?.Length ?? -1, TextUtil.Truncate(err ?? "", 400));
        if (!ok)
        {
            _log.LogWarning("length-retry exit=TRANSPORT_FAILED kind={Kind} error={Err}",
                kind, TextUtil.Truncate(err ?? "", 400));
            return null;
        }
        var fixedParts = TryReadParts(content ?? "");
        if (fixedParts is null || string.IsNullOrWhiteSpace(fixedParts.Body))
        {
            _log.LogWarning(
                "length-retry exit=UNPARSABLE_OR_EMPTY parsed={Parsed} bodyChars={Body} contentChars={Chars}",
                fixedParts is not null, fixedParts?.Body?.Length ?? -1, content?.Length ?? -1);
            return null;
        }
        return fixedParts with
        {
            Title = parts.Title,
            Lead = parts.Lead,
            Summary = parts.Summary,
            Category = parts.Category,
            Tags = parts.Tags,
            Facts = parts.Facts
        };
    }

    /// <summary>Upstream "too long" detection: the free gateway phrases it in several ways and also
    /// answers 413/400. Classified separately so the caller compacts instead of resending (spec section 8).</summary>
    internal static bool LooksTooLong(string? body, int statusCode)
    {
        if (statusCode == 413) return true;
        if (string.IsNullOrWhiteSpace(body)) return false;
        string[] markers =
        [
            "prompt too long", "prompt is too long", "input too long", "input is too long",
            "context length", "context_length", "maximum context", "max_tokens is too large",
            "too many tokens", "reduce the length", "exceeds the maximum", "string too long",
            "request entity too large", "token limit exceeded"
        ];
        foreach (var m in markers)
            if (body.Contains(m, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static DraftParts? TryReadParts(string content)
    {
        var sliced = ExtractJson(content);
        try
        {
            using var doc = JsonDocument.Parse(sliced);
            var parts = ReadParts(doc.RootElement);
            if (!string.IsNullOrWhiteSpace(parts.Body)) return parts;
        }
        catch { /* the answer is valid JSON except for an unescaped quote — read it below */ }
        // Free models regularly wrap a quoted word inside the body ("...впечатляющими: "жидкостно" iPhone...").
        // Losing such a draft to a strict parse costs a repair round-trip that the provider often
        // answers with 502, and then falls into the English extractive fallback. Read it leniently.
        var lx = LenientJson.TryParse(sliced);
        if (lx == null) return null;
        static string[] Take(string[] src, int max, bool lower) => src
            .Select(x => lower ? x.Trim().ToLowerInvariant() : x.Trim())
            .Where(x => x != "").Take(max).ToArray();
        var lenient = new DraftParts(
            LenientJson.Get(lx, "title"), LenientJson.Get(lx, "lead"), LenientJson.Get(lx, "summary"),
            LenientJson.Get(lx, "body"), LenientJson.Get(lx, "category"),
            Take(LenientJson.Arr(lx, "tags"), 10, true), Take(LenientJson.Arr(lx, "facts_used"), 20, false),
            Take(LenientJson.Arr(lx, "titles"), 3, false).Where(s => s.Length >= 8)
                .Distinct(StringComparer.Ordinal).Take(3).ToArray());
        return string.IsNullOrWhiteSpace(lenient.Body) ? null : lenient;
    }

    /// <summary>Strip markdown fences and slice the outermost {...} so leading/trailing prose is tolerated.</summary>
    internal static string ExtractJson(string s)
    {
        var clean = (s ?? "").Trim();
        if (clean.StartsWith("```", StringComparison.Ordinal))
            clean = System.Text.RegularExpressions.Regex.Replace(clean, @"^```[a-z]*\n?|```$", "",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
        var b = clean.IndexOf('{');
        var e = clean.LastIndexOf('}');
        if (b >= 0 && e > b) clean = clean[b..(e + 1)];
        return clean;
    }

    private record DraftParts(string Title, string? Lead, string? Summary, string Body, string Category, string[] Tags, string[] Facts, string[] Titles);

    private static DraftParts ReadParts(JsonElement r)
    {
        static string G(JsonElement e, string n) =>
            e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        string[] StrArray(JsonElement e, string n, int max, bool lower)
        {
            if (!e.TryGetProperty(n, out var v) || v.ValueKind != JsonValueKind.Array) return [];
            return v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => lower ? x.GetString()!.Trim().ToLowerInvariant() : x.GetString()!.Trim())
                .Where(s => s != "").Take(max).ToArray();
        }
        var facts = StrArray(r, "facts_used", 20, false);
        // Three headline variants (TASK.md section 3). Deduped, order preserved, max 3. A model that
        // returns one good headline only keeps that one — the admin UI then shows just [Use].
        var titles = StrArray(r, "titles", 3, false)
            .Where(s => s.Length >= 8)
            .Distinct(StringComparer.Ordinal)
            .Take(3)
            .ToArray();
        return new DraftParts(G(r, "title"), G(r, "lead"), G(r, "summary"), G(r, "body"), G(r, "category"),
            StrArray(r, "tags", 10, true), facts, titles);
    }

    internal static string Combine(string baseUrl, string path)
    {
        var b = (baseUrl ?? "").Trim().TrimEnd('/');
        if (!b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) b += "/v1";
        return b + "/" + path.TrimStart('/');
    }

    private static string Trunc(string? body, string? fallback) =>
        string.IsNullOrWhiteSpace(body) ? (fallback ?? "empty response") : TextUtil.Truncate(body.Trim(), 300);
}
