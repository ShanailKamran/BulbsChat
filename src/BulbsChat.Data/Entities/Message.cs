using NpgsqlTypes;

namespace BulbsChat.Data.Entities;

public class Message
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ChannelId { get; set; }
    public Guid SenderId { get; set; }
    public Guid ClientMessageId { get; set; } = Guid.NewGuid();
    public string RegionCode { get; set; } = "KHI";
    public string Content { get; set; } = string.Empty;
    public Guid? ReplyToMessageId { get; set; }
    public DateTimeOffset ClientSentAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? EditedAt { get; set; }
    public bool IsDeleted { get; set; }
    public DateTimeOffset? DeletedAt { get; set; }
    public NpgsqlTsVector? SearchVector { get; set; }

    public Channel Channel { get; set; } = null!;
    public AppUser Sender { get; set; } = null!;
    public Message? ReplyToMessage { get; set; }
    public ICollection<Attachment> Attachments { get; set; } = new List<Attachment>();
}
