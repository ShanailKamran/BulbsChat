using BulbsChat.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace BulbsChat.Web.Pages;

public class IndexModel : PageModel
{
    private readonly BulbsChatDbContext _db;

    public IndexModel(BulbsChatDbContext db)
    {
        _db = db;
    }

    public string DatabaseStatus { get; private set; } = "Not checked";

    public async Task<IActionResult> OnGetAsync()
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToPage("/Chat");

        try
        {
            var canConnect = await _db.Database.CanConnectAsync();
            DatabaseStatus = canConnect ? "Connected to PostgreSQL 17" : "Unavailable";
        }
        catch (Exception ex)
        {
            DatabaseStatus = $"Disconnected ({ex.GetType().Name})";
        }

        return Page();
    }
}
