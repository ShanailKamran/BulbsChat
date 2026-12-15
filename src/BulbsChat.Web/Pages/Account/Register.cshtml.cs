using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Text;
using BulbsChat.Data;
using BulbsChat.Data.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;

namespace BulbsChat.Web.Pages.Account;

public class RegisterModel : PageModel
{
    private readonly UserManager<AppUser> _userManager;
    private readonly SignInManager<AppUser> _signInManager;
    private readonly BulbsChatDbContext _db;
    private readonly string? _inviteKey;

    public RegisterModel(
        UserManager<AppUser> userManager,
        SignInManager<AppUser> signInManager,
        BulbsChatDbContext db,
        IConfiguration config)
    {
        _inviteKey = config["Registration:InviteKey"];
        _userManager = userManager;
        _signInManager = signInManager;
        _db = db;
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public class InputModel
    {
        [Required, StringLength(100, MinimumLength = 1)]
        public string DisplayName { get; set; } = string.Empty;

        [Required, StringLength(50, MinimumLength = 3)]
        public string UserName { get; set; } = string.Empty;

        [Required, EmailAddress, StringLength(255)]
        public string Email { get; set; } = string.Empty;

        [Required]
        public string HomeRegion { get; set; } = "KHI";

        [Required, StringLength(100, MinimumLength = 8)]
        [DataType(DataType.Password)]
        public string Password { get; set; } = string.Empty;

        [Required, Compare(nameof(Password), ErrorMessage = "Passwords do not match.")]
        [DataType(DataType.Password)]
        public string ConfirmPassword { get; set; } = string.Empty;

        [Required, StringLength(200)]
        public string InviteKey { get; set; } = string.Empty;
    }

    public IActionResult OnGet()
    {
        if (User.Identity?.IsAuthenticated == true)
            return RedirectToPage("/Chat");
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!ModelState.IsValid)
            return Page();

        // Fail closed: no configured key means nobody can register.
        if (string.IsNullOrEmpty(_inviteKey) || !CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(Input.InviteKey.Trim()), Encoding.UTF8.GetBytes(_inviteKey)))
        {
            ModelState.AddModelError(string.Empty, "Invalid invite key.");
            return Page();
        }

        var region = Input.HomeRegion is "KHI" or "LHE" or "ISB" ? Input.HomeRegion : "KHI";
        var user = new AppUser
        {
            Id = Guid.NewGuid(),
            UserName = Input.UserName.Trim(),
            Email = Input.Email.Trim(),
            DisplayName = Input.DisplayName.Trim(),
            HomeRegion = region,
            IsActive = true,
            EmailConfirmed = true,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };

        var result = await _userManager.CreateAsync(user, Input.Password);
        if (!result.Succeeded)
        {
            foreach (var err in result.Errors)
                ModelState.AddModelError(string.Empty, err.Description);
            return Page();
        }

        // Auto-enroll new user into the public community server if it exists
        var publicServer = await _db.Servers.AsNoTracking().FirstOrDefaultAsync(s => s.IsPublic);
        if (publicServer is not null)
        {
            _db.Memberships.Add(new Membership
            {
                ServerId = publicServer.Id,
                UserId = user.Id,
                Role = "member"
            });
            await _db.SaveChangesAsync();
        }

        await _signInManager.SignInAsync(user, isPersistent: true);
        return RedirectToPage("/Chat");
    }
}
