using System.Text;
using System.Text.RegularExpressions;

namespace Webezida.Services;

/// <summary>Removes every trace of the original material's origin from the PUBLISHED text
/// (TASK.md: "REMOVE ALL SOURCE ATTRIBUTION FROM GENERATED POSTS").
///
/// The finished post must read as a standalone Webezida news item: title / lead / body and nothing
/// else. Provenance is NOT deleted — SourceName, CanonicalUrl, NewsItemSource rows and the admin UI
/// keep it — it is only kept out of the text a human copies into a channel.
///
/// Two independent layers use this class:
///   1. <see cref="PromptRule"/> is injected into every prompt (generate, AI editor, OpenCode) so the
///      model is never told who the source is and is explicitly forbidden to mention it;
///   2. <see cref="Clean"/> is a deterministic net that runs on every write path and on Copy, so even
///      a model that ignores the rule cannot leak an outlet name, an author or a link into the post.
///
/// It is intentionally conservative: it removes attribution PHRASES and the outlet name used as an
/// attribution, never ordinary words that happen to look editorial ("По данным аналитиков" survives,
/// "По данным PC Gamer" does not).</summary>
public static class AttributionSanitizer
{
    /// <summary>Single source of the "no attribution" rule, appended to every system prompt.</summary>
    public const string PromptRule =
        "СТРОГО ЗАПРЕЩЕНО упоминать источник материала: название издания, сайта или канала, имя автора, " +
        "слова «источник», «автор», «по данным», «по материалам», «как сообщает», «по словам», «согласно», " +
        "«в статье», а также любые ссылки и URL. " +
        "Материал должен читаться как самостоятельная новость издания Webezida — заголовок, лид и текст.";

    private const RegexOptions CI = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    /// <summary>Prepositions that introduce an attribution. Always followed by a source name, so the
    /// bare word is never removed on its own.</summary>
    private const string Preps =
        @"по\s+данным|по\s+материалам|по\s+информации|по\s+сообщению|по\s+заявлению|по\s+словам|согласно|" +
        @"со\s+словами\s+слов|со\s+ссылкой\s+на|в\s+материале|в\s+статье|в\s+публикации|в\s+колонке|" +
        @"в\s+репортаже|в\s+обзоре|от\s+редакции|according\s+to|as\s+reported\s+by|per|via|in\s+a\s+report\s+by";

    /// <summary>Reporting verbs: "PC Gamer сообщает", "The Verge пишет", "PC Gamer reports".</summary>
    private const string Verbs =
        @"сообщ\w{0,6}|пиш\w{0,4}|написал[аи]?|отмеч\w{0,6}|уточнил[аи]?|заявля\w{0,5}|заявил[аи]?|" +
        @"утвержд\w{0,6}|подтвердил[аи]?|подтвержда\w{0,6}|рассказ\w{0,8}|информиру\w{0,4}|цитиру\w{0,4}|" +
        @"приводит|ссылается|комментиру\w{0,4}|добавил[аи]?|добавляет|отвечает|высказал[аи]?|переда[её]т|" +
        @"reports?|says?|said|wrote|notes|claims|states|adds|reveals|links\s+to";

    /// <summary>Explicit links and bare domains. A published post never carries a link, and a bare
    /// "pcgamer.com/news/x" is a link too.</summary>
    private static readonly Regex UrlRx = new(
        @"(?<![\p{L}\p{N}])(?:https?://|www\.)\S+|" +
        @"(?<![\p{L}\p{N}])[a-z0-9][a-z0-9-]{1,30}\.(?:com|net|org|ru|su|ua|by|kz|io|co|uk|de|fr|gg|me|tv|info|biz|news|tech|blog|site|online|app)(?:\.\w{2,4})?(?:/\S*)?",
        CI);

    private static readonly Regex UrlOnlyLineRx = new(@"^https?://\S+$|^www\.\S+$", CI);

    /// <summary>Attribution to an outlet the item never saw ("По данным Bloomberg, …",
    /// "According to TechCrunch, …", "Согласно «Коммерсанту», …"). The preposition is matched
    /// case-insensitively, but the NAME half is explicitly case-SENSITIVE: inside
    /// <see cref="CI"/> the class [A-ZА-ЯЁ] also folds lowercase words, so the name would swallow
    /// the rest of the sentence and the "ordinary wording" check would never pass. The inline
    /// "(?-i:)" group keeps the preposition case-insensitive and the name case-sensitive; the name
    /// must additionally survive <see cref="LooksLikeOutlet"/>.
    /// Group 1 is the quoted title «…», group 2 the bare name, group 3 the trailing comma.</summary>
    private static readonly Regex UnknownPrepNameRx = new(
        @"(?<![\p{L}\p{N}])(?:" + Preps + @")\s*[:：\-—–]?\s*" +
        @"(?:([«“][^»”\n]{2,80}[»”])|(" + PrepCapsName + @"(?:\s*(?:,|;|и(?![\p{L}])|and(?![\p{L}])|&)\s*" + PrepCapsName + @")*))(,?)",
        CI);

    /// <summary>One capitalised word of a name: "Bloomberg", "РБК", "The". Case-sensitive on
    /// purpose — see <see cref="UnknownPrepNameRx"/>.</summary>
    private const string PrepCapsName = @"(?-i:[A-ZА-ЯЁ][\p{L}\p{N}'’.\-]*(?:\s+[A-ZА-ЯЁ][\p{L}\p{N}'’.\-]*){0,3})";

    /// <summary>Does the matched name look like an outlet rather than ordinary wording?
    /// "Bloomberg и Financial Times" (multi-word), "РБК" (all-caps acronym) and "TechCrunch"
    /// (Latin brand) qualify; "аналитиков" and "Конституции" do not — so "по данным аналитиков"
    /// and "согласно Конституции" survive, while "По данным Bloomberg" does not.</summary>
    private static bool LooksLikeOutlet(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var tokens = Regex.Split(name, @"\s*(?:,|;|и|and|&)\s*|\s+").Where(t => t.Length > 0).ToArray();
        if (tokens.Length == 0) return false;
        if (!tokens.All(t => char.IsUpper(t[0]))) return false;  // "по данным аналитиков"
        if (tokens.Length > 1) return true;                       // "Financial Times"
        var single = tokens[0];
        return single.Any(c => c is >= 'A' and <= 'Z')            // Latin brand: "TechCrunch"
            || !single.Any(char.IsLower);                         // all-caps acronym: "РБК"
    }

    /// <summary>Removes attribution to an outlet this item never saw, keeping company facts and the
    /// usual "по данным аналитиков" wording. Mirrored by stripUnknownPrep() in the admin page.</summary>
    internal static string StripUnknownPrepAttribution(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        return UnknownPrepNameRx.Replace(text, m =>
        {
            if (m.Groups[1].Success) return " ";                                    // «Название издания»
            return LooksLikeOutlet(m.Groups[2].Value) ? " " : m.Value;
        });
    }

    /// <summary>"The Verge reports …", "Ars Technica пишет …" — a MULTI-WORD capitalised name in front
    /// of a reporting verb reads as a publication, so it goes even when the item never saw that outlet.
    /// A single-word name stays ("Valve reports …" is a company fact) and so does a Cyrillic
    /// multi-word name, which is usually a person ("Tencent Ли Цзюнь заявил …") — that is what the
    /// <see cref="ContainsLatinCapital"/> check in the replacer is for.</summary>
    private static readonly Regex ForeignNameVerbRx = new(
        @"(?<![\p{L}\p{N}])(" + MultiWordName + @")\s*,?\s+(?:" + Verbs + @")(?![а-яёa-z])" +
        @"(?:\s*,?\s*(?:что|который|которая|а|но|и|однако)(?![а-яёa-z]))?",
        CI);

    /// <summary>Two to four capitalised words: "The Verge", "Ars Technica". Case-sensitive on
    /// purpose — see <see cref="UnknownPrepNameRx"/>.</summary>
    private const string MultiWordName =
        @"(?-i:[A-ZА-ЯЁ][\p{L}\p{N}'’.\-]*(?:\s+[A-ZА-ЯЁ][\p{L}\p{N}'’.\-]*){1,3})";

    /// <summary>Latin brands ("The Verge", "Ars Technica", "IGN Games") are the ones that read as an
    /// outlet. A name that contains a Cyrillic capitalised word is almost always a person instead
    /// ("Tencent Ли Цзюнь заявил …"), so it stays.</summary>
    private static bool IsLatinOutletName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var tokens = name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length > 1
            && tokens.All(t => t[0] is >= 'A' and <= 'Z')
            && !PossessiveDeterminers.Contains(tokens[0]);
    }

    private static readonly HashSet<string> PossessiveDeterminers = new(StringComparer.OrdinalIgnoreCase)
    {
        "her", "his", "its", "my", "our", "their", "your"
    };

    /// <summary>Label that makes a whole line an attribution record ("Источник: …", "Автор статьи: …").</summary>
    private static readonly Regex LabelBareRx = new(
        @"^[^\p{L}\p{N}]{0,4}(?:источник|источники|источник(?:ом)?|первоисточник|автор|авторы|" +
        @"автор\s+статьи|автор\s+материала|автора\s+статьи|автора\s+материала|со\s+словами\s+слов|" +
        @"как\s+сообщает|как\s+сообщается|по\s+материалам|со\s+ссылкой\s+на|статья[-\s]оригинал|" +
        @"оригинал(?:ьной|ая)?\s+статьи|с\s+помощью\s+публикаци[ий])(?:\s*[:：\-—–]|\s*$)", CI);

    /// <summary>Weaker labels that only count as attribution when a separator follows.</summary>
    private static readonly Regex LabelWithSeparatorRx = new(
        @"^[^\p{L}\p{N}]{0,4}(?:фото|фотограф|фото\s+источник|медиа|пресс[-\s]служба|credit|credits|" +
        @"source|sources|original\s+source|via|media|outlet|photo|photograph|press\s+service|" +
        @"image\s+credit|read\s+more|читать\s+далее|публикаци[яию]|репост)\s*[:：\-—–]", CI);

    private static readonly Regex GenericAuthorRefRx = new(
        @"(?<![\p{L}\p{N}])(?:по\s+словам\s+автора(?:\s+статьи)?|в\s+статье[-\s]оригинале|" +
        @"в\s+оригинале\s+статьи|оригинал(?:ьной|ая)?\s+статьи|со\s+ссылкой\s+на\s+источник|" +
        @"оригинальной\s+публикаци[ий]|в\s+оригинале)(?![а-яёa-z])", CI);

    private static readonly Regex StrayLabelRx = new(
        @"(?<![\p{L}\p{N}])(?:источник|источники|источник(?:ом)?\s+материала|первоисточник|" +
        @"автор\s+статьи|автор\s+материала)\s*[:：]\s*", CI);

    private static readonly Regex SpaceBeforePunctRx = new(@"[ \t]+([,.;:!?%\)])", CI);
    private static readonly Regex SpaceAfterOpenRx = new(@"([\(])\s+", CI);
    private static readonly Regex MultiSpaceRx = new(@"[ \t]{2,}");
    private static readonly Regex LineHeadPunctRx = new(@"(?m)^[ \t]*[,;:\-—–]+[ \t]*");
    private static readonly Regex LineTailPunctRx = new(@"(?m)[,;:\-—–]+[ \t]*$");
    private static readonly Regex BlankLinesRx = new(@"\n{3,}");
    /// <summary>Capitalize a word that now starts a sentence after a removal ("По данным PC Gamer,
    /// компания…" → "Компания…"). ":" is NOT a sentence start, and a one-letter abbreviation dot
    /// ("т.е.") is not a sentence end, so "т.е. раньше" keeps its lowercase "раньше".</summary>
    private static readonly Regex SentenceStartWordRx = new(
        @"((?:^|[.!?…]\s+|\A\s+))(?<![^\p{L}\p{N}][а-яёa-z]\.\s)([а-яёa-z][а-яёa-z]+)", RegexOptions.Multiline | CI);
    /// <summary>Single-letter start ("о выходе…" → "О выходе…").</summary>
    private static readonly Regex SentenceStartLetterRx = new(
        @"((?:^|[.!?…]\s+|\A\s+))(?<![^\p{L}\p{N}][а-яёa-z]\.\s)([а-яёa-z])(?![а-яёa-z.])", RegexOptions.Multiline | CI);

    /// <summary>Removes attribution from one field (title, lead, body, summary).</summary>
    public static string Clean(string? text, IEnumerable<string>? sourceNames = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var names = NameAlternation(sourceNames);
        var t = NewsPublicationText.Clean(text).Replace("\r\n", "\n").Replace('\r', '\n');

        // Every removal runs on a single line. The patterns below use \s, which also matches a
        // newline, so on the joined "title\nlead\nbody" a multi-word capitalised name could reach
        // across the line break into the reporting verb of the NEXT field: "… Belmont's Curse" +
        // newline + "Konami отмечает" is one match for the name-then-verb rule, and the cleaner ate
        // real content (it reported attribution on a draft that had none). Line by line, a phrase can
        // only be removed where it really is.
        var kept = new List<string>();
        foreach (var raw in t.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) { kept.Add(""); continue; }
            if (IsAttributionLine(line, names)) continue;

            // 1. a published post never contains a link
            line = UrlRx.Replace(line, " ");
            // 2. attribution phrases inside a sentence
            foreach (var rx in PhraseRegexes(names)) line = rx.Replace(line, " ");
            // 2a. attribution to an outlet this item never saw ("По данным Bloomberg, …")
            line = StripUnknownPrepAttribution(line);
            // 2b. the same outlet named in front of a reporting verb ("The Verge reports …")
            line = ForeignNameVerbRx.Replace(line, m => IsLatinOutletName(m.Groups[1].Value) ? " " : m.Value);
            kept.Add(line);
        }
        // 3. tidy the punctuation the removals left behind
        return Tidy(string.Join("\n", kept));
    }

    /// <summary>Diagnostic for the admin panel and for tests: did anything have to be removed?</summary>
    public static bool ContainsAttribution(string? text, IEnumerable<string>? sourceNames = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var clean = Clean(text, sourceNames);
        return !string.Equals(clean, (text ?? "").Trim(), StringComparison.Ordinal);
    }

    /// <summary>Every outlet name a post must not mention: the item's own source plus its host, so a
    /// merged item is covered even when the visible source is a different outlet.</summary>
    public static string[] NamesFor(string? sourceName, string? canonicalUrl) =>
        NamesFor(new[] { sourceName }, canonicalUrl);

    public static string[] NamesFor(IEnumerable<string?>? sourceNames, string? canonicalUrl)
    {
        var names = new List<string>();
        foreach (var n in sourceNames ?? [])
            if (!string.IsNullOrWhiteSpace(n)) names.Add(n.Trim());
        if (!string.IsNullOrWhiteSpace(canonicalUrl))
        {
            var host = HostLabel(canonicalUrl);
            if (host.Length >= 5) names.Add(host);
        }
        return names.ToArray();
    }

    private static string HostLabel(string url)
    {
        try
        {
            var u = new Uri(url.Trim(), UriKind.Absolute);
            var h = u.Host.ToLowerInvariant();
            if (h.StartsWith("www.", StringComparison.Ordinal)) h = h[4..];
            var dot = h.IndexOf('.');
            if (dot > 0) h = h[..dot];
            return Regex.Replace(h, @"[^\p{L}\p{N}]", "");
        }
        catch { return ""; }
    }

    private static bool IsAttributionLine(string line, Regex? names)
    {
        if (line.Length <= 200 && (LabelBareRx.IsMatch(line) || LabelWithSeparatorRx.IsMatch(line)))
            return true;
        if (UrlOnlyLineRx.IsMatch(line)) return true;
        if (names != null && line.Length <= 120)
        {
            var bare = new Regex(@"^(?:" + names + ")[.,;:]?$", CI);
            if (bare.IsMatch(line)) return true;
        }
        return false;
    }

    private static IEnumerable<Regex> PhraseRegexes(Regex? names)
    {
        var n = names?.ToString() ?? @"(?!)";
        // "по данным PC Gamer, …" / "по данным PC Gamer и The Verge" / "according to The Verge"
        // One optional noun may sit between the preposition and the outlet ("по словам РЕДАКЦИИ
        // PC Gamer", "в материале ИЗДАНИЯ The Verge"). It is optional and the name is still
        // required, so this can only extend a match that was already an attribution.
        yield return new Regex(
            @"(?<![\p{L}\p{N}])(?:" + Preps + @")\s*(?:[а-яёa-z]{3,20}\s+)?[:：\-—–]?\s*" + n +
            @"(?:\s*(?:,|;|и|and|&|/)\s*" + n + @")*\s*,?", CI);
        // "PC Gamer сообщает" / "PC Gamer, пишет" / "The Verge reports", including the conjunction
        // that belonged to the removed clause ("IGN Games пишет, что релиз…" → "…релиз…")
        yield return new Regex(
            n + @"\s*[,;:]?\s+(?:" + Verbs + @")(?![а-яёa-z])\s*,?" +
            @"(?:\s*(?:что|который|которая|а|но|и|однако)(?![а-яёa-z]))?", CI);
        // sentence-final attribution: "… на полтора месяца. — PC Gamer"
        yield return new Regex(@"[—–-]\s*" + n + @"(?=$|[\s,.;:!?)\]])", CI);
        // leftover labels and author/original references without a name
        yield return StrayLabelRx;
        yield return GenericAuthorRefRx;
    }

    /// <summary>Alternation of outlet names, longest first, with a "squashed" variant so that
    /// "PC Gamer" also matches "pcgamer.com" / "PCGamer".</summary>
    private static Regex? NameAlternation(IEnumerable<string>? sourceNames)
    {
        var alts = new List<string>();
        foreach (var raw in sourceNames ?? [])
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var name = raw.Trim();
            if (name.Length is < 2 or > 120) continue;
            alts.Add(name);
            var squashed = Regex.Replace(name, @"[^\p{L}\p{N}]", "");
            if (squashed.Length >= 5 && squashed != name) alts.Add(squashed);
            // "IGN Games" must also be caught as "IGN"
            var generic = Regex.Match(name, @"^(?<base>.+?)\s+(?:games|tech|blog|news|gear|play|hardware)$", CI);
            if (generic.Success)
            {
                var b = generic.Groups["base"].Value.Trim();
                if (b.Length >= 3 && !b.Equals("OpenAI", StringComparison.OrdinalIgnoreCase))
                    alts.Add(b);
            }
        }
        if (alts.Count == 0) return null;
        var pattern = string.Join("|", alts
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(a => a.Length)
            .Select(Regex.Escape));
        return new Regex(@"(?<![\p{L}\p{N}])(?:" + pattern + @")(?![\p{L}\p{N}])", CI);
    }

    private static string Tidy(string s)
    {
        s = MultiSpaceRx.Replace(s, " ");
        s = SpaceBeforePunctRx.Replace(s, "$1");
        s = SpaceAfterOpenRx.Replace(s, "$1");
        s = LineHeadPunctRx.Replace(s, "");
        s = LineTailPunctRx.Replace(s, "");
        // Keep the paragraph structure: a blank line survives as a blank line, runs of them collapse.
        var lines = new List<string>();
        foreach (var raw in s.Split('\n'))
        {
            var l = raw.Trim();
            if (l.Length == 0)
            {
                if (lines.Count > 0 && lines[^1].Length > 0) lines.Add("");
                continue;
            }
            lines.Add(l);
        }
        s = BlankLinesRx.Replace(string.Join("\n", lines), "\n\n").Trim();
        s = SentenceStartWordRx.Replace(s, m => Cap(m));
        s = SentenceStartLetterRx.Replace(s, m => Cap(m));
        return s.Trim();
    }

    /// <summary>Keeps the matched sentence boundary and only re-cases the word after it.</summary>
    private static string Cap(Match m) =>
        m.Groups[1].Value + char.ToUpperInvariant(m.Groups[2].Value[0]) + m.Groups[2].Value[1..];

    /// <summary>Title / lead / body composed for the clipboard: three fields, nothing else.</summary>
    public static string ComposeForCopy(string? title, string? lead, string? body, IEnumerable<string>? sourceNames = null)
    {
        var parts = new List<string>();
        foreach (var field in new[] { title, lead, body })
        {
            var v = Clean(field, sourceNames);
            if (v.Length > 0) parts.Add(v);
        }
        return string.Join("\n\n", parts);
    }
}
