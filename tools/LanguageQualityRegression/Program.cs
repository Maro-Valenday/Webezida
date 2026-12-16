#if LANGUAGE_QUALITY_TEST
using System.Reflection;
using Webezida.Services;
using Webezida.Models;
using Microsoft.Extensions.Configuration;

var assertions = 0;
var failures = new List<string>();
RunExcerptBoundaryChecks();
RunHeadlineBoundaryChecks();
RunNarratorChecks();
RunProviderDiagnosticChecks();
RunSourceRouteChecks();
RunAttributionChecks();
if (failures.Count == 0)
    Console.WriteLine($"LANGUAGE QUALITY REGRESSION PASS ({assertions} assertions)");
else
{
    Console.WriteLine($"LANGUAGE QUALITY REGRESSION FAIL ({failures.Count}/{assertions} assertions)");
    Environment.ExitCode = 1;
}

void Check(bool condition, string name)
{
    assertions++;
    if (!condition)
    {
        failures.Add(name);
        Console.WriteLine("FAIL: " + name);
        return;
    }
    Console.WriteLine("PASS: " + name);
}

void RunExcerptBoundaryChecks()
{
    var source = string.Join(" ", Enumerable.Range(1, 120)
        .Select(i => $"The release contains verified change number {i} for supported systems."));
    var article = DeterministicArticleComposer.Build("A release improves supported systems", source);
    var words = article.Sentences.Sum(s => s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length);
    Check(words <= DeterministicArticleComposer.MaxArticleWords && article.Sentences.Count > 3,
        "source-only article retains detail within its 1000 word boundary");
    Check(article.Sentences.All(s => source.Contains(s, StringComparison.Ordinal) && s.EndsWith('.')),
        "the article boundary preserves complete source sentences");
    Check(!NewsPublicationText.ContainsScaffolding(article.Lead + " " + article.Body),
        "new source-only articles contain no legacy excerpt scaffolding");
}

void RunHeadlineBoundaryChecks()
{
    var method = typeof(NewsPipeline).GetMethod("BoundDeterministicHeadline", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new MissingMethodException("BoundDeterministicHeadline");
    var source = string.Join(' ', Enumerable.Range(0, 24).Select(i => "Headline" + i));
    var bounded = (string)method.Invoke(null, [source])!;
    var prefix = bounded[..^1];
    Check(bounded.Length <= ContentQualityGate.MaxTitleChars && bounded.EndsWith('\u2026'), "long deterministic headline includes ellipsis within the quality limit");
    Check(source.StartsWith(prefix, StringComparison.Ordinal) && char.IsWhiteSpace(source[prefix.Length]), "long deterministic headline ends at a complete word boundary");
    var withinLimit = new string('x', ContentQualityGate.MaxTitleChars);
    Check((string)method.Invoke(null, [withinLimit])! == withinLimit, "headline at the title limit remains unchanged");
}

void RunNarratorChecks()
{
    Check(Narrator("Il parere apre nuove prospettive", "La modifica riguarda la versione completa", "La nuova funzione sarà disponibile presto.", "it").Ok,
        "Italian article word 'Il' is not English first-person narration");
    Check(Narrator("Una nuova versione arriva questa settimana", "Il rapporto descrive il risultato", "Il test è terminato, i był częścią większego badania.", "pl").Ok,
        "Polish conjunction 'i' is not English first-person narration");
    Check(!Narrator("I found a new release date today", "The schedule will be shared after review", "The update arrives next week.", "en").Ok,
        "English first-person 'I' remains rejected");
    Check(!Narrator("A report about me and the release schedule", "The schedule will be shared after review", "The update arrives next week.", "en").Ok,
        "English first-person 'me' remains rejected");
    Check(!Narrator("My account explains the release schedule", "The schedule will be shared after review", "The update arrives next week.", "en").Ok,
        "English first-person 'my' remains rejected");
    Check(!Narrator("Я проверил новую версию приложения", "Изменение затрагивает пользователей", "Новая версия выйдет на следующей неделе.", "ru").Ok,
        "Russian first-person narration remains rejected");
}

void RunProviderDiagnosticChecks()
{
    var gate = new TranslationQualityGate();
    var prose = "The aircraft features exceptional maneuverability and an advanced radar system. "
        + "The new ship is no exception and retains the existing radio equipment. "
        + "The release notes describe the supported configuration and provide a complete deployment schedule.";
    TranslationGateResult Validate(string body) => gate.Validate("The update introduces a new aircraft",
        "The aircraft retains the existing radar equipment and missile systems.", body, null, "en");
    Check(Validate(prose).Ok, "ordinary exceptional and no exception source prose passes the language gate");
    foreach (var diagnostic in new[] { "null", "undefined", "System.InvalidOperationException: Failed to create a draft.",
        "Traceback (most recent call last):\n  at generator.py line 1", "gateway error: upstream unavailable" })
        Check(!Validate(diagnostic + "\n" + prose).Body.Ok, "provider diagnostic remains blocked: " + diagnostic.Split('\n')[0]);
    Check(!Validate("<html><body>" + prose + "</body></html>").Body.Ok, "raw HTML remains blocked");
}

void RunSourceRouteChecks()
{
    var sources = new[] {
        new Source { Id=1, Name="War Thunder News (EN)", Language="en", Enabled=true },
        new Source { Id=2, Name="War Thunder News (RU)", Language="ru", Enabled=true },
        new Source { Id=3, Name="Other News", Language="en", Enabled=true },
        new Source { Id=4, Name="Disabled News", Language="en", Enabled=false }
    };
    var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
        ["Collector:SourceNames"]="War Thunder News (EN), War Thunder News (RU)",
        ["Collector:Languages"]="en"
    }).Build();
    var filter = SourceRouteFilter.FromConfiguration(config);
    Check(SourceCollectionRouter.Select(sources, filter).Select(s=>s.Id).SequenceEqual(new[]{1}),
        "configured source names and language filter intersect for every collection entrypoint");
    Check(SourceCollectionRouter.Select(sources, filter with {Languages=[]}).Select(s=>s.Id).SequenceEqual(new[]{1,2}),
        "route language override retains the configured source allowlist");
    Check(SourceCollectionRouter.Select(sources, SourceRouteFilter.None).Count==3,
        "an unconfigured source route retains all enabled sources");
    Check(SourceCollectionRouter.Select(sources, filter with {SourceNames=["Missing source"]}).Count==0,
        "unknown configured source names cannot widen collection to other feeds");
}

void RunAttributionChecks()
{
    var domainSource = "The company posted an update on Change.org. The notice says the release will reach players after the next review. The team expects to share more details during the summer event. This report also lists the availability window and regional schedule.";
    var domainBody = Excerpt(domainSource);
    Check(IsVerifiedExcerpt(domainBody, domainSource), "Change.org fixture passes the bounded source-backed excerpt verifier");
    var domainCheck = Attribution(domainBody, domainSource, Array.Empty<string>());
    Check(domainCheck.Ok,
        "Change.org inside a verified source-backed excerpt is not treated as a citation link: " + domainCheck.Reason);

    var namedSource = "Game News described the new expansion on Thursday. The update will reach players after testing. A separate release date will be shared when available. Additional details are expected before the season starts.";
    Check(IsVerifiedExcerpt(Excerpt(namedSource), namedSource), "source-name fixture passes the bounded source-backed excerpt verifier");
    var nameCheck = Attribution(Excerpt(namedSource), namedSource, ["Game News"]);
    Check(nameCheck.Ok, "exact source name inside a verified source-backed excerpt is allowed: " + nameCheck.Reason);
    var titleCheck = Attribution(Excerpt(namedSource), namedSource, ["Game News"], title: "Game News announces a major update");
    Check(!titleCheck.Ok, "exact source name remains rejected in the title: " + titleCheck.Reason);
    var leadCheck = Attribution(Excerpt(namedSource), namedSource, ["Game News"], lead: "According to Game News, the update is coming soon.");
    Check(!leadCheck.Ok, "exact source name remains rejected in the lead: " + leadCheck.Reason);

    var unrelated = "The relevant source is Game News and Change.org carries the new release schedule. The article describes the update in detail. More information will be available after the next review.";
    var unrelatedCheck = Attribution(Excerpt(unrelated), namedSource, ["Game News"]);
    Check(!unrelatedCheck.Ok, "source name in an unverified excerpt remains rejected: " + unrelatedCheck.Reason);
    var genericCheck = Attribution("Материал оригинальной статьи содержит новое расписание.", null, Array.Empty<string>(), sourceBacked: false);
    Check(!genericCheck.Ok, "generic source attribution wording remains rejected: " + genericCheck.Reason);

    var frenchSource = "L'astronaute raconte comment son corps a vécu l'espace. Son témoignage décrit les effets de la mission spatiale et les changements observés pendant le vol. L'article rapporte plusieurs faits concernant les sensations de l'astronaute dans le cadre de cette expérience.";
    var frenchBody = "Bref extrait du contenu recueilli : «" + frenchSource + "». Le contexte de la publication est conservé, et aucun fait absent de la source n'est ajouté.";
    var frenchNames = new[] { "Numerama", "numerama" };
    var sanitizedFrenchBody = AttributionSanitizer.Clean(frenchBody, frenchNames);
    Check(!NewsPublicationText.ContainsScaffolding(sanitizedFrenchBody),
        "French attribution cleanup removes the legacy excerpt marker");
    Check(sanitizedFrenchBody == frenchSource,
        "French legacy cleanup preserves the complete source excerpt without its wrapper");
    var frenchCheck = Attribution(sanitizedFrenchBody, frenchSource, frenchNames, target: "fr");
    Check(frenchCheck.Ok, "French source-backed excerpt passes attribution after deterministic cleanup: " + frenchCheck.Reason);
    var frenchLeak = Attribution(sanitizedFrenchBody + " https://numerama.com/article", frenchSource,
        frenchNames, target: "fr");
    Check(!frenchLeak.Ok, "a French source URL outside the verified excerpt remains rejected: " + frenchLeak.Reason);
    var frenchTitleLeak = Attribution(sanitizedFrenchBody, frenchSource, frenchNames,
        title: "Numerama annonce une nouvelle date", target: "fr");
    Check(!frenchTitleLeak.Ok, "French source names in the title remain rejected: " + frenchTitleLeak.Reason);

    const string liveFrenchTitle = "The Terminal List : une nouvelle suite arrive sur Prime Video avec un changement majeur";
    const string liveFrenchLead = "Cette fiche conserve les détails publiés dans la source et n'ajoute aucun fait non vérifié.";
    const string liveFrenchSource = "Recevez tous les soirs un résumé de l’actu importante avec Le Récap’ La franchise The Terminal List continue de s’étendre dans le catalogue d’Amazon MGM Studios. Deux semaines après le lancement de la saison 2 de la série principale, le 21 octobre 2026, Prime Video commande Savage Son, une nouvelle série adaptée du roman du même nom, le to…";
    const string liveFrenchBody = "Bref extrait du contenu recueilli : «Recevez tous les soirs un résumé de l’actu importante avec Le Récap’ La franchise The Terminal List continue de s’étendre dans le catalogue d’Amazon MGM Studios. Deux semaines après le lancement de la saison 2 de la série principale, le 21 octobre 2026, Prime Video commande Savage Son, une nouvelle série adaptée du roman du même nom, le to…». Le contexte de la publication est conservé, et aucun fait absent de la source n'est ajouté.";
    var liveFrenchNames = new[] { "Numerama (FR)", "numerama" };
    var cleanedLiveFrenchTitle = AttributionSanitizer.Clean(liveFrenchTitle, liveFrenchNames);
    Check(cleanedLiveFrenchTitle == "The Terminal List: une nouvelle suite arrive sur Prime Video avec un changement majeur",
        "the observed Numerama title receives punctuation-only spacing normalization");
    Check(IsVerifiedExcerpt(liveFrenchBody, liveFrenchSource, "fr"),
        "the observed Numerama body is a verified French source-backed excerpt");
    var liveFrenchTitleCheck = Attribution(liveFrenchBody, liveFrenchSource, liveFrenchNames,
        title: liveFrenchTitle, target: "fr");
    Check(!liveFrenchTitleCheck.Ok, "the raw legacy French body cannot bypass the attribution gate: " + liveFrenchTitleCheck.Reason);
    var liveFrenchLeadCheck = Attribution(liveFrenchBody, liveFrenchSource, liveFrenchNames,
        lead: liveFrenchLead, target: "fr");
    Check(!liveFrenchLeadCheck.Ok, "the legacy French disclaimer lead remains blocked: " + liveFrenchLeadCheck.Reason);
}

QualityCheck Narrator(string title, string lead, string body, string target)
{
    var field = new TranslationFieldResult(true, "test fixture", 1, 0, 0);
    var language = new TranslationGateResult(field, field, field, target);
    var input = new QualityInput(title, lead, body, "Different source title", Array.Empty<string>(), "ok",
        language, ["verified fact"], null, false);
    return ContentQualityGate.Check(input).Checks.Single(check => check.Key == "narrator");
}

QualityCheck Attribution(string body, string? sourceText, IReadOnlyCollection<string> sourceNames,
    string title = "A new release is planned for this week",
    string lead = "The schedule will be shared after another review",
    bool sourceBacked = true,
    string target = "en")
{
    var field = new TranslationFieldResult(true, "test fixture", 1, 0, 0);
    var language = new TranslationGateResult(field, field, field, target);
    var input = new QualityInput(title, lead, body, "Different source title", sourceNames, "ok",
        language, ["verified fact"], sourceText, sourceBacked);
    return ContentQualityGate.Check(input).Checks.Single(check => check.Key == "attribution");
}

static string Excerpt(string source) => "Short excerpt from the collected material: \"" + source + "\"";

bool IsVerifiedExcerpt(string body, string source, string target = "en")
{
    var method = typeof(ContentQualityGate).GetMethod("TryGetBoundedSourceBackedExcerpt", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new MissingMethodException("TryGetBoundedSourceBackedExcerpt");
    object?[] args = [body, source, target, 0, 0];
    return (bool)method.Invoke(null, args)!;
}
#endif
