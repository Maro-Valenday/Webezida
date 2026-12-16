using System.Text.RegularExpressions;

using Webezida.Models;

namespace Webezida.Services;

/// <summary>One deterministic check of the finished material (TASK.md section 17).</summary>
public sealed record QualityCheck(string Key, string Label, bool Ok, string Reason);

/// <summary>Full post quality report. All checks are deterministic: no LLM, no network, always available,
/// so a FAIL is an honest fact and never a guess.</summary>
public sealed record QualityReport(
    IReadOnlyList<QualityCheck> Checks,
    int Score,
    IReadOnlyList<string> Failures)
{
    public bool Ok => Failures.Count == 0;

    /// <summary>pass | fail | unknown — what the admin feed filters on.</summary>
    public string Status => Ok ? "pass" : "fail";

    public string Reason => Failures.Count == 0 ? "" : string.Join("; ", Failures.Take(6));

    // camelCase keys: the admin UI and the JSON round-trip in NewsPipeline.ReadQualityReport
    // both read lowercase names.
    public object ToAdmin() => new
    {
        ok = Ok,
        status = Status,
        score = Score,
        reason = Reason,
        checks = Checks.Select(c => new { key = c.Key, label = c.Label, ok = c.Ok, reason = c.Reason })
    };
}

/// <summary>Inputs of one post check. Everything the checks need, nothing else — so the same gate
/// can run for a generated draft, a manual edit, an accepted AI edit and a restored version.</summary>
public sealed record QualityInput(
    string? Title,
    string? Lead,
    string? Body,
    string SourceTitle,
    IReadOnlyCollection<string> SourceNames,
    string ValidationStatus,
    TranslationGateResult? Language,
    IReadOnlyCollection<string> Facts,
    /// <summary>The extracted source article. Used to measure how much of the finished text was copied
    /// word for word. It is REQUIRED: with no source article the uniqueness requirement cannot be
    /// measured, and an unmeasured requirement is not a satisfied one — so the check fails rather
    /// than skipping.</summary>
    string? SourceText = null,
    /// <summary>True for the deterministic source-backed card. Its bounded excerpt is intentional,
    /// so the normal rewrite length and overlap bars must not reject a card for being shorter than or
    /// quoting the article it describes. The source must still be present and all other checks run.</summary>
    bool SourceBackedExcerpt = false,
    /// <summary>Deterministic v2. The gate recomputes the complete source-only composition and
    /// verifies it exactly, including every sentence and its order; this flag alone grants no pass.</summary>
    bool SourceOnlyArticle = false);

/// <summary>TASK.md sections 17-18. Nine named checks, one of which reuses the existing per-field
/// Russian gate. A single FAIL keeps the material out of the normal ready feed.
///
/// Why these are safe to enforce automatically:
/// * repetition is measured with <see cref="TextUtil.TitleSimilarity"/> / normalized equality, not with
///   "does it look repetitive" — a genuinely different lead never trips it;
/// * boilerplate is an explicit phrase list that mirrors the phrases the prompt forbids;
/// * the clickbait rule only fires when sensational words are present AND no fact/number supports them,
///   so a specific factual headline is never penalised.</summary>
public static class ContentQualityGate
{
    public const int MinTitleChars = 12;
    public const int MaxTitleChars = 110;
    public const int MinLeadChars = 20;
    public const int MaxLeadChars = 400;
    public const int MinBodySentences = 3;
    public const int MaxParens = 6;
    public const int MaxExclamations = 2;

    private static readonly IReadOnlyDictionary<string, (string Marker, char Open, char Close)> SourceExcerptMarkers =
        new Dictionary<string, (string, char, char)>(StringComparer.Ordinal)
        {
            ["en"] = ("Short excerpt from the collected material:", '"', '"'),
            ["ru"] = ("Короткая выдержка из собранных данных:", '«', '»'),
            ["uk"] = ("Стислий уривок зі зібраного матеріалу:", '«', '»'),
            ["bg"] = ("Кратък откъс от събрания материал:", '„', '“'),
            ["de"] = ("Kurzer Auszug aus dem gesammelten Material:", '„', '“'),
            ["fr"] = ("Bref extrait du contenu recueilli :", '«', '»'),
            ["es"] = ("Breve extracto del material recopilado:", '«', '»'),
            ["it"] = ("Breve estratto dal materiale raccolto:", '«', '»'),
            ["pt"] = ("Trecho breve do material recolhido:", '«', '»'),
            ["nl"] = ("Kort fragment uit het verzamelde materiaal:", '“', '”'),
            ["tr"] = ("Toplanan içerikten kısa alıntı:", '“', '”'),
            ["pl"] = ("Krótki fragment zebranego materiału:", '„', '”'),
        };
    /// <summary>A lead that is this similar to the title is a restated headline, not a lead.</summary>
    public const double MaxLeadTitleSimilarity = 0.62;
    public const double MaxBodyLeadSimilarity = 0.75;
    /// <summary>Share of the finished text's word 5-grams that may also occur in the source article.
    /// A rewrite reuses a few factual phrases; a copied or machine-translated article reuses most of
    /// them. The number is always reported so the admin sees the real distance from the original.</summary>
    public const double MaxSourceOverlap = 0.45;
    /// <summary>Minimum number of distinct word 5-grams in the body for the overlap percentage to
    /// describe the whole text rather than a handful of words.</summary>
    public const int MinShingles = 40;
    /// <summary>Smallest source article that can produce an overlap verdict at all. Below this the
    /// SOURCE side of the ratio has too few 5-grams for the percentage to mean anything.</summary>
    public const int MinSourceCharsForOriginality = 200;
    /// <summary>Maximum body size for the deterministic source-backed card shape. The card is a
    /// bounded excerpt plus fixed provenance wording; a larger body must go through the normal
    /// originality measurement instead of inheriting the excerpt exception.</summary>
    public const int MaxSourceBackedBodyChars = 900;

    // --- section 16: the body floor is DERIVED from the source volume, not declared.
    //
    // WHY: a fixed floor is wrong at both ends, and it was fixed at the low end.
    //   * Set it high and a 600-character note is asked for a 2 000-character post. The only way to
    //     reach that length without new facts is padding, and padding is exactly what the number
    //     gate then catches — the floor was manufacturing its own failures.
    //   * Set it low (it was 200) and a 6 000-character source is satisfied by four sentences, so
    //     section 14's expansion never happens and a long article reaches the feed as a stub. Both
    //     extremes occur in the live corpus: row 618 carries 622 characters of source, row 624
    //     carries 5 978.
    //
    // THE RATIO IS 1.0, and the reason is arithmetic, not taste. The governing requirement is that the
    // finished body is AT LEAST as long as the source. This constant is the floor the prompt states
    // (NewsPromptBuilder.LengthRule) AND the bar the gate applies, from one function, so a ratio
    // below 1.0 makes the requirement unreachable BY CONSTRUCTION: the prompt asks for
    // "bar .. bar*1.5", and bar*1.5 at 0.55 is 0.825 of the source, so even a model that answered at
    // the very top of the range it was given would land under the bar it is being failed by.
    //
    // MEASURED 2026-10-03 on the two rows the 41-8 criterion names, against the live gateway:
    //   row 655  source 2 297 chars -> body 1 527 chars = 66.5 %. The quality gate PASSED it and said
    //            so in its own verdict: "1527 chars (bar for this source: 1263, substantive tier)".
    //            1 263 is exactly round(2 297 * 0.55): the draft was not rejected for being short, it
    //            was ACCEPTED because the bar was computed at 55 %.
    //   row 653  source 1 108 chars -> body 752 chars = 67.9 %, against a thin-tier bar of 310.
    // Neither row was truncated in transit. See the note on MaxTokensAuto below.
    //
    // WHY a body may be as long as its source rather than shorter: the source is a listing-page
    // article whose paragraphs carry the specifics (prices in Golden Eagles, gun calibres, rank
    // conditions, a trophy's unlock rule). A 55 % rewrite has to DROP roughly half of them, and the
    // dropped ones are exactly the numbers and conditions a reader came for. At 1.0 the rewrite has
    // room to restate every specific in its own words, which is the whole point of the operation.
    //
    // The floor and the ceiling keep it a bound and not a formula to satisfy: 240 characters is the
    // shortest text that can hold MinBodySentences real sentences without being a lead, and 6 000 is
    // MaxSourceContextChars (SourceContextBuilder) — the largest source the prompt can carry at all.
    // A ceiling below the ratio's own demand would silently reintroduce the unreachable bar for
    // every source longer than it, which is what 3 600 did to anything above 3 600 characters.
    /// </summary>
    public const double BodyCharsPerSourceChar = 1.0;
    public const int MinBodyCharsFloor = 240;
    public const int MinBodyCharsCeiling = 6_000;

    // --- section 16, second half: the ratio still has TWO TIERS, and at 1.0 they CONVERGE.
    //
    // The two tiers existed because the two ends of the corpus needed opposite treatment: a
    // SOURCE-THIN item (622 characters) was asked to grow to 0.55 x 622 = 342 and the padding that
    // required was exactly what the number gate then caught, while a SUBSTANTIVE item (5 978) was
    // carrying three times more material than the model would write. One ratio could not serve both.
    //
    // At 1.0 the reason the tiers diverged is gone. The thin tier's complaint was that a ratio above
    // 1.0 demands MORE than the source contains. A ratio of exactly 1.0 demands no more than the
    // source contains: the model is asked to restate the source's own material, not to invent
    // material around it. So both tiers now state the same number, and the tier survives only as
    // the label the log line and the admin report print, so an operator reading "source-thin" still
    // knows which population a row came from.
    //
    // Measured thin-tier behaviour at 1.0 is in the R9 report: row 653 (1 108 characters, thin tier)
    // was regenerated against the live gateway and the specifics the old 0.28 ratio had discarded
    // (the 50 % Gaijin.Net discount, the ranks, the ammunition fit, the trophy) came back WITHOUT a
    // single invented numeral.
    //
    // WHY the boundary is still 1500: it is a reporting boundary now, not a behaviour boundary, and
    // changing it would silently relabel every row in the corpus for no behavioural gain.
    public const int SubstantiveSourceChars = 1_500;
    public const double ThinBodyCharsPerSourceChar = 1.0;

    /// <summary>True when the source is too small to be judged on VOLUME, so the low completeness
    /// ratio applies. Public so the correction retry and the admin report read the SAME tier the bar
    /// was computed from, instead of re-deriving it.</summary>
    public static bool IsSourceThin(int? sourceChars) =>
        sourceChars is null or <= 0 ? false : sourceChars.Value < SubstantiveSourceChars;

    /// <summary>The body length this item's source volume demands.
    ///
    /// A null, empty or non-positive source volume is treated as the CEILING, not the floor: with no
    /// material to expand there is no evidence that the draft was expanded, and the one thing this
    /// gate can still do is demand the full bar. The uniqueness check fails such an item anyway —
    /// this is the second, independent reason not to publish it.</summary>
    public static int MinBodyCharsFor(int? sourceChars)
    {
        if (sourceChars is null or <= 0) return MinBodyCharsCeiling;
        // ONE function, two tiers: the threshold scales with source volume (section 16), and a source
        // too thin to expand is judged on completeness instead of volume.
        var ratio = IsSourceThin(sourceChars) ? ThinBodyCharsPerSourceChar : BodyCharsPerSourceChar;
        return Math.Clamp((int)Math.Round(sourceChars.Value * ratio),
            MinBodyCharsFloor, MinBodyCharsCeiling);
    }

    /// <summary>Whether a draft failed the length bar and NOTHING ELSE, i.e. whether asking the
    /// model to expand it is the right remedy rather than the wrong one.
    ///
    /// "Solely on length" means all three of: the body is non-empty, it is below the bar, and it
    /// already carries MinBodySentences real sentences. A one-sentence stub is deliberately NOT
    /// length-only - that is a malformed draft the JSON repair and the language retry have to fix,
    /// and expanding a stub produces a longer stub. Every other verdict (number mismatch,
    /// boilerplate, narrator, overlap, attribution) is outside this predicate by construction, so a
    /// failure that is not length-only can never reach the expansion retry.</summary>
    public static bool LengthOnlyFailure(string body, int requiredChars)
    {
        if (requiredChars <= 0 || string.IsNullOrWhiteSpace(body)) return false;
        if (body.Length >= requiredChars) return false;
        return Sentences(body).Count >= MinBodySentences;
    }

    // --- The OUTPUT token budget, derived from the same bar the length gate applies.
    //
    // WHY this lives here and not in the gateway: the length gate and the prompt both read
    // MinBodyCharsFor, and a separate token number in the gateway is a second magic number that
    // silently drifts the moment BodyCharsPerSourceChar changes.
    //
    // CORRECTION, measured 2026-10-03 — the original text of this comment asserted that
    // "LlmGateway:MaxTokens = 900 ... the transport can carry roughly 900 x 2.8 = 2 500 characters,
    // so the answer was cut mid-JSON, the draft never parsed". THAT IS NOT WHAT HAPPENS on the
    // gateway this deployment actually uses, and it is recorded here because a false causal story
    // in this file is what sent the R9 investigation after MaxTokens in the first place.
    //
    // The measured fact: OmniRoute's cfp/* targets IGNORE max_tokens entirely. Same prompt, same
    // model, max_tokens requested 16 / 32 / 100 / 400 / 900 / 1698 / 3000 / 8000 ->
    //   cfp/qwen/qwen3-235b-a22b     completion_tokens = 394 on every one of them (finish "stop")
    //   cfp/deepseek/deepseek-chat   completion_tokens = 497 on every one of them
    //   cfp/moonshotai/kimi-k2.6     completion_tokens = 884 on every one of them
    // Nine request classes per model, zero variation. So on this gateway MaxTokens, MaxTokensAuto
    // and this function have NO causal power over how long the body is: output length is set by the
    // instruction in the prompt (LengthRule) and by what the model was shown, and by nothing else.
    // Raising the budget cannot make the article longer, and that is why the R9 fix moved the
    // LENGTH BAR and the INPUT BUDGET instead, leaving MaxTokens untouched.
    //
    // This function is KEPT, unchanged and still wired into OmniRouteGateway.OutputBudgetFor, for
    // two reasons: it is correct for any gateway that does honour max_tokens (an OpenAI-compatible
    // target configured as LlmGateway:Model), and it is the one place that guarantees a request is
    // never sized SMALLER than the body the quality gate will demand. It is no longer the reason a
    // body is short.
    //
    // ARITHMETIC, and where each number comes from:
    //   chars needed  = round(MinBodyCharsFor(sourceChars) x 1.5)      <- the top of the range
    //                    NewsPromptBuilder.LengthRule() asks for ("не меньше bar, оптимально bar-bar*1.5"),
    //                    so the budget must cover the top of the range, not the bottom of it.
    //   tokens        = chars needed / CharsPerToken
    //                 + EnvelopeChars / CharsPerToken                <- everything that is not the body
    //   answer        = tokens x TokenHeadroom
    //   result        = clamp(answer, MinOutputTokensFloor, MaxOutputTokensCeiling)
    //
    // CharsPerToken is measured, not guessed. Two live calls against the running gateway
    // (127.0.0.1:20128, cfp/qwen/qwen3-235b-a22b, max_tokens 4000, finish_reason "stop"):
    //   * JSON draft, 1 684 characters / 525 completion tokens -> 3.21 chars/token (ASCII envelope
    //     and escapes inflate the character count);
    //   * pure Russian prose, 2 950 characters of which 2 467 are Cyrillic, / 883 tokens ->
    //     3.34 chars/token over the whole answer and 2.79 chars/token counting Cyrillic only.
    //   2.5 is the planning ratio: below the measured worst case, so an ordinary answer is covered
    //   even when the model answers with more Latin product names than the sample did.
    //
    // EnvelopeChars is the non-body half of the draft contract: three headline variants (40-90
    // characters each), title, lead, summary, category, up to 5 tags, the verbatim facts_used lines
    // and every JSON key, brace and escape. 1 500 characters is generous for all of that together.
    //
    // TokenHeadroom covers the gap between "characters the model emits" and "tokens the tokenizer
    // counts", plus a model asked for a range that lands on its top end: without it the answer ends
    // in finish_reason "length" and the truncated JSON is discarded.
    //
    // The clamps: the floor is the pre-existing configured budget, so this never makes a request
    // SMALLER than the engine did before, and the ceiling keeps a hostile or degenerate source length
    // from asking a 32k-context model for an unbounded answer.
    public const double CharsPerToken = 2.5;
    public const int EnvelopeChars = 1_500;
    public const double TokenHeadroom = 1.25;
    public const int MinOutputTokensFloor = 900;
    public const int MaxOutputTokensCeiling = 8_000;

    /// <summary>The output-token budget that actually holds the body <see cref="MinBodyCharsFor"/>
    /// demands, plus the headline/lead/envelope and 25 % headroom. Same source length in, same
    /// budget the length check will be applied against — see the arithmetic above.</summary>
    public static int MaxTokensFor(int? sourceChars)
    {
        var bodyBar = MinBodyCharsFor(sourceChars);
        // LengthRule() asks for "bar .. bar*1.5"; budget the top of the range.
        var bodyChars = (int)Math.Round(bodyBar * 1.5);
        var tokens = Math.Ceiling(bodyChars / CharsPerToken)
                   + Math.Ceiling(EnvelopeChars / CharsPerToken);
        return Math.Clamp((int)Math.Ceiling(tokens * TokenHeadroom),
            MinOutputTokensFloor, MaxOutputTokensCeiling);
    }

    /// <summary>AI/editor boilerplate (section 18). Matched case-insensitively as a phrase.</summary>
    private static readonly string[] Boilerplate =
    [
        "компания сообщила о том", "компания объявила о том", "стало известно о том", "стало известно,",
        "официально сообщается", "официально объявлено", "как сообщается в", "в рамках данного",
        "в рамках этого события", "в данной статье", "в этой статье", "данный материал", "данная статья",
        "на текущий момент", "на сегодняшний день", "стоит отметить", "следует отметить",
        "it is worth noting", "as an ai", "i cannot", "i can't", "here is the rewritten",
        "это не просто", "не просто новость", "по всем фронтам", "в корне измени"
    ];

    /// <summary>Sensational words that are only acceptable with a factual basis in the text.</summary>
    private static readonly string[] ClickbaitWords =
    [
        "шок", "скандал", "сенсация", "разгром", "уничтож", "провал", "катастроф", "беспрецедент",
        "революц", "переворот", "ужас", "кошмар", "невероятн", "шокирующ", "взрыв", "взрывной",
        "легендарн", "тайна", "запрещ", "отмен", "всё изменит", "изменит всё", "последний шанс"
    ];

    private static readonly Regex SentenceSplit =
        new(@"(?<=[.!?…])\s+", RegexOptions.Compiled);
    /// <summary>Word/number runs, used for the word-for-word overlap measurement against the source.</summary>
    private static readonly Regex WordToken =
        new(@"\p{L}[\p{L}\p{N}]*|\p{N}+", RegexOptions.Compiled);
    private static readonly Regex Parens = new(@"\([^()]{0,80}\)", RegexOptions.Compiled);
    /// <summary>Tech acronyms transliterated into Cyrillic. The editor keeps product and platform names
    /// in their original spelling, and a Russian rendering of them ("ммо", "фпс", "гпу") is both a
    /// style break and a tell that the text was machine-mangled. Standalone lowercase words only, so
    /// legitimate Russian words that merely contain the letters ("вр", "лор", "пс") are not matched.</summary>
    private static readonly Regex CyrillicTransliteration =
        new(@"\b(?:ммо|длс|фпс|гпу|цпу|юи|апи|бпс|тпс|спс|халлоу|геймдев|фпси|пк|мп|мк|ссд|озу|имп|тб|дсд|кп|игп|ссд)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
    /// <summary>
    /// The same word twice in a row is a dropped word or a stuck repetition. Two letters is enough:
    /// "и и", "в в", "не не" never appear in finished Russian, while longer limits miss them.
    /// </summary>
    private static readonly Regex Stutter =
        new(@"\b(\p{L}{2,})(\s+\1\b)+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex FactEvidence = new(@"\d|[€$₽]|\b(?:fps|гб|гби|мби|тб|мгц|ггц|вт|ч|%|x)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Quoted speech, which is the only legitimate place for somebody else's "я"/"my".
    /// Stripped before the narrator check so a real quote from a developer or a player is not
    /// mistaken for an invented author.</summary>
    private static readonly Regex Quoted = new(@"«[^»]{0,600}»|""[^""]{0,600}""", RegexOptions.Compiled);

    /// <summary>First-person narration. A news item has no narrator, so every one of these is an
    /// invented speaker with an invented experience — the model copied the source author's voice
    /// ("это мой любимый герой", "почему не могу оторваться", "я адаптировал портрет") and the
    /// material then read as a personal story of Webezida. Editorial "мы/наш" is the outlet's own
    /// voice and stays allowed; only the singular narrator is banned.
    ///
    /// Two hard-won constraints on the Russian part:
    /// * ONLY unambiguous present-tense 1sg forms are listed ("могу", "думаю", "купил" is NOT
    ///   listed). Russian past-tense masculine 1sg and 3sg are spelled identically ("он смог" =
    ///   "я смог"), and a news item is full of third-person past, so a pattern with those forms
    ///   rejects honest hardware and business news.
    /// * Reflexive and possessive pronouns ("себе", "себя", "свою", "своих") are deliberately absent:
    ///   they are ordinary idiomatic Russian ("ударил на себя", "нарисовал свою карту") and listing
    ///   them turned two perfectly factual posts into QualityFailed.</summary>
    private static readonly Regex FirstPerson = new(
        @"\b(?:я|мне|меня|мной|мною|мо[йяеёюи]|моих|моим|моими|" +
        @"могу|хочу|думаю|играю|вижу|слышу|знаю|читаю|пишу|говорю|работаю|живу|умею|мечтаю|жду|верю|" +
        @"ищу|изучаю|использую|обожаю|люблю|ненавижу|покупаю|ставлю|замечаю|решаю|проверяю|тестирую|" +
        @"пробую|запускаю|добавляю|обновляю|загружаю|устанавливаю|теряю|нахожу|обещаю|повторяю|" +
        @"называю|советую|отвечаю|представляю|помню|понимаю|чувствую|считаю|рекомендую|сравниваю|" +
        @"измеряю|записываю|показываю|выпускаю|поддерживаю|открываю|закрываю|i|i'm|i've|" +
        @"i'll|my|mine|me|myself)\b",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static QualityReport Check(QualityInput input)
    {
        var title = (input.Title ?? "").Trim();
        var lead = (input.Lead ?? "").Trim();
        var body = (input.Body ?? "").Trim();
        var all = title + "\n" + lead + "\n" + body;
        var checks = new List<QualityCheck>
        {
            CheckTitle(title, IsSourceOnly(input) ? "" : input.SourceTitle),
            CheckLead(lead, title),
            CheckBody(body, lead, input.SourceText?.Length, input.SourceBackedExcerpt || IsSourceOnly(input), IsSourceOnly(input)),
            CheckLanguage(input.Language),
            CheckFacts(input.ValidationStatus, input.Facts),
            IsSourceOnly(input) ? CheckSourceOnly(input, lead, body) : CheckAttribution(title, lead, body, input.SourceNames, input.SourceText,
                input.SourceBackedExcerpt, input.Language?.TargetLang),
            CheckGarbage(all, title, body, input.SourceText, IsSourceOnly(input)),
            CheckNarrator(all, input.Language?.TargetLang),
            IsSourceOnly(input) ? CheckSourceOnly(input, lead, body) with { Key = "originality", Label = "Source fidelity" }
                : CheckOriginality(body, input.SourceText, input.SourceBackedExcerpt, input.Language?.TargetLang)
        };
        var passed = checks.Count(c => c.Ok);
        var failures = checks.Where(c => !c.Ok).Select(c => $"{c.Label}: {c.Reason}").ToList();
        var score = (int)Math.Round(100.0 * passed / Math.Max(1, checks.Count));
        return new QualityReport(checks, score, failures);
    }

    private static QualityCheck CheckSourceOnly(QualityInput input, string lead, string body)
    {
        if (string.IsNullOrWhiteSpace(input.SourceText))
            return new("attribution", "Source fidelity", false, "source-only article has no collected source text");
        try
        {
            // The bound headline may differ from the original. Lead selection uses the original
            // source title, supplied separately for this check even though copying it is intentional.
            var expected = DeterministicArticleComposer.Build(input.SourceTitle, input.SourceText);
            if (lead != expected.Lead || body != expected.Body
                || !input.Facts.SequenceEqual(expected.Sentences, StringComparer.Ordinal))
                return new("attribution", "Source fidelity", false, "source-only text or provenance differs from collected source composition");
            return new("attribution", "Source fidelity", true,
                $"{expected.Sentences.Count} complete source sentences; no paraphrase, translation or additional claims");
        }
        catch (InvalidOperationException)
        {
            return new("attribution", "Source fidelity", false, "collected source cannot produce a source-only article");
        }
    }

    private static bool IsSourceOnly(QualityInput input) => input.SourceOnlyArticle
        || string.Equals(input.ValidationStatus, "deterministic-source", StringComparison.OrdinalIgnoreCase);

    private static QualityCheck CheckNarrator(string all, string? targetLanguage)
    {
        var bare = Quoted.Replace(all, " ");
        var target = LangCatalog.Normalize(targetLanguage);
        Match? m = target is "en" or "ru" ? FirstPerson.Match(bare) : null;
        if (m is null || !m.Success)
            return new("narrator", "Own voice", true, "no invented first-person narrator");
        return new("narrator", "Own voice", false,
            "text speaks as a first-person narrator: '" + m.Value + "'");
    }

    /// <summary>How much of the finished body is copied word for word from the source article.
    /// The hard project rule is that the post must be our own material, not a translation or a
    /// copy of somebody else's text: this is the one deterministic measure of that, so the admin
    /// sees a percentage for every item instead of having to trust the model.</summary>
    private static QualityCheck CheckOriginality(string body, string? sourceText, bool sourceBackedExcerpt, string? targetLanguage)
    {
        // FAILS CLOSED. This used to report a PASS with the reason "no source text available to
        // compare", which made section 15 unprovable: the one deterministic measure of "this is our
        // own text, not a translation of somebody else's" silently did nothing on every item whose
        // extraction produced no article, and the admin read a green check that had never been
        // measured. Not measuring uniqueness is not the same as passing it — the text would then be
        // published as our material with nothing behind the claim.
        if (string.IsNullOrWhiteSpace(sourceText) ||
            sourceText.Trim().Length < MinSourceCharsForOriginality)
            return new("originality", "Own text", false,
                "no extracted source article to measure against — originality cannot be proven");
        if (sourceBackedExcerpt)
        {
            if (TryGetBoundedSourceBackedExcerpt(body, sourceText!, targetLanguage, out _, out _))
                return new("originality", "Own text", true,
                    "bounded source-backed excerpt is allowed; the source article is present for provenance");
            return new("originality", "Own text", false,
                "source-backed exception requires the bounded deterministic excerpt shape");
        }
        var src = Shingles(sourceText!, 5);
        var dst = Shingles(body, 5);
        if (dst.Count == 0)
            return new("originality", "Own text", false, "text is too short to compare with the source");
        var hits = dst.Count(src.Contains);
        var pct = (int)Math.Round(100.0 * hits / dst.Count);
        // The verdict is always the measured overlap — MinShingles only qualifies how firmly the
        // measurement can be read. An earlier shape returned an unconditional PASS for a short body,
        // which was the same skip-by-another-name: a sample too small to judge must be labelled a
        // sample too small to judge, not declared clean.
        if ((double)hits / dst.Count >= MaxSourceOverlap)
            return new("originality", "Own text", false,
                $"{pct}% of the text repeats the source word for word — this is a copy, not our material");
        var note = dst.Count < MinShingles
            ? $" ({dst.Count} word groups — a sample too small to read firmly)"
            : "";
        return new("originality", "Own text", true,
            $"{pct}% word-for-word overlap with the source, wording is our own{note}");
    }

    private static HashSet<string> Shingles(string text, int n)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        var words = WordToken.Matches(text).Select(m => m.Value.ToLowerInvariant()).ToList();
        for (var i = 0; i + n <= words.Count; i++)
            set.Add(string.Join(' ', words.GetRange(i, n)));
        return set;
    }

    /// <summary>Protects the source-backed exception from becoming a general originality bypass.
    /// Only the two bodies emitted by NewsPipeline are eligible: a short card with a quoted excerpt
    /// whose opening words can be found in the extracted source. An arbitrary body carrying the
    /// boolean flag fails closed.</summary>
    private static bool TryGetBoundedSourceBackedExcerpt(string body, string sourceText,
        string? targetLanguage, out int excerptStart, out int excerptLength)
    {
        excerptStart = 0;
        excerptLength = 0;
        if (body.Length > MaxSourceBackedBodyChars || string.IsNullOrWhiteSpace(sourceText)) return false;

        var target = LangCatalog.Normalize(targetLanguage);
        var markers = target.Length > 0
            ? SourceExcerptMarkers.Where(x => x.Key == target).Select(x => x.Value)
            : SourceExcerptMarkers.Where(x => x.Key is "en" or "ru").Select(x => x.Value);
        foreach (var (markerText, open, close) in markers)
        {
            var (markerAt, markerLength) = FindExcerptMarker(body, markerText);
            if (markerAt < 0) continue;
            var openAt = body.IndexOf(open, markerAt + markerLength);
            var closeAt = body.LastIndexOf(close);
            if (openAt < 0 || closeAt <= openAt) continue;

            var rawStart = openAt + 1;
            var rawExcerpt = body[rawStart..closeAt];
            var excerpt = rawExcerpt.Trim();
            if (excerpt.Length < 25 || excerpt.Length > 360) continue;
            var words = WordToken.Matches(excerpt).Select(m => m.Value.ToLowerInvariant()).ToArray();
            if (words.Length < 4) continue;

            // Truncate() may end the excerpt with an ellipsis or a partial final word. Checking the
            // first eight words proves that the quote starts in the fetched source without requiring
            // the truncated tail to be a complete token.
            var probe = string.Join(' ', words.Take(Math.Min(8, words.Length)));
            if (Norm(sourceText).Contains(probe, StringComparison.Ordinal))
            {
                excerptStart = rawStart + rawExcerpt.IndexOf(excerpt, StringComparison.Ordinal);
                excerptLength = excerpt.Length;
                return true;
            }
        }

        return false;
    }

    private static QualityCheck CheckTitle(string title, string sourceTitle)
    {
        if (title.Length == 0) return new("title", "Title", false, "title is empty");
        if (title.Length > MaxTitleChars)
            return new("title", "Title", false, $"title is too long ({title.Length} chars, max {MaxTitleChars})");
        if (title.Length < MinTitleChars)
            return new("title", "Title", false, $"title is too short ({title.Length} chars)");
        if (!string.IsNullOrWhiteSpace(sourceTitle) &&
            TextUtil.NormalizeTitle(title) == TextUtil.NormalizeTitle(sourceTitle))
            return new("title", "Title", false, "title is only the source title");
        return new("title", "Title", true, "specific headline, correct length");
    }

    private static QualityCheck CheckLead(string lead, string title)
    {
        if (lead.Length == 0) return new("lead", "Lead", false, "lead is empty");
        if (lead.Length < MinLeadChars)
            return new("lead", "Lead", false, $"lead is too short ({lead.Length} chars)");
        if (lead.Length > MaxLeadChars)
            return new("lead", "Lead", false, $"lead is too long ({lead.Length} chars)");
        if (!string.IsNullOrWhiteSpace(title))
        {
            var sim = TextUtil.TitleSimilarity(title, lead);
            if (sim >= MaxLeadTitleSimilarity)
                return new("lead", "Lead", false, $"lead repeats the title (similarity {sim:P0})");
            if (Same(lead, title))
                return new("lead", "Lead", false, "lead repeats the title verbatim");
        }
        return new("lead", "Lead", true, "adds information instead of restating the title");
    }

    private static QualityCheck CheckBody(string body, string lead, int? sourceChars, bool sourceBackedExcerpt, bool sourceOnlyArticle)
    {
        if (body.Length == 0) return new("body", "Body", false, "body is empty");
        var thin = IsSourceThin(sourceChars);
        var tier = sourceBackedExcerpt ? "source-backed card" : thin ? "source-thin tier" : "substantive tier";
        var minBodyChars = sourceBackedExcerpt ? MinBodyCharsFloor : MinBodyCharsFor(sourceChars);
        if (body.Length < minBodyChars)
            return new("body", "Body", false,
                $"body is too short for the source it came from ({body.Length} chars, needs {minBodyChars}, {tier})");
        var sentences = sourceOnlyArticle
            ? FactExtractor.SplitSentences(body).Select(x => x.Trim()).Where(x => x.Length > 0).ToList()
            : Sentences(body);
        if (sentences.Count < MinBodySentences)
            return new("body", "Body", false, $"body has only {sentences.Count} sentence(s)");
        var dupes = sentences.GroupBy(Norm, StringComparer.Ordinal)
            .Where(g => g.Count() >= 3)
            .Select(g => g.Key)
            .ToList();
        if (dupes.Count > 0)
            return new("body", "Body", false, "three identical sentences: " + TextUtil.Truncate(dupes[0], 60));
        if (!string.IsNullOrWhiteSpace(lead))
        {
            var first = sentences[0];
            if (Same(first, lead))
                return new("body", "Body", false, "body starts with a verbatim copy of the lead");
            var sim = TextUtil.TitleSimilarity(lead, first);
            if (sim >= MaxBodyLeadSimilarity)
                return new("body", "Body", false, $"body restates the lead (similarity {sim:P0})");
        }
        return new("body", "Body", true,
            $"{body.Length} chars (bar for this source: {minBodyChars}, {tier}), " +
            $"{sentences.Count} distinct sentences, lead not restated");
    }

    private static QualityCheck CheckLanguage(TranslationGateResult? gate)
    {
        if (gate == null)
            return new("language", "Language", false, "no per-field Russian gate result was recorded");
        // FIX A: this PASS text used to hardcode "Russian", so a draft written in English for an
        // "en" target was reported to the operator as Russian - the same wrong-language defect one
        // layer down, this time in the report rather than in the verdict. The gate result carries the
        // target it actually validated against (TranslationGateResult.TargetLang).
        if (gate.Ok) return new("language", "Language", true,
            "title, lead and body are " + LangCatalog.Profile(gate.TargetLang).DisplayName);
        return new("language", "Language", false, gate.Reason.Length == 0 ? "language gate failed" : gate.Reason);
    }

    private static QualityCheck CheckFacts(string validationStatus, IReadOnlyCollection<string> facts)
    {
        var status = (validationStatus ?? "").Trim().ToLowerInvariant();
        if (status == "number-mismatch")
            return new("facts", "Facts", false, "numbers in the text are not confirmed by the material");
        if (facts.Count == 0)
            return new("facts", "Facts", false, "no verified facts are attached to this draft");
        if (status.Length == 0)
            return new("facts", "Facts", false, "draft was never fact-validated");
        return new("facts", "Facts", true, status == "ok"
            ? $"{facts.Count} verified facts, no number mismatch"
            : $"{facts.Count} verified facts ({status})");
    }

    private static QualityCheck CheckAttribution(string title, string lead, string body,
        IReadOnlyCollection<string> names, string? sourceText, bool sourceBackedExcerpt,
        string? targetLanguage)
    {
        if (ContainsKnownSourceName(title + "\n" + lead, names)
            || ContainsAttribution(title + "\n" + lead, names))
            return new("attribution", "No attribution", false, "text still points at the source material (title or lead)");

        if (sourceBackedExcerpt && !string.IsNullOrWhiteSpace(sourceText)
            && TryGetBoundedSourceBackedExcerpt(body, sourceText, targetLanguage, out var excerptStart, out var excerptLength))
        {
            var outsidePrefix = body[..excerptStart];
            var outsideSuffix = body[(excerptStart + excerptLength)..];
            var target = LangCatalog.Normalize(targetLanguage);
            if (SourceExcerptMarkers.TryGetValue(target, out var marker))
            {
                var (markerAt, markerLength) = FindExcerptMarker(outsidePrefix, marker.Marker);
                if (markerAt >= 0) outsidePrefix = outsidePrefix.Remove(markerAt, markerLength);
            }

            var outsideExcerpt = outsidePrefix + "\n" + outsideSuffix;
            if (ContainsAttribution(outsideExcerpt, names))
                return new("attribution", "No attribution", false, "text still points at the source material (body outside verified excerpt)");
        }
        else if (ContainsAttribution(body, names))
        {
            return new("attribution", "No attribution", false, "text still points at the source material (unverified body)");
        }
        return new("attribution", "No attribution", true, "no source, author or URL in the text");
    }

    private static bool ContainsAttribution(string text, IReadOnlyCollection<string> names)
    {
        var cleaned = AttributionSanitizer.Clean(text, names);
        return !string.Equals(NormalizeSanitizerFormatting(cleaned), NormalizeSanitizerFormatting(text),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeSanitizerFormatting(string text)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        return string.Join('\n', lines.Select(line =>
        {
            var normalized = Regex.Replace(line.Trim(), @"[ \t]+([,.;:!?%\)])", "$1");
            normalized = Regex.Replace(normalized, @"([\(])[ \t]+", "$1");
            return Regex.Replace(normalized, @"[ \t]{2,}", " ");
        }));
    }

    private static (int Index, int Length) FindExcerptMarker(string text, string marker)
    {
        var index = text.IndexOf(marker, StringComparison.Ordinal);
        if (index >= 0) return (index, marker.Length);

        var normalized = NormalizeExcerptMarker(marker);
        if (normalized == marker) return (-1, 0);
        index = text.IndexOf(normalized, StringComparison.Ordinal);
        return index < 0 ? (-1, 0) : (index, normalized.Length);
    }

    private static string NormalizeExcerptMarker(string marker) =>
        Regex.Replace(marker, @"[ \t]+([:;!?])", "$1");

    private static bool ContainsKnownSourceName(string text, IReadOnlyCollection<string> names)
    {
        return names.Where(n => !string.IsNullOrWhiteSpace(n)).Any(name =>
            Regex.IsMatch(text, @"(?<![\p{L}\p{N}])" + Regex.Escape(name) + @"(?![\p{L}\p{N}])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }

    /// <summary>
    /// Whether the SOURCE itself contains <paramref name="token"/> as a standalone word,
    /// case-insensitively. Word-bounded on purpose: "мк" must match "МК 108" but must NOT match
    /// inside a longer Russian word, or the Ruling-2 exemption would swallow real transliterations.
    /// </summary>
    public static bool SourceContainsToken(string? sourceText, string token)
    {
        if (string.IsNullOrWhiteSpace(sourceText) || string.IsNullOrWhiteSpace(token)) return false;
        try
        {
            return System.Text.RegularExpressions.Regex.IsMatch(
                sourceText,
                @"\b" + System.Text.RegularExpressions.Regex.Escape(token) + @"\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase,
                TimeSpan.FromMilliseconds(250));
        }
        catch (System.ArgumentException) { return false; }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return false; }
    }

    private static QualityCheck CheckGarbage(string all, string title, string body, string? sourceText = null, bool sourceOnlyArticle = false)
    {
        if (NewsPublicationText.ContainsScaffolding(all))
            return new("garbage", "No garbage", false, "internal newsroom scaffolding is not publication content");
        if (sourceOnlyArticle)
            return new("garbage", "No garbage", true, "source-only copy-edit contains no newsroom scaffolding; the source-fidelity gate checks every sentence");
        var low = all.ToLowerInvariant();
        foreach (var b in Boilerplate)
            if (low.Contains(b, StringComparison.Ordinal))
                return new("garbage", "No garbage", false, "boilerplate phrase: " + b);
        var tr = CyrillicTransliteration.Match(low);
        // A token the SOURCE itself writes is not a transliteration the editor invented - it is the
        // source's own spelling, reproduced. Measured 2026-10-03 on row 655 (RU): warthunder.com
        // writes "пушками МК 108", the draft reproduced "МК 108" verbatim, and this check failed the
        // whole row with "tech acronym transliterated into Cyrillic: 'мк'" - score 89, and the row's
        // only failing check. The check is right about the STYLE and wrong about the CAUSE: it cannot
        // tell an editor's transliteration from a faithful copy, so it punished fidelity.
        //
        // The exemption is deliberately narrow: the token must appear in the source on a WORD
        // boundary, case-insensitively. A token absent from the source is still flagged, which is the
        // whole point of the check and is proven separately (see the report's Ruling-2 evidence).
        if (tr.Success && !SourceContainsToken(sourceText, tr.Value))
            return new("garbage", "No garbage", false,
                "tech acronym transliterated into Cyrillic: '" + tr.Value + "' — keep " +
                "the original spelling (MMO, DLC, FPS, GPU, CPU, UI, API)");
        var st = Stutter.Match(low);
        if (st.Success)
            return new("garbage", "No garbage", false, "word repeated in a row: '" + st.Value + "'");
        var parens = Parens.Matches(body).Count;
        if (parens > MaxParens)
            return new("garbage", "No garbage", false, $"too many parentheses ({parens}, max {MaxParens})");
        var bangs = body.Count(c => c == '!');
        if (bangs > MaxExclamations)
            return new("garbage", "No garbage", false, $"excessive exclamation marks ({bangs})");
        // Clickbait is a headline disease: sensational WORDS only matter where the reader decides
        // to click. Scanning the body too punished honest prose ("Oblivion шокирующе скучна"),
        // so the words are checked in the title — and only when the material supports no number.
        var titleLow = title.ToLowerInvariant();
        foreach (var w in ClickbaitWords)
        {
            if (!titleLow.Contains(w, StringComparison.Ordinal)) continue;
            if (!FactEvidence.IsMatch(all))
                return new("garbage", "No garbage", false,
                    "sensational headline without a factual basis: " + w);
        }
        return new("garbage", "No garbage", true, "no boilerplate, clickbait or punctuation noise");
    }

    private static List<string> Sentences(string body) =>
        SentenceSplit.Split(body)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .ToList();

    private static string Norm(string s) =>
        Regex.Replace((s ?? "").ToLowerInvariant(), @"[^\p{L}\p{N}]+", " ").Trim();

    private static bool Same(string a, string b) => Norm(a) == Norm(b);
}
