using System.Text.RegularExpressions;

namespace Webezida.Services;

/// <summary>Removes only known newsroom scaffolding. Source/provenance columns are untouched.
/// Shared verbatim by the producer and consumer so older persisted posts are also safe to display.</summary>
public static class NewsPublicationText
{
    private static readonly string[] LegacyPhrases =
    [
        "This source-backed card keeps the reported details tied to the original publication and adds no new claims.",
        "The record uses the original item and a bounded excerpt from its source.",
        "Short excerpt from the collected material:",
        "The original report remains linked, and no facts absent from the source were added.",
        "Карточка сохраняет сообщённые сведения из первоисточника и не добавляет неподтверждённых утверждений.",
        "Запись содержит исходный материал и ограниченную выдержку из источника.",
        "Короткая выдержка из собранных данных:",
        "Контекст записи сохранён. Факты, которых нет в источнике, не добавлялись.",
        "Це коротка картка, у якій збережено подробиці з джерела, і вона не додає фактів, яких там немає.",
        "У записі пояснено, що відомості надійшли від джерела, але контекст не змінено.",
        "Стислий уривок зі зібраного матеріалу:",
        "Це повідомлення зберігає контекст і посилання на джерело; нових фактів не додано.",
        "Тази карта показва как се запазва контекстът, за да се види, че сведенията идват от източника.",
        "Бележката записва, че контекстът е запазен и че се използват само проверени данни.",
        "Кратък откъс от събрания материал:",
        "В записа се вижда, че контекстът е запазен и не са добавени факти, които липсват в източника.",
        "Der Bericht enthält die Angaben aus der Quelle und ergänzt keine unbelegten Behauptungen.",
        "Die Karte verweist auf den Ursprung und übernimmt nur eine begrenzte Passage aus dem Bericht.",
        "Kurzer Auszug aus dem gesammelten Material:",
        "Der Kontext der Originalmeldung bleibt erhalten, und es werden keine unbelegten Fakten ergänzt.",
        "Cette fiche conserve les détails publiés dans la source et n'ajoute aucun fait non vérifié.",
        "La notice garde le contexte de la source et renvoie à l'article d'origine.",
        "Bref extrait du contenu recueilli :",
        "Le contexte de la publication est conservé, et aucun fait absent de la source n'est ajouté.",
        "Esta ficha conserva los detalles comunicados por la fuente y no añade hechos que no aparecen allí.",
        "El registro mantiene el contexto de la publicación y remite a la fuente original.",
        "Breve extracto del material recopilado:",
        "El contexto de la noticia queda registrado y no se añaden hechos que no estén en la fuente.",
        "Questa scheda conserva i dettagli riportati dalla fonte e non aggiunge fatti non verificati.",
        "Il testo mantiene il contesto della pubblicazione e rimanda alla fonte originale.",
        "Breve estratto dal materiale raccolto:",
        "Il contesto della notizia resta collegato alla fonte e non aggiunge dati assenti dal materiale.",
        "Esta ficha conserva os detalhes relatados pela fonte e não acrescenta fatos que não foram confirmados.",
        "O registro mantém o contexto da publicação e aponta para a fonte original.",
        "Trecho breve do material recolhido:",
        "O contexto da notícia permanece ligado à fonte, e nenhum dado ausente foi acrescentado.",
        "De bron noemt wat is gewijzigd, en deze kaart bewaart de details die in het bericht staan.",
        "Het bericht behoudt de context van de oorspronkelijke publicatie en de link naar de bron.",
        "Kort fragment uit het verzamelde materiaal:",
        "De tekst houdt het verband met de publicatie vast, en er komen geen feiten bij die niet in de bron staan.",
        "Bu kayıt, kaynakta bildirilen ayrıntıları korur ve doğrulanmamış yeni iddialar eklemez.",
        "Bu özet, özgün haberde yer alan bilgileri ve kaynak bağlantısını korur.",
        "Toplanan içerikten kısa alıntı:",
        "Bu metin kaynağa bağlı kalır ve kaynakta olmayan bilgiler eklemez.",
        "Ta karta zachowuje szczegóły podane przez źródło i nie dodaje niepotwierdzonych twierdzeń.",
        "Wpis zachowuje kontekst publikacji i odsyła do pierwotnego źródła.",
        "Krótki fragment zebranego materiału:",
        "W materiale zachowano kontekst, który znajduje się w źródle; nie dodano faktów, których tam nie ma.",
    ];

    public static string Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var value = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var hadMarker = LegacyPhrases.Any(p => p.EndsWith(':') && Contains(value, p));
        foreach (var phrase in LegacyPhrases)
            value = Regex.Replace(value, Pattern(phrase), "", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                TimeSpan.FromMilliseconds(250));
        value = Regex.Replace(value, @"[ \t]+", " ");
        value = Regex.Replace(value, @" *\n *", "\n").Trim();
        if (hadMarker)
        {
            // Old bodies wrapped the complete excerpt in a quotation and appended a period.
            // Unwrap only that known envelope, leaving genuine quotes inside the story intact.
            value = value.TrimEnd(' ', '.');
            if (value.Length > 1 && ((value[0] == '«' && value[^1] == '»')
                || (value[0] == '"' && value[^1] == '"') || (value[0] == '„' && value[^1] is '“' or '”')
                || (value[0] == '“' && value[^1] == '”')))
                value = value[1..^1].Trim();
        }
        return value;
    }

    public static bool ContainsScaffolding(string? text) =>
        !string.IsNullOrWhiteSpace(text) && LegacyPhrases.Any(p => Contains(text, p));

    private static bool Contains(string text, string phrase) => Regex.IsMatch(text, Pattern(phrase),
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250));
    private static string Pattern(string phrase) => Regex.Escape(phrase).Replace(@"\ ", @"\s*");
}
