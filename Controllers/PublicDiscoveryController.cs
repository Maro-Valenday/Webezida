using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Webezida.Data;
using Webezida.Models;
using Webezida.Services;

namespace Webezida.Controllers;

/// <summary>Small anonymous discovery surface for crawlers and feed readers.</summary>
[ApiController]
[AllowAnonymous]
public sealed class PublicDiscoveryController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IConfiguration _configuration;

    public PublicDiscoveryController(AppDbContext db, IConfiguration configuration)
    { _db = db; _configuration = configuration; }

    [HttpGet("/rss")]
    [HttpGet("/rss/{language}")]
    public async Task<IActionResult> Rss(string? language, CancellationToken ct)
    {
        var lang = string.IsNullOrWhiteSpace(language) || language.Equals("all", StringComparison.OrdinalIgnoreCase)
            ? null : LangCatalog.Normalize(language);
        if (language is not null && string.IsNullOrWhiteSpace(lang)) return NotFound();

        var query = _db.NewsItems.AsNoTracking().Where(x => PublicNewsApiController.PublicStatuses.Contains(x.Status));
        if (lang is not null) query = query.Where(x => (x.GeneratedLanguage != null && x.GeneratedLanguage != "" ? x.GeneratedLanguage : x.Language) == lang);
        var items = await query.OrderByDescending(x => x.PublishedAt).ThenByDescending(x => x.Id).Take(100)
            .Select(x => new FeedRow(x.Id, x.GeneratedTitle ?? x.Title, x.GeneratedLead ?? x.GeneratedSummary ?? "",
                x.GeneratedBody ?? "", x.GeneratedLanguage ?? x.Language, x.PublishedAt, x.CanonicalUrl, x.SourceName))
            .ToListAsync(ct);

        var baseUrl = PublicBaseUrl();
        var feedPath = lang is null ? "/rss" : "/rss/" + lang;
        var channel = new XElement("channel",
            new XElement("title", "Webezida" + (lang is null ? "" : " " + lang)),
            new XElement("link", baseUrl + feedPath),
            new XElement("description", "Webezida news feed"),
            new XElement("language", lang ?? "ru"));
        foreach (var item in items)
        {
            var articleLang = LangCatalog.Normalize(item.Language);
            var link = baseUrl + "/news/" + articleLang + "/" + item.Id;
            var description = Plain(NewsPublicationText.Clean(item.Lead) + "\n\n" + NewsPublicationText.Clean(item.Body), 1200);
            channel.Add(new XElement("item",
                new XElement("title", item.Title),
                new XElement("link", link),
                new XElement("guid", link),
                new XElement("description", description),
                new XElement("source", new XAttribute("url", SafeUrl(item.SourceUrl) ?? link), item.SourceName ?? ""),
                item.PublishedAt is { } at ? new XElement("pubDate", at.ToUniversalTime().ToString("R")) : null));
        }
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"),
            new XElement("rss", new XAttribute("version", "2.0"), channel));
        return Content(doc.ToString(SaveOptions.DisableFormatting), "application/rss+xml; charset=utf-8", Encoding.UTF8);
    }

    [HttpGet("/sitemap.xml")]
    public async Task<IActionResult> Sitemap(CancellationToken ct)
    {
        var baseUrl = PublicBaseUrl();
        XNamespace sitemap = "http://www.sitemaps.org/schemas/sitemap/0.9";
        var urls = new List<XElement>();
        foreach (var language in LangCatalog.Supported.Select(x => x.Code))
            urls.Add(new XElement(sitemap + "url", new XElement(sitemap + "loc", baseUrl + "/news/" + language)));
        var rows = await _db.NewsItems.AsNoTracking()
            .Where(x => PublicNewsApiController.PublicStatuses.Contains(x.Status))
            .OrderByDescending(x => x.UpdatedAt).Take(5000)
            .Select(x => new { x.Id, x.UpdatedAt, Language = x.GeneratedLanguage ?? x.Language }).ToListAsync(ct);
        foreach (var row in rows)
        {
            var language = LangCatalog.Normalize(row.Language);
            if (language.Length == 0) continue;
            urls.Add(new XElement(sitemap + "url",
                new XElement(sitemap + "loc", baseUrl + "/news/" + language + "/" + row.Id),
                new XElement(sitemap + "lastmod", row.UpdatedAt.ToUniversalTime().ToString("yyyy-MM-dd"))));
        }
        var doc = new XDocument(new XDeclaration("1.0", "utf-8", "yes"),
            new XElement(sitemap + "urlset", urls));
        return Content(doc.ToString(SaveOptions.DisableFormatting), "application/xml; charset=utf-8", Encoding.UTF8);
    }

    [HttpGet("/robots.txt")]
    public IActionResult Robots() => Content("User-agent: *\nAllow: /news/\nDisallow: /Admin\nDisallow: /api/admin\nSitemap: " + PublicBaseUrl() + "/sitemap.xml\n", "text/plain; charset=utf-8", Encoding.UTF8);

    private string PublicBaseUrl()
    {
        var configured = (_configuration["Site:PublicBaseUrl"] ?? "").Trim().TrimEnd('/');
        if (Uri.TryCreate(configured, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0)
            return configured;
        return $"{Request.Scheme}://{Request.Host}{Request.PathBase}".TrimEnd('/');
    }

    private static string? SafeUrl(string? value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme is "http" or "https" && uri.UserInfo.Length == 0 ? value : null;

    private static string Plain(string value, int max)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(value ?? "", "<[^>]+>", " ");
        text = System.Text.RegularExpressions.Regex.Replace(text, "\\s+", " ").Trim();
        return text.Length <= max ? text : text[..(max - 1)] + "…";
    }

    private sealed record FeedRow(int Id, string Title, string Lead, string Body, string Language,
        DateTime? PublishedAt, string SourceUrl, string? SourceName);
}
