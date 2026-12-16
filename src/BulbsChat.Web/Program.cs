using BulbsChat.Data;
using BulbsChat.Data.Entities;
using BulbsChat.Web.Endpoints;
using BulbsChat.Web.Hubs;
using BulbsChat.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.FileProviders;
using System.Threading.RateLimiting;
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

// Agents (scripts/LLMs) log in at /api/agent/login and send "Authorization: Bearer <token>".
builder.Services.AddAuthentication()
    .AddBearerToken(IdentityConstants.BearerScheme, o => o.BearerTokenExpiration = TimeSpan.FromHours(8));
// Only /api accepts bearer tokens; pages keep the cookie default so signed-out visitors get redirected to login.
builder.Services.AddAuthorization(o => o.AddPolicy("api",
    new AuthorizationPolicyBuilder(IdentityConstants.ApplicationScheme, IdentityConstants.BearerScheme)
        .RequireAuthenticatedUser()
        .Build()));

// Persist cookie/token keys so deploys and restarts don't sign everyone out.
var keysDir = builder.Configuration["Storage:KeysDir"];
if (!string.IsNullOrEmpty(keysDir))
    builder.Services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(keysDir));

// Bans take effect within a minute instead of the default 30.
builder.Services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.FromMinutes(1));
builder.Services.AddScoped<ChatService>();
builder.Services.AddSingleton<ChatBotService>();
builder.Services.AddHttpClient();
builder.Services.AddSingleton<LlmTalkService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LlmTalkService>());
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // /llm password: 5 tries per minute per client IP
    o.AddPolicy("llm-login", http => RateLimitPartition.GetFixedWindowLimiter(
        http.Connection.RemoteIpAddress?.ToString() ?? "?",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1) }));
});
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

// Avatars live outside the release folder so they survive deploys.
string StorageDir(string key, string fallback)
{
    var dir = builder.Configuration[key] ?? Path.Combine(app.Environment.ContentRootPath, "App_Data", fallback);
    Directory.CreateDirectory(dir);
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider(dir),
        RequestPath = "/" + fallback,
        OnPrepareResponse = c => c.Context.Response.Headers.XContentTypeOptions = "nosniff"
    });
    return dir;
}
// shortcut: uploaded files are public to anyone with the random URL; add an auth check if that matters.
var avatarDir = StorageDir("Storage:AvatarDir", "avatars");
var uploadDir = StorageDir("Storage:UploadDir", "uploads");
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapRazorPages();
app.MapChatApi(avatarDir, uploadDir);
app.MapLlm();
app.MapHub<ChatHub>("/hubs/chat");
app.MapHealthChecks("/health");

app.Run();

public partial class Program;
