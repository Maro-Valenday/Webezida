using System.Text.Json;
using System.Text.RegularExpressions;
using Webezida.Models;

namespace Webezida.Services;

/// <summary>News gateway backed by the operator's explicitly enabled OpenAI-compatible local agent.</summary>
public sealed class LocalAgentGateway
{
    private readonly LocalAgentAdapter _adapter;
    private readonly IPromptBudgetService _budget;
    private readonly ITranslatedContentValidator _validator;
    private readonly IConfiguration _configuration;
    private readonly LocalInferenceScheduler _scheduler;
    private readonly ILogger<LocalAgentGateway> _log;

    public LocalAgentGateway(LocalAgentAdapter adapter, IPromptBudgetService budget,
        ITranslatedContentValidator validator, IConfiguration configuration, LocalInferenceScheduler scheduler, ILogger<LocalAgentGateway> log)
    {
        _adapter = adapter;
        _budget = budget;
        _validator = validator;
        _configuration = configuration;
        _scheduler = scheduler;
        _log = log;
    }

    public async Task<(bool Ok, GatewayDraft? Draft, string? Error, GatewayErrorKind Kind)> GenerateAsync(
        GatewayRequest request, CancellationToken ct)
    {
        var options = _adapter.Options;
        var (system, user, _) = NewsPromptBuilder.Build(request);
        var fitted = _budget.Fit(system, user, options.Model, operation: "local-agent-news",
            sourceChars: request.ExtractedText?.Length ?? 0, factsChars: SourceContextBuilder.FormatFacts(request.Facts).Length);
        if (!fitted.Report.Sent)
            return Failure("local-agent prompt exceeds configured budget", GatewayErrorKind.PromptTooLong, options.Model);

        var maxTokens = Math.Clamp(_configuration.GetValue("Newsroom:AgentMaxTokens",
            _configuration.GetValue("LlmGateway:MaxTokens", 900)), 32, 8192);
        var key = $"news:{request.ItemId}:editorial-v1";
        var completion = await _scheduler.ExecuteAsync(key, "editorial", request.ItemId,
            token => _adapter.CompleteAsync(fitted.System, fitted.User, maxTokens, token), ct);
        if (!completion.Ok)
            return Failure(completion.Error ?? "local-agent request failed", Classify(completion.Error), completion.Model);

        var document = TryParse(completion.Text);
        if (document is not null && string.IsNullOrWhiteSpace(String(document.RootElement, "body")))
        {
            document.Dispose();
            document = null;
        }
        if (document is null && _configuration.GetValue("Newsroom:AgentJsonRepairEnabled", true))
        {
            // Qwen/llama.cpp can occasionally spend a completion on editorial scratch prose even
            // with response_format=json_object. Give the same durable single-flight scheduler one
            // bounded repair task, so a malformed completion never silently becomes a publication.
            var sourceChars = request.ExtractedText?.Length ?? 0;
            var bodyFloor = ContentQualityGate.MinBodyCharsFor(sourceChars);
            var bodyTarget = Math.Max(bodyFloor + 200, (int)(bodyFloor * 1.25));
            var facts = TextUtil.Truncate(SourceContextBuilder.FormatFacts(request.Facts), 4000);
            var source = TextUtil.Truncate(request.ExtractedText ?? "", Math.Min(options.MaxInputChars, 8000));
            var repairSystem = "Output exactly one valid JSON object. No analysis, planning, prose, markdown or code fence. " +
                "Use only facts from the supplied material. Required keys: titles (3 strings), title, lead, summary, body, " +
                "category, tags (array), facts_used (array). Russian text for all editorial fields. " +
                $"Body must be at least {bodyFloor} characters (target {bodyTarget}+). Keep technical acronyms in Latin form: GPU, CPU, GB, TB.";
            var repairUser = "TITLE: " + request.Title + "\nCATEGORY: " + request.Category +
                "\nVERIFIED FACTS:\n" + facts + "\nSOURCE TEXT:\n" + source +
                "\nReturn only the JSON object now.";
            var repairMaxTokens = Math.Clamp(Math.Max(maxTokens, 3500), 32, 8192);
            var repair = await _scheduler.ExecuteAsync($"news:{request.ItemId}:editorial-json-repair-v2", "editorial-json-repair", request.ItemId,
                token => _adapter.CompleteAsync(repairSystem, repairUser, repairMaxTokens, token), ct);
            if (repair.Ok)
            {
                document = TryParse(repair.Text);
                completion = repair;
            }
        }
        if (document is null)
        {
            _log.LogWarning("Local agent returned malformed structured output");
            return Failure("local-agent malformed JSON", GatewayErrorKind.Malformed, completion.Model);
        }

        var parsedBody = String(document.RootElement, "body");
        if (NeedsQualityRepair(parsedBody, request.ExtractedText)
            && _configuration.GetValue("Newsroom:AgentJsonRepairEnabled", true))
        {
            document.Dispose();
            document = null;
            var sourceChars = request.ExtractedText?.Length ?? 0;
            var bodyFloor = ContentQualityGate.MinBodyCharsFor(sourceChars);
            var bodyTarget = Math.Max(bodyFloor + 300, (int)(bodyFloor * 1.25));
            var facts = TextUtil.Truncate(SourceContextBuilder.FormatFacts(request.Facts), 4000);
            var source = TextUtil.Truncate(request.ExtractedText ?? "", Math.Min(options.MaxInputChars, 8000));
            var repairSystem = "Output exactly one valid JSON object. No analysis, planning, prose, markdown or code fence. " +
                "Write a fresh Russian article using only supplied facts; do not copy or repair a previous draft. " +
                $"The body must be at least {bodyFloor} characters (target {bodyTarget}+), in 5-7 substantive paragraphs. " +
                "Use Latin technical forms GPU, CPU, GB, TB, SSD. Never use Cyrillic acronym forms ПК, ММО, ДЛС, ФПС, ГПУ, ЦПУ, ЮИ, АПИ, БПС, ТПС, СПС, ФПСИ, МП, МК, ССД, ОЗУ, ИМП, ТБ, ДСД, КП or ИГП. " +
                "Do not invent quotes, numbers, dates or claims. Required keys: titles, title, lead, summary, body, category, tags, facts_used.";
            var repairUser = "TITLE: " + request.Title + "\nCATEGORY: " + request.Category +
                "\nVERIFIED FACTS:\n" + facts + "\nSOURCE TEXT:\n" + source +
                "\nReturn only the fresh JSON object.";
            var repairMaxTokens = Math.Clamp(Math.Max(maxTokens, 3500), 32, 8192);
            var repair = await _scheduler.ExecuteAsync($"news:{request.ItemId}:editorial-json-repair-v5", "editorial-json-quality-repair", request.ItemId,
                token => _adapter.CompleteAsync(repairSystem, repairUser, repairMaxTokens, token), ct);
            if (repair.Ok)
            {
                document = TryParse(repair.Text);
                completion = repair;
                if (document is not null && string.IsNullOrWhiteSpace(String(document.RootElement, "body")))
                {
                    document.Dispose();
                    document = null;
                }
            }
        }

        var parsedDocument = document ?? throw new InvalidOperationException("local-agent JSON document missing");
        using (parsedDocument)
        {
            var root = parsedDocument.RootElement;
            var title = NormalizeEditorialText(String(root, "title"));
            var lead = NormalizeEditorialText(String(root, "lead"));
            var summary = NormalizeEditorialText(String(root, "summary"));
            var body = NormalizeEditorialBody(lead, String(root, "body"));
            if (string.IsNullOrWhiteSpace(body))
                return Failure("local-agent returned an empty body", GatewayErrorKind.Empty, completion.Model);

            var target = LangCatalog.Normalize(request.TargetLang);
            var gate = _validator.Validate(title, lead, body,
                new TranslationGateInput(request.Title, Uri.TryCreate(request.SourceUrl, UriKind.Absolute, out var u) ? u.Host : null), target);
            // Normalize every headline option before NewsPipeline stores/selects it. The pipeline
            // keeps the first variant as the canonical title and may fill missing options later;
            // leaving the model's raw variant here would reintroduce a Cyrillic acronym after the
            // main title passed the same bounded cleanup.
            var variants = Array(root, "titles", 3)
                .Select(NormalizeEditorialText)
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Distinct(StringComparer.Ordinal)
                .Take(3)
                .ToArray();
            if (variants.Length == 0 && !string.IsNullOrWhiteSpace(title)) variants = [title];
            var draft = new GatewayDraft(
                title, lead, summary, body,
                NewsCategories.Normalize(String(root, "category")),
                Array(root, "tags", 10), Array(root, "facts_used", 20),
                target, String(root, "confidence"), gate.Ok ? "pass" : "fail",
                "local-agent:" + completion.Model, "local-agent", gate.Ok ? null : gate.Reason,
                gate.Ok ? GatewayErrorKind.None : GatewayErrorKind.LanguageValidation,
                Raw(root, "imagePromptJson"), gate.Ok ? "pass" : "fail", gate.Reason,
                gate.Title.Score, gate.Lead.Score, gate.Body.Score, gate.Mixed,
                variants);
            if (!gate.Ok) return (false, draft, gate.Reason, GatewayErrorKind.LanguageValidation);
            return (true, draft, null, GatewayErrorKind.None);
        }
    }

    private static JsonDocument? TryParse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonDocument.Parse(LocalAgentAdapter.StripJson(text)); }
        catch (JsonException) { return null; }
    }

    private static bool NeedsQualityRepair(string body, string? source)
    {
        if (body.Length < ContentQualityGate.MinBodyCharsFor(source?.Length)) return true;
        foreach (var token in new[]
        {
            "ммо", "длс", "фпс", "гпу", "цпу", "юи", "апи", "бпс", "тпс", "спс",
            "халлоу", "геймдев", "фпси", "пк", "мп", "мк", "ссд", "озу", "имп",
            "тб", "дсд", "кп", "игп"
        })
        {
            if (Regex.IsMatch(body, $@"\b{Regex.Escape(token)}\b", RegexOptions.IgnoreCase)
                && !ContentQualityGate.SourceContainsToken(source, token)) return true;
        }
        return false;
    }

    /// <summary>
    /// Removes one exact lead copy at the start of a model body and converts the small,
    /// explicitly-known Cyrillic technical abbreviations that the post gate rejects. This is
    /// bounded editorial cleanup: it cannot invent prose, remove an arbitrary paragraph, or
    /// bypass the language and post quality gates that run on the returned draft.
    /// </summary>
    private static string NormalizeEditorialBody(string lead, string body)
    {
        var normalized = (body ?? "").Trim();
        var leadText = (lead ?? "").Trim();
        if (normalized.Length > 0 && leadText.Length > 0
            && normalized.StartsWith(leadText, StringComparison.OrdinalIgnoreCase)
            && (normalized.Length == leadText.Length || char.IsWhiteSpace(normalized[leadText.Length])))
        {
            normalized = normalized[leadText.Length..].TrimStart();
        }

        return NormalizeEditorialText(normalized);
    }

    private static string NormalizeEditorialText(string text)
    {
        var normalized = (text ?? "").Trim();
        foreach (var (cyrillic, latin) in CyrillicAcronymReplacements)
            normalized = Regex.Replace(normalized, $@"\b{Regex.Escape(cyrillic)}\b", latin,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return normalized;
    }

    private static readonly (string Cyrillic, string Latin)[] CyrillicAcronymReplacements =
    [
        ("ПК", "PC"), ("ММО", "MMO"), ("ДЛС", "DLC"), ("ФПС", "FPS"),
        ("ГПУ", "GPU"), ("ЦПУ", "CPU"), ("ЮИ", "UI"), ("АПИ", "API"),
        ("БПС", "BPS"), ("ТПС", "TPS"), ("СПС", "SPS"), ("ФПСИ", "FPSI"),
        ("МП", "MP"), ("МК", "MK"), ("ССД", "SSD"), ("ОЗУ", "RAM"),
        ("ИМП", "IMP"), ("ТБ", "TB"), ("ДСД", "DSD"), ("КП", "KP"), ("ИГП", "IGP")
    ];

    private static (bool, GatewayDraft?, string, GatewayErrorKind) Failure(string error, GatewayErrorKind kind, string model)
        => (false, null, TextUtil.Truncate(error, 500), kind);

    private static GatewayErrorKind Classify(string? error)
    {
        var e = error ?? "";
        if (e.Contains("timeout", StringComparison.OrdinalIgnoreCase) || e.Contains("timed out", StringComparison.OrdinalIgnoreCase)) return GatewayErrorKind.Timeout;
        if (e.Contains("401", StringComparison.OrdinalIgnoreCase) || e.Contains("403", StringComparison.OrdinalIgnoreCase)) return GatewayErrorKind.Auth;
        if (e.Contains("429", StringComparison.OrdinalIgnoreCase) || e.Contains("rate", StringComparison.OrdinalIgnoreCase)) return GatewayErrorKind.RateLimit;
        if (e.Contains("413", StringComparison.OrdinalIgnoreCase) || e.Contains("too long", StringComparison.OrdinalIgnoreCase)) return GatewayErrorKind.PromptTooLong;
        if (e.Contains("HTTP 5", StringComparison.OrdinalIgnoreCase)) return GatewayErrorKind.Server;
        return GatewayErrorKind.Unavailable;
    }

    private static string String(JsonElement root, string name)
        => root.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.String ? node.GetString()?.Trim() ?? "" : "";

    private static string[] Array(JsonElement root, string name, int max)
        => root.TryGetProperty(name, out var node) && node.ValueKind == JsonValueKind.Array
            ? node.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                .Select(x => x.GetString()?.Trim() ?? "").Where(x => x.Length > 0)
                .Distinct(StringComparer.Ordinal).Take(max).ToArray()
            : [];

    private static string Raw(JsonElement root, string name)
        => root.TryGetProperty(name, out var node)
            ? node.ValueKind == JsonValueKind.String ? node.GetString() ?? "{}" : node.GetRawText()
            : "{}";
}
