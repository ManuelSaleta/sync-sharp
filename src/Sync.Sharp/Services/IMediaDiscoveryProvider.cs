using Sync.Sharp.Models;

namespace Sync.Sharp.Services;

/// <summary>
/// Represents a media item candidate emitted by a discovery provider for acquisition or quality upgrade.
/// </summary>
public sealed record DiscoveryCandidate(
    string ExternalId,
    string SearchQuery,
    MediaCategory Category,
    string? RequestedBy = null,
    bool IsUpgrade = false,
    int CurrentQualityScore = 0,
    string? CurrentQualityLabel = null);

/// <summary>
/// Pluggable media discovery provider abstraction (Radarr, Sonarr, Jarvis webhook, Composite, or Trending feeds).
/// </summary>
public interface IMediaDiscoveryProvider
{
    string ProviderName { get; }
    Task<IReadOnlyList<DiscoveryCandidate>> GetWantedCandidatesAsync(CancellationToken ct);
}
