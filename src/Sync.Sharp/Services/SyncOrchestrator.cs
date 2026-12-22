using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Simple.Sdk.Abstractions;
using Simple.Sdk.Models;
using Simple.Sdk.Slack;
using Sync.Sharp.Models;
using Sync.Sharp.Models.Options;

namespace Sync.Sharp.Services;

public sealed partial class SyncOrchestrator(
    IOptions<StorageConfigOpts> storageOptions,
    IOptions<VpnConfigOpts> vpnOptions,
    IOptions<IndexerConfigOpts> indexerOptions,
    IOptions<FiltersConfigOpts> filtersOptions,
    IOptions<DownloaderConfigOpts> downloaderOptions,
    IOptions<RsyncConfigOpts> rsyncOptions,
    IVpnGuardService vpnGuard,
    IStateStore stateStore,
    IMediaDiscoveryProvider discoveryProvider,
    IProwlarrClient prowlarrClient,
    IQBitClient qBitClient,
    IMediaTransferService rsyncService,
    IMediaPollingService plexPollingService,
    ILogger<SyncOrchestrator> logger,
    IRadarrClient? radarrClient = null,
    ISonarrClient? sonarrClient = null,
    IOptions<DiscoveryConfigOpts>? discoveryOptions = null,
    IClientProvider<SlackClient>? slackClient = null,
    IReleaseScorer? releaseScorer = null)
{
    private readonly StorageConfigOpts _storageConfig = storageOptions?.Value ?? throw new ArgumentNullException(nameof(storageOptions));
    private readonly VpnConfigOpts _vpnConfig = vpnOptions?.Value ?? throw new ArgumentNullException(nameof(vpnOptions));
    private readonly IndexerConfigOpts _indexerConfig = indexerOptions?.Value ?? throw new ArgumentNullException(nameof(indexerOptions));
    private readonly FiltersConfigOpts _filtersConfig = filtersOptions?.Value ?? throw new ArgumentNullException(nameof(filtersOptions));
    private readonly DownloaderConfigOpts _downloaderConfig = downloaderOptions?.Value ?? throw new ArgumentNullException(nameof(downloaderOptions));
    private readonly RsyncConfigOpts _rsyncConfig = rsyncOptions?.Value ?? throw new ArgumentNullException(nameof(rsyncOptions));
    private readonly DiscoveryConfigOpts _discoveryConfig = discoveryOptions?.Value ?? new DiscoveryConfigOpts();
    private readonly IReleaseScorer _releaseScorer = releaseScorer ?? new ReleaseScorer();

    public async Task RunCycleAsync(CancellationToken ct)
    {
        await using var lockStream = TryAcquireLockFile(_storageConfig.LockFile);
        if (lockStream is null)
        {
            logger.LogWarning("Another sync-sharp cycle is already holding lock '{LockFile}'; skipping.", _storageConfig.LockFile);
            return;
        }

        await stateStore.InitializeAsync(ct);

        if (!await VerifyVpnOrPauseAsync(ct))
        {
            return;
        }

        await DiscoverAndGrabCandidatesAsync(ct);

        await qBitClient.AuditPendingQuarantinedTorrentsAsync(ct);

        await ReportActiveDownloadProgressAsync(ct);

        await SweepCompletedTorrentsAsync(ct);
    }

    /// <summary>
    /// Fast lightweight tick executed while active downloads are in flight: audits pending quarantined magnets,
    /// updates live Slack download progress bars, and sweeps newly finished torrents immediately.
    /// </summary>
    public async Task<int> PollActiveProgressAndSweepAsync(CancellationToken ct)
    {
        await using var lockStream = TryAcquireLockFile(_storageConfig.LockFile);
        if (lockStream is null)
        {
            return 1;
        }

        await stateStore.InitializeAsync(ct);

        if (!await VerifyVpnOrPauseAsync(ct))
        {
            return 0;
        }

        await qBitClient.AuditPendingQuarantinedTorrentsAsync(ct);

        var activeCount = await ReportActiveDownloadProgressAsync(ct);

        await SweepCompletedTorrentsAsync(ct);

        return activeCount;
    }

    public async Task<int> GetActiveDownloadCountAsync(CancellationToken ct)
    {
        try
        {
            var active = await qBitClient.GetActiveTorrentsAsync(ct);
            return active.Count;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Could not query active download count from qBittorrent.");
            return 0;
        }
    }

    private async Task<bool> VerifyVpnOrPauseAsync(CancellationToken ct)
    {
        var vpnConnected = await vpnGuard.IsVpnConnectedAsync(ct);
        if (!vpnConnected && _vpnConfig.PauseTorrentsWhenDisconnected)
        {
            await qBitClient.PauseAllAsync(ct);
        }

        return vpnConnected;
    }

    private async Task DiscoverAndGrabCandidatesAsync(CancellationToken ct)
    {
        var candidates = await discoveryProvider.GetWantedCandidatesAsync(ct);
        var grabbedCount = 0;

        foreach (var candidate in candidates)
        {
            if (grabbedCount >= _indexerConfig.MaxGrabPerRun)
            {
                break;
            }

            if (await TryGrabCandidateAsync(candidate, ct))
            {
                grabbedCount++;
            }
        }
    }

    private async Task<bool> TryGrabCandidateAsync(DiscoveryCandidate candidate, CancellationToken ct)
    {
        var mediaCandidate = new MediaCandidate
        {
            Id = candidate.ExternalId,
            Title = candidate.SearchQuery,
            SearchQuery = candidate.SearchQuery,
            Category = candidate.Category
        };

        if (!candidate.IsUpgrade && await IsMediaAlreadyPresent(mediaCandidate, ct))
        {
            await stateStore.RecordGrabbedAsync(
                mediaCandidate.Id,
                mediaCandidate.InfoHash,
                mediaCandidate.Title,
                mediaCandidate.Category,
                ct,
                candidate.RequestedBy);
            return false;
        }

        var filter = candidate.Category.IsTv()
            ? _filtersConfig.Tv
            : _filtersConfig.Movies;

        var bestRelease = await prowlarrClient.SearchBestReleaseAsync(candidate.SearchQuery, filter, ct);
        if (bestRelease is null)
        {
            return false;
        }

        if (candidate.IsUpgrade)
        {
            var newQualityScore = _releaseScorer.GetQualityScore(bestRelease.Title, filter.PreferHevc);
            if (newQualityScore <= candidate.CurrentQualityScore)
            {
                logger.LogInformation(
                    "Skipping release '{ReleaseTitle}' (score {NewScore}) for upgrade candidate '{Query}' — does not beat existing quality '{CurrentQuality}' (score {CurrentScore}).",
                    bestRelease.Title,
                    newQualityScore,
                    candidate.SearchQuery,
                    candidate.CurrentQualityLabel ?? "Existing",
                    candidate.CurrentQualityScore);
                return false;
            }
        }

        var infoHash = !string.IsNullOrWhiteSpace(bestRelease.InfoHash)
            ? bestRelease.InfoHash
            : bestRelease.Guid;

        if (stateStore.IsHashProcessed(infoHash))
        {
            return false;
        }

        mediaCandidate.Title = bestRelease.Title;
        mediaCandidate.InfoHash = infoHash;

        if (!candidate.IsUpgrade && await IsMediaAlreadyPresent(mediaCandidate, ct))
        {
            await stateStore.RecordGrabbedAsync(
                mediaCandidate.Id,
                mediaCandidate.InfoHash,
                mediaCandidate.Title,
                mediaCandidate.Category,
                ct,
                candidate.RequestedBy);
            return false;
        }

        var downloadUri = bestRelease.GetBestDownloadUri();
        if (string.IsNullOrWhiteSpace(downloadUri))
        {
            return false;
        }

        if (!await qBitClient.AddTorrentQuarantinedAsync(downloadUri, candidate.Category, ct))
        {
            return false;
        }

        await stateStore.RecordGrabbedAsync(
            candidate.ExternalId,
            infoHash,
            bestRelease.Title,
            candidate.Category,
            ct,
            candidate.RequestedBy,
            isUpgrade: candidate.IsUpgrade,
            previousQuality: candidate.CurrentQualityLabel);

        await qBitClient.AuditAndQuarantineTorrentAsync(infoHash, ct);

        ClientResponse? slackResponse;
        if (candidate.IsUpgrade)
        {
            logger.LogInformation(
                "Quality upgrade found for '{Movie}' ({FromQuality} -> '{ReleaseTitle}', {Size}).",
                candidate.SearchQuery,
                candidate.CurrentQualityLabel ?? "Existing",
                bestRelease.Title,
                FormatBytes(bestRelease.Size));
            slackResponse = await NotifyUpgradeStartedAsync(candidate, bestRelease, infoHash, ct);
        }
        else
        {
            slackResponse = await NotifyDownloadStartedAsync(candidate, bestRelease, infoHash, ct);
        }

        if (slackResponse is { IsSuccess: true } && !string.IsNullOrWhiteSpace(slackResponse.MessageId))
        {
            await stateStore.UpdateSlackProgressAsync(
                infoHash,
                slackResponse.MessageId,
                slackResponse.Channel,
                lastProgressPercent: 0,
                ct);
        }

        return true;
    }

    private async Task<int> ReportActiveDownloadProgressAsync(CancellationToken ct)
    {
        IReadOnlyList<QBitTorrentItem> active;
        try
        {
            active = await qBitClient.GetActiveTorrentsAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Failed to query active torrents for progress reporting.");
            return 0;
        }

        if (active.Count == 0 || slackClient is null)
        {
            return active.Count;
        }

        foreach (var torrent in active)
        {
            if (torrent.Progress <= 0.0 || torrent.Progress >= 1.0)
            {
                continue;
            }

            var percent = Math.Clamp((int)Math.Floor(torrent.Progress * 100.0), 1, 99);
            var historyEntry = stateStore.GetByHash(torrent.Hash);
            var lastPercent = historyEntry?.LastProgressPercent ?? 0;

            var shouldUpdateInPlace = (lastPercent == 0 && percent >= 5) || (percent >= lastPercent + 10);
            if (!shouldUpdateInPlace)
            {
                continue;
            }

            var category = torrent.MediaCategory;
            var categoryLabel = category.IsTv() ? "TV" : "Movies";
            var displayTitle = !string.IsNullOrWhiteSpace(torrent.Name)
                ? torrent.Name
                : (!string.IsNullOrWhiteSpace(historyEntry?.Title) ? historyEntry.Title : torrent.Hash);

            var downloadedBytes = torrent.Size > 0
                ? (long)Math.Round(torrent.Size * Math.Clamp(torrent.Progress, 0.0, 1.0))
                : 0L;

            var header = historyEntry?.IsUpgrade == true
                ? $":sparkles: *Downloading Quality Upgrade* ({categoryLabel})"
                : $":arrow_down: *Downloading* ({categoryLabel})";

            var lines = new List<string>
            {
                header,
                $"• *Release:* `{displayTitle}`",
                $"• *Progress:* `{BuildProgressBar(percent)}` *{percent}%*"
            };

            if (torrent.Size > 0)
            {
                lines.Add($"• *Transferred:* {FormatBytes(downloadedBytes)} / {FormatBytes(torrent.Size)}");
            }

            if (torrent.DownloadSpeedBytesPerSec > 0)
            {
                var speedLine = $"• *Speed:* {FormatBytes(torrent.DownloadSpeedBytesPerSec)}/s";
                if (torrent.EtaSeconds is > 0 and < 8640000)
                {
                    speedLine += $" • *ETA:* {FormatEta(torrent.EtaSeconds)}";
                }
                lines.Add(speedLine);
            }

            if (historyEntry?.IsUpgrade == true && !string.IsNullOrWhiteSpace(historyEntry.PreviousQuality))
            {
                lines.Add($"• *Upgrading From:* `{historyEntry.PreviousQuality}`");
            }

            if (!string.IsNullOrWhiteSpace(historyEntry?.RequestedBy))
            {
                lines.Add($"• *Requested by:* {FormatRequester(historyEntry.RequestedBy)}");
            }

            var message = new Message(string.Join('\n', lines), channel: historyEntry?.SlackChannel)
            {
                Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["event"] = "download_progress",
                    ["hash"] = torrent.Hash,
                    ["release"] = displayTitle,
                    ["progress_percent"] = percent.ToString(CultureInfo.InvariantCulture),
                    ["category"] = category.ToNormalizedString()
                }
            };

            var updatedInPlace = false;
            if (!string.IsNullOrWhiteSpace(historyEntry?.SlackMessageTs))
            {
                var updateResp = await UpdateSlackNotificationSafelyAsync(historyEntry.SlackMessageTs, message, displayTitle, ct);
                updatedInPlace = updateResp is not null;
            }

            // Fallback to milestone post (25% / 50% / 75%) when BotToken chat.update is unavailable
            if (!updatedInPlace && (percent / 25 > lastPercent / 25))
            {
                var postResp = await PostSlackNotificationSafelyAsync(message, displayTitle, ct);
                await stateStore.UpdateSlackProgressAsync(
                    torrent.Hash,
                    postResp?.MessageId ?? historyEntry?.SlackMessageTs,
                    postResp?.Channel ?? historyEntry?.SlackChannel,
                    percent,
                    ct);
            }
            else if (updatedInPlace)
            {
                await stateStore.UpdateSlackProgressAsync(
                    torrent.Hash,
                    historyEntry!.SlackMessageTs,
                    historyEntry.SlackChannel,
                    percent,
                    ct);
            }
        }

        return active.Count;
    }

    private async Task SweepCompletedTorrentsAsync(CancellationToken ct)
    {
        var completed = await qBitClient.GetCompletedTorrentsAsync(ct);
        foreach (var torrent in completed)
        {
            var isSynced = stateStore.IsHashSynced(torrent.Hash);
            var category = torrent.MediaCategory;

            if (!isSynced)
            {
                var historyEntry = stateStore.GetByHash(torrent.Hash);
                if (_rsyncConfig.Enabled)
                {
                    await MarkDownloadProgressCompleteInPlaceAsync(torrent, category, historyEntry, ct);
                    await NotifyTransferStartedAsync(torrent, category, ct);
                }

                if (await rsyncService.TransferAsync(torrent, ct))
                {
                    await stateStore.MarkSyncedAsync(torrent.Hash, torrent.Name, category, ct);
                    isSynced = true;
                    historyEntry = stateStore.GetByHash(torrent.Hash);

                    await TriggerPlexScanAsync(category, ct);
                    await TriggerArrImportScanAsync(torrent, category, ct);

                    if (historyEntry?.IsUpgrade == true)
                    {
                        logger.LogInformation(
                            "Movie quality upgrade completed for '{Name}' (upgraded from '{PreviousQuality}').",
                            torrent.Name,
                            historyEntry.PreviousQuality ?? "Existing");
                        await NotifyUpgradeCompletedAsync(torrent, category, historyEntry, ct);
                    }
                    else
                    {
                        await NotifyTransferCompletedAsync(torrent, category, ct);
                    }
                }
            }

            if (isSynced)
            {
                await EvaluateAndCleanupSyncedTorrentAsync(torrent, ct);
            }
        }
    }

    private async Task MarkDownloadProgressCompleteInPlaceAsync(
        QBitTorrentItem torrent,
        MediaCategory category,
        MediaHistoryEntry? historyEntry,
        CancellationToken ct)
    {
        if (slackClient is null || string.IsNullOrWhiteSpace(historyEntry?.SlackMessageTs))
        {
            return;
        }

        var categoryLabel = category.IsTv() ? "TV" : "Movies";
        var displayTitle = !string.IsNullOrWhiteSpace(torrent.Name) ? torrent.Name : historyEntry.Title;
        var lines = new List<string>
        {
            $":package: *Download Complete — Verifying & Syncing* ({categoryLabel})",
            $"• *Release:* `{displayTitle}`",
            $"• *Progress:* `{BuildProgressBar(100)}` *100%*"
        };

        if (torrent.Size > 0)
        {
            lines.Add($"• *Size:* {FormatBytes(torrent.Size)}");
        }

        if (!string.IsNullOrWhiteSpace(historyEntry.RequestedBy))
        {
            lines.Add($"• *Requested by:* {FormatRequester(historyEntry.RequestedBy)}");
        }

        var message = new Message(string.Join('\n', lines), channel: historyEntry.SlackChannel)
        {
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["event"] = "download_completed",
                ["hash"] = torrent.Hash,
                ["release"] = displayTitle,
                ["progress_percent"] = "100",
                ["category"] = category.ToNormalizedString()
            }
        };

        await UpdateSlackNotificationSafelyAsync(historyEntry.SlackMessageTs, message, displayTitle, ct);
        await stateStore.UpdateSlackProgressAsync(torrent.Hash, historyEntry.SlackMessageTs, historyEntry.SlackChannel, 100, ct);
    }

    private async Task EvaluateAndCleanupSyncedTorrentAsync(QBitTorrentItem torrent, CancellationToken ct)
    {
        var seedingTimeMinutes = torrent.SeedingTimeSeconds / 60.0;
        var ratioSatisfied = _downloaderConfig.RatioLimit > 0 && torrent.Ratio >= _downloaderConfig.RatioLimit;
        var seedingTimeSatisfied = _downloaderConfig.SeedingTimeLimitMinutes > 0 && seedingTimeMinutes >= _downloaderConfig.SeedingTimeLimitMinutes;
        var shouldCleanup = _rsyncConfig.RemoveLocalAfterSync || ratioSatisfied || seedingTimeSatisfied;

        if (shouldCleanup)
        {
            await qBitClient.DeleteTorrentAsync(torrent.Hash, deleteFiles: true, ct);
            await rsyncService.CleanupLocalStagingAsync(torrent, ct);
            logger.LogInformation(
                "Cleaned up synced torrent '{Name}' and local staging files (ratio: {Ratio:F2}, seeded: {Minutes:F0}m).",
                torrent.Name,
                torrent.Ratio,
                seedingTimeMinutes);
        }
    }

    public class MediaCandidate
    {
        public string? Id { get; set; } = null;
        public string? InfoHash { get; set; } = null;
        public string Title { get; set; } = string.Empty;
        public MediaCategory Category { get; set; } = MediaCategory.Movies;
        public string SearchQuery { get; set; } = string.Empty;
    }

    private async Task TriggerPlexScanAsync(MediaCategory category, CancellationToken ct)
    {
        try
        {
            await plexPollingService.ForceScanLibraryAsync(category, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Failed to trigger Plex library scan for category {Category}.", category);
        }
    }

    private async Task TriggerArrImportScanAsync(QBitTorrentItem torrent, MediaCategory category, CancellationToken ct)
    {
        try
        {
            if (category.IsMovies() && radarrClient is { IsConfigured: true } && _discoveryConfig.Radarr.SyncOnImport)
            {
                var importRoot = !string.IsNullOrWhiteSpace(_discoveryConfig.Radarr.ImportScanRootDir)
                    ? _discoveryConfig.Radarr.ImportScanRootDir
                    : _rsyncConfig.DestMoviesDir;

                var scanPath = !string.IsNullOrWhiteSpace(importRoot) && !string.IsNullOrWhiteSpace(torrent.Name)
                    ? Path.Combine(importRoot, torrent.Name)
                    : importRoot;
                await radarrClient.TriggerDownloadedMoviesScanAsync(scanPath, ct);
            }
            else if (category.IsTv() && sonarrClient is { IsConfigured: true } && _discoveryConfig.Sonarr.SyncOnImport)
            {
                var scanPath = !string.IsNullOrWhiteSpace(_rsyncConfig.DestTvDir) && !string.IsNullOrWhiteSpace(torrent.Name)
                    ? Path.Combine(_rsyncConfig.DestTvDir, torrent.Name)
                    : null;
                await sonarrClient.TriggerDownloadedEpisodesScanAsync(scanPath, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Failed to trigger post-transfer *Arr import scan for '{Name}'.", torrent.Name);
        }
    }

    private Task<ClientResponse?> NotifyDownloadStartedAsync(
        DiscoveryCandidate candidate,
        ProwlarrRelease release,
        string infoHash,
        CancellationToken ct)
    {
        if (slackClient is null)
        {
            return Task.FromResult<ClientResponse?>(null);
        }

        var categoryLabel = candidate.Category.IsTv() ? "TV" : "Movies";
        var lines = new List<string>
        {
            $":arrow_down: *Download Started* ({categoryLabel})",
            $"• *Release:* `{release.Title}`"
        };

        if (!string.IsNullOrWhiteSpace(candidate.SearchQuery) &&
            !string.Equals(candidate.SearchQuery, release.Title, StringComparison.OrdinalIgnoreCase))
        {
            lines.Add($"• *Query:* `{candidate.SearchQuery}`");
        }

        if (release.Size > 0)
        {
            lines.Add($"• *Size:* {FormatBytes(release.Size)}");
        }

        if (!string.IsNullOrWhiteSpace(candidate.RequestedBy))
        {
            lines.Add($"• *Requested by:* {FormatRequester(candidate.RequestedBy)}");
        }

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["event"] = "download_started",
            ["hash"] = infoHash,
            ["release"] = release.Title,
            ["category"] = candidate.Category.ToNormalizedString()
        };

        if (!string.IsNullOrWhiteSpace(candidate.RequestedBy))
        {
            metadata["requested_by"] = candidate.RequestedBy;
        }

        var message = new Message(string.Join('\n', lines))
        {
            Metadata = metadata
        };

        return PostSlackNotificationSafelyAsync(message, release.Title, ct);
    }

    private Task<ClientResponse?> NotifyUpgradeStartedAsync(
        DiscoveryCandidate candidate,
        ProwlarrRelease release,
        string infoHash,
        CancellationToken ct)
    {
        if (slackClient is null)
        {
            return Task.FromResult<ClientResponse?>(null);
        }

        var lines = new List<string>
        {
            ":sparkles: *Movie Quality Upgrade Found*",
            $"• *Movie:* `{candidate.SearchQuery}`",
            $"• *Upgrading From:* `{candidate.CurrentQualityLabel ?? "Existing"}`",
            $"• *Upgrading To:* `{release.Title}`"
        };

        if (release.Size > 0)
        {
            lines.Add($"• *Size:* {FormatBytes(release.Size)}");
        }

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["event"] = "upgrade_started",
            ["hash"] = infoHash,
            ["release"] = release.Title,
            ["previous_quality"] = candidate.CurrentQualityLabel ?? "Existing",
            ["category"] = candidate.Category.ToNormalizedString()
        };

        var message = new Message(string.Join('\n', lines))
        {
            Metadata = metadata
        };

        return PostSlackNotificationSafelyAsync(message, release.Title, ct);
    }

    private Task<ClientResponse?> NotifyTransferStartedAsync(QBitTorrentItem torrent, MediaCategory category, CancellationToken ct)
    {
        if (slackClient is null)
        {
            return Task.FromResult<ClientResponse?>(null);
        }

        var historyEntry = stateStore.GetByHash(torrent.Hash);
        var displayTitle = !string.IsNullOrWhiteSpace(torrent.Name)
            ? torrent.Name
            : (!string.IsNullOrWhiteSpace(historyEntry?.Title) ? historyEntry.Title : torrent.Hash);
        var categoryLabel = category.IsTv() ? "TV" : "Movies";
        var destDir = category.IsTv() ? _rsyncConfig.DestTvDir : _rsyncConfig.DestMoviesDir;

        var lines = new List<string>
        {
            $":outbox_tray: *Transfer Started* ({categoryLabel})",
            $"• *Release:* `{displayTitle}`"
        };

        if (torrent.Size > 0)
        {
            lines.Add($"• *Size:* {FormatBytes(torrent.Size)}");
        }

        if (!string.IsNullOrWhiteSpace(destDir))
        {
            lines.Add($"• *Destination:* `{destDir}`");
        }

        if (!string.IsNullOrWhiteSpace(historyEntry?.RequestedBy))
        {
            lines.Add($"• *Requested by:* {FormatRequester(historyEntry.RequestedBy)}");
        }

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["event"] = "transfer_started",
            ["hash"] = torrent.Hash,
            ["release"] = displayTitle,
            ["category"] = category.ToNormalizedString()
        };

        if (!string.IsNullOrWhiteSpace(historyEntry?.RequestedBy))
        {
            metadata["requested_by"] = historyEntry.RequestedBy;
        }

        var message = new Message(string.Join('\n', lines))
        {
            Metadata = metadata
        };

        return PostSlackNotificationSafelyAsync(message, displayTitle, ct);
    }

    private Task<ClientResponse?> NotifyTransferCompletedAsync(QBitTorrentItem torrent, MediaCategory category, CancellationToken ct)
    {
        if (slackClient is null)
        {
            return Task.FromResult<ClientResponse?>(null);
        }

        var historyEntry = stateStore.GetByHash(torrent.Hash);
        var displayTitle = !string.IsNullOrWhiteSpace(torrent.Name)
            ? torrent.Name
            : (!string.IsNullOrWhiteSpace(historyEntry?.Title) ? historyEntry.Title : torrent.Hash);
        var categoryLabel = category.IsTv() ? "TV" : "Movies";
        var destDir = category.IsTv() ? _rsyncConfig.DestTvDir : _rsyncConfig.DestMoviesDir;

        var lines = new List<string>
        {
            $":white_check_mark: *Transfer Completed* ({categoryLabel})",
            $"• *Release:* `{displayTitle}`"
        };

        if (!string.IsNullOrWhiteSpace(historyEntry?.Title) &&
            !string.Equals(historyEntry.Title, displayTitle, StringComparison.OrdinalIgnoreCase))
        {
            lines.Add($"• *Matched Release:* `{historyEntry.Title}`");
        }

        if (torrent.Size > 0)
        {
            lines.Add($"• *Size:* {FormatBytes(torrent.Size)}");
        }

        if (!string.IsNullOrWhiteSpace(destDir))
        {
            lines.Add($"• *Destination:* `{destDir}`");
        }

        if (!string.IsNullOrWhiteSpace(historyEntry?.RequestedBy))
        {
            lines.Add($"• *Requested by:* {FormatRequester(historyEntry.RequestedBy)}");
        }

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["event"] = "transfer_completed",
            ["hash"] = torrent.Hash,
            ["release"] = displayTitle,
            ["category"] = category.ToNormalizedString()
        };

        if (!string.IsNullOrWhiteSpace(historyEntry?.RequestedBy))
        {
            metadata["requested_by"] = historyEntry.RequestedBy;
        }

        var message = new Message(string.Join('\n', lines))
        {
            Metadata = metadata
        };

        return PostSlackNotificationSafelyAsync(message, displayTitle, ct);
    }

    private Task<ClientResponse?> NotifyUpgradeCompletedAsync(
        QBitTorrentItem torrent,
        MediaCategory category,
        MediaHistoryEntry historyEntry,
        CancellationToken ct)
    {
        if (slackClient is null)
        {
            return Task.FromResult<ClientResponse?>(null);
        }

        var displayTitle = !string.IsNullOrWhiteSpace(torrent.Name) ? torrent.Name : historyEntry.Title;
        var destDir = !string.IsNullOrWhiteSpace(_discoveryConfig.Radarr.ImportScanRootDir)
            ? _discoveryConfig.Radarr.ImportScanRootDir
            : _rsyncConfig.DestMoviesDir;

        var lines = new List<string>
        {
            ":tada: *Movie Quality Upgrade Completed*",
            $"• *New Release:* `{displayTitle}`",
            $"• *Replaced Quality:* `{historyEntry.PreviousQuality ?? "Existing"}`"
        };

        if (torrent.Size > 0)
        {
            lines.Add($"• *Size:* {FormatBytes(torrent.Size)}");
        }

        if (!string.IsNullOrWhiteSpace(destDir))
        {
            lines.Add($"• *Destination:* `{destDir}`");
        }

        var metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["event"] = "upgrade_completed",
            ["hash"] = torrent.Hash,
            ["release"] = displayTitle,
            ["previous_quality"] = historyEntry.PreviousQuality ?? "Existing",
            ["category"] = category.ToNormalizedString()
        };

        var message = new Message(string.Join('\n', lines))
        {
            Metadata = metadata
        };

        return PostSlackNotificationSafelyAsync(message, displayTitle, ct);
    }

    private async Task<ClientResponse?> PostSlackNotificationSafelyAsync(Message message, string releaseName, CancellationToken ct)
    {
        if (slackClient is null)
        {
            return null;
        }

        try
        {
            var response = await slackClient.PostAsync(message, ct);
            if (response is { IsSuccess: false })
            {
                logger.LogWarning(
                    "Slack notification for '{Name}' returned non-success (status: {StatusCode}, error: {Error}).",
                    releaseName,
                    response.StatusCode,
                    response.Error);
            }
            return response;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Failed to send Slack notification for '{Name}'.", releaseName);
            return null;
        }
    }

    private async Task<ClientResponse?> UpdateSlackNotificationSafelyAsync(
        string messageTs,
        Message message,
        string releaseName,
        CancellationToken ct)
    {
        if (slackClient is null)
        {
            return null;
        }

        try
        {
            var response = await slackClient.UpdateAsync(messageTs, message, ct);
            if (response is { IsSuccess: false })
            {
                logger.LogWarning(
                    "Slack progress update for '{Name}' returned non-success (status: {StatusCode}, error: {Error}).",
                    releaseName,
                    response.StatusCode,
                    response.Error);
            }
            return response;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Failed to update Slack progress message for '{Name}'.", releaseName);
            return null;
        }
    }

    public static string BuildProgressBar(int percent, int width = 10)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        var filled = (int)Math.Round(clamped / 100.0 * width);
        var empty = Math.Max(0, width - filled);
        return $"{new string('█', filled)}{new string('░', empty)}";
    }

    public static string FormatBytes(long bytes)
    {
        const double gb = 1024.0 * 1024.0 * 1024.0;
        const double mb = 1024.0 * 1024.0;

        return bytes >= gb
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes / gb:F2} GB")
            : string.Create(CultureInfo.InvariantCulture, $"{bytes / mb:F1} MB");
    }

    public static string FormatEta(long etaSeconds)
    {
        if (etaSeconds <= 0 || etaSeconds >= 8640000)
        {
            return "unknown";
        }

        var ts = TimeSpan.FromSeconds(etaSeconds);
        if (ts.TotalHours >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)ts.TotalHours}h {ts.Minutes}m");
        }
        if (ts.TotalMinutes >= 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ts.Minutes}m {ts.Seconds}s");
        }
        return string.Create(CultureInfo.InvariantCulture, $"{ts.Seconds}s");
    }

    private static string FormatRequester(string requestedBy)
    {
        var trimmed = requestedBy.Trim();
        return SlackUserIdRegex().IsMatch(trimmed)
            ? $"<@{trimmed}>"
            : $"`{trimmed}`";
    }

    [GeneratedRegex("^[UW][A-Z0-9]{4,}$", RegexOptions.CultureInvariant)]
    private static partial Regex SlackUserIdRegex();

    public async Task<bool> IsMediaAlreadyPresent(MediaCandidate candidate, CancellationToken ct)
    {
        // Target release check: Verify matched release does not already exist in Plex before quarantining
        if (await plexPollingService.IsMediaAlreadyPresentAsync(candidate.Title, candidate.Category, ct: ct))
        {
            logger.LogInformation(
                "Skipping release '{ReleaseTitle}' for candidate '{Query}' - target media already exists in Plex server library.",
                candidate.Title,
                candidate.SearchQuery);

            return true;
        }

        return false;
    }

    private static FileStream? TryAcquireLockFile(string lockPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(lockPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }
}
