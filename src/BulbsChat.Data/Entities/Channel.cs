namespace BulbsChat.Data.Entities;

public class Channel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ServerId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Topic { get; set; }
    public string ChannelType { get; set; } = "text";
    public string RegionCode { get; set; } = "KHI";
    public bool IsPrivate { get; set; }
    public Guid? DmUserAId { get; set; }
    public Guid? DmUserBId { get; set; }
    public Guid CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastMessageAt { get; set; }

    public Server? Server { get; set; }
    public AppUser Creator { get; set; } = null!;
    public AppUser? DmUserA { get; set; }
    public AppUser? DmUserB { get; set; }
    public ICollection<Message> Messages { get; set; } = new List<Message>();
    public ICollection<ReadReceipt> ReadReceipts { get; set; } = new List<ReadReceipt>();
}
