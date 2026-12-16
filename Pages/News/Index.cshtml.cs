using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Webezida.Data;

namespace Webezida.Pages.News;

[AllowAnonymous]
public sealed class IndexModel : PublicNewsPageModel
{
    public IndexModel(AppDbContext db) : base(db) { }

    public IReadOnlyList<PublicNewsArticle> Items { get; private set; } = [];
    public string Search { get; private set; } = "";
    public string Category { get; private set; } = "";

    public async Task<IActionResult> OnGetAsync(string language, string? q, string? category,
        CancellationToken cancellationToken)
    {
        if (!TrySetLanguage(language)) return NotFound();

        Search = (q ?? "").Trim();
        if (Search.Length > 120) Search = Search[..120];
        Category = (category ?? "").Trim().ToLowerInvariant();
        if (Category.Length > 32) Category = Category[..32];

        var query = PublishedItems();
        if (Search.Length > 0)
            query = query.Where(item => item.Title.Contains(Search)
                || (item.GeneratedTitle ?? "").Contains(Search)
                || (item.GeneratedLead ?? "").Contains(Search)
                || item.Tags.Contains(Search)
                || item.SourceTags.Contains(Search));
        if (Category.Length > 0 && Category != "all")
            query = query.Where(item => item.Category == Category);

        var rows = await ProjectRows(query
            .OrderByDescending(item => item.PublishedAt)
            .ThenByDescending(item => item.Id)
            .Take(100))
            .ToListAsync(cancellationToken);
        Items = rows.Select(ToArticle).ToArray();
        var suffix = Search.Length > 0 ? $" — {Search}" : Category.Length > 0 ? $" — {Category}" : "";
        SetMeta($"{Text.News}{suffix}",
            Items.Count == 0 ? Text.EmptyFeed : $"{Text.News}: {Items.Count} published materials.",
            $"/news/{ActiveLanguage}");
        return Page();
    }
}
