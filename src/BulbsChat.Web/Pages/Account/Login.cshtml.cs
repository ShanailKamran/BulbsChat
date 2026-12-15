using System.ComponentModel.DataAnnotations;
using BulbsChat.Data.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace BulbsChat.Web.Pages.Account;

public class LoginModel : PageModel
{
    private readonly SignInManager<AppUser> _signInManager;
    private readonly UserManager<AppUser> _userManager;

    public LoginModel(SignInManager<AppUser> signInManager, UserManager<AppUser> userManager)
    {
        _signInManager = signInManager;
        _userManager = userManager;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public class InputModel
    {
        [Required]
        public string Identifier { get; set; } = string.Empty;

        [Required]
        [DataType(DataType.Password)]
        public string Password { get; set; } = string.Empty;

        public bool RememberMe { get; set; } = true;
    }

    public IActionResult OnGet()
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToPage("/Chat");
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(string? returnUrl = null)
    {
        if (!ModelState.IsValid)
            return Page();

        var id = Input.Identifier.Trim();
        var user = id.Contains('@')
            ? await _userManager.FindByEmailAsync(id)
            : await _userManager.FindByNameAsync(id);

        if (user is null || !user.IsActive)
        {
            ModelState.AddModelError(string.Empty, "Invalid credentials or inactive account.");
            return Page();
        }

        var result = await _signInManager.PasswordSignInAsync(
            user, Input.Password, Input.RememberMe, lockoutOnFailure: true);

        if (result.Succeeded)
            return LocalRedirect(string.IsNullOrEmpty(returnUrl) ? "/Chat" : returnUrl);

        ModelState.AddModelError(string.Empty, result.IsLockedOut
            ? "Account temporarily locked. Try again later."
            : "Invalid credentials.");
        return Page();
    }
}
