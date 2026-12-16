using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Webezida.Pages.Admin;

public class ItemModel : PageModel
{
    [BindProperty(SupportsGet = true)]
    public int Id { get; set; }
    public void OnGet() { }
}
