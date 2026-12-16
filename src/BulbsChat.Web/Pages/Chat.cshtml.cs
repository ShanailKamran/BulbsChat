using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace BulbsChat.Web.Pages;

// Cookie only, so signed-out visitors are redirected to login (the API also accepts bearer tokens and would answer 401).
[Authorize(AuthenticationSchemes = "Identity.Application")]
public class ChatModel : PageModel
{
    public void OnGet()
    {
    }
}
