using Webezida.Models;

namespace Webezida.Services;

/// <summary>Single source of the news-editor prompt. Text is canonical: gateways reuse it verbatim
/// so prompt changes happen in exactly one place.
///
/// The source block is NOT a blind substring: <see cref="SourceContextBuilder"/> ranks facts, lead,
/// high-density and fact-bearing paragraphs and strips boilerplate, then the whole request is fitted
/// into <see cref="IPromptBudgetService"/> (TASK.md section 19). Output is always Russian (section 8).
///
/// Style contract (sections 1-7): the model gets the verified facts and writes an OWN living Russian
/// news item — three headline variants, a lead that adds information instead of restating the title,
/// and a body with its own structure (hook → event → details → consequences → extra). The outlet is
/// never named and <see cref="AttributionSanitizer.PromptRule"/> forbids every form of attribution
/// (section 9).</summary>
public static class NewsPromptBuilder
{
    /// <summary>Smallest prose budget. It is the FLOOR of a derived range, not the budget itself: the real
    /// one is <see cref="SourceContextBuilder.BudgetFor"/> of the source length, so a long article is
    /// no longer cut to its first 2 000 characters before the model sees it (section 16).</summary>
    public const int SourceContextChars = SourceContextBuilder.MinSourceContextChars;

    public static (string System, string User, SourceContext Context) Build(
        GatewayRequest req, int? sourceBudget = null)
    {
        var budget = sourceBudget ?? SourceContextBuilder.BudgetFor(req.ExtractedText?.Length ?? 0);
        var ctx = SourceContextBuilder.Build(req.ExtractedText, req.Facts, req.Title, lead: null, maxChars: budget);
        var factBlock = SourceContextBuilder.FormatFacts(req.Facts);
        var target = LangCatalog.Normalize(req.TargetLang) is { Length: > 0 } t ? t : LangCatalog.Default;
        var targetName = LangCatalog.Profile(target).DisplayName;

        // The editorial contract below is written in Russian, because that is the language the models
        // behind the gateway were tuned against and every ban-list phrase reads correctly there. What
        // is NOT fixed is the OUTPUT language: the opening line, the self-review line and the
        // language block all name the resolved target. For a Russian target the prompt is byte for
        // byte the prompt this build has always sent, so nothing changes for existing deployments.
        var sys = (target == LangCatalog.Russian.Code ? "" : TargetPreamble(targetName, target)) +
            "Ты — живой редактор игрового/технологического издания Webezida. Пишешь на " +
            (target == LangCatalog.Russian.Code ? "русском " : targetName + " ") +
            "материал, который читают игроки и тех, кто следит за железом. " +
            "СТИЛЬ: живые короткие предложения, естественный человеческий ритм, никакого канцелярита, " +
            "никаких шаблонных оборотов и ощущения машинного перевода. Без воды. " +
            "СТРОГО ЗАПРЕЩЕНО: добавлять факты, числа, даты, цитаты, версии, названия или события, которых нет в исходных данных. " +
            "Нельзя придумывать сенсацию, драму или масштаб, которых в материале нет. " +
            "СТРОГО ЗАПРЕЩЕНО ПИСАТЬ ОТ ПЕРВОГО ЛИЦА. У новости нет рассказчика: не пиши «я», «мой», «мне», «я адаптировал…», " +
            "«это мой любимый герой», не переноси в текст личный опыт и впечатления автора исходного материала. " +
            "Если в исходнике это личное мнение или репортаж от первого лица — передай сам факт или оценку в безличной форме, " +
            "не от лица Webezida и не от лица вымышленного автора. " +
            "Сохраняй числа, даты, модели железа, версии игр и имена сущностей без искажений. " +
            "Технические названия и названия игр оставляй в их корректном оригинальном написании. " +
            "Имена людей, компаний и продуктов тоже не переводи на кириллицу и не транслитерируй: " +
            "Brett Ostrum, William Pugh, Akim Kaliberda, Copilot+ PC, RTX 5090, DLSS 5 — латиницей, " +
            "дословно как в исходных данных. " +
            "ПЕРЕД ОТВЕТОМ перечитай написанный " + (target == LangCatalog.Russian.Code ? "русский " : targetName + " ") +
            "текст и исправь в нём грамматику, опечатки, кальки " +
            "и пропущенные слова: не оставляй предложений без сказуемого, разорванных слов " +
            "и русской транслитерации латинских терминов («ммо», «халлоу», «геймдев»). " +
            DomainBlock(req.Profile) + ContentTypeBlock(req.ContentType) + " " +
            AttributionSanitizer.PromptRule + " " +
            StyleBanList + " " +
            LanguageValidator.RuleFor(target, req.Profile) + " " +
            "Отвечай СТРОГО валидным JSON без markdown-обёртки.";

        // The outlet is deliberately NOT named: the model must not be able to attribute the post,
        // and it must not learn the name it would then be tempted to print (section 9).
        var user = "КАТЕГОРИЯ: " + req.Category + "\n" +
            "ТИП МАТЕРИАЛА: " + req.ContentType + "\n" +
            "АУДИТОРИЯ И УПОР: " + AudienceHint(req.Category) + "\n\n" +
            "ЗАГОЛОВКИ: придумай РОВНО 3 варианта, все фактически верные:\n" +
            "1) titles[0] — main: точный и конкретный, 40-90 символов.\n" +
            "2) titles[1] — more engaging: другой ракурс, с интригой или неожиданным углом.\n" +
            "3) titles[2] — strong hook: самый цепляющий, но без выдуманной сенсации.\n" +
            "Заголовок должен заставлять открыть пост: выноси конкретный факт, цифру, конфликт, " +
            "изменение, масштаб или последствия. Безликие заголовки вида «компания выпустила...» запрещены. " +
            "Если новость объективно скучная — не выдумывай драму, просто напиши её точно.\n\n" +
            "ЛИД: 1-2 предложения, которые НЕ повторяют заголовок, а отвечают: что произошло, " +
            "почему это интересно, что изменилось.\n\n" +
            LengthRule(req.ExtractedText?.Length ?? 0) +
            "ОСНОВНОЙ ТЕКСТ: своя структура, не порядок исходной статьи: зацепка → главное событие → " +
            "важные детали → последствия (что это значит для игрока/пользователя) → важная дополнительная информация. " +
            "Двух предложений мало: раскрой детали, ради которых материал читают. " +
            "Не повторяй одну мысль три раза, не делай буквальный перевод. " +
            "Пиши от третьего лица / в безличной форме: у материала нет рассказчика от первого лица.\n\n" +
            "ПРОВЕРЕННЫЕ ФАКТЫ (используй ТОЛЬКО их, ничего не выдумывай):\n" + factBlock + "\n\n" +
            "КОМПАКТНЫЙ КОНТЕКСТ МАТЕРИАЛА (используй как факты, не копируй дословно):\n" + ctx.Text + "\n\n" +
            "Верни JSON: {\"titles\": [\"заголовок 1\", \"заголовок 2\", \"заголовок 3\"], " +
            "\"title\": \"= titles[0]\", \"lead\": \"1-2 предложения\", " +
            "\"summary\": \"1-2 предложения\", \"body\": \"тело материала нужного объёма, своими словами\", " +
            "\"category\": \"games|hardware|software|ai|tech|other\", \"tags\": [\"до 5 строчных тегов\"], " +
            "\"facts_used\": [\"дословно те ФАКТЫ из блока 'ПРОВЕРЕННЫЕ ФАКТЫ', которые ты использовал, " +
            "одной строкой каждый; НЕ номера и не номера строк, а сам текст факта\"]}";
        return (sys, user, ctx);
    }

    /// <summary>Sections 14 + 16: how long the body must be, and what expansion means.
    ///
    /// WHY the number is asked for in the prompt at all: the gate already derives a floor from the
    /// source volume (<see cref="ContentQualityGate.MinBodyCharsFor"/>), but a model that is not told
    /// the length writes the four-to-seven sentences it was asked for before this change — roughly
    /// 400 characters — and is then failed by a 3 288-character bar it had no way to know about. The
    /// prompt therefore states the SAME number the gate will apply, and asks for some headroom above
    /// it because a model asked for an exact length lands on it or under it. One definition, two
    /// places: if the formula moves, the prompt and the gate move with it.
    ///
    /// WHY expansion is spelled out as facts + explanation + context + consequence, and why the ban on
    /// invention is repeated here rather than only in the system block: length is the one thing that
    /// makes a model pad. Without the ban in the same sentence as the demand, a longer body is
    /// produced with invented numbers, specifications and dates — the exact failure
    /// <c>ValidateNumbers</c> and the facts check exist to catch. Expansion here means spending more
    /// words on the material that IS there, never adding material that is not.
    /// </summary>
    private static string LengthRule(int sourceChars)
    {
        var bar = ContentQualityGate.MinBodyCharsFor(sourceChars);
        var target = (int)(bar * 1.5);
        return "ОБЪЁМ: тело материала — не меньше " + bar + " символов, оптимально " + bar + "–" + target + ". " +
            "Этот порог выведен из реального объёма исходника (" + sourceChars + " символов): чем больше исходного " +
            "материала, тем подробнее текст. Расширяй исходник, а не украшай его: разбери факты по смыслу, " +
            "объясни, что именно изменилось и почему это важно, добавь контекст (что было до этого, с чем сравнивается) " +
            "и последствия для игрока. НИКОГДА не добавляй отсебятину: ни новых чисел, ни дат, ни версий, " +
            "ни характеристик, ни цитат, ни оценок, которых нет в исходных данных. Если материала не хватает на объём — " +
            "пиши объяснение и следствия своими словами, а не выдумывай детали.\n\n";
    }

    /// <summary>TASK.md section 18: the exact phrases that make a text read as a machine rewrite.
    /// They are listed so the model actively avoids them; the deterministic
    /// <see cref="ContentQualityGate"/> fails the material if any of them still shows up.</summary>
    private const string StyleBanList =
        "ЗАПРЕЩЕНОЕ (не пиши так): «Компания сообщила о том, что…», «Компания объявила о том, что…», " +
        "«Стало известно о том, что…», «В рамках данного события…», «На текущий момент…», " +
        "«Стоит отметить…», «В данной статье мы расскажем…», «As an AI…», " +
        "«это не просто новость», «по всем фронтам», «в корне измени…». " +
        "Не пиши от первого лица: «я попробовал…», «мой любимый…», «мне больше всего понравилось…». " +
        "Пиши прямо: вместо «компания сообщила о выпуске» — «компания представила». " +
        "Не повторяй одно и то же предложение три раза и не набивай текст скобками и восклицаниями. " +
        "Не подставляй русскую транслитерацию латиницы: MMO, DLC, FPS, GPU, UI, API, PC, VR, UE остаются " +
        "латиницей, а не «ммо», «длс», «фпс», «гпу», «юи», «писи», «вр». " +
        "Не переноси в русский текст грубую лексику и брань из исходника и не добавляй своей: перескажи " +
        "смысл своими словами или опусти реплику. ";

    /// <summary>Domain identity / vocabulary / tone, straight from configuration. Empty when no
    /// profile is selected: the prompt then carries no domain claim at all, which is honest for a
    /// deployment that has not configured a domain.</summary>
    private static string DomainBlock(DomainProfile? profile)
    {
        if (profile is null || profile.Id.Length == 0) return "";
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(profile.Identity))
            parts.Add("ДОМЕН (" + profile.DisplayName + "): " + profile.Identity);
        if (!string.IsNullOrWhiteSpace(profile.Vocabulary))
            parts.Add("СЛОВАРЬ ДОМЕНА: " + profile.Vocabulary);
        if (!string.IsNullOrWhiteSpace(profile.Tone))
            parts.Add("ТОН: " + profile.Tone);
        return parts.Count == 0 ? "" : string.Join(" ", parts) + " ";
    }

    /// <summary>The content axis changes the FORM of the item, not its subject. It must never relax the
    /// first-person ban above: the deterministic quality gate has no notion of a content type, so a
    /// diary written in "we" would be generated and then blocked. The forms differ in register and
    /// structure only.</summary>
    private static string ContentTypeBlock(NewsContentType type) => type switch
    {
        NewsContentType.Post =>
            "ФОРМА: POST — авторский материал: разбор, объяснение, сравнение. Можно начать с контекста " +
            "и закончить выводом, но факты остаются только из исходных данных. " +
            "СТРОГО ЗАПРЕЩЕНО ПИСАТЬ ОТ ПЕРВОГО ЛИЦА. ",
        NewsContentType.DeveloperDiary =>
            "ФОРМА: DEVELOPER DIARY — запись о работе над продуктом: что меняли, зачем, на что повлияло, " +
            "в какой версии. Сухо и по делу, без рекламных превосходных степеней и без «мы рады представить». " +
            "Разработчиков упоминать безлично: команда, авторы изменения, разработчики. " +
            "СТРОГО ЗАПРЕЩЕНО ПИСАТЬ ОТ ПЕРВОГО ЛИЦА. ",
        _ =>
            "ФОРМА: NEWS — новостная заметка: что произошло, когда, что это значит. Без от лица автора. ",
    };

    /// <summary>Section 7: what this category of reader actually cares about.</summary>
    private static string AudienceHint(string? category) => Models.NewsCategories.Normalize(category) switch
    {
        "games" => "игроки. Упор на геймплей, что изменилось в игре, на что игрок повлияет. Живее и динамичнее.",
        "hardware" => "железо и энтузиасты. Упор на конкретные характеристики, цифры, сравнение с прошлым.",
        "ai" => "все, кому интересен ИИ. Упор на практический результат: что теперь реально можно делать.",
        "software" => "пользователи ПО. Упор на то, что реально меняется для обычного пользователя.",
        "tech" => "техническая аудитория. Упор на суть изменения и на то, что это значит на практике.",
        _ => "широкая техническая аудитория. Упор на суть новости и её последствия.",
    };

    /// <summary>Opening block for a non-Russian target. It is stated in the TARGET language and
    /// placed before every Russian editorial rule, because a model reads the language of the first
    /// instruction as the language it is expected to answer in. Without it, "пиши на русском" buried
    /// in the middle of the prompt is what a remote gateway answers in, whatever the operator asked
    /// for.</summary>
    private static string TargetPreamble(string targetName, string target) =>
        $"WRITE THE ENTIRE ANSWER IN {targetName.ToUpperInvariant()} ({target}). " +
        $"The editorial rules below are written in Russian for historical reasons — follow them, but write " +
        $"title, lead, summary and body in {targetName} ({target}). Do not answer in Russian. " +
        $"Do not translate product names, model numbers or game titles.\n";

    /// <summary>Same prompt, already fitted into the budget. Used by gateways so that no over-budget
    /// request can be assembled anywhere (section 19).</summary>
    public static (string System, string User, SourceContext Context, PromptBudgetReport Report) BuildFitted(
        GatewayRequest req, IPromptBudgetService budget, string model, int? sourceBudget = null)
    {
        var (sys, user, ctx) = Build(req, sourceBudget);
        var (system, user2, report) = budget.Fit(sys, user, model,
            operation: "generate-news", sourceChars: ctx.SourceChars, factsChars: ctx.FactsChars);
        return (system, user2, ctx, report);
    }

    public static string ToStrictJsonInstruction(string? targetLang = null, DomainProfile? profile = null) =>
        "Верни СТРОГО валидный JSON без markdown-обёртки и без пояснений: " +
        "{\"titles\": [\"заголовок 1\", \"заголовок 2\", \"заголовок 3\"], \"title\": \"= titles[0]\", " +
        "\"lead\": \"...\", \"summary\": \"...\", \"body\": \"...\", " +
        "\"category\": \"games|hardware|software|ai|tech|other\", \"tags\": [...], " +
        "\"facts_used\": [\"текст использованных фактов, а не их номера\"]}. " +
        AttributionSanitizer.PromptRule + " " +
        StyleBanList + " " +
        LanguageValidator.RuleFor(targetLang, profile);

    public static string LanguageRule(DomainProfile? profile = null) => LanguageValidator.RussianRuleFor(profile);

    /// <summary>The language block for a resolved target language.</summary>
    public static string LanguageRuleFor(string? targetLang) => LanguageValidator.RuleFor(targetLang);
}
