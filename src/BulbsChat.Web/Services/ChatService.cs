using System.Data;
using BulbsChat.Data;
using BulbsChat.Data.Entities;
using BulbsChat.Web.Models;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace BulbsChat.Web.Services;

public sealed class ChatService
{
    private readonly BulbsChatDbContext _db;

    public ChatService(BulbsChatDbContext db)
    {
        _db = db;
    }

    public async Task<bool> UserCanAccessChannelAsync(Guid userId, Guid channelId, CancellationToken ct = default)
    {
        var channel = await _db.Channels
            .AsNoTracking()
            .Where(c => c.Id == channelId)
            .Select(c => new { c.ServerId, c.ChannelType, c.DmUserAId, c.DmUserBId })
            .FirstOrDefaultAsync(ct);

        if (channel is null) return false;

        if (channel.ChannelType == "dm")
            return channel.DmUserAId == userId || channel.DmUserBId == userId;

        return await _db.Memberships
            .AsNoTracking()
            .AnyAsync(m => m.ServerId == channel.ServerId && m.UserId == userId, ct);
    }

    public async Task<WorkspaceDto> GetWorkspaceAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await _db.Users.AsNoTracking().FirstAsync(u => u.Id == userId, ct);

        var unreadMap = await GetUnreadCountsAsync(userId, ct);

        var memberships = await _db.Memberships
            .AsNoTracking()
            .Where(m => m.UserId == userId)
            .Include(m => m.Server)
            .ThenInclude(s => s.Channels)
            .OrderBy(m => m.Server.Name)
            .ToListAsync(ct);

        var servers = memberships.Select(m => new ServerSummaryDto(
            m.Server.Id,
            m.Server.Name,
            m.Server.Slug,
            m.Server.Description,
            m.Server.RegionCode,
            m.Server.IsPublic,
            m.Role,
            m.Server.Channels
                .OrderBy(c => c.Name)
                .Select(c => new ChannelSummaryDto(
                    c.Id,
                    c.ServerId,
                    c.Name,
                    c.Topic,
                    c.ChannelType,
                    c.RegionCode,
                    unreadMap.GetValueOrDefault(c.Id, 0),
                    c.LastMessageAt))
                .ToList(),
            m.Server.IconUrl
        )).ToList();

        var dmChannels = await _db.Channels
            .AsNoTracking()
            .Where(c => c.ChannelType == "dm" && (c.DmUserAId == userId || c.DmUserBId == userId))
            .Include(c => c.DmUserA)
            .Include(c => c.DmUserB)
            .OrderByDescending(c => c.LastMessageAt ?? c.CreatedAt)
            .ToListAsync(ct);

        // DMs this user closed, unless a message came in after they closed it.
        var closed = (await _db.Database.SqlQuery<Guid>($"""
            SELECT cc.channel_id AS "Value" FROM channel_closes cc
            WHERE cc.user_id = {userId}
              AND NOT EXISTS (SELECT 1 FROM messages m WHERE m.channel_id = cc.channel_id AND m.created_at > cc.closed_at)
            """).ToListAsync(ct)).ToHashSet();

        var dms = dmChannels.Where(c => !closed.Contains(c.Id)).Select(c =>
        {
            var other = c.DmUserAId == userId ? c.DmUserB : c.DmUserA;
            var label = other is not null ? other.DisplayName : c.Name;
            return new ChannelSummaryDto(
                c.Id,
                null,
                label,
                other is not null ? $"@{other.UserName}" : c.Topic,
                "dm",
                c.RegionCode,
                unreadMap.GetValueOrDefault(c.Id, 0),
                c.LastMessageAt);
        }).ToList();

        var joinedIds = memberships.Select(m => m.ServerId).ToHashSet();
        var discoverable = await _db.Servers
            .AsNoTracking()
            .Where(s => s.IsPublic && !joinedIds.Contains(s.Id))
            .OrderBy(s => s.Name)
            .Select(s => new PublicServerDto(
                s.Id,
                s.Name,
                s.Slug,
                s.Description,
                s.RegionCode,
                s.Memberships.Count))
            .ToListAsync(ct);

        return new WorkspaceDto(
            new UserSummaryDto(user.Id, user.UserName ?? "", user.DisplayName, user.HomeRegion, user.StatusText, user.AvatarUrl),
            servers,
            dms,
            discoverable,
            user.IsGlobalAdmin,
            await GetMaxUploadMbAsync(ct),
            await ListEmojisAsync(joinedIds, ct));
    }

    private async Task<Dictionary<Guid, long>> GetUnreadCountsAsync(Guid userId, CancellationToken ct)
    {
        var result = new Dictionary<Guid, long>();
        var conn = (NpgsqlConnection)_db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);

        try
        {
            await using var cmd = new NpgsqlCommand(
                "SELECT channel_id, unread_count FROM v_user_unread_counts WHERE user_id = @uid", conn);
            cmd.Parameters.AddWithValue("uid", userId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                result[reader.GetGuid(0)] = reader.GetInt64(1);
            }
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }

        return result;
    }

    public async Task<(Guid ServerId, Guid DefaultChannelId)> CreateServerAsync(
        Guid ownerId,
        CreateServerRequest req,
        CancellationToken ct = default)
    {
        var region = req.RegionCode is "KHI" or "LHE" or "ISB" ? req.RegionCode : "KHI";
        var slug = req.Slug.Trim().ToLowerInvariant();

        var conn = (NpgsqlConnection)_db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);

        try
        {
            await using var cmd = new NpgsqlCommand(
                "CALL sp_create_server_with_owner(@owner, @name, @slug, @desc, @region, @isPublic, @maxMembers, NULL, NULL)",
                conn);
            cmd.Parameters.AddWithValue("owner", ownerId);
            cmd.Parameters.AddWithValue("name", req.Name.Trim());
            cmd.Parameters.AddWithValue("slug", slug);
            cmd.Parameters.AddWithValue("desc", (object?)req.Description?.Trim() ?? DBNull.Value);
            cmd.Parameters.AddWithValue("region", region);
            cmd.Parameters.AddWithValue("isPublic", req.IsPublic);
            cmd.Parameters.AddWithValue("maxMembers", 500);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                throw new InvalidOperationException("sp_create_server_with_owner returned no output.");

            return (reader.GetGuid(0), reader.GetGuid(1));
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }
    }

    public async Task JoinServerAsync(Guid userId, Guid serverId, CancellationToken ct = default)
    {
        var exists = await _db.Memberships.AnyAsync(m => m.ServerId == serverId && m.UserId == userId, ct);
        if (exists) return;

        var server = await _db.Servers.AsNoTracking().FirstOrDefaultAsync(s => s.Id == serverId, ct)
            ?? throw new KeyNotFoundException("Server not found.");

        if (!server.IsPublic)
            throw new UnauthorizedAccessException("Cannot self-join a private server.");

        _db.Memberships.Add(new Membership
        {
            ServerId = serverId,
            UserId = userId,
            Role = "member"
        });
        await _db.SaveChangesAsync(ct);
    }

    public async Task LeaveServerAsync(Guid userId, Guid serverId, CancellationToken ct = default)
    {
        var membership = await _db.Memberships
            .FirstOrDefaultAsync(m => m.ServerId == serverId && m.UserId == userId, ct);

        if (membership is null) return;
        if (membership.Role == "owner")
            throw new InvalidOperationException("Server owner cannot leave their own server.");

        _db.Memberships.Remove(membership);
        await _db.SaveChangesAsync(ct);
    }

    public async Task<ChannelSummaryDto> CreateChannelAsync(
        Guid userId,
        Guid serverId,
        CreateChannelRequest req,
        CancellationToken ct = default)
    {
        var membership = await _db.Memberships
            .AsNoTracking()
            .Include(m => m.Server)
            .FirstOrDefaultAsync(m => m.ServerId == serverId && m.UserId == userId, ct)
            ?? throw new UnauthorizedAccessException("You are not a member of this server.");

        var channelType = req.ChannelType == "announcement" ? "announcement" : "text";
        var channel = new Channel
        {
            ServerId = serverId,
            Name = req.Name.Trim().ToLowerInvariant().Replace(' ', '-'),
            Topic = req.Topic?.Trim(),
            ChannelType = channelType,
            RegionCode = membership.Server.RegionCode,
            IsPrivate = false,
            CreatedBy = userId
        };

        _db.Channels.Add(channel);
        await _db.SaveChangesAsync(ct);

        return new ChannelSummaryDto(
            channel.Id,
            channel.ServerId,
            channel.Name,
            channel.Topic,
            channel.ChannelType,
            channel.RegionCode,
            0,
            null);
    }

    public async Task<ChannelSummaryDto> GetOrCreateDmAsync(Guid userId, Guid targetUserId, CancellationToken ct = default)
    {
        if (userId == targetUserId)
            throw new InvalidOperationException("Cannot start a direct message with yourself.");

        var target = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == targetUserId && u.IsActive, ct)
            ?? throw new KeyNotFoundException("Target user not found.");

        var (userA, userB) = string.CompareOrdinal(userId.ToString(), targetUserId.ToString()) < 0
            ? (userId, targetUserId)
            : (targetUserId, userId);

        var existing = await _db.Channels
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.ChannelType == "dm" && c.DmUserAId == userA && c.DmUserBId == userB, ct);

        if (existing is null)
        {
            existing = new Channel
            {
                ServerId = null,
                Name = $"dm-{userA.ToString()[..8]}-{userB.ToString()[..8]}",
                Topic = $"Direct message",
                ChannelType = "dm",
                RegionCode = target.HomeRegion,
                IsPrivate = true,
                DmUserAId = userA,
                DmUserBId = userB,
                CreatedBy = userId
            };
            _db.Channels.Add(existing);
            await _db.SaveChangesAsync(ct);
        }

        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM channel_closes WHERE user_id = {userId} AND channel_id = {existing.Id}", ct);

        return new ChannelSummaryDto(
            existing.Id,
            null,
            target.DisplayName,
            $"@{target.UserName}",
            "dm",
            existing.RegionCode,
            0,
            existing.LastMessageAt);
    }

    public async Task<PagedMessagesDto> GetChannelMessagesAsync(
        Guid userId,
        Guid channelId,
        DateTimeOffset? beforeSentAt,
        Guid? beforeId,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (!await UserCanAccessChannelAsync(userId, channelId, ct))
            throw new UnauthorizedAccessException("No access to this channel.");

        limit = Math.Clamp(limit, 1, 100);

        IQueryable<Message> query = _db.Messages
            .AsNoTracking()
            .Where(m => m.ChannelId == channelId && !m.IsDeleted
                && !_db.MessageHides.Any(h => h.UserId == userId && h.MessageId == m.Id));

        if (beforeSentAt.HasValue && beforeId.HasValue)
        {
            var cursorTime = beforeSentAt.Value;
            var cursorId = beforeId.Value;
            query = query.Where(m =>
                m.ClientSentAt < cursorTime ||
                (m.ClientSentAt == cursorTime && m.Id.CompareTo(cursorId) < 0));
        }
        else if (beforeSentAt.HasValue)
        {
            var cursorTime = beforeSentAt.Value;
            query = query.Where(m => m.ClientSentAt < cursorTime);
        }

        var rows = await query
            .OrderByDescending(m => m.ClientSentAt)
            .ThenByDescending(m => m.Id)
            .Take(limit + 1)
            .Select(m => new MessageDto(
                m.Id,
                m.ChannelId,
                m.SenderId,
                m.Sender.DisplayName,
                m.Sender.UserName ?? "",
                m.ClientMessageId,
                m.Content,
                m.ReplyToMessageId,
                m.ClientSentAt,
                m.CreatedAt,
                m.EditedAt,
                m.IsDeleted))
            .ToListAsync(ct);

        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);

        // Return oldest-to-newest for display so out-of-order timestamps render strictly sorted
        rows.Reverse();
        rows = await WithAttachmentsAsync(rows, ct);

        var oldest = rows.FirstOrDefault();
        return new PagedMessagesDto(
            rows,
            hasMore,
            hasMore ? oldest?.ClientSentAt : null,
            hasMore ? oldest?.Id : null);
    }

    public async Task<SendMessageResultDto> SendMessageIdempotentAsync(
        Guid senderId,
        SendMessageRequest req,
        CancellationToken ct = default)
    {
        var content = req.Content?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(content) || content.Length > 4000)
            throw new ArgumentException("Message content must be between 1 and 4000 characters.");

        if (!await _db.Users.AnyAsync(u => u.Id == senderId && u.IsActive, ct))
            throw new UnauthorizedAccessException("This account is banned.");

        var clientMsgId = req.ClientMessageId == Guid.Empty ? Guid.NewGuid() : req.ClientMessageId;
        var sentAt = req.ClientSentAt ?? DateTimeOffset.UtcNow;

        Guid messageId;
        bool wasDuplicate;

        var conn = (NpgsqlConnection)_db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);

        try
        {
            await using var cmd = new NpgsqlCommand(
                "CALL sp_send_message_idempotent(@ch, @sender, @clientMsgId, @content, @replyTo, @sentAt, NULL, NULL)",
                conn);
            cmd.Parameters.AddWithValue("ch", req.ChannelId);
            cmd.Parameters.AddWithValue("sender", senderId);
            cmd.Parameters.AddWithValue("clientMsgId", clientMsgId);
            cmd.Parameters.AddWithValue("content", content);
            cmd.Parameters.Add(new NpgsqlParameter("replyTo", NpgsqlDbType.Uuid)
            {
                Value = (object?)req.ReplyToMessageId ?? DBNull.Value
            });
            cmd.Parameters.AddWithValue("sentAt", sentAt);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
                throw new InvalidOperationException("sp_send_message_idempotent returned no output.");

            messageId = reader.GetGuid(0);
            wasDuplicate = reader.GetBoolean(1);
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }

        var dto = await _db.Messages
            .AsNoTracking()
            .Where(m => m.Id == messageId)
            .Select(m => new MessageDto(
                m.Id,
                m.ChannelId,
                m.SenderId,
                m.Sender.DisplayName,
                m.Sender.UserName ?? "",
                m.ClientMessageId,
                m.Content,
                m.ReplyToMessageId,
                m.ClientSentAt,
                m.CreatedAt,
                m.EditedAt,
                m.IsDeleted))
            .FirstAsync(ct);

        return new SendMessageResultDto(dto, wasDuplicate);
    }

    public async Task<MessageDto> EditMessageAsync(
        Guid userId,
        Guid messageId,
        string newContent,
        CancellationToken ct = default)
    {
        var trimmed = newContent?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed) || trimmed.Length > 4000)
            throw new ArgumentException("Message content must be between 1 and 4000 characters.");

        var msg = await _db.Messages
            .Include(m => m.Sender)
            .FirstOrDefaultAsync(m => m.Id == messageId, ct)
            ?? throw new KeyNotFoundException("Message not found.");

        if (msg.SenderId != userId)
            throw new UnauthorizedAccessException("You can only edit your own messages.");

        msg.Content = trimmed;
        msg.EditedAt = DateTimeOffset.UtcNow;

        // PostgreSQL trigger trg_messages_audit_changes automatically writes UPDATE to audit_log
        await _db.SaveChangesAsync(ct);

        return new MessageDto(
            msg.Id,
            msg.ChannelId,
            msg.SenderId,
            msg.Sender.DisplayName,
            msg.Sender.UserName ?? "",
            msg.ClientMessageId,
            msg.Content,
            msg.ReplyToMessageId,
            msg.ClientSentAt,
            msg.CreatedAt,
            msg.EditedAt,
            msg.IsDeleted);
    }

    public async Task<(Guid ChannelId, Guid MessageId)> SoftDeleteMessageAsync(
        Guid userId,
        Guid messageId,
        CancellationToken ct = default)
    {
        var msg = await _db.Messages.FirstOrDefaultAsync(m => m.Id == messageId, ct)
            ?? throw new KeyNotFoundException("Message not found.");

        if (msg.SenderId != userId && !await CanModerateChannelAsync(userId, msg.ChannelId, ct))
            throw new UnauthorizedAccessException("You can only delete your own messages.");

        if (!msg.IsDeleted)
        {
            msg.IsDeleted = true;
            msg.DeletedAt = DateTimeOffset.UtcNow;
            // PostgreSQL trigger trg_messages_audit_changes automatically writes SOFT_DELETE to audit_log
            await _db.SaveChangesAsync(ct);
        }

        return (msg.ChannelId, msg.Id);
    }

    public async Task<List<MessageDto>> WithAttachmentsAsync(List<MessageDto> rows, CancellationToken ct = default)
    {
        if (rows.Count == 0) return rows;
        var ids = rows.Select(r => r.Id).ToList();
        var byMessage = (await _db.Attachments.AsNoTracking()
                .Where(a => ids.Contains(a.MessageId))
                .OrderBy(a => a.CreatedAt)
                .Select(a => new AttachmentDto(a.Id, a.MessageId, a.StorageUrl, a.FileName, a.ContentType, a.FileSizeBytes))
                .ToListAsync(ct))
            .ToLookup(a => a.MessageId);
        var reactions = await GetReactionsAsync(ids, ct);
        return rows.Select(r => r with
        {
            Attachments = byMessage.Contains(r.Id) ? byMessage[r.Id].ToList() : r.Attachments,
            Reactions = reactions.GetValueOrDefault(r.Id, [])
        }).ToList();
    }

    // ---- permissions ----

    public Task<bool> IsGlobalAdminAsync(Guid userId, CancellationToken ct = default) =>
        _db.Users.AnyAsync(u => u.Id == userId && u.IsGlobalAdmin && u.IsActive, ct);

    public Task<string?> GetServerRoleAsync(Guid userId, Guid serverId, CancellationToken ct = default) =>
        _db.Memberships.Where(m => m.ServerId == serverId && m.UserId == userId).Select(m => m.Role).FirstOrDefaultAsync(ct);

    // Server owner/admin, or a global admin.
    public async Task<bool> CanManageServerAsync(Guid userId, Guid serverId, CancellationToken ct = default) =>
        await GetServerRoleAsync(userId, serverId, ct) is "owner" or "admin" || await IsGlobalAdminAsync(userId, ct);

    private async Task<bool> CanModerateChannelAsync(Guid userId, Guid channelId, CancellationToken ct)
    {
        var serverId = await _db.Channels.Where(c => c.Id == channelId).Select(c => c.ServerId).FirstOrDefaultAsync(ct);
        return serverId is { } sid ? await CanManageServerAsync(userId, sid, ct) : await IsGlobalAdminAsync(userId, ct);
    }

    // ---- reactions ----

    private sealed record ReactionRow(Guid MessageId, string Emoji, Guid UserId);

    private async Task<Dictionary<Guid, IReadOnlyList<ReactionDto>>> GetReactionsAsync(List<Guid> messageIds, CancellationToken ct)
    {
        var rows = await _db.Database.SqlQuery<ReactionRow>($@"
            SELECT message_id AS ""MessageId"", emoji AS ""Emoji"", user_id AS ""UserId""
            FROM message_reactions WHERE message_id = ANY({messageIds.ToArray()}) ORDER BY created_at").ToListAsync(ct);
        return rows.GroupBy(r => r.MessageId).ToDictionary(
            g => g.Key,
            g => (IReadOnlyList<ReactionDto>)g.GroupBy(r => r.Emoji).Select(e => new ReactionDto(e.Key, e.Select(x => x.UserId).ToList())).ToList());
    }

    public async Task<(Guid ChannelId, IReadOnlyList<ReactionDto> Reactions)> ToggleReactionAsync(
        Guid userId, Guid messageId, string emoji, CancellationToken ct = default)
    {
        emoji = emoji?.Trim() ?? "";
        var valid = emoji.StartsWith(':') ? System.Text.RegularExpressions.Regex.IsMatch(emoji, "^:[a-z0-9_]{2,32}:$")
            : emoji.Length is > 0 and <= 16 && !emoji.Any(char.IsWhiteSpace) && !emoji.Any(char.IsAsciiLetterOrDigit);
        if (!valid) throw new ArgumentException("Invalid emoji.");

        var channelId = await _db.Messages.Where(m => m.Id == messageId && !m.IsDeleted).Select(m => (Guid?)m.ChannelId).FirstOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException("Message not found.");
        if (!await UserCanAccessChannelAsync(userId, channelId, ct))
            throw new UnauthorizedAccessException("No access to this channel.");

        var removed = await _db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM message_reactions WHERE message_id = {messageId} AND user_id = {userId} AND emoji = {emoji}", ct);
        if (removed == 0)
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO message_reactions (message_id, user_id, emoji) VALUES ({messageId}, {userId}, {emoji}) ON CONFLICT DO NOTHING", ct);

        var all = await GetReactionsAsync([messageId], ct);
        return (channelId, all.GetValueOrDefault(messageId, []));
    }

    // ---- members / roles (private servers are joined by being added here) ----

    public Task<List<MemberDto>> ListMembersAsync(Guid serverId, CancellationToken ct = default) =>
        _db.Memberships.AsNoTracking().Where(m => m.ServerId == serverId)
            .OrderBy(m => m.User.DisplayName)
            .Select(m => new MemberDto(m.UserId, m.User.DisplayName, m.User.UserName ?? "", m.Role))
            .ToListAsync(ct);

    public async Task AddMemberAsync(Guid serverId, Guid userId, CancellationToken ct = default)
    {
        if (!await _db.Users.AnyAsync(u => u.Id == userId && u.IsActive, ct))
            throw new KeyNotFoundException("User not found.");
        if (await _db.Memberships.AnyAsync(m => m.ServerId == serverId && m.UserId == userId, ct)) return;
        _db.Memberships.Add(new Membership { ServerId = serverId, UserId = userId, Role = "member" });
        await _db.SaveChangesAsync(ct);
    }

    public async Task SetMemberRoleAsync(Guid serverId, Guid userId, string role, CancellationToken ct = default)
    {
        if (role is not ("admin" or "member")) throw new ArgumentException("Role must be admin or member.");
        var m = await _db.Memberships.FirstOrDefaultAsync(x => x.ServerId == serverId && x.UserId == userId, ct)
            ?? throw new KeyNotFoundException("Not a member.");
        if (m.Role == "owner") throw new InvalidOperationException("The owner's role can't be changed.");
        m.Role = role;
        await _db.SaveChangesAsync(ct);
    }

    public async Task UpdateServerAsync(Guid serverId, UpdateServerRequest req, CancellationToken ct = default)
    {
        var name = req.Name?.Trim() ?? "";
        if (name.Length is < 2 or > 100) throw new ArgumentException("Server name must be 2-100 characters.");
        var desc = string.IsNullOrWhiteSpace(req.Description) ? null : req.Description.Trim()[..Math.Min(req.Description.Trim().Length, 300)];
        await _db.Servers.Where(s => s.Id == serverId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Name, name)
            .SetProperty(x => x.Description, desc)
            .SetProperty(x => x.IsPublic, req.IsPublic)
            .SetProperty(x => x.UpdatedAt, DateTimeOffset.UtcNow), ct);
    }

    // Owners can't be removed; only the owner or a global admin can remove another admin.
    public async Task RemoveMemberAsync(Guid actorId, Guid serverId, Guid userId, CancellationToken ct = default)
    {
        var m = await _db.Memberships.FirstOrDefaultAsync(x => x.ServerId == serverId && x.UserId == userId, ct)
            ?? throw new KeyNotFoundException("Not a member.");
        if (m.Role == "owner") throw new InvalidOperationException("The owner can't be removed.");
        if (m.Role == "admin" && await GetServerRoleAsync(actorId, serverId, ct) != "owner" && !await IsGlobalAdminAsync(actorId, ct))
            throw new UnauthorizedAccessException("Only the owner can remove an admin.");
        _db.Memberships.Remove(m);
        await _db.SaveChangesAsync(ct);
    }

    // Keeps at least one channel so the server stays usable.
    public async Task<Guid> DeleteChannelAsync(Guid channelId, CancellationToken ct = default)
    {
        var serverId = await _db.Channels.Where(c => c.Id == channelId && c.ServerId != null).Select(c => c.ServerId).FirstOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException("Channel not found.");
        if (await _db.Channels.CountAsync(c => c.ServerId == serverId, ct) <= 1)
            throw new InvalidOperationException("A server needs at least one channel.");
        await _db.Channels.Where(c => c.Id == channelId).ExecuteDeleteAsync(ct);
        return serverId;
    }

    public Task<Guid?> GetChannelServerAsync(Guid channelId, CancellationToken ct = default) =>
        _db.Channels.Where(c => c.Id == channelId).Select(c => c.ServerId).FirstOrDefaultAsync(ct);

    public async Task SetServerIconAsync(Guid serverId, string url, CancellationToken ct = default) =>
        await _db.Servers.Where(s => s.Id == serverId).ExecuteUpdateAsync(s => s.SetProperty(x => x.IconUrl, url), ct);

    // ---- global admin ----

    public Task<List<AdminUserDto>> ListAllUsersAsync(CancellationToken ct = default) =>
        _db.Users.AsNoTracking().OrderBy(u => u.DisplayName)
            .Select(u => new AdminUserDto(u.Id, u.UserName ?? "", u.DisplayName, u.IsActive, u.IsGlobalAdmin)).ToListAsync(ct);

    public Task<List<AdminServerDto>> ListAllServersAsync(CancellationToken ct = default) =>
        _db.Servers.AsNoTracking().OrderBy(s => s.Name)
            .Select(s => new AdminServerDto(s.Id, s.Name, s.IsPublic, s.Memberships.Count)).ToListAsync(ct);

    // Channels, messages, memberships, emojis cascade in the database.
    public Task DeleteServerAsync(Guid serverId, CancellationToken ct = default) =>
        _db.Servers.Where(s => s.Id == serverId).ExecuteDeleteAsync(ct);

    public async Task<int> GetMaxUploadMbAsync(CancellationToken ct = default) =>
        int.TryParse(await _db.Database.SqlQuery<string>($"SELECT value AS \"Value\" FROM app_settings WHERE key = 'max_upload_mb'").FirstOrDefaultAsync(ct), out var mb) ? mb : 2;

    public async Task SetMaxUploadMbAsync(int mb, CancellationToken ct = default)
    {
        // shortcut: capped at 25 MB because Kestrel's default request limit is 30 MB; raise that limit to go higher.
        if (mb is < 1 or > 25) throw new ArgumentException("Upload size must be 1 to 25 MB.");
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO app_settings (key, value) VALUES ('max_upload_mb', {mb.ToString()}) ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value", ct);
    }

    // ---- custom emojis ----

    private async Task<List<EmojiDto>> ListEmojisAsync(IReadOnlyCollection<Guid> serverIds, CancellationToken ct) =>
        await _db.Database.SqlQuery<EmojiDto>($@"
            SELECT id AS ""Id"", server_id AS ""ServerId"", name AS ""Name"", url AS ""Url"" FROM custom_emojis
            WHERE server_id IS NULL OR server_id = ANY({serverIds.ToArray()}) ORDER BY name").ToListAsync(ct);

    public async Task<EmojiDto> AddEmojiAsync(Guid? serverId, string name, string url, Guid userId, CancellationToken ct = default)
    {
        name = name?.Trim().ToLowerInvariant() ?? "";
        if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z0-9_]{2,32}$"))
            throw new ArgumentException("Emoji name: 2-32 lowercase letters, digits or _.");
        var id = Guid.NewGuid();
        try
        {
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO custom_emojis (id, server_id, name, url, created_by) VALUES ({id}, {serverId}, {name}, {url}, {userId})", ct);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new InvalidOperationException($"An emoji named :{name}: already exists here.");
        }
        return new EmojiDto(id, serverId, name, url);
    }

    public async Task<Guid?> GetEmojiServerAsync(Guid emojiId, CancellationToken ct = default) =>
        (await _db.Database.SqlQuery<EmojiDto>($@"SELECT id AS ""Id"", server_id AS ""ServerId"", name AS ""Name"", url AS ""Url"" FROM custom_emojis WHERE id = {emojiId}")
            .FirstOrDefaultAsync(ct) ?? throw new KeyNotFoundException("Emoji not found.")).ServerId;

    public Task DeleteEmojiAsync(Guid emojiId, CancellationToken ct = default) =>
        _db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM custom_emojis WHERE id = {emojiId}", ct);

    public async Task<AttachmentDto> AddAttachmentAsync(
        Guid userId, Guid messageId, string fileName, string contentType, long size, string url, string sha256,
        CancellationToken ct = default)
    {
        var a = new Attachment
        {
            MessageId = messageId,
            UploadedBy = userId,
            FileName = fileName,
            ContentType = contentType,
            FileSizeBytes = size,
            StorageUrl = url,
            ChecksumSha256 = sha256
        };
        _db.Attachments.Add(a);
        await _db.SaveChangesAsync(ct);
        return new AttachmentDto(a.Id, a.MessageId, a.StorageUrl, a.FileName, a.ContentType, a.FileSizeBytes);
    }

    // "Delete for me": any message the user can see; nobody else is affected.
    // "Close chat" on a DM: hidden from this user's sidebar until someone sends a newer message.
    public async Task CloseDmAsync(Guid userId, Guid channelId, CancellationToken ct = default)
    {
        if (!await _db.Channels.AnyAsync(c => c.Id == channelId && c.ChannelType == "dm" && (c.DmUserAId == userId || c.DmUserBId == userId), ct))
            throw new KeyNotFoundException("DM not found.");
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO channel_closes (user_id, channel_id) VALUES ({userId}, {channelId}) ON CONFLICT (user_id, channel_id) DO UPDATE SET closed_at = NOW()", ct);
    }

    public async Task<(string? PublicKey, string? WrappedKey)> GetE2eKeysAsync(Guid userId, CancellationToken ct = default) => (
        await _db.Database.SqlQuery<string?>($"SELECT e2e_public_key AS \"Value\" FROM users WHERE id = {userId}").FirstOrDefaultAsync(ct),
        await _db.Database.SqlQuery<string?>($"SELECT e2e_wrapped_key AS \"Value\" FROM users WHERE id = {userId}").FirstOrDefaultAsync(ct));

    public async Task SetE2eKeysAsync(Guid userId, string publicKey, string wrappedKey, CancellationToken ct = default)
    {
        // Both are opaque base64 from the browser; only shape and size are checked here.
        if (!System.Text.RegularExpressions.Regex.IsMatch(publicKey, "^[A-Za-z0-9+/=]{40,200}$") ||
            !System.Text.RegularExpressions.Regex.IsMatch(wrappedKey, "^[A-Za-z0-9+/=]{8,40}\\.[A-Za-z0-9+/=]{40,1000}$"))
            throw new ArgumentException("Bad key format.");
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE users SET e2e_public_key = {publicKey}, e2e_wrapped_key = {wrappedKey} WHERE id = {userId}", ct);
    }

    public async Task HideMessageForUserAsync(Guid userId, Guid messageId, CancellationToken ct = default)
    {
        var channelId = await _db.Messages.Where(m => m.Id == messageId).Select(m => (Guid?)m.ChannelId).FirstOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException("Message not found.");
        if (!await UserCanAccessChannelAsync(userId, channelId, ct))
            throw new UnauthorizedAccessException("No access to this channel.");
        await _db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO message_hides (user_id, message_id) VALUES ({userId}, {messageId}) ON CONFLICT DO NOTHING", ct);
    }

    public async Task MarkChannelReadAsync(
        Guid userId,
        Guid channelId,
        Guid? lastReadMessageId,
        CancellationToken ct = default)
    {
        if (!await UserCanAccessChannelAsync(userId, channelId, ct))
            throw new UnauthorizedAccessException("No access to this channel.");

        var channelRegion = await _db.Channels
            .AsNoTracking()
            .Where(c => c.Id == channelId)
            .Select(c => c.RegionCode)
            .FirstAsync(ct);

        var conn = (NpgsqlConnection)_db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);

        try
        {
            await using var cmd = new NpgsqlCommand(@"
                INSERT INTO read_receipts (channel_id, user_id, last_read_message_id, region_code, last_read_at)
                VALUES (@ch, @uid, @msgId, @region, NOW())
                ON CONFLICT (channel_id, user_id)
                DO UPDATE SET
                    last_read_message_id = COALESCE(EXCLUDED.last_read_message_id, read_receipts.last_read_message_id),
                    last_read_at = GREATEST(read_receipts.last_read_at, NOW());", conn);

            cmd.Parameters.AddWithValue("ch", channelId);
            cmd.Parameters.AddWithValue("uid", userId);
            cmd.Parameters.Add(new NpgsqlParameter("msgId", NpgsqlDbType.Uuid)
            {
                Value = (object?)lastReadMessageId ?? DBNull.Value
            });
            cmd.Parameters.AddWithValue("region", channelRegion);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }
    }

    public async Task<IReadOnlyList<SearchHitDto>> SearchMessagesAsync(
        Guid userId,
        string queryText,
        int limit = 30,
        CancellationToken ct = default)
    {
        var trimmed = queryText?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(trimmed)) return Array.Empty<SearchHitDto>();

        limit = Math.Clamp(limit, 1, 50);
        var hits = new List<SearchHitDto>();

        var conn = (NpgsqlConnection)_db.Database.GetDbConnection();
        var shouldClose = conn.State != ConnectionState.Open;
        if (shouldClose) await conn.OpenAsync(ct);

        try
        {
            await using var cmd = new NpgsqlCommand(@"
                -- Rank only the newest 200 accessible matches: common words match most of the table,
                -- and ranking all of them took seconds at 200k messages.
                WITH q AS (SELECT websearch_to_tsquery('english', @query) AS tsq),
                recent AS (
                    SELECT m.id, m.channel_id, m.sender_id, m.content, m.client_sent_at, m.search_vector
                    FROM messages m
                    JOIN channels c ON c.id = m.channel_id
                    CROSS JOIN q
                    WHERE m.is_deleted = FALSE
                      AND m.search_vector @@ q.tsq
                      AND NOT EXISTS (SELECT 1 FROM message_hides h WHERE h.user_id = @uid AND h.message_id = m.id)
                      AND (
                          (c.channel_type = 'dm' AND @uid IN (c.dm_user_a_id, c.dm_user_b_id))
                          OR EXISTS (
                              SELECT 1 FROM memberships mb
                              WHERE mb.server_id = c.server_id AND mb.user_id = @uid
                          )
                      )
                    ORDER BY m.client_sent_at DESC
                    LIMIT 200
                )
                SELECT
                    r.id,
                    r.channel_id,
                    c.name,
                    COALESCE(s.name, 'Direct Message'),
                    u.display_name,
                    r.content,
                    r.client_sent_at,
                    ts_rank_cd(r.search_vector, q.tsq) AS rank
                FROM recent r
                JOIN channels c ON c.id = r.channel_id
                LEFT JOIN servers s ON s.id = c.server_id
                JOIN users u ON u.id = r.sender_id
                CROSS JOIN q
                ORDER BY rank DESC, r.client_sent_at DESC
                LIMIT @lim;", conn);

            cmd.Parameters.AddWithValue("query", trimmed);
            cmd.Parameters.AddWithValue("uid", userId);
            cmd.Parameters.AddWithValue("lim", limit);

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                hits.Add(new SearchHitDto(
                    reader.GetGuid(0),
                    reader.GetGuid(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetFieldValue<DateTimeOffset>(6),
                    reader.GetFloat(7)));
            }
        }
        finally
        {
            if (shouldClose) await conn.CloseAsync();
        }

        return hits;
    }

    public async Task<IReadOnlyList<UserSummaryDto>> ListActiveUsersAsync(Guid excludeUserId, CancellationToken ct = default)
    {
        return await _db.Users
            .AsNoTracking()
            .Where(u => u.IsActive && u.Id != excludeUserId)
            .OrderBy(u => u.DisplayName)
            .Select(u => new UserSummaryDto(u.Id, u.UserName ?? "", u.DisplayName, u.HomeRegion, u.StatusText, u.AvatarUrl))
            .ToListAsync(ct);
    }
}
