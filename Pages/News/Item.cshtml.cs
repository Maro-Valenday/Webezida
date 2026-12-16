using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Webezida.Data;

namespace Webezida.Pages.News;

[AllowAnonymous]
public sealed class ItemModel : PublicNewsPageModel
{
    public ItemModel(AppDbContext db) : base(db) { }

    public PublicNewsArticle Article { get; private set; } = null!;

    public async Task<IActionResult> OnGetAsync(string language, int id, CancellationToken cancellationToken)
    {
        if (!TrySetLanguage(language)) return NotFound();

        var row = await ProjectRows(PublishedItems().Where(item => item.Id == id))
            .FirstOrDefaultAsync(cancellationToken);
        if (row is null) return NotFound();

        Article = ToArticle(row);
        SetMeta(Article.Title,
            string.IsNullOrWhiteSpace(Article.Lead) ? Article.Summary : Article.Lead,
            $"/news/{ActiveLanguage}/{Article.Id}", Article.ImagePath);
        return Page();
    }
}
