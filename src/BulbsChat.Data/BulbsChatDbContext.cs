using BulbsChat.Data.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace BulbsChat.Data;

public class BulbsChatDbContext : IdentityDbContext<AppUser, IdentityRole<Guid>, Guid>
{
    public BulbsChatDbContext(DbContextOptions<BulbsChatDbContext> options)
        : base(options)
    {
    }

    public DbSet<Server> Servers => Set<Server>();
    public DbSet<Channel> Channels => Set<Channel>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<ReadReceipt> ReadReceipts => Set<ReadReceipt>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<MessageHide> MessageHides => Set<MessageHide>();
    public DbSet<AuditLogEntry> AuditLogs => Set<AuditLogEntry>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<AppUser>(entity =>
        {
            entity.ToTable("users");
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.UserName).HasColumnName("user_name").HasMaxLength(50).IsRequired();
            entity.Property(e => e.NormalizedUserName).HasColumnName("normalized_user_name").HasMaxLength(50).IsRequired();
            entity.Property(e => e.Email).HasColumnName("email").HasMaxLength(255).IsRequired();
            entity.Property(e => e.NormalizedEmail).HasColumnName("normalized_email").HasMaxLength(255).IsRequired();
            entity.Property(e => e.EmailConfirmed).HasColumnName("email_confirmed");
            entity.Property(e => e.PasswordHash).HasColumnName("password_hash").IsRequired();
            entity.Property(e => e.SecurityStamp).HasColumnName("security_stamp");
            entity.Property(e => e.ConcurrencyStamp).HasColumnName("concurrency_stamp");
            entity.Property(e => e.PhoneNumber).HasColumnName("phone_number").HasMaxLength(30);
            entity.Property(e => e.PhoneNumberConfirmed).HasColumnName("phone_number_confirmed");
            entity.Property(e => e.TwoFactorEnabled).HasColumnName("two_factor_enabled");
            entity.Property(e => e.LockoutEnd).HasColumnName("lockout_end");
            entity.Property(e => e.LockoutEnabled).HasColumnName("lockout_enabled");
            entity.Property(e => e.AccessFailedCount).HasColumnName("access_failed_count");
            entity.Property(e => e.DisplayName).HasColumnName("display_name").HasMaxLength(100).IsRequired();
            entity.Property(e => e.AvatarUrl).HasColumnName("avatar_url");
            entity.Property(e => e.StatusText).HasColumnName("status_text").HasMaxLength(160);
            entity.Property(e => e.HomeRegion).HasColumnName("home_region").HasMaxLength(20).HasDefaultValue("KHI").IsRequired();
            entity.Property(e => e.IsActive).HasColumnName("is_active").HasDefaultValue(true);
            entity.Property(e => e.IsGlobalAdmin).HasColumnName("is_global_admin");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
        });

        builder.Entity<IdentityRole<Guid>>().ToTable("asp_net_roles");
        builder.Entity<IdentityUserRole<Guid>>().ToTable("asp_net_user_roles");
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("asp_net_user_claims");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("asp_net_user_logins");
        builder.Entity<IdentityRoleClaim<Guid>>().ToTable("asp_net_role_claims");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("asp_net_user_tokens");

        builder.Entity<Server>(entity =>
        {
            entity.ToTable("servers");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(100).IsRequired();
            entity.Property(e => e.Slug).HasColumnName("slug").HasMaxLength(100).IsRequired();
            entity.Property(e => e.Description).HasColumnName("description");
            entity.Property(e => e.OwnerId).HasColumnName("owner_id");
            entity.Property(e => e.RegionCode).HasColumnName("region_code").HasMaxLength(20).HasDefaultValue("KHI").IsRequired();
            entity.Property(e => e.IsPublic).HasColumnName("is_public");
            entity.Property(e => e.IconUrl).HasColumnName("icon_url");
            entity.Property(e => e.MaxMembers).HasColumnName("max_members").HasDefaultValue(500);
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");

            entity.HasIndex(e => e.Slug).IsUnique();
            entity.HasOne(e => e.Owner)
                .WithMany(u => u.OwnedServers)
                .HasForeignKey(e => e.OwnerId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<Channel>(entity =>
        {
            entity.ToTable("channels");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.ServerId).HasColumnName("server_id");
            entity.Property(e => e.Name).HasColumnName("name").HasMaxLength(100).IsRequired();
            entity.Property(e => e.Topic).HasColumnName("topic").HasMaxLength(300);
            entity.Property(e => e.ChannelType).HasColumnName("channel_type").HasMaxLength(20).HasDefaultValue("text").IsRequired();
            entity.Property(e => e.RegionCode).HasColumnName("region_code").HasMaxLength(20).HasDefaultValue("KHI").IsRequired();
            entity.Property(e => e.IsPrivate).HasColumnName("is_private");
            entity.Property(e => e.DmUserAId).HasColumnName("dm_user_a_id");
            entity.Property(e => e.DmUserBId).HasColumnName("dm_user_b_id");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.Property(e => e.LastMessageAt).HasColumnName("last_message_at");

            entity.HasOne(e => e.Server)
                .WithMany(s => s.Channels)
                .HasForeignKey(e => e.ServerId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Creator)
                .WithMany()
                .HasForeignKey(e => e.CreatedBy)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.DmUserA)
                .WithMany()
                .HasForeignKey(e => e.DmUserAId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.DmUserB)
                .WithMany()
                .HasForeignKey(e => e.DmUserBId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(e => new { e.DmUserAId, e.DmUserBId }).IsUnique();
        });

        builder.Entity<Membership>(entity =>
        {
            entity.ToTable("memberships");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.ServerId).HasColumnName("server_id");
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.Role).HasColumnName("role").HasMaxLength(20).HasDefaultValue("member").IsRequired();
            entity.Property(e => e.Nickname).HasColumnName("nickname").HasMaxLength(80);
            entity.Property(e => e.IsMuted).HasColumnName("is_muted");
            entity.Property(e => e.JoinedAt).HasColumnName("joined_at");

            entity.HasIndex(e => new { e.ServerId, e.UserId }).IsUnique();
            entity.HasOne(e => e.Server)
                .WithMany(s => s.Memberships)
                .HasForeignKey(e => e.ServerId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.User)
                .WithMany(u => u.Memberships)
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Message>(entity =>
        {
            entity.ToTable("messages");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.ChannelId).HasColumnName("channel_id");
            entity.Property(e => e.SenderId).HasColumnName("sender_id");
            entity.Property(e => e.ClientMessageId).HasColumnName("client_message_id");
            entity.Property(e => e.RegionCode).HasColumnName("region_code").HasMaxLength(20).HasDefaultValue("KHI").IsRequired();
            entity.Property(e => e.Content).HasColumnName("content").HasMaxLength(4000).IsRequired();
            entity.Property(e => e.ReplyToMessageId).HasColumnName("reply_to_message_id");
            entity.Property(e => e.ClientSentAt).HasColumnName("client_sent_at");
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");
            entity.Property(e => e.EditedAt).HasColumnName("edited_at");
            entity.Property(e => e.IsDeleted).HasColumnName("is_deleted");
            entity.Property(e => e.DeletedAt).HasColumnName("deleted_at");
            entity.Property(e => e.SearchVector)
                .HasColumnName("search_vector")
                .HasComputedColumnSql("to_tsvector('english', coalesce(content, ''))", stored: true);

            entity.HasIndex(e => new { e.ChannelId, e.SenderId, e.ClientMessageId }).IsUnique();
            entity.HasIndex(e => e.SearchVector).HasMethod("GIN");

            entity.HasOne(e => e.Channel)
                .WithMany(c => c.Messages)
                .HasForeignKey(e => e.ChannelId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Sender)
                .WithMany(u => u.SentMessages)
                .HasForeignKey(e => e.SenderId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.ReplyToMessage)
                .WithMany()
                .HasForeignKey(e => e.ReplyToMessageId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<ReadReceipt>(entity =>
        {
            entity.ToTable("read_receipts");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.ChannelId).HasColumnName("channel_id");
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.LastReadMessageId).HasColumnName("last_read_message_id");
            entity.Property(e => e.RegionCode).HasColumnName("region_code").HasMaxLength(20).HasDefaultValue("KHI").IsRequired();
            entity.Property(e => e.LastReadAt).HasColumnName("last_read_at");

            entity.HasIndex(e => new { e.ChannelId, e.UserId }).IsUnique();
            entity.HasOne(e => e.Channel)
                .WithMany(c => c.ReadReceipts)
                .HasForeignKey(e => e.ChannelId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.User)
                .WithMany(u => u.ReadReceipts)
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.LastReadMessage)
                .WithMany()
                .HasForeignKey(e => e.LastReadMessageId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        builder.Entity<Attachment>(entity =>
        {
            entity.ToTable("attachments");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.MessageId).HasColumnName("message_id");
            entity.Property(e => e.UploadedBy).HasColumnName("uploaded_by");
            entity.Property(e => e.FileName).HasColumnName("file_name").HasMaxLength(255).IsRequired();
            entity.Property(e => e.ContentType).HasColumnName("content_type").HasMaxLength(120).IsRequired();
            entity.Property(e => e.FileSizeBytes).HasColumnName("file_size_bytes");
            entity.Property(e => e.StorageUrl).HasColumnName("storage_url").IsRequired();
            entity.Property(e => e.ChecksumSha256).HasColumnName("checksum_sha256").HasMaxLength(64).IsRequired();
            entity.Property(e => e.CreatedAt).HasColumnName("created_at");

            entity.HasOne(e => e.Message)
                .WithMany(m => m.Attachments)
                .HasForeignKey(e => e.MessageId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(e => e.Uploader)
                .WithMany()
                .HasForeignKey(e => e.UploadedBy)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<MessageHide>(entity =>
        {
            entity.ToTable("message_hides");
            entity.HasKey(e => new { e.UserId, e.MessageId });
            entity.Property(e => e.UserId).HasColumnName("user_id");
            entity.Property(e => e.MessageId).HasColumnName("message_id");
            entity.Property(e => e.HiddenAt).HasColumnName("hidden_at");
        });

        builder.Entity<AuditLogEntry>(entity =>
        {
            entity.ToTable("audit_log");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            entity.Property(e => e.EntityName).HasColumnName("entity_name").HasMaxLength(60).IsRequired();
            entity.Property(e => e.EntityId).HasColumnName("entity_id");
            entity.Property(e => e.Action).HasColumnName("action").HasMaxLength(20).IsRequired();
            entity.Property(e => e.ActorId).HasColumnName("actor_id");
            entity.Property(e => e.OldData).HasColumnName("old_data").HasColumnType("jsonb");
            entity.Property(e => e.NewData).HasColumnName("new_data").HasColumnType("jsonb");
            entity.Property(e => e.OccurredAt).HasColumnName("occurred_at");

            entity.HasOne(e => e.Actor)
                .WithMany()
                .HasForeignKey(e => e.ActorId)
                .OnDelete(DeleteBehavior.SetNull);
        });
    }
}
