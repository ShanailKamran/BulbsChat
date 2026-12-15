namespace BulbsChat.Data.Entities;

public class Membership
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ServerId { get; set; }
    public Guid UserId { get; set; }
    public string Role { get; set; } = "member";
    public string? Nickname { get; set; }
    public bool IsMuted { get; set; }
    public DateTimeOffset JoinedAt { get; set; } = DateTimeOffset.UtcNow;

    public Server Server { get; set; } = null!;
    public AppUser User { get; set; } = null!;
}
