using BulbsChat.Data;
using BulbsChat.Web.Models;
using BulbsChat.Web.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace BulbsChat.Tests;

public class ChatServiceIntegrationTests
{
    private static readonly string ConnStr =
        Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
        ?? "Host=localhost;Port=5432;Database=bulbschat;Username=bulbschat_admin;Password=bulbschat_dev_password_change_me";

    private static readonly Guid TahaId = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid ShanailId = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid GeneralChannelId = Guid.Parse("40000000-0000-0000-0000-000000000001");

    private static BulbsChatDbContext CreateDb()
    {
        var opts = new DbContextOptionsBuilder<BulbsChatDbContext>()
            .UseNpgsql(ConnStr)
            .Options;
        return new BulbsChatDbContext(opts);
    }

    [Fact]
    public async Task SendMessage_IdempotencyKey_RejectsDuplicateAndSortsOutOfOrder()
    {
        await using var db = CreateDb();
        if (!await db.Database.CanConnectAsync()) return;

        var chat = new ChatService(db);
        var idemKey = Guid.NewGuid();
        var lateTimestamp = DateTimeOffset.UtcNow.AddMinutes(-15);
        var newerTimestamp = DateTimeOffset.UtcNow.AddMinutes(-1);

        var first = await chat.SendMessageIdempotentAsync(ShanailId, new SendMessageRequest(
            GeneralChannelId, idemKey, "Phase 2 idempotency integration check", null, newerTimestamp));

        var duplicate = await chat.SendMessageIdempotentAsync(ShanailId, new SendMessageRequest(
            GeneralChannelId, idemKey, "Phase 2 idempotency integration check", null, newerTimestamp));

        var outOfOrder = await chat.SendMessageIdempotentAsync(TahaId, new SendMessageRequest(
            GeneralChannelId, Guid.NewGuid(), "Delayed earlier message for ordering check", null, lateTimestamp));

        try
        {
            Assert.False(first.WasDuplicate);
            Assert.True(duplicate.WasDuplicate);
            Assert.Equal(first.Message.Id, duplicate.Message.Id);

            var page = await chat.GetChannelMessagesAsync(ShanailId, GeneralChannelId, null, null, 50);
            var idxLate = page.Messages.ToList().FindIndex(m => m.Id == outOfOrder.Message.Id);
            var idxNew = page.Messages.ToList().FindIndex(m => m.Id == first.Message.Id);
            Assert.True(idxLate >= 0 && idxNew >= 0 && idxLate < idxNew,
                "Out-of-order delayed message should sort before newer message by ClientSentAt.");
        }
        finally
        {
            await chat.SoftDeleteMessageAsync(ShanailId, first.Message.Id);
            await chat.SoftDeleteMessageAsync(TahaId, outOfOrder.Message.Id);
        }
    }

    [Fact]
    public async Task EditAndDelete_LogsAuditRecords_AndFullTextSearchFindsContent()
    {
        await using var db = CreateDb();
        if (!await db.Database.CanConnectAsync()) return;

        var chat = new ChatService(db);
        var token = $"bulbsfts{Guid.NewGuid():N}"[..16];

        var sent = await chat.SendMessageIdempotentAsync(ShanailId, new SendMessageRequest(
            GeneralChannelId, Guid.NewGuid(), $"Initial message with keyword {token}"));

        var edited = await chat.EditMessageAsync(ShanailId, sent.Message.Id, $"Edited message with keyword {token}");
        Assert.NotNull(edited.EditedAt);

        var hits = await chat.SearchMessagesAsync(TahaId, token);
        Assert.Contains(hits, h => h.MessageId == sent.Message.Id);

        await chat.SoftDeleteMessageAsync(ShanailId, sent.Message.Id);

        var auditActions = await db.AuditLogs
            .AsNoTracking()
            .Where(a => a.EntityName == "messages" && a.EntityId == sent.Message.Id)
            .Select(a => a.Action)
            .ToListAsync();

        Assert.Contains("UPDATE", auditActions);
        Assert.Contains("SOFT_DELETE", auditActions);

        var hitsAfterDelete = await chat.SearchMessagesAsync(TahaId, token);
        Assert.DoesNotContain(hitsAfterDelete, h => h.MessageId == sent.Message.Id);
    }
}
