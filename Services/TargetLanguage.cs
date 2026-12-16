namespace Webezida.Services;

/// <summary>Which writing system a language is written in. The quality gate needs this much and no
/// more: "is this text in the target language" is decided on the DOMINANT SCRIPT of the letters plus
/// a function-word signal, never on a fixed character count.</summary>
public enum LangScript
{
    Unknown,
    Cyrillic,
    Latin
}

/// <summary>Everything the prompt and the gate need to know about one target language.</summary>
public sealed record LangProfile(
    string Code,
    string DisplayName,
    LangScript Script,
    /// <summary>Minimum share of the target script among the letters of a body.</summary>
    double MinBodyShare,
    /// <summary>Relaxed share for a headline, which is mostly product names and numbers.</summary>
    double MinTitleShare,
    /// <summary>Function words. A run of them is real evidence of the language; a bare script
    /// ratio cannot tell English from German because both are Latin.</summary>
    string[] Stopwords)
{
    public bool IsSupported => Script != LangScript.Unknown;
}

/// <summary>Result of the language detector: a best guess, the evidence behind it, and an honest
/// confidence. <see cref="Confident"/> is false when the text is too short or too ambiguous, and the
/// caller must then treat the guess as a hint rather than a fact.</summary>
public sealed record LangDetection(
    string Code,
    bool Confident,
    double ScriptShare,
    LangScript Script,
    int Letters,
    int StopwordHits,
    string Evidence)
{
    public string Describe() => Confident
        ? $"{Code} ({Script.ToString().ToLowerInvariant()} {ScriptShare:P0}, {Letters} letters, {StopwordHits} function words)"
        : $"unknown ({Evidence})";
}

/// <summary>Single source of truth for "which language is this text in" and "which language is the
/// operator asking for".
///
/// WHAT THIS DETECTOR IS: a dominant-script measurement over every letter in the text, guarded by a
/// minimum evidence count, plus a function-word tally to separate languages that share a script.
///
/// WHAT IT IS NOT, and the limits are stated rather than hidden:
/// * It separates Cyrillic from Latin reliably. That is the distinction the news pipeline actually
///   needs, because a source article and its draft are either in one script or the other.
/// * Among Latin-script languages (en/de/fr/es/pt/it/nl/tr) the script ratio carries no information
///   at all; only the function-word tally does, and that tally is approximate. "de" and "nl" are
///   close enough that a short text can be misread. The detector therefore reports
///   <see cref="LangDetection.Confident"/> = false rather than guessing confidently.
/// * It is a heuristic on letters. A headline made only of "RTX 5090 / PS5 / Steam" has almost no
///   evidence and is reported as unknown, which is the correct answer, not a failure.</summary>
public static class LangCatalog
{
    public const string Default = "ru";

    public static readonly LangProfile Russian = new(
        "ru", "Russian", LangScript.Cyrillic, 0.30, 0.20,
        ["и", "в", "не", "на", "что", "с", "по", "это", "как", "для", "от", "до", "но", "же", "так",
         "уже", "все", "всего", "его", "её", "их", "мы", "вы", "они", "будет", "есть", "который"]);

    public static readonly LangProfile Ukrainian = new(
        "uk", "Ukrainian", LangScript.Cyrillic, 0.30, 0.20,
        ["і", "в", "не", "на", "що", "з", "це", "як", "для", "від", "та", "але", "вже", "усі", "її"]);

    public static readonly LangProfile Bulgarian = new(
        "bg", "Bulgarian", LangScript.Cyrillic, 0.30, 0.20,
        ["и", "в", "на", "се", "за", "от", "да", "не", "че", "по", "като", "със", "но"]);

    public static readonly LangProfile English = new(
        "en", "English", LangScript.Latin, 0.60, 0.45,
        ["the", "and", "of", "to", "in", "is", "it", "for", "on", "with", "that", "this", "was",
         "are", "be", "has", "have", "will", "from", "at", "by", "as", "but", "not", "they"]);

    public static readonly LangProfile German = new(
        "de", "German", LangScript.Latin, 0.60, 0.45,
        ["der", "die", "das", "und", "ist", "nicht", "mit", "für", "von", "sich", "auf", "ein",
         "eine", "auch", "werden", "wird", "aber", "oder", "bei", "nach"]);

    public static readonly LangProfile French = new(
        "fr", "French", LangScript.Latin, 0.60, 0.45,
        ["le", "la", "les", "des", "et", "est", "pas", "pour", "une", "dans", "que", "qui", "sur",
         "avec", "plus", "ce", "il", "elle", "nous", "vous", "au", "aux"]);

    public static readonly LangProfile Spanish = new(
        "es", "Spanish", LangScript.Latin, 0.60, 0.45,
        ["el", "la", "los", "las", "y", "es", "no", "para", "una", "con", "que", "por", "como",
         "más", "pero", "sus", "este", "esta", "son", "pero", "del", "al"]);

    public static readonly LangProfile Italian = new(
        "it", "Italian", LangScript.Latin, 0.60, 0.45,
        ["il", "lo", "la", "gli", "che", "di", "e", "per", "con", "non", "una", "sono", "del",
         "della", "nel", "più", "anche", "come", "ma", "questo"]);

    public static readonly LangProfile Portuguese = new(
        "pt", "Portuguese", LangScript.Latin, 0.60, 0.45,
        ["o", "a", "os", "as", "de", "que", "e", "do", "da", "em", "um", "para", "com", "não",
         "por", "mais", "como", "mas", "foi", "são"]);

    public static readonly LangProfile Dutch = new(
        "nl", "Dutch", LangScript.Latin, 0.60, 0.45,
        ["de", "het", "een", "en", "van", "is", "niet", "dat", "op", "met", "voor", "zijn", "aan",
         "maar", "ook", "naar", "door", "worden", "heeft"]);

    public static readonly LangProfile Turkish = new(
        "tr", "Turkish", LangScript.Latin, 0.60, 0.45,
        ["bir", "ve", "bu", "için", "ile", "olarak", "daha", "olan", "var", "çok", "kadar",
         "gibi", "ancak", "sonra", "veya"]);

    public static readonly LangProfile Polish = new(
        "pl", "Polish", LangScript.Latin, 0.60, 0.45,
        ["nie", "się", "jest", "że", "w", "z", "do", "na", "to", "jak", "ale", "przez", "oraz",
         "tym", "być", "który"]);

    private static readonly LangProfile[] All =
        [Russian, Ukrainian, Bulgarian, English, German, French, Spanish, Italian, Portuguese, Dutch, Turkish, Polish];

    public static IReadOnlyList<LangProfile> Supported => All;

    /// <summary>Normalises "EN", "en-US", "en_GB" to a supported code, or "" when unsupported.
    /// An empty or unknown code never silently becomes the default here: the caller decides.</summary>
    public static string Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return "";
        var c = code.Trim().ToLowerInvariant().Replace('_', '-');
        var primary = c.Split('-')[0];
        return All.Any(p => p.Code == primary) ? primary : "";
    }

    public static LangProfile Profile(string? code) =>
        All.FirstOrDefault(p => p.Code == Normalize(code)) ?? Russian;

    public static bool IsSupported(string? code) => Normalize(code) != "";

    /// <summary>Letters, script split and function-word hits of one text.</summary>
    public static (int Cyrillic, int Latin, int Letters, int Words) Measure(string? text)
    {
        var s = text ?? "";
        int cyr = 0, lat = 0;
        foreach (var c in s)
        {
            if (c is >= 'Ѐ' and <= 'ӿ') cyr++;
            else if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')
                or (>= 'À' and <= 'ÿ') or (>= 'Ā' and <= 'ſ')) lat++;
        }
        var words = s.Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries).Length;
        return (cyr, lat, cyr + lat, words);
    }

    public static LangScript ScriptOf(string? text)
    {
        var (cyr, lat, _, _) = Measure(text);
        if (cyr == 0 && lat == 0) return LangScript.Unknown;
        if (cyr > lat) return LangScript.Cyrillic;
        if (lat > cyr) return LangScript.Latin;
        return LangScript.Unknown;
    }

    /// <summary>Counts how many tokens of the text are function words of one profile.
    /// The comparison is on lower-case, punctuation-stripped tokens, so "The," and "the" both hit.</summary>
    public static int StopwordHits(string? text, LangProfile profile)
    {
        if (text is not { Length: > 0 } || profile.Stopwords.Length == 0) return 0;
        var set = profile.Stopwords.ToHashSet(StringComparer.Ordinal);
        int hits = 0;
        foreach (var raw in text.Split(new[] { ' ', '\n', '\r', '\t', ',', '.', ';', ':', '!', '?', '(', ')', '"', '\'' },
                     StringSplitOptions.RemoveEmptyEntries))
        {
            if (set.Contains(raw.ToLowerInvariant())) hits++;
        }
        return hits;
    }

    /// <summary>Detects the language of a text. This REPLACES the old "three Cyrillic characters
    /// means Russian" rule, which classified any text with a Russian product name as Russian and
    /// every English text as English regardless of what it contained.
    ///
    /// Evidence required before a confident verdict: at least <see cref="MinLetters"/> letters and
    /// at least <see cref="MinStopwords"/> function words, or a script share so lopsided that the
    /// script alone settles it.</summary>
    public const int MinLetters = 40;
    public const int MinStopwords = 2;

    public static LangDetection Detect(string? text)
    {
        var (cyr, lat, letters, _) = Measure(text);
        if (letters < MinLetters)
            return new("", false, 0, LangScript.Unknown, letters, 0,
                $"only {letters} letters, need {MinLetters}");

        var script = cyr > lat ? LangScript.Cyrillic : lat > cyr ? LangScript.Latin : LangScript.Unknown;
        if (script == LangScript.Unknown)
            return new("", false, 0.5, LangScript.Unknown, letters, 0, "cyrillic and latin letters are balanced");
        var share = script == LangScript.Cyrillic ? (double)cyr / letters : (double)lat / letters;

        // A lopsided script settles the question on its own, but only when the text is not simply
        // full of product names: a Russian article quoted in a Latin-script wrapper is not Russian.
        if (share < 0.55)
            return new("", false, share, script, letters, 0, $"no script dominates ({share:P0})");

        var candidates = All.Where(p => p.Script == script).ToList();
        if (candidates.Count == 1)
            return new(candidates[0].Code, true, share, script, letters, 0, "script is decisive");

        int best = 0; string bestCode = ""; int bestHits = 0;
        foreach (var p in candidates)
        {
            var hits = StopwordHits(text, p);
            if (hits > bestHits) { bestHits = hits; bestCode = p.Code; best = hits; }
        }
        if (best < MinStopwords)
            return new("", false, share, script, letters, best,
                $"script says {script.ToString().ToLowerInvariant()} but fewer than {MinStopwords} function words");
        return new(bestCode, true, share, script, letters, best, $"{best} function words");
    }
}

/// <summary>Decides which language one news item must be written in.
///
/// Precedence, highest first:
///   1. the language the caller explicitly asked for (the translate endpoint's <c>lang</c>);
///   2. <c>Translation:PerSource:{SourceName}</c> — the per-source override;
///   3. <c>Source.Language</c> when <c>Translation:UseSourceLanguageAsTarget</c> is on — the source
///      row's own declared language, which until now was written by the seeder and never read;
///   4. <c>Translation:TargetLangDefault</c> — the configured default, "ru".
///
/// The default stays "ru" so an existing deployment changes nothing until an operator asks for a
/// different language. Nothing here ever returns an unsupported code: an unknown request falls back
/// to the configured default and says so through <see cref="LastFallback"/> for the admin panel.</summary>
public sealed class TargetLanguageResolver
{
    private readonly IConfiguration _cfg;
    private readonly ILogger<TargetLanguageResolver> _log;

    public TargetLanguageResolver(IConfiguration cfg, ILogger<TargetLanguageResolver> log)
    {
        _cfg = cfg; _log = log;
    }

    public string Default =>
        LangCatalog.Normalize(_cfg["Translation:TargetLangDefault"]) is { Length: > 0 } d
            ? d : LangCatalog.Default;

    /// <summary>Whether <c>Source.Language</c> is allowed to decide the target language.
    ///
    /// WHY THIS FLAG IS THE FIX FOR THE WRONG-LANGUAGE GATE (measured, row 612): the War Thunder
    /// News (EN) source row declares Language="en" and the item stored Language="en", yet the gate
    /// rejected its draft with "title: title is not Russian (cyrillic 0 %, needs 20 %)" - because
    /// with this flag off, <see cref="Resolve"/> fell through to the configured default "ru" and an
    /// ENGLISH source was held to a CYRILLIC share. With it on, the required script follows the
    /// item's target: an "en" target is measured on a Latin share (LangProfile.English: 45 % of the
    /// letters of a headline, 60 % of a body) and a long Cyrillic run becomes the mixed-language
    /// signal instead of a long English one.
    ///
    /// THE GATE IS NOT WEAKENED FOR RUSSIAN. Nothing here changes TranslationQualityGate: the
    /// share, the long-foreign-run test and MaxForeignLetterShare are the same code for every
    /// target, and for a "ru" target Foreign() measures Latin runs exactly as before, so a Russian
    /// item still fails on English text. Only the target the measurement is taken against moves.
    ///
    /// WHY the target comes from the SOURCE ROW and never from the detected script. A gate that
    /// picks its own target by sniffing the text under test measures nothing at all: every answer
    /// would pass in whatever language it happened to be written. <c>Source.Language</c> is a
    /// curated per-feed declaration, and the two things that outrank it (an explicit caller request
    /// and Translation:PerSource) are decisions as well. A single page whose detector misreads the
    /// script therefore cannot move the target - which is exactly what the detected script would have
    /// let it do.</summary>
    public bool UseSourceLanguageAsTarget =>
        _cfg.GetValue("Translation:UseSourceLanguageAsTarget", false);

    /// <summary>Last reason a request fell back to the default, for the admin panel. Not a verdict.</summary>
    public string LastFallback { get; private set; } = "";

    public bool PerSourceConfigured(string? sourceName) =>
        !string.IsNullOrWhiteSpace(sourceName)
        && !string.IsNullOrWhiteSpace(NormalizeOverride(sourceName));

    public string NormalizeOverride(string? sourceName)
    {
        if (string.IsNullOrWhiteSpace(sourceName)) return "";
        var raw = _cfg["Translation:PerSource:" + sourceName.Trim()];
        return LangCatalog.Normalize(raw);
    }

    public string Resolve(string? sourceName = null, string? sourceLanguage = null, string? requested = null)
    {
        LastFallback = "";

        if (!string.IsNullOrWhiteSpace(requested))
        {
            var want = LangCatalog.Normalize(requested);
            if (want.Length > 0) return want;
            LastFallback = $"requested language '{requested}' is not supported; using the configured default";
            _log.LogWarning("Unsupported target language '{Requested}' requested; falling back to {Default}",
                requested, Default);
        }

        var perSource = NormalizeOverride(sourceName);
        if (perSource.Length > 0) return perSource;

        if (UseSourceLanguageAsTarget && !string.IsNullOrWhiteSpace(sourceLanguage))
        {
            var src = LangCatalog.Normalize(sourceLanguage);
            if (src.Length > 0) return src;
        }

        return Default;
    }
}
