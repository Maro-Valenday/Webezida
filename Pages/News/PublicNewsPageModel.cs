using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;
using Webezida.Controllers;
using Webezida.Data;
using Webezida.Models;
using Webezida.Services;

namespace Webezida.Pages.News;

[AllowAnonymous]
public abstract class PublicNewsPageModel : PageModel
{
    private readonly AppDbContext _db;

    protected PublicNewsPageModel(AppDbContext db) => _db = db;

    public string ActiveLanguage { get; private set; } = "";
    public PublicNewsLabels Text => PublicNewsLabels.For(ActiveLanguage);
    public IReadOnlyList<LangProfile> SupportedLanguages => LangCatalog.Supported;

    protected bool TrySetLanguage(string? language)
    {
        ActiveLanguage = LangCatalog.Normalize(language);
        if (ActiveLanguage.Length == 0) return false;

        ViewData["Language"] = ActiveLanguage;
        ViewData["LanguageLabel"] = Text.Language;
        return true;
    }

    protected void SetMeta(string title, string description, string? canonicalPath = null, string? imagePath = null)
    {
        ViewData["Title"] = string.IsNullOrWhiteSpace(title) ? Text.News : title.Trim();
        ViewData["MetaDescription"] = TextUtil.Truncate(
            Regex.Replace(description ?? string.Empty, @"\s+", " ").Trim(), 300);
        ViewData["CanonicalUrl"] = AbsoluteUrl(canonicalPath ?? Request.Path.ToString());
        ViewData["OgImage"] = SafeLocalPath(imagePath) is { } image ? AbsoluteUrl(image) : null;
    }

    protected IQueryable<NewsItem> PublishedItems()
    {
        var language = ActiveLanguage;
        return _db.NewsItems.AsNoTracking()
            .Where(item => PublicNewsApiController.PublicStatuses.Contains(item.Status))
            .Where(item => (item.GeneratedLanguage != null && item.GeneratedLanguage != ""
                ? item.GeneratedLanguage : item.Language) == language);
    }

    protected static IQueryable<PublicNewsRow> ProjectRows(IQueryable<NewsItem> items) =>
        items.Select(item => new PublicNewsRow(
                item.Id, item.GeneratedTitle, item.Title, item.GeneratedLead, item.GeneratedSummary,
                item.GeneratedBody, item.GeneratedLanguage, item.Language, item.SourceName,
                item.CanonicalUrl, item.PublishedAt, item.Category, item.Tags, item.SourceTags,
                item.SelectedImagePath, item.LocalImagePath));

    protected static PublicNewsArticle ToArticle(PublicNewsRow row) => new(
        row.Id,
        FirstNonEmpty(row.GeneratedTitle, row.Title),
        NewsPublicationText.Clean(row.GeneratedLead),
        NewsPublicationText.Clean(row.GeneratedSummary),
        NewsPublicationText.Clean(row.GeneratedBody),
        FirstNonEmpty(row.GeneratedLanguage, row.Language),
        row.SourceName ?? "",
        row.CanonicalUrl ?? "",
        SafeHttpUrl(row.CanonicalUrl),
        row.PublishedAt,
        row.Category ?? "other",
        TagDiscovery.Split(string.Join(",", new[] { row.Tags, row.SourceTags })),
        SafeLocalPath(row.SelectedImagePath) ?? SafeLocalPath(row.LocalImagePath));

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";

    private static string? SafeHttpUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !string.Equals(value, value.Trim(), StringComparison.Ordinal))
            return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || !(uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            || string.IsNullOrWhiteSpace(uri.Host)
            || uri.UserInfo.Length > 0)
            return null;
        return value;
    }

    protected static string? SafeLocalPath(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var path = value.Trim();
        if (!path.StartsWith("/images/", StringComparison.OrdinalIgnoreCase)
            || path.Contains("..", StringComparison.Ordinal)
            || path.Contains('\\', StringComparison.Ordinal)
            || path.Contains(':', StringComparison.Ordinal)
            || path.Contains("//", StringComparison.Ordinal)) return null;
        return path;
    }

    protected string AbsoluteUrl(string path)
    {
        var safePath = string.IsNullOrWhiteSpace(path) ? "/" : path.Trim();
        if (!safePath.StartsWith('/')) safePath = "/" + safePath;
        return $"{Request.Scheme}://{Request.Host}{Request.PathBase}{safePath}";
    }
}

public sealed record PublicNewsRow(
    int Id,
    string? GeneratedTitle,
    string Title,
    string? GeneratedLead,
    string? GeneratedSummary,
    string? GeneratedBody,
    string? GeneratedLanguage,
    string Language,
    string? SourceName,
    string? CanonicalUrl,
    DateTime? PublishedAt,
    string? Category,
    string? Tags,
    string? SourceTags,
    string? SelectedImagePath,
    string? LocalImagePath);

public sealed record PublicNewsArticle(
    int Id,
    string Title,
    string Lead,
    string Summary,
    string Body,
    string Language,
    string SourceName,
    string OriginalUrl,
    string? SafeOriginalUrl,
    DateTime? PublishedAt,
    string Category,
    IReadOnlyList<string> Tags,
    string? ImagePath);

public sealed record PublicNewsLabels(
    string News,
    string Language,
    string EmptyFeed,
    string ReadMore,
    string OriginalSource,
    string BackToNews)
{
    public static PublicNewsLabels For(string language) => language switch
    {
        "ru" => new("Новости", "Язык", "Пока нет опубликованных новостей на русском языке.", "Подробнее", "Первоисточник", "К новостям"),
        "uk" => new("Новини", "Мова", "Поки що немає опублікованих новин українською мовою.", "Читати далі", "Першоджерело", "До новин"),
        "bg" => new("Новини", "Език", "Все още няма публикувани новини на български език.", "Прочетете още", "Първоизточник", "Към новините"),
        "de" => new("Nachrichten", "Sprache", "Es sind noch keine Nachrichten auf Deutsch veröffentlicht.", "Weiterlesen", "Originalquelle", "Zur Nachrichtenübersicht"),
        "fr" => new("Actualités", "Langue", "Aucune actualité n’est encore publiée en français.", "Lire la suite", "Source originale", "Retour aux actualités"),
        "es" => new("Noticias", "Idioma", "Aún no hay noticias publicadas en español.", "Leer más", "Fuente original", "Volver a noticias"),
        "it" => new("Notizie", "Lingua", "Non ci sono ancora notizie pubblicate in italiano.", "Leggi tutto", "Fonte originale", "Torna alle notizie"),
        "pt" => new("Notícias", "Idioma", "Ainda não há notícias publicadas em português.", "Ler mais", "Fonte original", "Voltar às notícias"),
        "nl" => new("Nieuws", "Taal", "Er is nog geen nieuws in het Nederlands gepubliceerd.", "Lees meer", "Oorspronkelijke bron", "Terug naar het nieuws"),
        "tr" => new("Haberler", "Dil", "Bu dilde henüz yayımlanmış haber yok.", "Devamını oku", "Orijinal kaynak", "Haberlere dön"),
        "pl" => new("Wiadomości", "Język", "Nie opublikowano jeszcze wiadomości po polsku.", "Czytaj dalej", "Źródło oryginalne", "Wróć do wiadomości"),
        _ => new("News", "Language", "No news has been published in English yet.", "Read more", "Original source", "Back to news"),
    };
}
