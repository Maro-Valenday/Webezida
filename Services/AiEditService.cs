using System.Text.Json;
using System.Text.RegularExpressions;
using Webezida.Models;

namespace Webezida.Services;

/// <summary>AI content editor operations (TASK.md section 13). Ids are the stable API contract;
/// labels are what the admin UI shows.</summary>
public static class AiEditOperations
{
    public const string Improve = "improve";
    public const string Shorten = "shorten";
    public const string Expand = "expand";
    public const string Rewrite = "rewrite";
    public const string Translate = "translate";
    public const string FixTitle = "fixTitle";
    public const string AltTitle = "altTitle";
    public const string TitleOptions = "titleOptions";
    public const string Summary = "summary";
    public const string Tags = "tags";
    public const string Simplify = "simplify";
    public const string Technical = "technical";
    public const string Conversational = "conversational";
    public const string RemoveRepetition = "removeRepetition";
    public const string FactCheck = "factCheck";

    public static readonly (string Id, string Label)[] All =
    [
        (Improve, "Улучшить"),
        (Rewrite, "Переписать"),
        (Shorten, "Сократить"),
        (Expand, "Расширить"),
        (Simplify, "Упростить"),
        (Technical, "Более технично"),
        (Conversational, "Более разговорно"),
        (RemoveRepetition, "Убрать повторы"),
        (FixTitle, "Исправить заголовок"),
        (AltTitle, "Альтернативный заголовок"),
        (TitleOptions, "3 варианта заголовка"),
        (Summary, "Сгенерировать summary"),
        (Tags, "Сгенерировать теги"),
        (Translate, "Перевести на русский"),
        (FactCheck, "Fact Check"),
    ];

    /// <summary>Operations that return an editable text preview (everything except factCheck).</summary>
    public static bool IsTextOperation(string? id) =>
        !string.IsNullOrWhiteSpace(id) && All.Any(x => x.Id == id) && id != FactCheck;

    public static string Label(string? id) =>
        All.FirstOrDefault(x => x.Id == id).Label ?? (id ?? "");
}
public record AiEditPreview(
    bool Ok,
    string Operation,
    string Title,
    string Lead,
    string Body,
    string Tags,
    string Model,
    string? Note,
    string? Error,
    /// <summary>TASK.md section 3: headline options produced by the titleOptions operation.
    /// Choosing one in the UI is a database write, never another LLM call.</summary>
    string[]? TitleVariants = null);

public record FactCheckWarning(string Kind, string Severity, string Claim, string Note, string Source);

public record FactCheckReport(
    DateTime At,
    string Model,
    bool LlmUsed,
    int WarningCount,
    List<FactCheckWarning> Warnings,
    string Disclaimer);

/// <summary>Generate → Preview → Accept → Reject editor over the configured LLM gateway.
///
/// Nothing here writes to the database: a preview is text for the operator to inspect. Accepting
/// is an explicit API call that stores a new GeneratedPost version (the active draft is never
/// overwritten in place, so any version can be restored).
///
/// Fact check is advisory: it reports suspicious claims, changed numbers/dates/model names and
/// unsupported statements. It is not a truth oracle (TASK.md section 15).</summary>
public class AiEditService
{
    private static string SystemFor(DomainProfile? profile) => "Ты редактор игрового/технологического издания Webezida. " +
        "Работаешь ТОЛЬКО с переданными данными. " +
        "СТИЛЬ: живые короткие предложения, естественный человеческий ритм, никакого канцелярита, " +
        "никаких шаблонных оборотов и ощущения машинного перевода. " +
        "СТРОГО ЗАПРЕЩЕНО: добавлять факты, числа, даты, цитаты, версии, названия или события, которых нет в исходных данных. " +
        "СТРОГО ЗАПРЕЩЕНО: дословно копировать исходную статью. " +
        "СТРОГО ЗАПРЕЩЕНО: писать от первого лица и выдавать чужой опыт или чужую позицию за нашу. " +
        "Никаких «я», «мне», «мой», «я попробовал», «я считаю», «по моему мнению» — только третье лицо " +
        "или безличная форма («по мнению разработчиков», «в сообществе считают»). Редакционное «мы/наш» допустимо. " +
        "Сохраняй числа, даты, модели железа, версии игр и имена сущностей без искажений. " +
        "Технические названия и названия игр сохраняй в их корректном оригинальном написании. " +
        AttributionSanitizer.PromptRule + " " +
        "Без кликбейта, без выдуманных оценок, сенсаций и цитат. " +
        "Контраст, неожиданный факт, число или сравнение можно использовать ТОЛЬКО если это следует из материала. " +
        StyleBanList + " " +
        LanguageValidator.RussianRuleFor(profile) + " " +
        "Отвечай СТРОГО валидным JSON без markdown-обёртки и без пояснений.";

    /// <summary>TASK.md sections 1/18: the exact phrases the editor must never produce. Mirrors the
    /// generation prompt so a manual AI edit cannot undo the style contract, and the deterministic
    /// <see cref="ContentQualityGate"/> still fails the text if one of them slips through.</summary>
    private const string StyleBanList =
        "ЗАПРЕЩЕНОЕ (не пиши так): «Компания сообщила о том, что…», «Компания объявила о том, что…», " +
        "«Стало известно о том, что…», «В рамках данного события…», «На текущий момент…», " +
        "«Стоит отметить…», «В данной статье мы расскажем…», «As an AI…», " +
        "«это не просто новость», «по всем фронтам», «в корне измени…», " +
        "«я попробовал…», «мне больше всего понравилось…», «мой любимый…». " +
        "Не повторяй одно и то же предложение три раза и не набивай текст скобками и восклицаниями.";

    private const string Disclaimer =
        "Предупреждения — подсказка рецензента, а не приговор. Проверяйте по оригиналу.";

    private const string ShapeHint =
        "Верни JSON: {\"title\": \"...\", \"lead\": \"1-2 предложения\", \"body\": \"текст поста\", " +
        "\"tags\": [\"до 5 строчных тегов через запятую в массиве\"]}. " +
        "Поля, которые не меняются в этом задании, верни ТОЧНО как в исходном варианте.";

    private readonly LlmGatewayChain _chain;
    private readonly IPromptBudgetService _budget;
    private readonly DomainProfileRegistry _profiles;
    private readonly ILogger<AiEditService> _log;

    public AiEditService(LlmGatewayChain chain, IPromptBudgetService budget, DomainProfileRegistry profiles, ILogger<AiEditService> log)
    {
        _chain = chain; _budget = budget; _profiles = profiles; _log = log;
    }

    /// <summary>An edit must keep the vocabulary the item was generated with, so the prompt is built
    /// from the profile stored on the item. An item ingested before profiles existed, or one whose
    /// profile has since been removed from configuration, falls back to the configured default
    /// instead of failing the edit.</summary>
    private DomainProfile ProfileFor(NewsItem item) =>
        _profiles.TryGet(item.DomainProfileId, out var profile) ? profile : _profiles.Default;

    /// <summary>Text an edit should operate on when it is NOT yet the item's stored draft.
    ///
    /// WHY THIS EXISTS: the automatic shorten runs inside the generate pass, BEFORE the new draft is
    /// written to <c>item.Generated*</c> (the GeneratedPost row is built later in that same pass).
    /// Reading the draft off the item therefore fell through to <c>ExtractedText</c>, so the editor was
    /// handed the raw source article instead of the text it was asked to shorten, and the "did it
    /// actually get shorter" check then compared a summary of the SOURCE against the length of the
    /// DRAFT - which rejected almost every real draft. Callers that edit an already-stored draft keep
    /// the item-based behaviour by passing null.</summary>
    public sealed record AiEditText(string? Title, string? Lead, string? Body);

    public async Task<AiEditPreview> PreviewAsync(
        NewsItem item, string operation, string? instruction, CancellationToken ct,
        AiEditText? text = null)
    {
        if (!AiEditOperations.IsTextOperation(operation))
            return Fail(operation, "unknown or non-text operation");

        // Deterministic net: neither the current draft nor the model's answer may carry attribution
        // into the accepted version, whatever the operation was (TASK.md).
        var names = SourceNames(item);
        var title = AttributionSanitizer.Clean(text?.Title ?? item.GeneratedTitle ?? item.Title ?? "", names);
        var lead = AttributionSanitizer.Clean(text?.Lead ?? item.GeneratedLead ?? "", names);
        var body = AttributionSanitizer.Clean(text?.Body ?? item.GeneratedBody ?? item.ExtractedText ?? "", names);
        var tags = (item.Tags ?? "").Trim();
        if (string.IsNullOrWhiteSpace(body))
            return Fail(operation, "nothing to edit: generate a draft first");

        // Translate is a no-op when the material is already Russian — do not burn a gateway call.
        if (operation == AiEditOperations.Translate && IsRussian(body))
            return new AiEditPreview(true, operation, title, lead, body, tags, "noop",
                "Материал уже на русском — перевод не требуется.", null);

        var (facts, src) = SourceContext(item);
        var task = TaskText(operation, instruction);
        // The outlet is never named: every operation (rewrite, improve, translate, summary) must
        // produce text that reads as an original Webezida item, so naming the source here would
        // invite the model to attribute the post (TASK.md).
        var user = $"ОПЕРАЦИЯ: {task}\n\n" +
            (string.IsNullOrWhiteSpace(instruction) ? "" : $"ДОПОЛНИТЕЛЬНАЯ УКАЗОВКА: {TextUtil.Truncate(instruction.Trim(), 300)}\n\n") +
            $"ТЕКУЩИЙ ВАРИАНТ (его нужно обработать):\n" +
            $"Заголовок: {TextUtil.Truncate(title, 200)}\nЛид: {TextUtil.Truncate(lead, 400)}\nТекст:\n{TextUtil.Truncate(body, 2200)}\n\n" +
            $"ПРОВЕРЕННЫЕ ФАКТЫ ИЗ МАТЕРИАЛА (не выдумывай ничего сверх них):\n{facts}\n\n" +
            $"КОМПАКТНЫЙ КОНТЕКСТ МАТЕРИАЛА (не копируй дословно):\n{src}\n\n" +
            $"{AttributionSanitizer.PromptRule}\n\n{ShapeHint}";

        // Same centralized budget as Generate (spec section 4): the editor can never send an
        // over-budget request, so Rewrite cannot fail with 6000 while Generate works.
        var (fitSystem, fitUser, budget) = _budget.Fit(SystemFor(ProfileFor(item)), user, "ai-edit:" + operation,
            operation: "ai-" + operation, sourceChars: src.Length, factsChars: facts.Length);
        if (!budget.Sent)
            return Fail(operation, $"prompt too long: {budget.FinalInputChars} chars exceeds hard max {budget.HardMax}");

        // titleOptions asks the model for a headline set and leaves the text as it is: it works on the
        // draft when there is one and on the material when there is not, so it must not be blocked
        // by the "nothing to edit" check above.
        if (operation == AiEditOperations.TitleOptions && string.IsNullOrWhiteSpace(body))
            return Fail(operation, "nothing to work with: generate a draft or fetch the material first");

        var (ok, raw, model, err) = await _chain.CompleteAsync(fitSystem, fitUser, 1100, ct, "ai-" + operation);
        if (!ok)
        {
            _log.LogWarning("AI edit {Op} #{Id} failed: {Err}", operation, item.Id, TextUtil.Truncate(err, 300));
            return Fail(operation, err.Length == 0 ? "gateway unavailable" : err);
        }

        var parts = ReadParts(raw);
        // A non-JSON answer is still usable as plain body text (free models often ignore the shape).
        if (parts == null)
        {
            var plain = StripFences(raw);
            if (string.IsNullOrWhiteSpace(plain))
                return Fail(operation, "gateway returned empty text");
            parts = new Parts(title, lead, plain, tags, []);
        }

        // spec section 6: a clearly English result is not a success — one corrective retry, then fail
        if (NeedsRussian(operation) && LanguageValidator.IsClearlyEnglish(parts.Body))
        {
            _log.LogWarning("AI edit {Op} #{Id}: language validation failed ({Desc})", operation, item.Id,
                LanguageValidator.Describe(parts.Body));
            var corrected = await LanguageCorrectionAsync(parts, ct);
            if (corrected == null)
                return Fail(operation, $"language validation failed: result is not Russian ({LanguageValidator.Describe(parts.Body)})");
            parts = corrected;
            if (LanguageValidator.IsClearlyEnglish(parts.Body))
                return Fail(operation, $"language validation failed after retry: result is still not Russian ({LanguageValidator.Describe(parts.Body)})");
        }

        return new AiEditPreview(true, operation,
            Clip(AttributionSanitizer.Clean(parts.Title, names), title, 500),
            Clip(AttributionSanitizer.Clean(parts.Lead, names), lead, 2000),
            Clip(AttributionSanitizer.Clean(parts.Body, names), body, 12000),
            Clip(parts.Tags, tags, 512), model, null, null,
            // headline options: cleaned and de-duplicated exactly like the generation path
            parts.Titles.Where(v => !string.IsNullOrWhiteSpace(v))
                .Select(v => TextUtil.Truncate(AttributionSanitizer.Clean(v, names).Trim(), 200))
                .Where(v => v.Length >= 8)
                .Distinct(StringComparer.Ordinal)
                .Take(3)
                .ToArray() is { Length: > 0 } opt ? opt : null);
    }

    /// <summary>Outlet names that must never appear in the published text: this item's own source,
    /// the sources merged into it, and the host of its canonical URL.</summary>
    public static string[] SourceNames(NewsItem item) =>
        AttributionSanitizer.NamesFor(
            new[] { item.SourceName }.Concat(item.LinkedSources.Select(s => s.SourceName)),
            item.CanonicalUrl);

    /// <summary>Fact check is a diagnostic, so its answer language does not matter; text operations must be Russian.</summary>
    private static bool NeedsRussian(string op) => op != AiEditOperations.FactCheck;

    private async Task<Parts?> LanguageCorrectionAsync(Parts parts, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            title = parts.Title, lead = parts.Lead, body = parts.Body, tags = parts.Tags
        });
        var instruction = LanguageValidator.CorrectiveInstruction + "\n" + ShapeHint
            + "\nResult to rewrite:\n" + TextUtil.Truncate(payload, 2000);
        var (fitSystem, fitUser, budget) = _budget.Fit(null, instruction, "ai-edit-language",
            operation: "ai-language-retry");
        if (!budget.Sent) return null;
        var (ok, raw, _, err) = await _chain.CompleteAsync(fitSystem, fitUser, 900, ct, "ai-language-retry");
        if (!ok)
        {
            _log.LogWarning("AI edit language retry failed: {Err}", TextUtil.Truncate(err, 200));
            return null;
        }
        var fixed2 = ReadParts(raw);
        if (fixed2 != null) return fixed2;
        var plain = StripFences(raw);
        return string.IsNullOrWhiteSpace(plain) ? null
            : new Parts(parts.Title, parts.Lead, plain, parts.Tags, parts.Titles);
    }

    public async Task<FactCheckReport> FactCheckAsync(NewsItem item, CancellationToken ct)
    {
        var draft = ((item.GeneratedTitle ?? "") + "\n" + (item.GeneratedLead ?? "") + "\n" + (item.GeneratedBody ?? "")).Trim();
        var source = ((item.Title ?? "") + "\n" + (item.ExtractedText ?? "")).Trim();
        var warnings = new List<FactCheckWarning>();
        warnings.AddRange(HeuristicWarnings(source, draft));

        var (facts, src) = SourceContext(item, 1800);
        var user = $"ПРОВЕРЬ СГЕНЕРИРОВАННЫЙ МАТЕРИАЛ НА ПОДДЕРЖКУ ИСТОЧНИКОМ.\n\n" +
            $"КОМПАКТНЫЙ КОНТЕКСТ ИСТОЧНИКА:\n{src}\n\n" +
            $"ПРОВЕРЕННЫЕ ФАКТЫ:\n{facts}\n\n" +
            $"СГЕНЕРИРОВАННЫЙ МАТЕРИАЛ:\n{TextUtil.Truncate(draft, 2400)}\n\n" +
            "Найди: числа, которых нет в источнике; изменённые числа; изменённые даты; " +
            "неверные названия моделей/версий; утверждения без поддержки в источнике; прямые цитаты, которых нет в источнике.\n" +
            "Если материал точен — верни пустой массив warnings. Не выдумывай замечания.\n" +
            "Верни JSON: {\"warnings\": [{\"kind\": \"number|date|model|quote|unsupported\", " +
            "\"severity\": \"high|medium|low\", \"claim\": \"фрагмент из материала\", \"note\": \"почему сомнительно\"}]}";

        var (fcSystem, fcUser, fcBudget) = _budget.Fit(SystemFor(ProfileFor(item)), user, "fact-check",
            operation: "fact-check", sourceChars: src.Length, factsChars: facts.Length);
        if (!fcBudget.Sent)
            return new FactCheckReport(DateTime.UtcNow, "none", false, warnings.Count, warnings, Disclaimer);

        var (ok, raw, model, err) = await _chain.CompleteAsync(fcSystem, fcUser, 1100, ct, "fact-check");
        if (ok)
        {
            foreach (var w in ReadWarnings(raw))
                warnings.Add(new FactCheckWarning(w.Kind, w.Severity, Clip(w.Claim, "", 300), w.Note, "llm"));
        }
        else
        {
            _log.LogInformation("Fact check #{Id}: LLM unavailable ({Err}), heuristic-only report", item.Id,
                TextUtil.Truncate(err, 200));
            model = "heuristic-only";
        }

        var deduped = warnings
            .Where(w => !string.IsNullOrWhiteSpace(w.Claim) || !string.IsNullOrWhiteSpace(w.Note))
            .GroupBy(w => (w.Claim.Trim().ToLowerInvariant(), w.Kind))
            .Select(g => g.First())
            .OrderByDescending(w => w.Severity == "high" ? 2 : w.Severity == "medium" ? 1 : 0)
            .ToList();

        return new FactCheckReport(DateTime.UtcNow, ok ? model : "heuristic-only", ok, deduped.Count, deduped,
            Disclaimer);
    }

    /// <summary>Deterministic layer: numbers / model names / dates in the draft that the source
    /// does not contain. Runs with no LLM at all, so it is always available.</summary>
    public static List<FactCheckWarning> HeuristicWarnings(string source, string draft)
    {
        var res = new List<FactCheckWarning>();
        var srcNums = Numbers(source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var n in Numbers(draft).Distinct(StringComparer.OrdinalIgnoreCase))
            if (!srcNums.Contains(n))
                res.Add(new FactCheckWarning("number", "high", n,
                    "Число есть в материале, но не найдено в исходном тексте", "heuristic"));

        var srcModels = ModelTokens(source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var m in ModelTokens(draft).Distinct(StringComparer.OrdinalIgnoreCase))
            if (!srcModels.Contains(m))
                res.Add(new FactCheckWarning("model", "high", m,
                    "Модель/версия не найдена в исходном тексте", "heuristic"));

        var srcDates = DateTokens(source).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var d in DateTokens(draft).Distinct(StringComparer.OrdinalIgnoreCase))
            if (!srcDates.Contains(d))
                res.Add(new FactCheckWarning("date", "medium", d,
                    "Дата есть в материале, но не найдена в исходном тексте", "heuristic"));
        return res;
    }

    private static IEnumerable<string> Numbers(string s) => Regex.Matches(s ?? "", @"\d+(?:[.,]\d+)?%?")
        .Select(m => m.Value.Replace(",", ".").Replace(" ", ""));

    private static IEnumerable<string> ModelTokens(string s) => Regex.Matches(
        s ?? "", @"\b(?:RTX|RX|Ryzen|Core|Arc|GTX|PS[45]|Xbox\s?Series)\s?-?\d{2,5}\b|\bv?\d+\.\d+(?:\.\d+)?\b",
        RegexOptions.IgnoreCase).Select(m => m.Value.Trim());

    private static IEnumerable<string> DateTokens(string s) => Regex.Matches(
        s ?? "", @"\b\d{1,2}[./]\d{1,2}[./]\d{2,4}\b|\b\d{4}-\d{2}-\d{2}\b|\b(?:январ|феврал|март|апрел|ма[йя]|июн|июл|август|сентябр|октябр|ноябр|декабр)[а-я]*\s+\d{4}\b",
        RegexOptions.IgnoreCase).Select(m => m.Value.Trim());

    private static bool IsRussian(string s) =>
        s.Count(c => c >= 'А' && c <= 'я' || c == 'ё' || c == 'Ё') >= 10;

    private (string Facts, string Source) SourceContext(NewsItem item, int sourceBudget = 1600)
    {
        var factsJson = item.Generations?.Where(g => g.IsActive)
            .Select(g => g.FactsJson).FirstOrDefault();
        var facts = new List<string>();
        if (!string.IsNullOrWhiteSpace(factsJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<List<string>>(factsJson);
                if (parsed != null) facts.AddRange(parsed.Where(f => !string.IsNullOrWhiteSpace(f)));
            }
            catch { /* malformed facts from an older draft: fall back to the extractor */ }
        }
        if (facts.Count == 0)
            facts = FactExtractor.Extract(item.Title ?? "", item.ExtractedText ?? "");
        var factBlock = facts.Count == 0
            ? "(факты не выделены — опирайся только на исходный текст)"
            : SourceContextBuilder.FormatFacts(facts);
        // Compact, fact-ranked source context instead of a 3000-char prefix of the raw article.
        var ctx = SourceContextBuilder.Build(item.ExtractedText, facts, item.Title, null, sourceBudget);
        return (factBlock, ctx.Text.Length > 0 ? ctx.Text : TextUtil.Truncate(TextUtil.StripHtml(item.ExtractedText ?? ""), 1200));
    }

    /// <summary>TASK.md section 10: every operation now works in the living Russian news style and
    /// must keep the facts untouched. The title operations are the place where a clickbait headline
    /// could sneak in, so the instruction names the fact as the mandatory core.</summary>
    private static string TaskText(string op, string? instruction) => op switch
    {
        AiEditOperations.Improve =>
            "СДЕЛАТЬ текст ЖИВЕЕ: короткие живые предложения, человеческий ритм, конкретные формулировки вместо канцелярита. Убрать воду и шаблонные обороты. Факты, числа и даты не менять.",
        AiEditOperations.Rewrite =>
            "ПЕРЕПИСАТЬ текст с нуля в стиле живого русскоязычного новостного поста: своя структура (зацепка → событие → детали → последствия), естественный язык, не буквальный перевод. Не копировать предложения исходника. Факты, числа и даты сохранить без изменений.",
        AiEditOperations.Shorten =>
            "СОКРАТИТЬ текст примерно на 30%, сохранив ВСЕ факты, числа и даты. Убрать воду и повторы, оставить живой ритм.",
        AiEditOperations.Expand =>
            "РАСШИРИТЬ текст контекстом, который УЖЕ есть в материале. Добавить практический смысл для читателя. Не добавлять ничего сверх материала.",
        AiEditOperations.Simplify =>
            "УПРОСТИТЬ язык: меньше терминов, проще формулировки, смысл не менять.",
        AiEditOperations.Technical =>
            "Сделать текст БОЛЕЕ ТЕХНИЧЕСКИМ: точные названия, характеристики, версии. Не выдумывать характеристики.",
        AiEditOperations.Conversational =>
            "Сделать текст БОЛЕЕ РАЗГОВОРНЫМ и живым, без преувеличений и без «воды».",
        AiEditOperations.RemoveRepetition =>
            "УБРАТЬ ПОВТОРЫ и тавтологию, сохранив все факты.",
        AiEditOperations.FixTitle =>
            "СДЕЛАТЬ заголовок ЦЕПЛЯЮЩИМ и точным: вынести конкретный факт, число или изменение, 40-90 символов. Никакой выдуманной сенсации и кликбейта. Вернуть только поле title, остальные поля — как в текущем варианте.",
        AiEditOperations.AltTitle =>
            "ПРИДУМАТЬ заголовок с ДРУГИМ углом подачи, чем текущий (для A/B выбора): та же фактура, другой ракурс. Вернуть только поле title.",
        AiEditOperations.TitleOptions =>
            "СДЕЛАТЬ РОВНО 3 ВАРИАНТА заголовка: titles[0] — точный и конкретный, titles[1] — более цепляющий, другой ракурс, titles[2] — сильный крючок. Все три фактически верные, без выдуманной сенсации. Верни JSON с массивом titles и title = titles[0].",
        AiEditOperations.Summary =>
            "СДЕЛАТЬ КРАТКОЕ РЕЗЮМЕ (1-2 живых предложения) по проверенным фактам, без воды. Вернуть только поле body как summary.",
        AiEditOperations.Tags =>
            "СГЕНЕРИРОВАТЬ до 5 тегов по теме новости (строчными буквами). Вернуть только поле tags.",
        AiEditOperations.Translate =>
            "ПЕРЕВЕСТИ материал на русский язык естественным новостным стилем, не дословно. Технические названия, модели железа, версии игр и названия игр сохранить в оригинальном написании. Числа и даты не менять.",
        _ => "УЛУЧШИТЬ текст.",
    };

    private record Parts(string Title, string Lead, string Body, string Tags, string[] Titles);

    private static Parts? ReadParts(string raw)
    {
        var sliced = OmniRouteGateway.ExtractJson(raw);
        try
        {
            using var doc = JsonDocument.Parse(sliced);
            var r = doc.RootElement;
            string G(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? "" : "";
            string[] Tags()
            {
                if (r.TryGetProperty("tags", out var v))
                {
                    if (v.ValueKind == JsonValueKind.Array)
                        return v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                            .Select(x => x.GetString()!.Trim().ToLowerInvariant())
                            .Where(t => t != "").Take(6).ToArray();
                    if (v.ValueKind == JsonValueKind.String)
                        return (v.GetString() ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
                            .Select(t => t.Trim().ToLowerInvariant()).Where(t => t != "").Take(6).ToArray();
                }
                return [];
            }
            static string[] Titles(JsonElement r)
            {
                if (!r.TryGetProperty("titles", out var v) || v.ValueKind != JsonValueKind.Array) return [];
                return v.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String)
                    .Select(x => x.GetString()!.Trim())
                    .Where(t => t.Length >= 8)
                    .Distinct(StringComparer.Ordinal).Take(3).ToArray();
            }
            var body = G("body");
            var titles = Titles(r);
            // The titleOptions operation may legitimately return ONLY titles and no body: its whole
            // result is the headline set, so an empty body must not discard it.
            if (string.IsNullOrWhiteSpace(body) && titles.Length == 0) return null;
            return new Parts(G("title"), G("lead"), body.Trim(), string.Join(",", Tags()), titles);
        }
        catch { /* fall through to the lenient reader */ }
        // Same tolerance as the news gateway: an unescaped quote inside the text must not discard
        // an otherwise usable edit.
        var lx = LenientJson.TryParse(sliced);
        if (lx == null) return null;
        var lenientBody = LenientJson.Get(lx, "body");
        var lenientTitles = LenientJson.Arr(lx, "titles")
            .Select(t => t.Trim()).Where(t => t.Length >= 8)
            .Distinct(StringComparer.Ordinal).Take(3).ToArray();
        if (string.IsNullOrWhiteSpace(lenientBody) && lenientTitles.Length == 0) return null;
        var tags = LenientJson.Arr(lx, "tags")
            .Select(t => t.Trim().ToLowerInvariant()).Where(t => t != "").Take(6);
        return new Parts(LenientJson.Get(lx, "title"), LenientJson.Get(lx, "lead"),
            lenientBody.Trim(), string.Join(",", tags), lenientTitles);
    }

    private static List<(string Kind, string Severity, string Claim, string Note)> ReadWarnings(string raw)
    {
        var res = new List<(string, string, string, string)>();
        try
        {
            using var doc = JsonDocument.Parse(OmniRouteGateway.ExtractJson(raw));
            if (!doc.RootElement.TryGetProperty("warnings", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return res;
            foreach (var w in arr.EnumerateArray().Take(20))
            {
                if (w.ValueKind != JsonValueKind.Object) continue;
                string G(string n) => w.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString() ?? "" : "";
                var kind = G("kind") is "number" or "date" or "model" or "quote" or "unsupported" ? G("kind") : "unsupported";
                var sev = G("severity") is "high" or "medium" or "low" ? G("severity") : "medium";
                res.Add((kind, sev, TextUtil.Truncate(G("claim"), 300), TextUtil.Truncate(G("note"), 400)));
            }
        }
        catch { /* free models may answer with prose: keep the heuristic report only */ }
        return res;
    }

    private static string StripFences(string s) =>
        Regex.Replace((s ?? "").Trim(), @"^```[a-z]*|```$", "", RegexOptions.IgnoreCase).Trim();

    private static string Clip(string? value, string fallback, int max)
    {
        var v = (value ?? "").Trim();
        if (v == "") v = (fallback ?? "").Trim();
        return v.Length == 0 ? v : v[..Math.Min(max, v.Length)];
    }

    private static AiEditPreview Fail(string op, string error) =>
        new(false, op, "", "", "", "", "", null, TextUtil.Truncate(error, 500));
}
