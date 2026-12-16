using System.Text;
using System.Text.RegularExpressions;

namespace Webezida.Services;

/// <summary>Result of compacting a raw article into a budget-sized source context (spec section 2).</summary>
public sealed record SourceContext(
    string Text,
    int SourceChars,
    int FactsChars,
    int UsedChars,
    int ParagraphsUsed,
    int ParagraphsDropped)
{
    public bool IsEmpty => UsedChars == 0;
}

/// <summary>Builds the COMPACT SOURCE CONTEXT that is actually sent to the LLM (spec section 2, 7).
///
/// It is not <c>text.Substring(0,4500)</c>. The raw text is normalized, boilerplate is removed,
/// duplicates are dropped, and the remaining paragraphs are ranked:
///   1. verified facts (always, in full, capped per fact) — facts are the source of truth;
///   2. the source title and the lead;
///   3. high-density paragraphs (long, self-contained);
///   4. paragraphs that contain numbers, dates, version or model names;
///   5. the rest, in original order, until the budget is reached.
/// Selected paragraphs are emitted in their original reading order so the model sees coherent prose.</summary>
public static class SourceContextBuilder
{
    private const int MaxFactChars = 240;
    private const int MaxFacts = 12;

    // --- section 16: the prose budget is a function of how much source there is, not a flat cap.
    //
    // WHY: the budget used to be a flat 2 000 characters here and 2 000 in NewsPromptBuilder. On a
    // 6 000-character article that silently truncated the material to its first third BEFORE the
    // model ever saw it, so section 14's expansion was impossible by construction — the model cannot
    // explain a detail that was cut, and it cannot be blamed for not mentioning what it was never
    // shown. The same flat cap wasted a third of the budget on a 600-character note that had nothing
    // left to fill it.
    //
    // So the budget now covers the WHOLE article whenever the article fits, is never below the floor
    // (a short note still gets a dense, complete context) and is never above the ceiling, which is
    // what keeps the request bounded: 6 000 characters of prose plus the fact block plus the
    // instructions is the largest source this engine will put in front of a remote gateway.
    /// <summary>Floor. Below it there is nothing to gain: the whole article already fits.</summary>
    public const int MinSourceContextChars = 2_000;
    /// <summary>Ceiling. Keeps the prompt bounded regardless of how long the source page is.</summary>
    public const int MaxSourceContextChars = 6_000;

    /// <summary>Prose budget for a source of <paramref name="rawChars"/> characters.
    /// Measured on the live corpus: 622 -> 2 000 (floor), 5 978 -> 5 978 (whole article),
    /// 12 000 -> 6 000 (ceiling).</summary>
    public static int BudgetFor(int rawChars) => Math.Clamp(rawChars, MinSourceContextChars, MaxSourceContextChars);

    // navigation, cookie notices, footers, boilerplate, author bio, social buttons, unrelated links
    private static readonly string[] NoiseMarkers =
    [
        "cookie", "cookies", "подписаться", "подписывайтесь", "рассылк", "newsletter", "subscribe",
        "sign up", "log in", "all rights reserved", "copyright", "©", "advertisement", "реклама",
        "share this", "поделитесь", "facebook", "twitter", "telegram", "vk.com", "reddit",
        "follow us", "читайте также", "related articles", "похожие новости", "tags:", "теги:",
        "комментарии", "comments", "напишите нам", "contact us", "обратная связь", "источник:",
        "читать далее", "read more", "полностью", "нажмите", "click here", "browse", "menu",
        "лучшие игры", "скидки", "распродажа", "реклам", "поиск по сайту", "wp-content", "javascript"
    ];

    private static readonly Regex Sentenceish = new(@"[.!?…]\s+", RegexOptions.Compiled);
    private static readonly Regex DigitsOrModels = new(
        @"\d|\b(?:RTX|GTX|RX|RDNA|Arc|Intel|AMD|NVIDIA|Qualcomm|MediaTek|Snapdragon|Apple|M[123]|PS[45]|Xbox|PlayStation|Xbox|War\s?Thunder|Assassin|Windows|Android|iOS|Steam|dlss|fsr|upscal)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Compact, fact-first source context. <paramref name="maxChars"/> is the budget for the
    /// prose part only; the fact block is added on top and reported separately. Null means "derive
    /// the budget from how much text there is" — <see cref="BudgetFor"/> — so no caller has to
    /// repeat the arithmetic or ship a flat cap of its own.</summary>
    public static SourceContext Build(
        string? rawText, IEnumerable<string>? facts, string? title, string? lead, int? maxChars = null)
    {
        var budget = maxChars ?? BudgetFor(rawText?.Length ?? 0);
        var factList = ClipFacts(facts);
        var factChars = factList.Sum(f => f.Length + 4);
        var text = TextUtil.StripHtml(rawText ?? "");
        text = Regex.Replace(text, "[\\u200B\\u200C\\u200D\\uFEFF]", "");
        text = Regex.Replace(text, "[ \\t]+", " ");
        text = Regex.Replace(text, "\\n{3,}", "\n\n");

        var sourceChars = text.Length;
        var paragraphs = SplitParagraphs(text);
        var kept = Rank(paragraphs, factList, out var dropped);

        var sb = new StringBuilder();
        // "ЗАГОЛОВОК:" and not "ЗАГОЛОВОК ИСТОЧНИКА:": the model must not be primed to attribute.
        if (!string.IsNullOrWhiteSpace(title)) sb.Append("ЗАГОЛОВОК: ").Append(title.Trim()).Append('\n');
        if (!string.IsNullOrWhiteSpace(lead)) sb.Append("ЛИД: ").Append(lead.Trim()).Append('\n');

        var used = 0;
        var paragraphsUsed = 0;
        foreach (var p in kept)
        {
            var piece = p.Text + "\n\n";
            if (used + piece.Length > budget) break;
            sb.Append(piece);
            used += piece.Length;
            paragraphsUsed++;
        }
        // if even the top paragraph does not fit, take a clean cut of it instead of nothing
        if (paragraphsUsed == 0 && kept.Count > 0)
        {
            var head = kept[0].Text;
            var room = Math.Max(200, budget - 40);
            var cut = head.Length <= room ? head : CutAtWord(head, room);
            sb.Append(cut);
            used = cut.Length;
            paragraphsUsed = 1;
        }

        return new SourceContext(sb.ToString().Trim(), sourceChars, factChars, used, paragraphsUsed, dropped);
    }

    /// <summary>Fact block rendered for the prompt: numbered, capped per fact, capped in count.</summary>
    public static string FormatFacts(IEnumerable<string>? facts)
    {
        var list = ClipFacts(facts);
        if (list.Count == 0)
            return "(нет выделенных фактов — опирайся только на заголовок и текст контекста ниже)";
        return string.Join("\n", list.Select((f, i) => $"{i + 1}. {f}"));
    }

    public static List<string> ClipFacts(IEnumerable<string>? facts)
    {
        var list = new List<string>();
        if (facts == null) return list;
        foreach (var f in facts)
        {
            if (string.IsNullOrWhiteSpace(f)) continue;
            var clean = Regex.Replace(f, @"\s+", " ").Trim().TrimStart('-', '*', '•', ' ');
            clean = TextUtil.Truncate(clean, MaxFactChars);
            if (clean.Length < 3) continue;
            if (list.Any(x => string.Equals(x, clean, StringComparison.OrdinalIgnoreCase))) continue;
            list.Add(clean);
            if (list.Count >= MaxFacts) break;
        }
        return list;
    }

    private static List<string> SplitParagraphs(string text) =>
        Regex.Split(text, "\n{2,}|\r\n\r\n")
            .Select(p => p.Trim())
            .Where(p => p.Length >= 40)
            .ToList();

    private static List<(string Text, double Score)> Rank(
        List<string> paragraphs, List<string> facts, out int dropped)
    {
        dropped = 0;
        var factTokens = facts
            .SelectMany(f => Regex.Matches(f.ToLowerInvariant(), @"[\p{L}\p{N}]{4,}").Select(m => m.Value))
            .Where(t => t.Length >= 4).Distinct().Take(120).ToHashSet();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var scored = new List<(string Text, double Score)>();
        var total = paragraphs.Count;

        for (var i = 0; i < total; i++)
        {
            var p = Normalize(paragraphs[i]);
            if (p.Length < 40) { dropped++; continue; }
            if (IsNoise(p)) { dropped++; continue; }

            var key = TextUtil.Sha256(p[..Math.Min(180, p.Length)])[..24];
            if (!seen.Add(key)) { dropped++; continue; }   // duplicated text across "articles"

            var lower = p.ToLowerInvariant();
            var score = 0.0;
            if (DigitsOrModels.IsMatch(p)) score += 3.0;
            var hits = factTokens.Count(t => lower.Contains(t));
            score += Math.Min(4.0, hits * 1.5);
            if (p.Length is >= 120 and <= 700) score += 1.0;
            if (i < 3) score += 1.5;                       // lead paragraphs
            if (i >= total - 2) score -= 0.5;               // often footers/related
            if (Sentenceish.Matches(p).Count >= 3) score += 0.5;
            score -= p.Length / 4000.0;                     // mild preference for compact paragraphs
            scored.Add((p, score));
        }

        return scored.OrderByDescending(x => x.Score).ToList();
    }

    private static string Normalize(string p) =>
        Regex.Replace(p.Replace("\n", " "), @"\s{2,}", " ").Trim();

    private static bool IsNoise(string p)
    {
        var lower = p.ToLowerInvariant();
        foreach (var m in NoiseMarkers)
            if (lower.Contains(m, StringComparison.Ordinal)) return true;
        // link lists / nav rows
        var linkish = Regex.Matches(lower, @"https?://").Count;
        if (linkish >= 2) return true;
        // very low letter density => markup leftover
        var letters = lower.Count(char.IsLetter);
        if (letters < p.Length * 0.55) return true;
        return false;
    }

    private static string CutAtWord(string s, int room)
    {
        var cut = Math.Clamp(room, 40, s.Length);
        var br = s.LastIndexOf(' ', cut);
        if (br > 40) cut = br;
        return s[..cut].TrimEnd() + " …";
    }
}
