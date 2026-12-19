using System.Security.Claims;
using System.Security.Cryptography;
using BulbsChat.Data.Entities;
using BulbsChat.Web.Hubs;
using BulbsChat.Web.Models;
using BulbsChat.Web.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;

namespace BulbsChat.Web.Endpoints;

public static class ChatApiEndpoints
{
    public static IEndpointRouteBuilder MapChatApi(this IEndpointRouteBuilder app, string avatarDir, string uploadDir)
    {
        // Agent login: returns { accessToken, expiresIn, refreshToken } for Bearer auth on every /api route.
        app.MapPost("/api/agent/login", async (AgentLoginRequest req, SignInManager<AppUser> signIn) =>
        {
            var user = await signIn.UserManager.FindByNameAsync(req.UserName ?? "");
            if (user is null || !user.IsActive)
                return Results.Unauthorized();
            var check = await signIn.CheckPasswordSignInAsync(user, req.Password ?? "", lockoutOnFailure: true);
            if (!check.Succeeded)
                return Results.Unauthorized();
            var principal = await signIn.CreateUserPrincipalAsync(user);
            return Results.SignIn(principal, authenticationScheme: IdentityConstants.BearerScheme);
        });

        var api = app.MapGroup("/api").RequireAuthorization("api");

        api.MapPost("/me/avatar", async (IFormFile file, ClaimsPrincipal user, UserManager<AppUser> users, ChatService chat, CancellationToken ct) =>
        {
            var me = await users.FindByIdAsync(GetUserId(user).ToString())
                ?? throw new UnauthorizedAccessException("User not found.");
            var (fileName, _, _) = await SaveImageAsync(file, avatarDir, await MaxBytes(chat, ct), ct);

            var old = me.AvatarUrl;
            me.AvatarUrl = $"/avatars/{fileName}";
            me.UpdatedAt = DateTimeOffset.UtcNow;
            await users.UpdateAsync(me);
            if (old?.StartsWith("/avatars/") == true)
                File.Delete(Path.Combine(avatarDir, Path.GetFileName(old)));

            return Results.Ok(new { avatarUrl = me.AvatarUrl });
        }).DisableAntiforgery(); // cookie is SameSite=Lax, so cross-site multipart posts carry no session

        api.MapPut("/me/profile", async (UpdateProfileRequest req, ClaimsPrincipal user, UserManager<AppUser> users) =>
        {
            var me = await users.FindByIdAsync(GetUserId(user).ToString()) ?? throw new UnauthorizedAccessException("User not found.");
            var name = req.DisplayName?.Trim() ?? "";
            if (name.Length is < 1 or > 100) throw new ArgumentException("Display name must be 1-100 characters.");
            var status = req.StatusText?.Trim();
            if (status?.Length > 160) throw new ArgumentException("Status must be 160 characters or fewer.");
            me.DisplayName = name;
            me.StatusText = string.IsNullOrEmpty(status) ? null : status;
            me.UpdatedAt = DateTimeOffset.UtcNow;
            await users.UpdateAsync(me);
            return Results.Ok(new { me.DisplayName, me.StatusText });
        });

        // Share an image, GIF, video or audio file in a channel: creates a message (caption or a camera glyph) with the file attached.
        api.MapPost("/channels/{channelId:guid}/images", async (
            Guid channelId,
            IFormFile file,
            [FromForm] string? caption,
            ClaimsPrincipal user,
            ChatService chat,
            IHubContext<ChatHub> hub,
            CancellationToken ct) =>
        {
            var userId = GetUserId(user);
            if (!await chat.UserCanAccessChannelAsync(userId, channelId, ct))
                throw new UnauthorizedAccessException("No access to this channel.");

            var (fileName, contentType, sha) = await SaveImageAsync(file, uploadDir, await MaxBytes(chat, ct), ct, media: true);
            var text = string.IsNullOrWhiteSpace(caption) ? ImageOnlyContent : caption.Trim();
            var sent = await chat.SendMessageIdempotentAsync(userId, new SendMessageRequest(channelId, Guid.NewGuid(), text), ct);
            var att = await chat.AddAttachmentAsync(userId, sent.Message.Id, Path.GetFileName(file.FileName) is { Length: > 0 } n ? n[..Math.Min(n.Length, 255)] : fileName,
                contentType, file.Length, $"/uploads/{fileName}", sha, ct);
            var msg = sent.Message with { Attachments = [att] };
            await hub.Clients.Group(ChatHub.GroupName(channelId)).SendAsync("MessageReceived", msg, ct);
            return Results.Ok(sent with { Message = msg });
        }).DisableAntiforgery();

        api.MapPost("/messages/{messageId:guid}/hide", async (Guid messageId, ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
        {
            await chat.HideMessageForUserAsync(GetUserId(user), messageId, ct);
            return Results.NoContent();
        });

        api.MapGet("/workspace", async (ClaimsPrincipal user, ChatService chat, IConfiguration cfg, CancellationToken ct) =>
            Results.Ok(await chat.GetWorkspaceAsync(GetUserId(user), ct) with { GifsEnabled = !string.IsNullOrEmpty(cfg["Giphy:ApiKey"]) }));

        api.MapPost("/channels/{channelId:guid}/close", async (Guid channelId, ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
        {
            await chat.CloseDmAsync(GetUserId(user), channelId, ct);
            return Results.NoContent();
        });

        // E2E keys: the public key is readable by any signed-in user, the wrapped private key only by its owner.
        api.MapGet("/me/e2e", async (ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
        {
            var (pub, wrapped) = await chat.GetE2eKeysAsync(GetUserId(user), ct);
            return Results.Ok(new { publicKey = pub, wrappedKey = wrapped });
        });
        api.MapPut("/me/e2e", async (E2eKeysRequest req, ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
        {
            await chat.SetE2eKeysAsync(GetUserId(user), req.PublicKey ?? "", req.WrappedKey ?? "", ct);
            return Results.NoContent();
        });
        api.MapGet("/users/{userId:guid}/e2e", async (Guid userId, ChatService chat, CancellationToken ct) =>
            Results.Ok(new { publicKey = (await chat.GetE2eKeysAsync(userId, ct)).PublicKey }));

        // GIPHY search through the server so the API key stays private. Empty q = trending.
        api.MapGet("/gifs", async (string? q, IConfiguration cfg, IHttpClientFactory http, CancellationToken ct) =>
        {
            var key = cfg["Giphy:ApiKey"];
            if (string.IsNullOrEmpty(key)) return Results.Json(new { error = "GIF search isn't set up." }, statusCode: 404);
            var url = string.IsNullOrWhiteSpace(q)
                ? $"https://api.giphy.com/v1/gifs/trending?api_key={key}&limit=24&rating=pg-13"
                : $"https://api.giphy.com/v1/gifs/search?api_key={key}&limit=24&rating=pg-13&q={Uri.EscapeDataString(q.Trim()[..Math.Min(q.Trim().Length, 50)])}";
            using var doc = System.Text.Json.JsonDocument.Parse(await http.CreateClient().GetStringAsync(url, ct));
            var gifs = doc.RootElement.GetProperty("data").EnumerateArray().Select(g => new
            {
                title = g.GetProperty("title").GetString(),
                url = g.GetProperty("images").GetProperty("fixed_height").GetProperty("url").GetString(),
                preview = g.GetProperty("images").GetProperty("fixed_height_small").GetProperty("url").GetString()
            }).ToList();
            return Results.Ok(gifs);
        });

        api.MapGet("/presence", () => Results.Ok(ChatHub.OnlineUserIds));

        api.MapGet("/users", async (ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
            Results.Ok(await chat.ListActiveUsersAsync(GetUserId(user), ct)));

        api.MapPost("/servers", async (ClaimsPrincipal user, CreateServerRequest req, ChatService chat, CancellationToken ct) =>
        {
            var (serverId, defaultChannelId) = await chat.CreateServerAsync(GetUserId(user), req, ct);
            return Results.Created($"/api/servers/{serverId}", new { serverId, defaultChannelId });
        });

        api.MapPost("/servers/{serverId:guid}/join", async (Guid serverId, ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
        {
            await chat.JoinServerAsync(GetUserId(user), serverId, ct);
            return Results.Ok();
        });

        api.MapPost("/servers/{serverId:guid}/leave", async (Guid serverId, ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
        {
            await chat.LeaveServerAsync(GetUserId(user), serverId, ct);
            return Results.Ok();
        });

        api.MapPost("/servers/{serverId:guid}/channels", async (Guid serverId, ClaimsPrincipal user, CreateChannelRequest req, ChatService chat, CancellationToken ct) =>
        {
            var ch = await chat.CreateChannelAsync(GetUserId(user), serverId, req, ct);
            return Results.Created($"/api/channels/{ch.Id}", ch);
        });

        api.MapPost("/dms", async (ClaimsPrincipal user, CreateDmRequest req, ChatService chat, CancellationToken ct) =>
        {
            var dm = await chat.GetOrCreateDmAsync(GetUserId(user), req.TargetUserId, ct);
            return Results.Ok(dm);
        });

        api.MapGet("/channels/{channelId:guid}/messages", async (
            Guid channelId,
            DateTimeOffset? beforeSentAt,
            Guid? beforeId,
            int? limit,
            ClaimsPrincipal user,
            ChatService chat,
            CancellationToken ct) =>
        {
            var page = await chat.GetChannelMessagesAsync(GetUserId(user), channelId, beforeSentAt, beforeId, limit ?? 50, ct);
            return Results.Ok(page);
        });

        api.MapPost("/channels/{channelId:guid}/messages", async (
            Guid channelId,
            SendMessageRequest req,
            ClaimsPrincipal user,
            ChatService chat,
            ChatBotService bot,
            IHubContext<ChatHub> hub,
            CancellationToken ct) =>
        {
            var fixedReq = req with { ChannelId = channelId };
            var result = await chat.SendMessageIdempotentAsync(GetUserId(user), fixedReq, ct);
            if (!result.WasDuplicate)
            {
                await hub.Clients.Group(ChatHub.GroupName(channelId))
                    .SendAsync("MessageReceived", result.Message, ct);
                bot.OnMessageSent(result.Message);
            }
            return Results.Ok(result);
        });

        api.MapPut("/messages/{messageId:guid}", async (
            Guid messageId,
            EditMessageRequest req,
            ClaimsPrincipal user,
            ChatService chat,
            IHubContext<ChatHub> hub,
            CancellationToken ct) =>
        {
            var updated = await chat.EditMessageAsync(GetUserId(user), messageId, req.Content, ct);
            await hub.Clients.Group(ChatHub.GroupName(updated.ChannelId))
                .SendAsync("MessageEdited", updated, ct);
            return Results.Ok(updated);
        });

        api.MapDelete("/messages/{messageId:guid}", async (
            Guid messageId,
            ClaimsPrincipal user,
            ChatService chat,
            IHubContext<ChatHub> hub,
            CancellationToken ct) =>
        {
            var (channelId, deletedId) = await chat.SoftDeleteMessageAsync(GetUserId(user), messageId, ct);
            await hub.Clients.Group(ChatHub.GroupName(channelId))
                .SendAsync("MessageDeleted", new { ChannelId = channelId, MessageId = deletedId }, ct);
            return Results.NoContent();
        });

        api.MapPost("/channels/{channelId:guid}/read", async (
            Guid channelId,
            MarkReadRequest req,
            ClaimsPrincipal user,
            ChatService chat,
            CancellationToken ct) =>
        {
            await chat.MarkChannelReadAsync(GetUserId(user), channelId, req.LastReadMessageId, ct);
            return Results.Ok();
        });

        api.MapPost("/messages/{messageId:guid}/reactions", async (Guid messageId, ReactRequest req, ClaimsPrincipal user,
            ChatService chat, IHubContext<ChatHub> hub, CancellationToken ct) =>
        {
            var (channelId, reactions) = await chat.ToggleReactionAsync(GetUserId(user), messageId, req.Emoji, ct);
            await hub.Clients.Group(ChatHub.GroupName(channelId))
                .SendAsync("ReactionsChanged", new { ChannelId = channelId, MessageId = messageId, Reactions = reactions }, ct);
            return Results.Ok(reactions);
        });

        // ---- server management: owner/admins of the server, or a global admin ----
        var srv = api.MapGroup("/servers/{serverId:guid}").AddEndpointFilter(async (ctx, next) =>
        {
            var http = ctx.HttpContext;
            var serverId = Guid.Parse((string)http.Request.RouteValues["serverId"]!);
            var chat = http.RequestServices.GetRequiredService<ChatService>();
            var userId = GetUserId(http.User);
            // reading the member list only needs membership
            var ok = http.Request.Method == "GET" && http.Request.Path.Value!.EndsWith("/members")
                ? await chat.GetServerRoleAsync(userId, serverId) is not null || await chat.IsGlobalAdminAsync(userId)
                : await chat.CanManageServerAsync(userId, serverId);
            return ok ? await next(ctx) : Results.Json(new { error = "Only this server's admins can do that." }, statusCode: 403);
        });

        srv.MapGet("/members", async (Guid serverId, ChatService chat, CancellationToken ct) =>
            Results.Ok(await chat.ListMembersAsync(serverId, ct)));

        srv.MapPost("/members", async (Guid serverId, AddMemberRequest req, ChatService chat, CancellationToken ct) =>
        {
            await chat.AddMemberAsync(serverId, req.UserId, ct);
            return Results.Ok();
        });

        // Only the owner (or a global admin) makes or removes admins.
        srv.MapPut("/members/{memberId:guid}/role", async (Guid serverId, Guid memberId, SetRoleRequest req, ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
        {
            var me = GetUserId(user);
            if (await chat.GetServerRoleAsync(me, serverId, ct) != "owner" && !await chat.IsGlobalAdminAsync(me, ct))
                return Results.Json(new { error = "Only the owner can assign admins." }, statusCode: 403);
            await chat.SetMemberRoleAsync(serverId, memberId, req.Role, ct);
            return Results.Ok();
        });

        srv.MapPut("", async (Guid serverId, UpdateServerRequest req, ChatService chat, CancellationToken ct) =>
        {
            await chat.UpdateServerAsync(serverId, req, ct);
            return Results.Ok();
        });

        // Deleting a whole server: its owner or a global admin, not other server admins.
        srv.MapDelete("", async (Guid serverId, ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
        {
            var me = GetUserId(user);
            if (await chat.GetServerRoleAsync(me, serverId, ct) != "owner" && !await chat.IsGlobalAdminAsync(me, ct))
                return Results.Json(new { error = "Only the owner can delete the server." }, statusCode: 403);
            await chat.DeleteServerAsync(serverId, ct);
            return Results.NoContent();
        });

        srv.MapDelete("/members/{memberId:guid}", async (Guid serverId, Guid memberId, ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
        {
            await chat.RemoveMemberAsync(GetUserId(user), serverId, memberId, ct);
            return Results.NoContent();
        });

        srv.MapPost("/icon", async (Guid serverId, IFormFile file, ChatService chat, CancellationToken ct) =>
        {
            var (fileName, _, _) = await SaveImageAsync(file, uploadDir, await MaxBytes(chat, ct), ct);
            var url = $"/uploads/{fileName}";
            await chat.SetServerIconAsync(serverId, url, ct);
            return Results.Ok(new { iconUrl = url });
        }).DisableAntiforgery();

        srv.MapPost("/emojis", async (Guid serverId, IFormFile file, [FromForm] string name, ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
            Results.Ok(await AddEmoji(serverId, file, name, user, chat, uploadDir, ct))).DisableAntiforgery();

        api.MapDelete("/channels/{channelId:guid}", async (Guid channelId, ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
        {
            if (await chat.GetChannelServerAsync(channelId, ct) is not { } serverId || !await chat.CanManageServerAsync(GetUserId(user), serverId, ct))
                return Results.Json(new { error = "Only this server's admins can delete channels." }, statusCode: 403);
            await chat.DeleteChannelAsync(channelId, ct);
            return Results.NoContent();
        });

        api.MapDelete("/emojis/{emojiId:guid}", async (Guid emojiId, ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
        {
            var me = GetUserId(user);
            var ok = await chat.GetEmojiServerAsync(emojiId, ct) is { } sid
                ? await chat.CanManageServerAsync(me, sid, ct)
                : await chat.IsGlobalAdminAsync(me, ct);
            if (!ok) return Results.Json(new { error = "Not allowed." }, statusCode: 403);
            await chat.DeleteEmojiAsync(emojiId, ct);
            return Results.NoContent();
        });

        // ---- global admin ----
        var admin = api.MapGroup("/admin").AddEndpointFilter(async (ctx, next) =>
            await ctx.HttpContext.RequestServices.GetRequiredService<ChatService>().IsGlobalAdminAsync(GetUserId(ctx.HttpContext.User))
                ? await next(ctx)
                : Results.Json(new { error = "Global admins only." }, statusCode: 403));

        admin.MapGet("/users", async (ChatService chat, CancellationToken ct) => Results.Ok(await chat.ListAllUsersAsync(ct)));

        admin.MapPost("/users/{targetId:guid}/ban", async (Guid targetId, BanRequest req, UserManager<AppUser> users) =>
        {
            var target = await users.FindByIdAsync(targetId.ToString());
            if (target is null) return Results.NotFound();
            if (target.IsGlobalAdmin) return Results.Json(new { error = "Global admins can't be banned." }, statusCode: 400);
            target.IsActive = !req.Banned;
            target.UpdatedAt = DateTimeOffset.UtcNow;
            await users.UpdateAsync(target);
            await users.UpdateSecurityStampAsync(target); // signs them out within a minute (see SecurityStampValidatorOptions)
            return Results.Ok();
        });

        admin.MapGet("/servers", async (ChatService chat, CancellationToken ct) => Results.Ok(await chat.ListAllServersAsync(ct)));

        admin.MapDelete("/servers/{serverId:guid}", async (Guid serverId, ChatService chat, CancellationToken ct) =>
        {
            await chat.DeleteServerAsync(serverId, ct);
            return Results.NoContent();
        });

        admin.MapGet("/settings", async (ChatService chat, CancellationToken ct) => Results.Ok(new SettingsDto(await chat.GetMaxUploadMbAsync(ct))));

        admin.MapPut("/settings", async (SettingsDto req, ChatService chat, CancellationToken ct) =>
        {
            await chat.SetMaxUploadMbAsync(req.MaxUploadMb, ct);
            return Results.Ok(req);
        });

        admin.MapPost("/emojis", async (IFormFile file, [FromForm] string name, ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
            Results.Ok(await AddEmoji(null, file, name, user, chat, uploadDir, ct))).DisableAntiforgery();

        api.MapGet("/search", async (string q, ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
            Results.Ok(await chat.SearchMessagesAsync(GetUserId(user), q, 30, ct)));

        return app;
    }

    public const string ImageOnlyContent = "\U0001F4F7";

    private static async Task<long> MaxBytes(ChatService chat, CancellationToken ct) => await chat.GetMaxUploadMbAsync(ct) * 1024L * 1024;

    private const long MaxEmojiBytes = 512 * 1024;

    private static async Task<EmojiDto> AddEmoji(Guid? serverId, IFormFile file, string name, ClaimsPrincipal user, ChatService chat, string uploadDir, CancellationToken ct)
    {
        var (fileName, _, _) = await SaveImageAsync(file, uploadDir, MaxEmojiBytes, ct);
        try
        {
            return await chat.AddEmojiAsync(serverId, name, $"/uploads/{fileName}", GetUserId(user), ct);
        }
        catch
        {
            File.Delete(Path.Combine(uploadDir, fileName));
            throw;
        }
    }

    // Validates size and magic bytes, then writes the file under a random name. Returns (name, content type, sha256).
    private static async Task<(string FileName, string ContentType, string Sha256)> SaveImageAsync(IFormFile file, string dir, long maxBytes, CancellationToken ct, bool media = false)
    {
        if (file.Length == 0 || file.Length > maxBytes)
            throw new ArgumentException($"{(media ? "File" : "Image")} must be {(maxBytes >= 1024 * 1024 ? $"{maxBytes / (1024 * 1024)} MB" : $"{maxBytes / 1024} KB")} or smaller.");

        var head = new byte[16];
        await using (var s = file.OpenReadStream())
            await s.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        var ext = (media ? DetectMediaExtension(head) : DetectImageExtension(head))
            ?? throw new ArgumentException(media ? "Only images (PNG, JPEG, GIF, WebP), videos (MP4, WebM, MOV) or audio (MP3, M4A, OGG, WAV) are allowed."
                : "Only PNG, JPEG, GIF or WebP images are allowed.");

        var fileName = $"{Guid.NewGuid():N}{ext}";
        await using (var dest = File.Create(Path.Combine(dir, fileName)))
        await using (var src = file.OpenReadStream())
            await src.CopyToAsync(dest, ct);
        await using var hashStream = file.OpenReadStream();
        var sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(hashStream, ct));
        var contentType = ext switch
        {
            ".png" => "image/png", ".jpg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp",
            ".mp4" => "video/mp4", ".mov" => "video/quicktime", ".webm" => "video/webm",
            ".m4a" => "audio/mp4", ".ogg" => "audio/ogg", ".mp3" => "audio/mpeg", _ => "audio/wav"
        };
        return (fileName, contentType, sha);
    }

    // Trust the file's magic bytes, not its name or Content-Type.
    public static string? DetectImageExtension(ReadOnlySpan<byte> h) =>
        h.Length >= 4 && h[0] == 0x89 && h[1..4].SequenceEqual("PNG"u8) ? ".png"
        : h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF ? ".jpg"
        : h.Length >= 6 && (h[..6].SequenceEqual("GIF87a"u8) || h[..6].SequenceEqual("GIF89a"u8)) ? ".gif"
        : h.Length >= 12 && h[..4].SequenceEqual("RIFF"u8) && h[8..12].SequenceEqual("WEBP"u8) ? ".webp"
        : null;

    // Images plus common video/audio containers, again by magic bytes.
    public static string? DetectMediaExtension(ReadOnlySpan<byte> h) =>
        DetectImageExtension(h)
        ?? (h.Length >= 12 && h[4..8].SequenceEqual("ftyp"u8) ? (h[8..12].SequenceEqual("qt  "u8) ? ".mov" : h[8..11].SequenceEqual("M4A"u8) ? ".m4a" : ".mp4")
        : h.Length >= 4 && h[0] == 0x1A && h[1] == 0x45 && h[2] == 0xDF && h[3] == 0xA3 ? ".webm"
        : h.Length >= 4 && h[..4].SequenceEqual("OggS"u8) ? ".ogg"
        : h.Length >= 3 && (h[..3].SequenceEqual("ID3"u8) || (h[0] == 0xFF && (h[1] & 0xE0) == 0xE0)) ? ".mp3"
        : h.Length >= 12 && h[..4].SequenceEqual("RIFF"u8) && h[8..12].SequenceEqual("WAVE"u8) ? ".wav"
        : null);

    private static Guid GetUserId(ClaimsPrincipal user) =>
        Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? throw new UnauthorizedAccessException("User ID claim missing."));
}
