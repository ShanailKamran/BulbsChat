using System.Collections.Concurrent;
using BulbsChat.Web.Hubs;
using BulbsChat.Web.Models;
using Microsoft.AspNetCore.SignalR;

namespace BulbsChat.Web.Services;

// "/chat <message>": BulbsBot answers in the same channel. Each (user, channel) has its own short context,
// so two people asking at the same moment never see each other's messages.
public sealed class ChatBotService(IServiceScopeFactory scopes, IHttpClientFactory clients, IConfiguration cfg,
    IHubContext<ChatHub> hub, ILogger<ChatBotService> log)
{
    public static readonly Guid BotUserId = Guid.Parse("00000000-0000-0000-0000-0000000000b0"); // seeded in db/01_schema.sql
    public const int ContextMessages = 4; // the model sees at most 4 messages: the new question + up to 3 earlier ones

    private sealed class Thread
    {
        public readonly SemaphoreSlim Lock = new(1, 1);   // one answer at a time per user, in order
        public readonly List<(string Role, string Content)> Messages = [];
    }

    // shortcut: contexts live in memory and reset on restart/deploy; store them in the DB if they must survive.
    private readonly ConcurrentDictionary<(Guid User, Guid Channel), Thread> _threads = new();

    public static string? GetPrompt(string content) =>
        content.StartsWith("/chat ", StringComparison.OrdinalIgnoreCase) && content[6..].Trim() is { Length: > 0 } p ? p : null;

    // Call after a message is stored and broadcast. Returns at once; the answer arrives as a normal message.
    public void OnMessageSent(MessageDto msg)
    {
        if (msg.SenderId == BotUserId || GetPrompt(msg.Content) is not { } prompt) return;
        _ = Task.Run(() => RespondAsync(msg, prompt));
    }

    // The context the model gets for the next question: earlier messages of this thread, newest last, capped.
    public static List<(string Role, string Content)> BuildContext(IReadOnlyList<(string Role, string Content)> history, string prompt) =>
        [.. history.TakeLast(ContextMessages - 1), ("user", prompt)];

    private async Task RespondAsync(MessageDto msg, string prompt)
    {
        var thread = _threads.GetOrAdd((msg.SenderId, msg.ChannelId), _ => new Thread());
        await thread.Lock.WaitAsync();
        using var typing = new CancellationTokenSource();
        try
        {
            _ = ShowTypingAsync(msg.ChannelId, typing.Token);
            var context = BuildContext(thread.Messages, prompt);
            var reply = await AuroraLlm.CompleteAsync(clients, cfg,
                $"You are BulbsBot, a helpful assistant in a group chat app, answering {msg.SenderDisplayName}. Keep replies short.",
                context, maxTokens: 300, temperature: 0.7, CancellationToken.None);
            typing.Cancel();

            if (reply is null)
                reply = "The AI model on aurora is not answering right now. Try again in a minute.";
            else
            {
                thread.Messages.Add(("user", prompt));
                thread.Messages.Add(("assistant", reply));
                if (thread.Messages.Count > ContextMessages) thread.Messages.RemoveRange(0, thread.Messages.Count - ContextMessages);
            }

            using var scope = scopes.CreateScope();
            var chat = scope.ServiceProvider.GetRequiredService<ChatService>();
            var sent = await chat.SendMessageIdempotentAsync(BotUserId,
                new SendMessageRequest(msg.ChannelId, Guid.NewGuid(), reply.Length > 4000 ? reply[..4000] : reply, msg.Id));
            await hub.Clients.Group(ChatHub.GroupName(msg.ChannelId)).SendAsync("MessageReceived", sent.Message);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "/chat reply failed in channel {Channel}", msg.ChannelId);
        }
        finally
        {
            typing.Cancel();
            thread.Lock.Release();
        }
    }

    // Clients clear "is typing" after 2 s, so repeat it while the model works.
    private async Task ShowTypingAsync(Guid channelId, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await hub.Clients.Group(ChatHub.GroupName(channelId))
                    .SendAsync("UserTyping", new { ChannelId = channelId, UserId = BotUserId, DisplayName = "BulbsBot" }, ct);
                await Task.Delay(1500, ct);
            }
        }
        catch (OperationCanceledException) { }
    }
}
