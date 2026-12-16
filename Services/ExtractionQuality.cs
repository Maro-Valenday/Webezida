using System.Text.RegularExpressions;

namespace Webezida.Services;

/// <summary>Extraction quality verdict. Anything but Success is retained as an incomplete,
/// non-publishable NewsItem and recorded in IngestAttempt for bounded retry.</summary>
public enum QualityResult
{
    Success,
    LowQuality,
    Blocked,
    Empty,
    TemporaryFailure
}

/// <summary>Validates extracted article text before it may become a NewsItem.
/// Pure static function: no shared state, no cache (spec section 8 — nothing to freeze/repeat).</summary>
public static class ExtractionQuality
{
    private static readonly string[] BlockMarkers =
    [
        "cookie", "captcha", "access denied", "403 forbidden", "404 not found",
        "cloudflare", "enable javascript", "confirm you are human",
        "subscribe to continue", "sign in to continue", "just a moment",
        "attention required", "are you a robot", "verify you are human"
    ];

    public static (QualityResult Result, string Reason) Assess(string title, string text, string url)
    {
        var t = (text ?? "").Trim();
        if (t.Length == 0) return (QualityResult.Empty, "empty text");
        if (t.Length < 300) return (QualityResult.LowQuality, $"too short ({t.Length} chars)");

        // network/HTTP level failures surfaced as text are temporary, not content verdicts
        if (t.StartsWith("HTTP ", StringComparison.OrdinalIgnoreCase) && t.Length < 120)
            return (QualityResult.TemporaryFailure, t);

        var paras = t.Split('\n').Select(p => p.Trim()).Where(p => p.Length >= 40).ToList();
        if (paras.Count < 2) return (QualityResult.LowQuality, "fewer than 2 paragraphs >=40 chars");

        var sentences = Regex.Split(t, @"(?<=[.!?…])\s+")
            .Select(s => s.Trim()).Where(s => s.Length >= 30).ToList();
        if (sentences.Distinct(StringComparer.OrdinalIgnoreCase).Count() < 3)
            return (QualityResult.LowQuality, "fewer than 3 unique sentences");

        // same sentence pasted over and over (template/boilerplate pages)
        if (sentences.Count >= 6)
        {
            var top = sentences.GroupBy(s => s, StringComparer.OrdinalIgnoreCase)
                .Max(g => (double)g.Count() / sentences.Count);
            if (top > 0.5) return (QualityResult.LowQuality, "repeated boilerplate sentences");
        }

        var lower = t.ToLowerInvariant();
        if (BlockMarkers.Any(m => lower.Contains(m)) && t.Length < 1500)
            return (QualityResult.Blocked, "block/consent/captcha page markers");

        // meaningful content mentions the story: at least 2 title words (>=4 chars) appear in text
        var titleWords = Regex.Split((title ?? "").ToLowerInvariant(), @"[^a-zа-я0-9]+")
            .Where(w => w.Length >= 4).Distinct().ToList();
        if (titleWords.Count >= 3 && titleWords.Count(w => lower.Contains(w)) < 2)
            return (QualityResult.LowQuality, "title/content mismatch (boilerplate suspected)");

        return (QualityResult.Success, "ok");
    }

    /// <summary>Backoff for temporary/deferred retries: 5 min, 30 min, then 2 h. Attempt &gt;3 → failed.</summary>
    public static TimeSpan? BackoffFor(int attemptCount) => attemptCount switch
    {
        1 => TimeSpan.FromMinutes(5),
        2 => TimeSpan.FromMinutes(30),
        3 => TimeSpan.FromHours(2),
        _ => null
    };
}
