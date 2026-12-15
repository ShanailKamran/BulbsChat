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
    IReadOnlyList<ChannelSummaryDto> Channels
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
    IReadOnlyList<PublicServerDto> DiscoverableServers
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
}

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

public sealed record AgentLoginRequest(string? UserName, string? Password);
