using System.Collections.Concurrent;
using System.Security.Claims;
using BulbsChat.Web.Models;
using BulbsChat.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace BulbsChat.Web.Hubs;

[Authorize]
public sealed class ChatHub : Hub
{
    private readonly ChatService _chat;
    private readonly ChatBotService _bot;

    public ChatHub(ChatService chat, ChatBotService bot)
    {
        _chat = chat;
        _bot = bot;
    }

    private Guid CurrentUserId =>
        Guid.Parse(Context.User?.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? throw new HubException("Not authenticated."));

    // Open connections per user (several tabs/devices count once).
    // shortcut: in-memory, so it assumes one app instance; use a shared store if the app is ever scaled out.
    private static readonly ConcurrentDictionary<Guid, int> Connections = new();

    public static IReadOnlyList<Guid> OnlineUserIds =>
        [.. Connections.Where(kv => kv.Value > 0).Select(kv => kv.Key), ChatBotService.BotUserId];

    public override async Task OnConnectedAsync()
    {
        if (Connections.AddOrUpdate(CurrentUserId, 1, (_, n) => n + 1) == 1)
            await Clients.All.SendAsync("PresenceChanged", new { UserId = CurrentUserId, Online = true });
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var id = CurrentUserId;
        if (Connections.AddOrUpdate(id, 0, (_, n) => Math.Max(0, n - 1)) == 0)
        {
            Connections.TryRemove(new KeyValuePair<Guid, int>(id, 0));
            await Clients.All.SendAsync("PresenceChanged", new { UserId = id, Online = false });
        }
        await base.OnDisconnectedAsync(exception);
    }

    public async Task JoinChannel(Guid channelId)
    {
        if (!await _chat.UserCanAccessChannelAsync(CurrentUserId, channelId))
            throw new HubException("Access denied to channel.");

        await Groups.AddToGroupAsync(Context.ConnectionId, GroupName(channelId));
    }

    public async Task LeaveChannel(Guid channelId)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, GroupName(channelId));
    }

    public async Task<SendMessageResultDto> SendMessage(SendMessageRequest request)
    {
        var result = await _chat.SendMessageIdempotentAsync(CurrentUserId, request);

        if (!result.WasDuplicate)
        {
            await Clients.Group(GroupName(request.ChannelId))
                .SendAsync("MessageReceived", result.Message);
            _bot.OnMessageSent(result.Message);
        }

        return result;
    }

    public async Task<MessageDto> EditMessage(Guid messageId, string newContent)
    {
        var updated = await _chat.EditMessageAsync(CurrentUserId, messageId, newContent);
        await Clients.Group(GroupName(updated.ChannelId))
            .SendAsync("MessageEdited", updated);
        return updated;
    }

    public async Task DeleteMessage(Guid messageId)
    {
        var (channelId, deletedId) = await _chat.SoftDeleteMessageAsync(CurrentUserId, messageId);
        await Clients.Group(GroupName(channelId))
            .SendAsync("MessageDeleted", new { ChannelId = channelId, MessageId = deletedId });
    }

    public async Task MarkRead(Guid channelId, Guid? lastReadMessageId)
    {
        await _chat.MarkChannelReadAsync(CurrentUserId, channelId, lastReadMessageId);
        await Clients.Group(GroupName(channelId))
            .SendAsync("ReadReceiptUpdated", new
            {
                ChannelId = channelId,
                UserId = CurrentUserId,
                LastReadMessageId = lastReadMessageId,
                ReadAt = DateTimeOffset.UtcNow
            });
    }

    public async Task Typing(Guid channelId)
    {
        if (!await _chat.UserCanAccessChannelAsync(CurrentUserId, channelId))
            return;

        var displayName = Context.User?.Identity?.Name ?? "Someone";
        await Clients.OthersInGroup(GroupName(channelId))
            .SendAsync("UserTyping", new { ChannelId = channelId, UserId = CurrentUserId, DisplayName = displayName });
    }

    public static string GroupName(Guid channelId) => $"channel:{channelId}";
}
