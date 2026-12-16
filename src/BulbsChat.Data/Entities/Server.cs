namespace BulbsChat.Data.Entities;

public class Server
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public string? Description { get; set; }
    public Guid OwnerId { get; set; }
    public string RegionCode { get; set; } = "KHI";
    public bool IsPublic { get; set; }
    public string? IconUrl { get; set; }
    public int MaxMembers { get; set; } = 500;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public AppUser Owner { get; set; } = null!;
    public ICollection<Channel> Channels { get; set; } = new List<Channel>();
    public ICollection<Membership> Memberships { get; set; } = new List<Membership>();
}
