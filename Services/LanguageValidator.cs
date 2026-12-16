using System.Text.RegularExpressions;
using Webezida.Models;

namespace Webezida.Services;

/// <summary>Language check for LLM output (spec sections 5 and 6).
///
/// The material must be Russian; technical names and game titles stay in their original spelling,
/// which is why the check works on the CYRILLIC share of letters rather than on a dictionary:
/// an English body stays ~0% Cyrillic even when it is full of "RTX 5090" / "PlayStation 5".</summary>
public static class LanguageValidator
{
    private static readonly Regex Sentenceish = new(@"[.!?…]\s+", RegexOptions.Compiled);

    public sealed record Result(bool IsRussian, double CyrillicRatio, double LatinRatio, int Cyrillic, int Latin, int Words, string Verdict);

    public static Result Analyze(string? text)
    {
        var s = text ?? "";
        var cyr = s.Count(c => c is >= 'Ѐ' and <= 'ӿ');
        var lat = s.Count(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z'));
        var letters = cyr + lat;
        var words = s.Split(new[] { ' ', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries).Length;
        var cr = letters == 0 ? 0 : (double)cyr / letters;
        var lr = letters == 0 ? 0 : (double)lat / letters;
        var isRussian = letters >= 20 && cr >= 0.30;
        var verdict = letters == 0 ? "empty"
            : isRussian ? "russian"
            : cr < 0.08 && lr > 0.60 ? "clearly-english"
            : "weak-cyrillic";
        return new Result(isRussian, cr, lr, cyr, lat, words, verdict);
    }

    /// <summary>True when the text is unmistakably not Russian (spec section 6: do not save as success).</summary>
    public static bool IsClearlyEnglish(string? text)
    {
        var r = Analyze(text);
        if (r.Verdict == "empty") return false;
        if (r.CyrillicRatio >= 0.08) return false;
        // require real prose, not a couple of latin tokens
        if (r.Words < 12) return false;
        return r.LatinRatio > 0.60;
    }

    public static string Describe(string? text)
    {
        var r = Analyze(text);
        return $"{r.Verdict} (cyr {r.CyrillicRatio:P0}, lat {r.LatinRatio:P0}, words {r.Words})";
    }

    /// <summary>Corrective instruction used for the single language retry (spec section 6). Written in
    /// Russian on purpose: an English corrective instruction is what the free models keep answering
    /// in English to, so the instruction now states the target language in the target language.</summary>
    public const string CorrectiveInstruction =
        "Перепиши этот результат на естественный русский язык. Не добавь и не убери ни одного факта. " +
        "Верни только требуемую структуру ответа, без комментариев и без markdown-обёртки.";

    /// <summary>Language block appended to every news system prompt (spec section 5).
    ///
    /// The worked examples are the selected domain profile's <c>KeepSpelling</c> list, which lives in
    /// configuration. The rule used to name three concrete products in code, which meant every
    /// deployment shipped a vocabulary for a domain it may not cover at all — and a profile with no
    /// terms simply gets the rule without an example list.</summary>
    public static string RussianRuleFor(DomainProfile? profile) =>
        "ЯЗЫК: title, lead, summary и body MUST be written in natural Russian (ru). " +
        "Keep technical names, product names, model numbers and game titles in their original spelling" +
        KeepSpellingExample(profile, "например") +
        " — не переводи их.";

    /// <summary>The language block for an arbitrary target language, written IN that language.
    ///
    /// Why the instruction is in the target language: the models behind the gateway reliably answer
    /// in the language the instruction is written in. A Russian block asking for English output gets
    /// Russian output back far more often than not, which is exactly the failure the old hard-locked
    /// build could not escape. An unsupported code falls back to the Russian block rather than
    /// emitting a broken instruction.</summary>
    public static string RuleFor(string? targetLang, DomainProfile? profile = null)
    {
        var code = LangCatalog.Normalize(targetLang);
        if (code.Length == 0 || code == LangCatalog.Russian.Code) return RussianRuleFor(profile);
        if (!LangCatalog.IsSupported(code)) return RussianRuleFor(profile);
        return
            $"LANGUAGE: title, lead, summary and body MUST be written in natural {LangCatalog.Profile(code).DisplayName} ({code}). " +
            "Write this instruction in the target language and keep technical names, product names, model numbers " +
            "and game titles in their original spelling" +
            KeepSpellingExample(profile, "for example") + " — do not translate them.";
    }

    private static string KeepSpellingExample(DomainProfile? profile, string marker) =>
        profile is { KeepSpelling.Length: > 0 }
            ? $" ({marker} {string.Join(", ", profile.KeepSpelling)})"
            : "";

    /// <summary>The corrective instruction for the single language retry, in the target language.</summary>
    public static string CorrectiveFor(string? targetLang)
    {
        var code = LangCatalog.Normalize(targetLang);
        if (code.Length == 0 || code == LangCatalog.Russian.Code) return CorrectiveInstruction;
        var name = LangCatalog.Profile(code).DisplayName;
        return $"Rewrite this result in natural {name} ({code}). Do not add or remove a single fact. " +
               "Return only the requested response structure, with no commentary and no markdown wrapper.";
    }

    public static string[] Sentences(string? text) => Sentenceish.Split((text ?? "").Trim());
}
