namespace BulbsChat.Data.Entities;

public class AuditLogEntry
{
    public long Id { get; set; }
    public string EntityName { get; set; } = string.Empty;
    public Guid EntityId { get; set; }
    public string Action { get; set; } = string.Empty;
    public Guid? ActorId { get; set; }
    public string? OldData { get; set; }
    public string? NewData { get; set; }
    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;

    public AppUser? Actor { get; set; }
}
