namespace Sync.Sharp.Models;

public sealed record MediaHistoryEntry(
    string? ExternalId,
    string InfoHash,
    string Title,
    MediaCategory Category,
    MediaSyncStatus Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset? SyncedAt,
    string? RequestedBy = null,
    bool IsUpgrade = false,
    string? PreviousQuality = null,
    string? SlackMessageTs = null,
    string? SlackChannel = null,
    int LastProgressPercent = 0
);

public sealed record SyncStateDocument(
    List<MediaHistoryEntry> Items
);
