using System.Text.RegularExpressions;

namespace Webezida.Services;

/// <summary>
/// Groups the error strings stored on NewsItem by root cause so the admin can see
/// WHAT is failing instead of one flat "Failures: N" counter.
/// Purely diagnostic: it never mutates state and never changes pipeline behaviour.
/// Rule order matters — the first match wins (see RULES).
/// </summary>
public static class FailureClassifier
{
    public const string Provider = "provider";
    public const string Timeout = "timeout";
    public const string PromptTooLong = "promptTooLong";
    public const string Extraction = "extraction";
    public const string Validation = "validation";
    public const string Other = "other";

    public static readonly string[] All =
        { Provider, Timeout, PromptTooLong, Extraction, Validation, Other };

    public static readonly Dictionary<string, string> Labels = new()
    {
        [Provider] = "Провайдер / шлюз",
        [Timeout] = "Таймаут",
        [PromptTooLong] = "Слишком длинный промпт",
        [Extraction] = "Извлечение контента",
        [Validation] = "Валидация / факт-чек",
        [Other] = "Прочее",
    };

    private static readonly (string Group, Regex Pattern)[] RULES =
    {
        // 1) explicit context/prompt overflow — must win over the generic provider words
        //    (the gateway wraps it: "Server: gateway HTTP 502: … Prompt too long (max 6000 characters)")
        (PromptTooLong, My("prompt too long|context length|maximum context|too many tokens|reduce the length")),
        // 2) transport timeouts — chain errors also contain "gateway"/"unavailable", so check early
        (Timeout, My(@"\btimeout\b|timed out|timeout:|deadline exceeded")),
        // 3) validation of the produced draft
        (Validation, My(@"validat|fact ?check|hallucin|low_confidence|schema")),
        // 4) page/HTML extraction problems.
        //    ANCHORED (^): ArticleExtractor always produces these messages as the whole string
        //    ("HTTP 404", "content too short — …", "img: The SSL connection could not be established").
        //    Anchoring is required: an unanchored "http \d{3}" would also swallow LLM gateway
        //    answers like "Server: gateway HTTP 502 …" and report them as extraction failures,
        //    and a bare "403" would swallow a "HTTP 403" page that our own extractor rejected.
        (Extraction, My(@"^(http \d{3}|content too short|img:|page too large|unsupported content-type"
                      + @"|empty page|extract|ssrf|url blocked|no article body)")),
        // 5) the LLM provider / gateway itself: OpenCode process, OmniRoute, Cloudflare, 5xx, auth
        (Provider, My(@"opencode|omniroute|gateway|cloudflare|upstream|provider|"
                    + @"trying to start process|unavailable|refused|bad gateway|server error"
                    + @"|\bquota\b|auth:|unauthorized|rate limit|forbidden|http 5\d\d")),
    };

    private static Regex My(string pattern) =>
        new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>Classify one item. GenerationError is inspected first: an LLM failure
    /// outranks an image-download note that may sit in ExtractionError at the same time.</summary>
    public static string Group(string? generationError, string? extractionError)
    {
        var g = Classify(generationError);
        if (g != Other) return g;
        return Classify(extractionError);
    }

    private static string Classify(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return Other;
        var s = error.Trim();
        foreach (var (group, pattern) in RULES)
            if (pattern.IsMatch(s)) return group;
        return Other;
    }

    /// <summary>Aggregate over rows shaped like (generationError, extractionError).</summary>
    public static Dictionary<string, int> Aggregate(IEnumerable<(string? Gen, string? Ext)> rows)
    {
        var map = All.ToDictionary(g => g, _ => 0);
        foreach (var r in rows)
        {
            if (string.IsNullOrWhiteSpace(r.Gen) && string.IsNullOrWhiteSpace(r.Ext)) continue;
            map[Group(r.Gen, r.Ext)]++;
        }
        return map;
    }
}
