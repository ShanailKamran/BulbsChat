namespace BulbsChat.Data.Entities;

public class MessageHide
{
    public Guid UserId { get; set; }
    public Guid MessageId { get; set; }
    public DateTimeOffset HiddenAt { get; set; } = DateTimeOffset.UtcNow;
}
