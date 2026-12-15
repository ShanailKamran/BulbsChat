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
                .ToList()
        )).ToList();

        var dmChannels = await _db.Channels
            .AsNoTracking()
            .Where(c => c.ChannelType == "dm" && (c.DmUserAId == userId || c.DmUserBId == userId))
            .Include(c => c.DmUserA)
            .Include(c => c.DmUserB)
            .OrderByDescending(c => c.LastMessageAt ?? c.CreatedAt)
            .ToListAsync(ct);

        var dms = dmChannels.Select(c =>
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
            discoverable);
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

        if (msg.SenderId != userId)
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
        return rows.Select(r => byMessage.Contains(r.Id) ? r with { Attachments = byMessage[r.Id].ToList() } : r).ToList();
    }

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
                WITH q AS (SELECT websearch_to_tsquery('english', @query) AS tsq)
                SELECT
                    m.id,
                    m.channel_id,
                    c.name,
                    COALESCE(s.name, 'Direct Message'),
                    u.display_name,
                    m.content,
                    m.client_sent_at,
                    ts_rank_cd(m.search_vector, q.tsq) AS rank
                FROM messages m
                JOIN channels c ON c.id = m.channel_id
                LEFT JOIN servers s ON s.id = c.server_id
                JOIN users u ON u.id = m.sender_id
                CROSS JOIN q
                WHERE m.is_deleted = FALSE
                  AND m.search_vector @@ q.tsq
                  AND (
                      (c.channel_type = 'dm' AND @uid IN (c.dm_user_a_id, c.dm_user_b_id))
                      OR EXISTS (
                          SELECT 1 FROM memberships mb
                          WHERE mb.server_id = c.server_id AND mb.user_id = @uid
                      )
                  )
                ORDER BY rank DESC, m.client_sent_at DESC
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
