using Webezida.Models;

namespace Webezida.Services;

/// <summary>
/// The END-OF-ARTICLE CREDIT LINE: one sentence naming the outlet a published post came from, with a
/// link to the original. It exists for the public site, which must show where the material came from.
///
/// WHY IT IS A COLUMN AND NOT PART OF THE TEXT.
/// <see cref="AttributionSanitizer"/> deliberately removes every outlet name, author label and URL
/// from the free text on every write path (TASK.md section 9: "Source metadata продолжать хранить в
/// БД/Admin", and the Copy payload must contain only title / lead / body). That control is correct
/// and it is NOT touched here. The credit therefore cannot live in GeneratedTitle / GeneratedLead /
/// GeneratedBody, and nothing in this file concatenates it into them: the sentence is a separate
/// structured field, stored next to the text and rendered by the consumer as its own line. A reader
/// of the post still gets a clean article; a reader of the feed also gets the provenance.
///
/// The two requirements are reconciled by keeping them on different surfaces, not by weakening
/// either: the sanitizer keeps owning the text, this type owns the metadata field.
///
/// The sentence is generated, never authored: <c>"Оригинальная публикация: PC Gamer (https://…)"</c>
/// is composed from <see cref="NewsItem.SourceName"/> and <see cref="NewsItem.CanonicalUrl"/>, so
/// there is no prompt to drift and no operator step to forget. Russian and English are both built
/// from the same two parts.
/// </summary>
public static class AttributionStatement
{
    /// <summary>Column width, mirrored by the DDL in <c>DbInitializer.Columns</c>.</summary>
    public const int MaxLength = 512;

    /// <summary>Language of a post is the language it was WRITTEN in (GeneratedLanguage), not the
    /// language of the feed it came from. The two differ for every Russian post built from an English
    /// source, which is the normal case here, so the credit is written in the reader's language.</summary>
    private static string EffectiveLanguage(string? generated, string? source) =>
        !string.IsNullOrWhiteSpace(generated) ? generated : (source ?? "");

    /// <summary>
    /// Composes the credit line. Returns "" when there is nothing to credit — an item with neither a
    /// source name nor a usable URL has no provenance, and inventing a sentence for it would be a
    /// lie in a field whose whole purpose is to be true.
    ///
    /// A stored value that is not an absolute http(s) URL is dropped rather than printed: the line is
    /// rendered as a link, and a relative or javascript: target in a public feed is a hazard, not a
    /// formatting detail.
    /// </summary>
    public static string Build(string? sourceName, string? originalUrl, string? language)
    {
        var name = (sourceName ?? "").Trim();
        var url = SafeUrl(originalUrl);
        if (name.Length == 0 && url.Length == 0) return "";

        // Russian for a Cyrillic target, English for everything else. An unknown code normalises to ""
        // and falls through to Russian, which is LangCatalog.Default — the same default the rest of
        // the service writes with, so a credit can never be in a third language by accident.
        var code = LangCatalog.Normalize(language);
        var cyrillic = code.Length == 0
            || LangCatalog.Supported.FirstOrDefault(p => p.Code == code)?.Script == LangScript.Cyrillic;

        var label = cyrillic ? "Оригинальная публикация" : "Original source";
        if (name.Length == 0) name = HostOf(url);
        var head = name.Length == 0 ? $"{label}: " : $"{label}: {name} (";

        // Truncate the URL, never the label: a cut that leaves "…)" instead of a half word is a
        // dead link at worst and a readable sentence at best.
        var room = MaxLength - head.Length - 1;
        if (room <= 0) return TextUtil.Truncate(head.TrimEnd(), MaxLength);
        var shown = url.Length <= room ? url : url[..Math.Max(0, room - 1)] + "…";
        return $"{head}{shown})";
    }

    /// <summary>
    /// The credit to publish for one item: the stored column when it is there, otherwise the same
    /// value composed on the spot.
    ///
    /// The fallback is what makes the contract TOTAL rather than "true for rows written after the
    /// column existed": a post published before this column was added still answers with a credit,
    /// and it is the byte-identical sentence <see cref="Ensure"/> would have written. It is a pure
    /// function of columns the public feed already exposes, and it performs NO write — a GET on the
    /// feed must not mutate the database.
    /// </summary>
    public static string For(NewsItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!string.IsNullOrWhiteSpace(item.AttributionText)) return item.AttributionText;
        return Build(item.SourceName, item.CanonicalUrl, EffectiveLanguage(item.GeneratedLanguage, item.Language));
    }

    /// <summary>
    /// Writes the credit onto a tracked item. Idempotent and deterministic — it recomputes from
    /// <see cref="NewsItem.SourceName"/>, <see cref="NewsItem.CanonicalUrl"/> and the language, so
    /// calling it twice produces the same string and calling it after an edit repairs the column
    /// instead of leaving a stale credit next to new text.
    ///
    /// Called from the generation path, so an item is never published without a credit unless it has
    /// no provenance at all.
    /// </summary>
    public static void Ensure(NewsItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        item.AttributionText = Build(
            item.SourceName, item.CanonicalUrl, EffectiveLanguage(item.GeneratedLanguage, item.Language));
    }

    /// <summary>Only an absolute http/https URL is allowed into a public credit line.</summary>
    private static string SafeUrl(string? raw)
    {
        var s = (raw ?? "").Trim();
        if (s.Length == 0) return "";
        return Uri.TryCreate(s, UriKind.Absolute, out var u)
               && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)
            ? s
            : "";
    }

    private static string HostOf(string url)
    {
        if (url.Length == 0) return "";
        try
        {
            var h = new Uri(url).Host;
            return h.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? h[4..] : h;
        }
        catch { return ""; }
    }
}
