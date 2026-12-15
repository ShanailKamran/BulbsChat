using BulbsChat.Data;
using BulbsChat.Data.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace BulbsChat.Web.Services;

public static class DemoUserSeeder
{
    public const string DefaultDemoPassword = "BulbsChat#2026";

    public static async Task EnsureDemoPasswordsAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<BulbsChatDbContext>();
        var userManager = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();

        if (!await db.Database.CanConnectAsync())
            return;

        var dummyUsers = await db.Users
            .Where(u => u.IsActive && u.PasswordHash != null && u.PasswordHash.StartsWith("AQAAAAIAAYagAAAAEDummy"))
            .ToListAsync();

        foreach (var user in dummyUsers)
        {
            user.PasswordHash = userManager.PasswordHasher.HashPassword(user, DefaultDemoPassword);
            user.SecurityStamp = Guid.NewGuid().ToString();
            user.ConcurrencyStamp = Guid.NewGuid().ToString();
        }

        if (dummyUsers.Count > 0)
        {
            await db.SaveChangesAsync();
        }
    }
}
