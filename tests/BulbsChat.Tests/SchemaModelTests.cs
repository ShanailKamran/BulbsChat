using BulbsChat.Data;
using BulbsChat.Data.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace BulbsChat.Tests;

public class SchemaModelTests
{
    private static BulbsChatDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<BulbsChatDbContext>()
            .UseNpgsql("Host=localhost;Database=bulbschat_test;Username=test;Password=test")
            .Options;

        return new BulbsChatDbContext(options);
    }

    [Fact]
    public void Model_ContainsAllEightCoreBcnfTables()
    {
        using var context = CreateContext();
        var tableNames = context.Model.GetEntityTypes()
            .Select(et => et.GetTableName())
            .Where(name => name is not null)
            .ToHashSet();

        var expectedTables = new[]
        {
            "users",
            "servers",
            "channels",
            "memberships",
            "messages",
            "read_receipts",
            "attachments",
            "audit_log"
        };

        foreach (var table in expectedTables)
        {
            Assert.Contains(table, tableNames);
        }
    }

    [Fact]
    public void MessageEntity_HasUniqueIdempotencyIndex()
    {
        using var context = CreateContext();
        var messageType = context.Model.FindEntityType(typeof(Message));
        Assert.NotNull(messageType);

        var hasIdempotencyIndex = messageType!.GetIndexes().Any(idx =>
            idx.IsUnique &&
            idx.Properties.Select(p => p.Name).SequenceEqual(new[]
            {
                nameof(Message.ChannelId),
                nameof(Message.SenderId),
                nameof(Message.ClientMessageId)
            }));

        Assert.True(hasIdempotencyIndex);
    }
}
