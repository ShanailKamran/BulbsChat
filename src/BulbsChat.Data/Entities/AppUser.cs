using Microsoft.AspNetCore.Identity;

namespace BulbsChat.Data.Entities;

public class AppUser : IdentityUser<Guid>
{
    public string DisplayName { get; set; } = string.Empty;
    public string? AvatarUrl { get; set; }
    public string? StatusText { get; set; }
    public string HomeRegion { get; set; } = "KHI";
    public bool IsActive { get; set; } = true;
    public bool IsGlobalAdmin { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    public ICollection<Server> OwnedServers { get; set; } = new List<Server>();
    public ICollection<Membership> Memberships { get; set; } = new List<Membership>();
    public ICollection<Message> SentMessages { get; set; } = new List<Message>();
    public ICollection<ReadReceipt> ReadReceipts { get; set; } = new List<ReadReceipt>();
}
