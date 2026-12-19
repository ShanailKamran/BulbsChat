namespace BulbsChat.Web.Models;

public sealed record UserSummaryDto(
    Guid Id,
    string UserName,
    string DisplayName,
    string HomeRegion,
    string? StatusText,
    string? AvatarUrl = null
);

public sealed record ChannelSummaryDto(
    Guid Id,
    Guid? ServerId,
    string Name,
    string? Topic,
    string ChannelType,
    string RegionCode,
    long UnreadCount,
    DateTimeOffset? LastMessageAt
);

public sealed record ServerSummaryDto(
    Guid Id,
    string Name,
    string Slug,
    string? Description,
    string RegionCode,
    bool IsPublic,
    string MyRole,
    IReadOnlyList<ChannelSummaryDto> Channels,
    string? IconUrl = null
);

public sealed record PublicServerDto(
    Guid Id,
    string Name,
    string Slug,
    string? Description,
    string RegionCode,
    int MemberCount
);

public sealed record WorkspaceDto(
    UserSummaryDto CurrentUser,
    IReadOnlyList<ServerSummaryDto> Servers,
    IReadOnlyList<ChannelSummaryDto> DirectMessages,
    IReadOnlyList<PublicServerDto> DiscoverableServers,
    bool IsGlobalAdmin = false,
    int MaxUploadMb = 2,
    IReadOnlyList<EmojiDto>? Emojis = null,
    bool GifsEnabled = false
);

public sealed record MessageDto(
    Guid Id,
    Guid ChannelId,
    Guid SenderId,
    string SenderDisplayName,
    string SenderUserName,
    Guid ClientMessageId,
    string Content,
    Guid? ReplyToMessageId,
    DateTimeOffset ClientSentAt,
    DateTimeOffset CreatedAt,
    DateTimeOffset? EditedAt,
    bool IsDeleted
)
{
    // Filled after the query (positional records can't take optional args inside EF projections).
    public IReadOnlyList<AttachmentDto> Attachments { get; init; } = [];
    public IReadOnlyList<ReactionDto> Reactions { get; init; } = [];
}

public sealed record ReactionDto(string Emoji, IReadOnlyList<Guid> UserIds);
public sealed record EmojiDto(Guid Id, Guid? ServerId, string Name, string Url);
public sealed record MemberDto(Guid UserId, string DisplayName, string UserName, string Role);
public sealed record AdminUserDto(Guid Id, string UserName, string DisplayName, bool IsActive, bool IsGlobalAdmin);
public sealed record AdminServerDto(Guid Id, string Name, bool IsPublic, int MemberCount);
public sealed record ReactRequest(string Emoji);
public sealed record AddMemberRequest(Guid UserId);
public sealed record SetRoleRequest(string Role);
public sealed record BanRequest(bool Banned);
public sealed record SettingsDto(int MaxUploadMb);
public sealed record UpdateProfileRequest(string DisplayName, string? StatusText);
public sealed record UpdateServerRequest(string Name, string? Description, bool IsPublic);

public sealed record AttachmentDto(Guid Id, Guid MessageId, string Url, string FileName, string ContentType, long SizeBytes);

public sealed record PagedMessagesDto(
    IReadOnlyList<MessageDto> Messages,
    bool HasMore,
    DateTimeOffset? NextBeforeSentAt,
    Guid? NextBeforeId
);

public sealed record SendMessageRequest(
    Guid ChannelId,
    Guid ClientMessageId,
    string Content,
    Guid? ReplyToMessageId = null,
    DateTimeOffset? ClientSentAt = null
);

public sealed record SendMessageResultDto(
    MessageDto Message,
    bool WasDuplicate
);

public sealed record CreateServerRequest(
    string Name,
    string Slug,
    string? Description,
    string RegionCode,
    bool IsPublic
);

public sealed record CreateChannelRequest(
    string Name,
    string? Topic,
    string ChannelType
);

public sealed record CreateDmRequest(
    Guid TargetUserId
);

public sealed record EditMessageRequest(
    string Content
);

public sealed record MarkReadRequest(
    Guid? LastReadMessageId
);

public sealed record SearchHitDto(
    Guid MessageId,
    Guid ChannelId,
    string ChannelName,
    string ServerName,
    string SenderDisplayName,
    string Content,
    DateTimeOffset ClientSentAt,
    float Rank
);

public sealed record E2eKeysRequest(string? PublicKey, string? WrappedKey);

public sealed record AgentLoginRequest(string? UserName, string? Password);
