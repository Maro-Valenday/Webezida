using Microsoft.AspNetCore.Mvc.RazorPages;
using Webezida.Services;

namespace Webezida.Pages.Admin;

public class IndexModel : PageModel
{
    private readonly IConfiguration _configuration;
    public bool DeterministicOnly { get; private set; }

    public IndexModel(IConfiguration configuration) => _configuration = configuration;

    public void OnGet() => DeterministicOnly = NewsroomRuntime.DeterministicOnly(_configuration);
}
