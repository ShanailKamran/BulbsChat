namespace BulbsChat.Data.Entities;

public class ReadReceipt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ChannelId { get; set; }
    public Guid UserId { get; set; }
    public Guid? LastReadMessageId { get; set; }
    public string RegionCode { get; set; } = "KHI";
    public DateTimeOffset LastReadAt { get; set; } = DateTimeOffset.UtcNow;

    public Channel Channel { get; set; } = null!;
    public AppUser User { get; set; } = null!;
    public Message? LastReadMessage { get; set; }
}
