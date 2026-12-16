using Webezida.Models;

namespace Webezida.Services;

/// <summary>Classified gateway failure. Quota/RateLimit/Auth mean "do not save a fake draft";
/// Server/Empty/Malformed/Unavailable may fall back to the honest extractive draft.</summary>
public enum GatewayErrorKind
{
    None,
    Timeout,
    RateLimit,
    Quota,
    Auth,
    Server,
    Empty,
    Malformed,
    Unavailable,
    /// <summary>Upstream rejected the input as too long. Never resend the same prompt: compact, then retry once.</summary>
    PromptTooLong,
    /// <summary>Answer came back in the wrong language (not Russian). Never saved as a success.</summary>
    LanguageValidation
}

/// <summary>Provider-agnostic news input. Carries only news content + metadata (never secrets).</summary>
public record GatewayRequest(
    int ItemId,
    string Title,
    string SourceName,
    string SourceUrl,
    DateTime? PublishedAt,
    string ExtractedText,
    List<string> Facts,
    string Category,
    string Tags,
    string Language,
    string? ImageMeta,
    /// <summary>Language the draft must be WRITTEN in ("ru", "en", ...). Defaults to the source
    /// language of the old contract, so every existing caller keeps its previous behaviour until a
    /// resolver supplies the operator's configured target.</summary>
    string TargetLang = LangCatalog.Default,
    /// <summary>Selected domain profile (Track W1). Null for callers that have no configured domain,
    /// which is exactly the "no domain configured" case: the prompt then carries no domain
    /// vocabulary and no product-name examples.</summary>
    DomainProfile? Profile = null,
    /// <summary>Content axis. Orthogonal to <c>Category</c>: it changes which publishing form the
    /// draft is written as, not what it is about.</summary>
    NewsContentType ContentType = NewsContentType.News);

/// <summary>Provider-agnostic structured draft.</summary>
public record GatewayDraft(
    string Title,
    string Lead,
    string Summary,
    string Body,
    string Category,
    string[] Tags,
    string[] Facts,
    string Language,
    string Confidence,
    string ValidationStatus,
    string Model,
    string Provider,
    string? Error,
    GatewayErrorKind ErrorKind,
    string ImagePromptJson = "{}",
    // --- translation quality gate diagnostics (TASK.md sections 13/14) ---
    // Every field is a *separate* check; GateResult is "pass" only when all three passed.
    string GateResult = "",
    string GateReason = "",
    double TitleScore = 0,
    double LeadScore = 0,
    double BodyScore = 0,
    bool Mixed = false,
    // --- headline options (TASK.md section 3) ---
    // Up to three variants of the same headline (main / more engaging / strong hook). They arrive
    // in the SAME generation call, so picking one in the admin panel never costs another LLM call.
    // Title always mirrors TitleVariants[0] when that array is present.
    string[]? TitleVariants = null,
    // --- section 16 length-retry trace (ADDITIVE, JOB 0) ---
    // One line, non-empty only when the single expansion retry actually ran:
    //   "length_retry_attempted before=<n> bar=<n> after=<n> adopted=<true|false>"
    // Without it the retry was observable only through ILogger, which no redirected stdout captures,
    // so "did the expansion retry happen and did it help" had no database answer. Empty = not attempted.
    string LengthRetryTrace = "")
{
    /// <summary>Never-null view of the headline options (an older caller may leave them unset).</summary>
    public string[] TitleVariantList => TitleVariants ?? [];
}

/// <summary>LLM gateway abstraction. Implementations must not know concrete upstream providers.</summary>
public interface ILlmGateway
{
    string Name { get; }
    Task<(bool Ok, GatewayDraft? Draft, string? Error, GatewayErrorKind Kind)> GenerateAsync(
        GatewayRequest req, string model, CancellationToken ct);
}
