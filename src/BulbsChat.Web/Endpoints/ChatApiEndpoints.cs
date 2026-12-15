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
    private const long MaxImageBytes = 2 * 1024 * 1024;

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

        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapPost("/me/avatar", async (IFormFile file, ClaimsPrincipal user, UserManager<AppUser> users, CancellationToken ct) =>
        {
            var me = await users.FindByIdAsync(GetUserId(user).ToString())
                ?? throw new UnauthorizedAccessException("User not found.");
            var (fileName, _, _) = await SaveImageAsync(file, avatarDir, ct);

            var old = me.AvatarUrl;
            me.AvatarUrl = $"/avatars/{fileName}";
            me.UpdatedAt = DateTimeOffset.UtcNow;
            await users.UpdateAsync(me);
            if (old?.StartsWith("/avatars/") == true)
                File.Delete(Path.Combine(avatarDir, Path.GetFileName(old)));

            return Results.Ok(new { avatarUrl = me.AvatarUrl });
        }).DisableAntiforgery(); // cookie is SameSite=Lax, so cross-site multipart posts carry no session

        // Share an image in a channel: creates a message (caption or a camera glyph) with the image attached.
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

            var (fileName, contentType, sha) = await SaveImageAsync(file, uploadDir, ct);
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

        api.MapGet("/workspace", async (ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
            Results.Ok(await chat.GetWorkspaceAsync(GetUserId(user), ct)));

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
            IHubContext<ChatHub> hub,
            CancellationToken ct) =>
        {
            var fixedReq = req with { ChannelId = channelId };
            var result = await chat.SendMessageIdempotentAsync(GetUserId(user), fixedReq, ct);
            if (!result.WasDuplicate)
            {
                await hub.Clients.Group(ChatHub.GroupName(channelId))
                    .SendAsync("MessageReceived", result.Message, ct);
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

        api.MapGet("/search", async (string q, ClaimsPrincipal user, ChatService chat, CancellationToken ct) =>
            Results.Ok(await chat.SearchMessagesAsync(GetUserId(user), q, 30, ct)));

        return app;
    }

    public const string ImageOnlyContent = "\U0001F4F7";

    // Validates size and magic bytes, then writes the file under a random name. Returns (name, content type, sha256).
    private static async Task<(string FileName, string ContentType, string Sha256)> SaveImageAsync(IFormFile file, string dir, CancellationToken ct)
    {
        if (file.Length is 0 or > MaxImageBytes)
            throw new ArgumentException("Image must be between 1 byte and 2 MB.");

        var head = new byte[12];
        await using (var s = file.OpenReadStream())
            await s.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct);
        var ext = DetectImageExtension(head)
            ?? throw new ArgumentException("Only PNG, JPEG, GIF or WebP images are allowed.");

        var fileName = $"{Guid.NewGuid():N}{ext}";
        await using (var dest = File.Create(Path.Combine(dir, fileName)))
        await using (var src = file.OpenReadStream())
            await src.CopyToAsync(dest, ct);
        await using var hashStream = file.OpenReadStream();
        var sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(hashStream, ct));
        var contentType = ext switch { ".png" => "image/png", ".jpg" => "image/jpeg", ".gif" => "image/gif", _ => "image/webp" };
        return (fileName, contentType, sha);
    }

    // Trust the file's magic bytes, not its name or Content-Type.
    public static string? DetectImageExtension(ReadOnlySpan<byte> h) =>
        h.Length >= 4 && h[0] == 0x89 && h[1..4].SequenceEqual("PNG"u8) ? ".png"
        : h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF ? ".jpg"
        : h.Length >= 6 && (h[..6].SequenceEqual("GIF87a"u8) || h[..6].SequenceEqual("GIF89a"u8)) ? ".gif"
        : h.Length >= 12 && h[..4].SequenceEqual("RIFF"u8) && h[8..12].SequenceEqual("WEBP"u8) ? ".webp"
        : null;

    private static Guid GetUserId(ClaimsPrincipal user) =>
        Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? throw new UnauthorizedAccessException("User ID claim missing."));
}
