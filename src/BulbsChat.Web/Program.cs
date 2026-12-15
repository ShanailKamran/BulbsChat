using BulbsChat.Data;
using BulbsChat.Data.Entities;
using BulbsChat.Web.Endpoints;
using BulbsChat.Web.Hubs;
using BulbsChat.Web.Services;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Host=localhost;Port=5432;Database=bulbschat;Username=bulbschat_admin;Password=bulbschat_dev_password_change_me";

builder.Services.AddDbContext<BulbsChatDbContext>(options =>
    options.UseNpgsql(connectionString));

builder.Services.AddIdentity<AppUser, IdentityRole<Guid>>(options =>
    {
        options.Password.RequireDigit = true;
        options.Password.RequiredLength = 8;
        options.Password.RequireNonAlphanumeric = false;
        options.Password.RequireUppercase = false;
        options.User.RequireUniqueEmail = true;
    })
    .AddEntityFrameworkStores<BulbsChatDbContext>()
    .AddDefaultTokenProviders();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.LoginPath = "/Account/Login";
    options.LogoutPath = "/Account/Logout";
    options.AccessDeniedPath = "/Account/Login";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
});

builder.Services.AddScoped<ChatService>();
builder.Services.AddRazorPages();
builder.Services.AddSignalR();
builder.Services.AddHealthChecks();

var app = builder.Build();

app.UseExceptionHandler(errApp =>
{
    errApp.Run(async context =>
    {
        var ex = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        if (context.Request.Path.StartsWithSegments("/api"))
        {
            context.Response.ContentType = "application/json";
            context.Response.StatusCode = ex switch
            {
                ArgumentException => StatusCodes.Status400BadRequest,
                UnauthorizedAccessException => StatusCodes.Status403Forbidden,
                KeyNotFoundException => StatusCodes.Status404NotFound,
                InvalidOperationException => StatusCodes.Status409Conflict,
                PostgresException pg when pg.SqlState == "23505" => StatusCodes.Status409Conflict,
                PostgresException pg when pg.SqlState == "42501" => StatusCodes.Status403Forbidden,
                PostgresException pg when pg.SqlState == "23514" => StatusCodes.Status400BadRequest,
                _ => StatusCodes.Status500InternalServerError
            };
            await context.Response.WriteAsJsonAsync(new { error = ex?.Message ?? "Unexpected server error." });
            return;
        }

        context.Response.Redirect("/Error");
    });
});

if (!app.Environment.IsDevelopment())
{
    app.UseHsts();
}

app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapRazorPages();
app.MapChatApi();
app.MapHub<ChatHub>("/hubs/chat");
app.MapHealthChecks("/health");

await DemoUserSeeder.EnsureDemoPasswordsAsync(app.Services);

app.Run();

public partial class Program;
