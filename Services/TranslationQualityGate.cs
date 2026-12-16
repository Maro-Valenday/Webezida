using System.Text.RegularExpressions;

using Webezida.Models;

namespace Webezida.Services;

/// <summary>Per-field result of the translation quality gate (TASK.md sections 3-7, 11, 12).
/// <paramref name="Score"/> is now the share of the TARGET script, not always the Cyrillic share, so
/// an English draft is scored on the same scale as a Russian one.</summary>
public sealed record TranslationFieldResult(
    bool Ok, string Reason, double Score, int EnglishChars, int LongestEnglishSegment);

/// <summary>Overall gate decision. Title, lead and body are validated SEPARATELY — a title in the
/// target language with a body in another one is a FAIL, never a partial success (section 6).</summary>
public sealed record TranslationGateResult(
    TranslationFieldResult Title,
    TranslationFieldResult Lead,
    TranslationFieldResult Body,
    /// <summary>The language this gate actually validated against. Defaults to "ru" so every
    /// existing caller and every stored row keeps its old meaning.</summary>
    string TargetLang = LangCatalog.Default)
{
    public bool Ok => Title.Ok && Lead.Ok && Body.Ok;

    /// <summary>What the operator sees in the admin panel (section 13). Reports the TARGET language
    /// when the text matches it, and "mixed" when the fields disagree with each other — the
    /// "en/ru" split the old hard-locked build could not even express.</summary>
    public string Language
    {
        get
        {
            var target = LangCatalog.Normalize(TargetLang) is { Length: > 0 } t ? t : LangCatalog.Default;
            var shares = new[] { Title.Score, Lead.Score, Body.Score };
            var lo = shares.Min();
            var hi = shares.Max();
            if (lo >= 0.20) return target;                 // every field carries the target script
            if (hi >= 0.20) return "mixed";                 // some fields do, some do not
            return "unknown";
        }
    }

    /// <summary>True when at least one field carries a long contiguous run in the WRONG script, or
    /// when the fields disagree with each other. Language-aware: for an English target a long
    /// Cyrillic run is the mixed signal, not a long English one.</summary>
    public bool Mixed =>
        Title.LongestEnglishSegment > TranslationQualityGate.MaxPlainEnglishSegment
        || Lead.LongestEnglishSegment > TranslationQualityGate.MaxPlainEnglishSegment
        || Body.LongestEnglishSegment > TranslationQualityGate.MaxPlainEnglishSegment
        || (Title.LongestEnglishSegment > 0 || Lead.LongestEnglishSegment > 0 || Body.LongestEnglishSegment > 0)
           && Language == "mixed";

    public string Reason
    {
        get
        {
            var parts = new List<string>();
            if (!Title.Ok) parts.Add("title: " + Title.Reason);
            if (!Lead.Ok) parts.Add("lead: " + Lead.Reason);
            if (!Body.Ok) parts.Add("body: " + Body.Reason);
            return parts.Count == 0 ? "" : string.Join("; ", parts);
        }
    }

    public object ToAdmin() => new
    {
        ok = Ok,
        language = Language,
        targetLang = TargetLang,
        mixed = Mixed,
        reason = Reason,
        title = new { ok = Title.Ok, score = Math.Round(Title.Score, 3), reason = Title.Reason },
        lead = new { ok = Lead.Ok, score = Math.Round(Lead.Score, 3), reason = Lead.Reason },
        body = new { ok = Body.Ok, score = Math.Round(Body.Score, 3), reason = Body.Reason }
    };
}

/// <summary>Context the gate may compare against (used to detect "the model just copied the source").</summary>
public sealed record TranslationGateInput(string? SourceTitle = null, string? SourceHost = null);

public interface ITranslatedContentValidator
{
    TranslationGateResult Validate(string? title, string? lead, string? body,
        TranslationGateInput? context = null, string? targetLang = null);
}

/// <summary>TASK.md sections 2-12. The generated material must be natural prose in the TARGET
/// language in EVERY field — Russian by default, but whatever the operator configured per source.
///
/// Why the checks work on the dominant SCRIPT and on contiguous foreign-script segments rather than
/// on a word list: product names (RTX 5090, Windows 11, PlayStation 5, Steam, Ryzen 7 9800X3D) are
/// legitimately Latin, while a Russian paragraph is unambiguously dominant in Cyrillic and an
/// English paragraph is unambiguously dominant in Latin. A body that is half in the other script
/// therefore fails both the ratio test and the long-segment test, no matter how many product names
/// it contains. This is the SAME rule the Russian-only build used, applied to the target's script
/// instead of to Cyrillic — the mixed-language detection is not weakened, it is directed.</summary>
public sealed class TranslationQualityGate : ITranslatedContentValidator
{
    /// <summary>A run in the wrong script longer than this many characters is prose, not a product name.</summary>
    public const int MaxPlainEnglishSegment = 160;

    private const int MinTitleChars = 12;
    private const int MinLeadChars = 20;
    private const int MinBodyChars = 200;
    private const double MaxForeignLetterShare = 0.35;

    private static readonly Regex HostnameLike =
        new(@"^[a-z0-9]([a-z0-9\-]*[a-z0-9])?(\.[a-z0-9\-]+)+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HtmlLike = new(@"<\s*(html|body|div|p|a|span|script|meta)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RawJsonLike = new(@"^\s*[\{\[]\s*""['""]", RegexOptions.Compiled);

    /// <summary>Signals that the model returned something that is not article text at all (section 12).</summary>
    private static readonly string[] GarbageMarkers =
    {
        "i cannot", "i can't", "i am unable", "as an ai", "i'm sorry", "i am sorry",
        "```json", "```", "{\"title\"", "{\"body\"",
        "system prompt", "you are an ai", "here is the rewritten", "fallback:",
        "gateway error", "http 4", "http 5", "error:"
    };

    // Match diagnostic shapes rather than ordinary prose: "exceptional maneuverability" and
    // "Juneau is no exception" are source facts, not failed provider responses.
    private static readonly Regex DiagnosticOutput = new(
        @"(?im)^\s*(?:null|undefined)\s*$|^\s*(?:[A-Za-z_][\w.]*\.)?(?:[A-Za-z_]\w*)?Exception\s*(?::|$)|^\s*Traceback\s*\(most recent call last\)\s*:",
        RegexOptions.Compiled, TimeSpan.FromMilliseconds(250));

    public TranslationGateResult Validate(string? title, string? lead, string? body,
        TranslationGateInput? context = null, string? targetLang = null)
    {
        var target = LangCatalog.Normalize(targetLang) is { Length: > 0 } t ? t : LangCatalog.Default;
        var profile = LangCatalog.Profile(target);
        return new TranslationGateResult(
            CheckTitle((title ?? "").Trim(), context, profile),
            CheckLead((lead ?? "").Trim(), profile),
            CheckBody((body ?? "").Trim(), profile),
            target);
    }

    private static TranslationFieldResult Ok(string what, double score, int en = 0, int seg = 0)
        => new(true, what + " ok", score, en, seg);

    private static TranslationFieldResult Fail(string reason, double score = 0, int en = 0, int seg = 0)
        => new(false, reason, score, en, seg);

    private TranslationFieldResult CheckTitle(string t, TranslationGateInput? ctx, LangProfile p)
    {
        if (t.Length == 0) return Fail("title is empty");
        if (Garbage(t)) return Fail("title looks like a model/provider message, not a headline");
        if (t.Length < MinTitleChars) return Fail($"title is too short ({t.Length} chars)");
        if (HostnameLike.IsMatch(t) && !t.Contains(' ')) return Fail("title is only a hostname");
        if (!string.IsNullOrWhiteSpace(ctx?.SourceHost) &&
            t.Equals(ctx!.SourceHost!.Trim(), StringComparison.OrdinalIgnoreCase))
            return Fail("title is only the source hostname");
        if (!string.IsNullOrWhiteSpace(ctx?.SourceTitle) &&
            TextUtil.NormalizeTitle(t) == TextUtil.NormalizeTitle(ctx!.SourceTitle!))
            return Fail("title is only the source title");

        var share = TargetShare(t, p);
        var (foreign, seg) = Foreign(t, p);
        // A headline may legitimately be almost entirely product names, so the bar is the profile's
        // relaxed title share. A headline written in the SOURCE language when the target is another
        // one lands far below it and is rejected here, exactly as English used to be rejected for ru.
        if (share < p.MinTitleShare)
            return Fail($"title is not {p.DisplayName} ({p.Script.ToString().ToLowerInvariant()} {share:P0}, needs {p.MinTitleShare:P0})", share, foreign, seg);
        if (seg > MaxPlainEnglishSegment)
            return Fail($"title has a long {Other(p)} segment ({seg} chars)", share, foreign, seg);
        return Ok("title", share, foreign, seg);
    }

    private TranslationFieldResult CheckLead(string l, LangProfile p)
    {
        if (l.Length == 0) return Fail("lead is empty");
        if (Garbage(l)) return Fail("lead looks like a model/provider message, not a lead");
        if (l.Length < MinLeadChars) return Fail($"lead is too short ({l.Length} chars)");
        var share = TargetShare(l, p);
        var (foreign, seg) = Foreign(l, p);
        if (share < p.MinTitleShare)
            return Fail($"lead is not {p.DisplayName} ({p.Script.ToString().ToLowerInvariant()} {share:P0})", share, foreign, seg);
        if (seg > MaxPlainEnglishSegment)
            return Fail($"lead has a long {Other(p)} segment ({seg} chars)", share, foreign, seg);
        return Ok("lead", share, foreign, seg);
    }

    private TranslationFieldResult CheckBody(string b, LangProfile p)
    {
        if (b.Length == 0) return Fail("body is empty");
        if (Garbage(b)) return Fail("body looks like a model/provider message or raw markup, not an article");
        if (HtmlLike.IsMatch(b)) return Fail("body still contains raw HTML");
        if (RawJsonLike.IsMatch(b)) return Fail("body is an unparsed JSON wrapper");
        if (b.Length < MinBodyChars) return Fail($"body is too short ({b.Length} chars, needs {MinBodyChars})");
        var share = TargetShare(b, p);
        var (foreign, seg) = Foreign(b, p);
        if (share < p.MinBodyShare)
            return Fail($"body is not {p.DisplayName} ({p.Script.ToString().ToLowerInvariant()} {share:P0})", share, foreign, seg);
        if (seg > MaxPlainEnglishSegment)
            return Fail($"body has a long {Other(p)} segment ({seg} chars)", share, foreign, seg);
        var (_, lat, letters, _) = LangCatalog.Measure(b);
        if (letters > 0 && foreign / (double)letters > MaxForeignLetterShare)
            return Fail($"body is mixed {p.Code.ToUpperInvariant()}/{(p.Script == LangScript.Cyrillic ? "EN" : "other")} ({foreign} of {letters} letters are outside the target script)", share, foreign, seg);
        return Ok("body", share, foreign, seg);
    }

    /// <summary>Share of the letters written in the target language's script.</summary>
    internal static double TargetShare(string text, LangProfile p)
    {
        var (cyr, lat, letters, _) = LangCatalog.Measure(text);
        if (letters == 0) return 0;
        return p.Script switch
        {
            LangScript.Cyrillic => (double)cyr / letters,
            LangScript.Latin => (double)lat / letters,
            _ => 0
        };
    }

    /// <summary>Name of the script that is NOT the target, for the failure message.</summary>
    private static string Other(LangProfile p) =>
        p.Script == LangScript.Cyrillic ? "Latin" : "Cyrillic";

    private static bool Garbage(string s)
    {
        var low = s.ToLowerInvariant();
        foreach (var m in GarbageMarkers)
            if (low.Contains(m, StringComparison.Ordinal)) return true;
        return DiagnosticOutput.IsMatch(s);
    }

    /// <summary>Counts the letters written OUTSIDE the target script and the longest contiguous run
    /// of words made only of them. A run is a maximal sequence of words that carry no target-script
    /// letter at all — exactly the shape of "…, but NVIDIA has announced …" or a pasted paragraph in
    /// the wrong language.
    ///
    /// For a Cyrillic target this is the original "English" measurement, unchanged. For a Latin
    /// target it measures Cyrillic runs instead, so a Russian body cannot pass an English gate.</summary>
    internal static (int ForeignChars, int LongestSegment) Foreign(string text, LangProfile p)
    {
        var wantCyr = p.Script == LangScript.Cyrillic;
        var words = (text ?? "").Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        int letters = 0, longest = 0, run = 0;
        foreach (var w in words)
        {
            int cyr = 0, lat = 0;
            foreach (var c in w)
            {
                if (c is >= 'Ѐ' and <= 'ӿ') cyr++;
                else if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')
                    or (>= 'À' and <= 'ÿ') or (>= 'Ā' and <= 'ſ')) lat++;
            }
            var isTarget = wantCyr ? cyr > 0 : lat > 0;
            var foreign = wantCyr ? lat : cyr;
            letters += foreign;
            if (isTarget || foreign == 0)
            {
                if (run > longest) longest = run;
                run = 0;
            }
            else run += w.Length + 1;
        }
        if (run > longest) longest = run;
        return (letters, longest);
    }

    /// <summary>Backwards-compatible helper: the foreign-script measurement for a Russian target,
    /// which is what this method always meant before the gate became target-aware.</summary>
    internal static (int EnglishChars, int LongestSegment) English(string text)
        => Foreign(text, LangCatalog.Russian);
}
