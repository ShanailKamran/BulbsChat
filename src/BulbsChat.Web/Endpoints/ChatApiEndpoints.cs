using System.Security.Claims;
using BulbsChat.Web.Hubs;
using BulbsChat.Web.Models;
using BulbsChat.Web.Services;
using Microsoft.AspNetCore.SignalR;

namespace BulbsChat.Web.Endpoints;

public static class ChatApiEndpoints
{
    public static IEndpointRouteBuilder MapChatApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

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

    private static Guid GetUserId(ClaimsPrincipal user) =>
        Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? throw new UnauthorizedAccessException("User ID claim missing."));
}
