using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sync.Sharp.Models.Options;

namespace Sync.Sharp.Services;

/// <summary>
/// Composite discovery provider combining interactive Slack approvals (<see cref="JarvisWebhookDiscoveryProvider"/>)
/// with catalog missing/upgrade polling (<see cref="RadarrDiscoveryProvider"/> and <see cref="SonarrDiscoveryProvider"/>).
/// </summary>
public sealed class CompositeMediaDiscoveryProvider(
    JarvisWebhookDiscoveryProvider jarvisProvider,
    RadarrDiscoveryProvider radarrProvider,
    SonarrDiscoveryProvider sonarrProvider,
    IOptions<DiscoveryConfigOpts> discoveryOptions,
    ILogger<CompositeMediaDiscoveryProvider> logger) : IMediaDiscoveryProvider
{
    private readonly DiscoveryConfigOpts _opts = discoveryOptions?.Value ?? new DiscoveryConfigOpts();

    public string ProviderName => "Composite";

    public async Task<IReadOnlyList<DiscoveryCandidate>> GetWantedCandidatesAsync(CancellationToken ct)
    {
        var combined = new List<DiscoveryCandidate>();
        var seenQueries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AppendUnique(IEnumerable<DiscoveryCandidate> items)
        {
            foreach (var item in items)
            {
                var dedupeKey = $"{item.Category}:{item.SearchQuery.Trim()}";
                if (seenQueries.Add(dedupeKey))
                {
                    combined.Add(item);
                }
            }
        }

        // 1. Interactive Slack /download approvals always take top priority
        var jarvisItems = await jarvisProvider.GetWantedCandidatesAsync(ct);
        AppendUnique(jarvisItems);

        // 2. Radarr monitored missing + gradual cutoff-unmet quality upgrades
        if (_opts.Radarr.IsConfigured)
        {
            try
            {
                var radarrItems = await radarrProvider.GetWantedCandidatesAsync(ct);
                AppendUnique(radarrItems);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Radarr discovery failed inside CompositeMediaDiscoveryProvider; continuing with remaining providers.");
            }
        }

        // 3. Sonarr monitored missing TV episodes
        if (_opts.Sonarr.IsConfigured)
        {
            try
            {
                var sonarrItems = await sonarrProvider.GetWantedCandidatesAsync(ct);
                AppendUnique(sonarrItems);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Sonarr discovery failed inside CompositeMediaDiscoveryProvider; continuing.");
            }
        }

        return combined;
    }
}
