using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sync.Sharp.Models;
using Sync.Sharp.Models.Options;

namespace Sync.Sharp.Services;

/// <summary>
/// Discovery provider that polls Radarr v3 API for monitored missing movies and cutoff-unmet quality upgrade candidates.
/// </summary>
public sealed class RadarrDiscoveryProvider(
    IRadarrClient radarrClient,
    IStateStore stateStore,
    ILogger<RadarrDiscoveryProvider> logger,
    IOptions<DiscoveryConfigOpts>? discoveryOptions = null,
    IOptions<FiltersConfigOpts>? filtersOptions = null) : IMediaDiscoveryProvider
{
    private readonly RadarrConfigOpts _radarrOpts = discoveryOptions?.Value.Radarr ?? new RadarrConfigOpts();
    private readonly CategoryFilterConfigOpts _movieFilter = filtersOptions?.Value.Movies ?? new CategoryFilterConfigOpts();

    public string ProviderName => "Radarr";

    public async Task<IReadOnlyList<DiscoveryCandidate>> GetWantedCandidatesAsync(CancellationToken ct)
    {
        if (!radarrClient.IsConfigured)
        {
            logger.LogWarning("Radarr discovery provider is active, but Radarr BaseUrl/ApiKey are not configured.");
            return [];
        }

        var movies = await radarrClient.GetMonitoredMoviesAsync(ct);
        var candidates = new List<DiscoveryCandidate>();

        foreach (var movie in movies)
        {
            if (!movie.Monitored || movie.HasFile || !movie.IsAvailable)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(movie.Title))
            {
                continue;
            }

            var externalId = BuildMovieExternalId(movie, isUpgrade: false, qualityScore: 0);
            if (stateStore.IsExternalIdProcessed(externalId) ||
                (!string.IsNullOrWhiteSpace(movie.ImdbId) && stateStore.IsExternalIdProcessed(movie.ImdbId)))
            {
                continue;
            }

            var searchQuery = BuildSearchQuery(movie);
            candidates.Add(new DiscoveryCandidate(externalId, searchQuery, MediaCategory.Movies));
        }

        var missingCount = candidates.Count;
        var upgradeCount = 0;

        if (_radarrOpts.UpgradeAllowed && _radarrOpts.MaxUpgradesPerRun > 0)
        {
            var cutoffMovies = await radarrClient.GetCutoffUnmetMoviesAsync(ct);
            foreach (var movie in cutoffMovies)
            {
                if (upgradeCount >= _radarrOpts.MaxUpgradesPerRun)
                {
                    break;
                }

                if (!movie.Monitored || !movie.HasFile || string.IsNullOrWhiteSpace(movie.Title))
                {
                    continue;
                }

                var currentScore = ReleaseScorer.ScoreExistingRadarrFile(movie.MovieFile, _movieFilter.PreferHevc);
                var currentLabel = ReleaseScorer.FormatExistingRadarrQuality(movie.MovieFile);
                var externalId = BuildMovieExternalId(movie, isUpgrade: true, qualityScore: currentScore);

                if (stateStore.IsExternalIdProcessed(externalId))
                {
                    continue;
                }

                var searchQuery = BuildSearchQuery(movie);
                candidates.Add(new DiscoveryCandidate(
                    ExternalId: externalId,
                    SearchQuery: searchQuery,
                    Category: MediaCategory.Movies,
                    RequestedBy: "radarr:quality-upgrade",
                    IsUpgrade: true,
                    CurrentQualityScore: currentScore,
                    CurrentQualityLabel: currentLabel));

                upgradeCount++;
            }
        }

        logger.LogInformation(
            "Radarr discovery found {MissingCount} wanted missing movie(s) and {UpgradeCount} quality upgrade candidate(s).",
            missingCount,
            upgradeCount);

        return candidates;
    }

    private static string BuildMovieExternalId(RadarrMovie movie, bool isUpgrade, int qualityScore)
    {
        var baseKey = movie.TmdbId > 0
            ? $"tmdb:{movie.TmdbId}"
            : (!string.IsNullOrWhiteSpace(movie.ImdbId)
                ? $"imdb:{movie.ImdbId}"
                : $"id:{movie.Id}");

        return isUpgrade
            ? $"radarr:upgrade:{baseKey}:from:{qualityScore}"
            : $"radarr:{baseKey}";
    }

    private static string BuildSearchQuery(RadarrMovie movie) =>
        movie.Year > 0
            ? $"{movie.Title.Trim()} {movie.Year}"
            : movie.Title.Trim();
}
