namespace Webezida.Services;

public record TranslationResult(
    bool Ok,
    string Text,
    string Backend,
    string? Error,
    /// <summary>Language the text was actually produced in. Reported honestly: it is the resolved
    /// target, and the quality gate re-checks the text against it before anything is stored.</summary>
    string Language = LangCatalog.Default,
    /// <summary>Headline produced by the same call. The old contract returned only the body, so a
    /// translate left a Russian title above an English body — the exact mixed-language state the
    /// gate exists to prevent.</summary>
    string Title = "",
    string Lead = "",
    string Summary = "");

public class TranslationService
{
    private bool DeterministicOnly => NewsroomRuntime.DeterministicOnly(_cfg);
    private readonly LlmGatewayChain _chain;
    private readonly IConfiguration _cfg;
    private readonly TargetLanguageResolver _lang;
    private readonly ILogger<TranslationService> _log;

    public TranslationService(LlmGatewayChain chain, IConfiguration cfg,
        TargetLanguageResolver lang, ILogger<TranslationService> log)
    {
        _chain = chain; _cfg = cfg; _lang = lang; _log = log;
    }

    public string Backend => _cfg["Translation:Backend"] ?? "gateway";

    /// <summary>The configured default target language. <c>Translation:TargetLangDefault</c> is now
    /// honoured end to end: this is what a caller that does not name a language gets.</summary>
    public string DefaultTarget => _lang.Default;

    public async Task<TranslationResult> TranslateAsync(string text, string targetLang, NewsEditorInput? ctx, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) return new(false, "", Backend, "empty text", targetLang);
        var target = LangCatalog.Normalize(targetLang) is { Length: > 0 } t ? t : DefaultTarget;
        // Translation is an editorial AI operation. The scheduled News Engine is deterministic-only,
        // so reject this route explicitly instead of falling through to the gateway.
        if (DeterministicOnly)
            return new(false, text, "deterministic-only", "AI translation is disabled for the automatic news pipeline", target);
        var backend = Backend.ToLowerInvariant();
        if (backend is "libretranslate" or "argos" or "ltengine")
            return new(false, text, backend, $"backend '{backend}' not configured — add URL/key in config; source text returned unchanged", target);
        // opencode backend is retired: the gateway chain is the only LLM path (spec: OpenCode not mandatory)
        if (backend == "opencode")
            _log.LogInformation("Translation backend 'opencode' retired, using gateway chain");
        // primary: gateway chain — the same news prompt, strict JSON, facts from ctx
        if (ctx != null)
        {
            var facts = string.IsNullOrWhiteSpace(ctx.Tags)
                ? new List<string>()
                : ctx.Tags.Split(',').Select(t => t.Trim()).Where(t => t != "").ToList();
            var (ok, draft, log, _) = await _chain.GenerateNewsAsync(new GatewayRequest(
                ctx.ItemId, ctx.Title, ctx.SourceName, ctx.SourceUrl, ctx.PublishedAt,
                text, facts, ctx.Category, ctx.Tags, ctx.Language, ctx.ImageMeta, target), ct);
            if (ok && draft != null)
            {
                var names = AttributionSanitizer.NamesFor(ctx.SourceName, ctx.SourceUrl);
                // ALL THREE fields are returned, not just the body. The caller stores them together;
                // returning only the body is what left a stale title above a translated body.
                return new(true, AttributionSanitizer.Clean(draft.Body, names), "gateway", null, target,
                    AttributionSanitizer.Clean(draft.Title, names),
                    AttributionSanitizer.Clean(draft.Lead, names),
                    AttributionSanitizer.Clean(draft.Summary, names));
            }
            return new(false, text, "gateway", log, target);
        }
        return new(false, text, "gateway", "no context", target);
    }
}
