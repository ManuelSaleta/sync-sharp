using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Plex.Core.Http;
using Plex.Core.Http.Common;
using Plex.Core.Http.Models;
using Simple.Sdk.Abstractions;
using Simple.Sdk.Models;
using Simple.Sdk.Slack;
using Sync.Sharp.Models;
using Sync.Sharp.Models.Options;
using Sync.Sharp.Services;

namespace Sync.Sharp.Tests;

public sealed class RadarrUpgradeAndOrganizerTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _stateFilePath;
    private readonly string _lockFilePath;

    public RadarrUpgradeAndOrganizerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sync-sharp-upgrade-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _stateFilePath = Path.Combine(_tempDir, "state.json");
        _lockFilePath = Path.Combine(_tempDir, "sync.lock");
    }

    private static JsonSerializerOptions CreateAppJsonOptions() =>
        new(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
        };

    [Fact]
    public void ReleaseScorer_Prefers2160pHevcOver1080pAndPenalizesYify()
    {
        var scorer = new ReleaseScorer();
        var filter = new CategoryFilterConfigOpts
        {
            MinSizeMb = 1000,
            MaxSizeMb = 16000,
            PreferHevc = true,
            AllowedPatterns = ["1080p", "2160p"]
        };

        var yify = MakeRelease("Inception (2010) 1080p BrRip x264 - 1.85GB -YIFY", sizeGb: 1.85, seeders: 900);
        var web1080 = MakeRelease("Inception.2010.1080p.WEB-DL.DDP5.1.H.264", sizeGb: 6.5, seeders: 300);
        var uhd2160Hevc = MakeRelease("Inception.2010.2160p.UHD.BluRay.x265.10bit", sizeGb: 13.5, seeders: 120);

        scorer.GetQualityScore(uhd2160Hevc.Title, preferHevc: true)
            .Should().BeGreaterThan(scorer.GetQualityScore(web1080.Title, preferHevc: true));
        scorer.GetQualityScore(web1080.Title, preferHevc: true)
            .Should().BeGreaterThan(scorer.GetQualityScore(yify.Title, preferHevc: true));

        var best = scorer.SelectBestRelease([yify, web1080, uhd2160Hevc], filter, minSeeders: 50);
        best.Should().NotBeNull();
        best!.Title.Should().Be(uhd2160Hevc.Title);
    }

    [Fact]
    public async Task RadarrDiscoveryProvider_EmitsMissingAndCappedCutoffUnmetQualityUpgrades()
    {
        var jsonOpts = CreateAppJsonOptions();
        var stateStore = new JsonStateStore(
            Options.Create(new StorageConfigOpts { StateFilePath = _stateFilePath, LockFile = _lockFilePath }),
            jsonOpts,
            NullLogger<JsonStateStore>.Instance);
        await stateStore.InitializeAsync(CancellationToken.None);

        var handler = new MockHttpMessageHandler(req =>
        {
            if (req.RequestUri!.PathAndQuery == "/api/v3/movie?monitored=true")
            {
                return MockHttpMessageHandler.JsonResponse("""
                [
                  { "id": 1, "title": "Dune: Part Two", "year": 2024, "tmdbId": 693134, "hasFile": false, "monitored": true, "isAvailable": true }
                ]
                """);
            }

            if (req.RequestUri.AbsolutePath == "/api/v3/wanted/cutoff")
            {
                return MockHttpMessageHandler.JsonResponse("""
                {
                  "page": 1,
                  "pageSize": 50,
                  "totalRecords": 2,
                  "records": [
                    {
                      "id": 2,
                      "title": "Inception",
                      "year": 2010,
                      "tmdbId": 27205,
                      "hasFile": true,
                      "monitored": true,
                      "isAvailable": true,
                      "movieFile": {
                        "id": 10,
                        "relativePath": "Inception.2010.1080p.BrRip.x264.YIFY.mp4",
                        "size": 1986422374,
                        "quality": { "quality": { "id": 7, "name": "Bluray-1080p", "source": "bluray", "resolution": 1080 } },
                        "mediaInfo": { "videoCodec": "x264" }
                      }
                    },
                    {
                      "id": 3,
                      "title": "Interstellar",
                      "year": 2014,
                      "tmdbId": 157336,
                      "hasFile": true,
                      "monitored": true,
                      "isAvailable": true,
                      "movieFile": {
                        "id": 11,
                        "relativePath": "Interstellar.2014.720p.WEB-DL.mkv",
                        "quality": { "quality": { "id": 5, "name": "WEBDL-720p", "source": "webdl", "resolution": 720 } }
                      }
                    }
                  ]
                }
                """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var discoveryOpts = Options.Create(new DiscoveryConfigOpts
        {
            Provider = "Composite",
            Radarr = new RadarrConfigOpts
            {
                BaseUrl = "http://radarr.local:7878",
                ApiKey = "secret",
                UpgradeAllowed = true,
                MaxUpgradesPerRun = 1
            }
        });

        var radarrClient = new RadarrClient(new HttpClient(handler), discoveryOpts, jsonOpts, NullLogger<RadarrClient>.Instance);
        var radarrProvider = new RadarrDiscoveryProvider(
            radarrClient,
            stateStore,
            NullLogger<RadarrDiscoveryProvider>.Instance,
            discoveryOpts,
            Options.Create(new FiltersConfigOpts()));

        var jarvisProvider = new JarvisWebhookDiscoveryProvider(stateStore, NullLogger<JarvisWebhookDiscoveryProvider>.Instance);
        jarvisProvider.EnqueueBatch(new JarvisTriggerPayload("b1", "U99999", [new JarvisCandidateItem("Blade Runner 2049", 2017, "movies")]));

        var sonarrClient = new SonarrClient(new HttpClient(handler), discoveryOpts, jsonOpts, NullLogger<SonarrClient>.Instance);
        var sonarrProvider = new SonarrDiscoveryProvider(sonarrClient, stateStore, NullLogger<SonarrDiscoveryProvider>.Instance);

        var composite = new CompositeMediaDiscoveryProvider(
            jarvisProvider,
            radarrProvider,
            sonarrProvider,
            discoveryOpts,
            NullLogger<CompositeMediaDiscoveryProvider>.Instance);

        var candidates = await composite.GetWantedCandidatesAsync(CancellationToken.None);
        candidates.Should().HaveCount(3);
        candidates[0].SearchQuery.Should().Be("Blade Runner 2049 2017");
        candidates[0].IsUpgrade.Should().BeFalse();

        candidates[1].SearchQuery.Should().Be("Dune: Part Two 2024");
        candidates[1].IsUpgrade.Should().BeFalse();

        candidates[2].SearchQuery.Should().Be("Inception 2010");
        candidates[2].IsUpgrade.Should().BeTrue();
        candidates[2].CurrentQualityLabel.Should().Contain("Bluray-1080p").And.Contain("YIFY/LQ");
    }

    [Fact]
    public async Task SyncOrchestrator_ExecutesQualityUpgrade_UpdatesSlackProgressInPlace_AndPostsUpgradeCompletion()
    {
        var jsonOpts = CreateAppJsonOptions();
        var stateStore = new JsonStateStore(
            Options.Create(new StorageConfigOpts { StateFilePath = _stateFilePath, LockFile = _lockFilePath }),
            jsonOpts,
            NullLogger<JsonStateStore>.Instance);
        await stateStore.InitializeAsync(CancellationToken.None);

        const string upgradeHash = "cccc3333cccc3333cccc3333cccc3333cccc3333";
        var upgradeCandidate = new DiscoveryCandidate(
            ExternalId: "radarr:upgrade:tmdb:27205:from:90",
            SearchQuery: "Inception 2010",
            Category: MediaCategory.Movies,
            RequestedBy: "radarr:quality-upgrade",
            IsUpgrade: true,
            CurrentQualityScore: 90,
            CurrentQualityLabel: "1080p x264 YIFY/LQ");

        var uhdRelease = MakeRelease("Inception.2010.2160p.UHD.BluRay.x265.10bit", sizeGb: 12.5, seeders: 150, hash: upgradeHash);

        var slackRecorder = new RecordingSlackClient();
        var qbitStub = new MutableQBitClient();
        string? scannedRadarrPath = null;
        var radarrStub = new RecordingRadarrClient(p => scannedRadarrPath = p);

        // Plex says movie ALREADY exists — Upgrade must bypass Plex duplicate gate!
        var plexStub = new AlwaysPresentPlexPollingService();

        var discoveryOpts = Options.Create(new DiscoveryConfigOpts
        {
            Provider = "Composite",
            Radarr = new RadarrConfigOpts
            {
                BaseUrl = "http://127.0.0.1:7878",
                ApiKey = "radarr-key",
                SyncOnImport = true,
                ImportScanRootDir = "/media-root/.radarr-imports"
            }
        });

        var orchestrator = new SyncOrchestrator(
            storageOptions: Options.Create(new StorageConfigOpts { StateFilePath = _stateFilePath, LockFile = _lockFilePath }),
            vpnOptions: Options.Create(new VpnConfigOpts { RequiredInterface = "wg0" }),
            indexerOptions: Options.Create(new IndexerConfigOpts { BaseUrl = "http://localhost:9696", ApiKey = "key", MaxGrabPerRun = 3 }),
            filtersOptions: Options.Create(new FiltersConfigOpts()),
            downloaderOptions: Options.Create(new DownloaderConfigOpts { BaseUrl = "http://localhost:8080", StagingDir = _tempDir }),
            rsyncOptions: Options.Create(new RsyncConfigOpts { Enabled = true, DestMoviesDir = ".radarr-imports" }),
            vpnGuard: new AlwaysConnectedVpnGuard(),
            stateStore: stateStore,
            discoveryProvider: new StaticDiscoveryProvider([upgradeCandidate]),
            prowlarrClient: new StaticProwlarrClient(uhdRelease),
            qBitClient: qbitStub,
            rsyncService: new AlwaysSuccessTransferService(),
            plexPollingService: plexStub,
            logger: NullLogger<SyncOrchestrator>.Instance,
            radarrClient: radarrStub,
            discoveryOptions: discoveryOpts,
            slackClient: slackRecorder);

        // Cycle 1: Grabs upgrade & posts ':sparkles: *Movie Quality Upgrade Found*' (capturing ts)
        await orchestrator.RunCycleAsync(CancellationToken.None);

        slackRecorder.Posts.Should().ContainSingle();
        slackRecorder.Posts[0].Metadata!["event"].Should().Be("upgrade_started");
        slackRecorder.Posts[0].Text.Should().Contain("Movie Quality Upgrade Found").And.Contain("1080p x264 YIFY/LQ");

        // Fast Poll: Torrent reaches 55% downloading -> updates Slack card IN-PLACE via chat.update!
        qbitStub.ActiveTorrents =
        [
            new QBitTorrentItem(
                Hash: upgradeHash,
                Name: "Inception.2010.2160p.UHD.BluRay.x265.10bit.mkv",
                State: "downloading",
                Progress: 0.55,
                Size: 13_421_772_800,
                Ratio: 0.0,
                SeedingTime: 0,
                Category: "movies",
                DownloadSpeedBytesPerSec: 20 * 1024 * 1024,
                EtaSeconds: 295)
        ];

        var remainingActive = await orchestrator.PollActiveProgressAndSweepAsync(CancellationToken.None);
        remainingActive.Should().Be(1);
        slackRecorder.Updates.Should().ContainSingle();
        slackRecorder.Updates[0].MessageId.Should().Be("1700000500.000100");
        slackRecorder.Updates[0].Message.Text.Should().Contain("55%").And.Contain("20.0 MB/s");

        // Completion Sweep: Torrent reaches 100% -> triggers rrsync, Radarr .radarr-imports scan, & ':tada: *Movie Quality Upgrade Completed*'
        qbitStub.ActiveTorrents = [];
        qbitStub.CompletedTorrents =
        [
            new QBitTorrentItem(
                Hash: upgradeHash,
                Name: "Inception.2010.2160p.UHD.BluRay.x265.10bit.mkv",
                State: "uploading",
                Progress: 1.0,
                Size: 13_421_772_800,
                Ratio: 0.1,
                SeedingTime: 30,
                Category: "movies")
        ];

        await orchestrator.PollActiveProgressAndSweepAsync(CancellationToken.None);

        scannedRadarrPath.Should().Be("/media-root/.radarr-imports/Inception.2010.2160p.UHD.BluRay.x265.10bit.mkv");
        slackRecorder.Posts.Last().Metadata!["event"].Should().Be("upgrade_completed");
        slackRecorder.Posts.Last().Text.Should().Contain("Movie Quality Upgrade Completed").And.Contain("1080p x264 YIFY/LQ");
    }

    [Fact]
    public async Task QBitClient_AuditPendingQuarantinedTorrents_PrunesAlreadySyncedStaleEmptyDirTorrents()
    {
        var jsonOpts = CreateAppJsonOptions();
        var stateStore = new JsonStateStore(
            Options.Create(new StorageConfigOpts { StateFilePath = _stateFilePath, LockFile = _lockFilePath }),
            jsonOpts,
            NullLogger<JsonStateStore>.Instance);
        await stateStore.InitializeAsync(CancellationToken.None);
        await stateStore.MarkSyncedAsync("224bf45881252643dfc2e71abc7b2660a21c68c4", "Inception YIFY", MediaCategory.Movies, CancellationToken.None);

        string? deletedHash = null;
        var startedCalled = false;
        var handler = new MockHttpMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/api/v2/auth/login")
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (req.RequestUri.PathAndQuery == "/api/v2/torrents/info?filter=paused")
            {
                return MockHttpMessageHandler.JsonResponse("""
                [
                  {
                    "hash": "224bf45881252643dfc2e71abc7b2660a21c68c4",
                    "name": "Inception (2010) 1080p BrRip x264 - 1.85GB -YIFY",
                    "state": "pausedDL",
                    "progress": 0.0,
                    "size": 1986422374,
                    "ratio": 0.0,
                    "seeding_time": 0,
                    "category": "movies"
                  }
                ]
                """);
            }
            if (req.RequestUri.AbsolutePath == "/api/v2/torrents/delete")
            {
                deletedHash = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (req.RequestUri.AbsolutePath == "/api/v2/torrents/start")
            {
                startedCalled = true;
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var qbit = new QBitClient(
            new HttpClient(handler),
            Options.Create(new DownloaderConfigOpts { BaseUrl = "http://127.0.0.1:8080", Username = "admin", Password = "secret" }),
            jsonOpts,
            NullLogger<QBitClient>.Instance,
            stateStore: stateStore);

        await qbit.AuditPendingQuarantinedTorrentsAsync(CancellationToken.None);

        startedCalled.Should().BeFalse();
        deletedHash.Should().Contain("224bf45881252643dfc2e71abc7b2660a21c68c4");
    }

    [Fact]
    public async Task PlexLibraryOrganizer_DryRunAndExecute_MovesLooseFilesAndSidecarsIntoCanonicalTitleYearFolders()
    {
        var moviesRoot = Path.Combine(_tempDir, "Movies");
        Directory.CreateDirectory(moviesRoot);

        var looseVideo = Path.Combine(moviesRoot, "Dune.Part.Two.2024.1080p.WEB-DL.x265.mkv");
        var looseSub = Path.Combine(moviesRoot, "Dune.Part.Two.2024.1080p.WEB-DL.x265.en.srt");
        await File.WriteAllTextAsync(looseVideo, "video-bytes");
        await File.WriteAllTextAsync(looseSub, "sub-bytes");

        var existingFolder = Path.Combine(moviesRoot, "Arrival (2016)");
        Directory.CreateDirectory(existingFolder);
        var alreadyOrganizedVideo = Path.Combine(existingFolder, "Arrival.2016.1080p.BluRay.mkv");
        await File.WriteAllTextAsync(alreadyOrganizedVideo, "video-bytes");

        var plexStub = new StubPlexClientForOrganizer([
            new PlexMetadataItem
            {
                RatingKey = "1",
                Title = "Dune: Part Two",
                Year = 2024,
                Media = [new PlexMediaInfo { Part = [new PlexPart { File = "/media/Movies/Dune.Part.Two.2024.1080p.WEB-DL.x265.mkv" }] }]
            },
            new PlexMetadataItem
            {
                RatingKey = "2",
                Title = "Arrival",
                Year = 2016,
                Media = [new PlexMediaInfo { Part = [new PlexPart { File = "/media/Movies/Arrival (2016)/Arrival.2016.1080p.BluRay.mkv" }] }]
            }
        ]);

        var organizer = new PlexLibraryOrganizer(
            plexStub,
            Options.Create(new StorageConfigOpts
            {
                StateFilePath = _stateFilePath,
                PlexMoviesPrefix = "/media/Movies",
                LocalMoviesRoot = moviesRoot
            }),
            NullLogger<PlexLibraryOrganizer>.Instance);

        // 1. Dry run reports planned move without touching disk
        var dryResult = await organizer.OrganizeMoviesAsync(dryRun: true);
        dryResult.AlreadyOrganizedCount.Should().Be(1);
        dryResult.Moves.Should().ContainSingle();
        dryResult.Moves[0].Executed.Should().BeFalse();
        File.Exists(looseVideo).Should().BeTrue();

        // 2. Live execution creates 'Dune - Part Two (2024)/' and moves both video and .srt sidecar
        var execResult = await organizer.OrganizeMoviesAsync(dryRun: false);
        execResult.Moves.Should().ContainSingle();
        execResult.Moves[0].Executed.Should().BeTrue();

        var expectedVideo = Path.Combine(moviesRoot, "Dune - Part Two (2024)", "Dune.Part.Two.2024.1080p.WEB-DL.x265.mkv");
        var expectedSub = Path.Combine(moviesRoot, "Dune - Part Two (2024)", "Dune.Part.Two.2024.1080p.WEB-DL.x265.en.srt");
        File.Exists(expectedVideo).Should().BeTrue();
        File.Exists(expectedSub).Should().BeTrue();
        File.Exists(looseVideo).Should().BeFalse();
        plexStub.RefreshTriggered.Should().BeTrue();
    }

    private static ProwlarrRelease MakeRelease(string title, double sizeGb, int seeders, string? hash = null) =>
        new(
            Guid: hash ?? Guid.NewGuid().ToString("N"),
            Title: title,
            Size: (long)(sizeGb * 1024 * 1024 * 1024),
            IndexerId: 1,
            Indexer: "Test",
            InfoHash: hash ?? Guid.NewGuid().ToString("N"),
            MagnetUrl: $"magnet:?xt=urn:btih:{hash ?? Guid.NewGuid().ToString("N")}",
            DownloadUrl: null,
            Seeders: seeders,
            Leechers: 1,
            PublishDate: DateTimeOffset.UtcNow,
            Categories: []);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class RecordingSlackClient : IClientProvider<SlackClient>
    {
        public List<Message> Posts { get; } = [];
        public List<(string MessageId, Message Message)> Updates { get; } = [];

        public Task<ClientResponse?> PostAsync(Message message, CancellationToken cancellationToken = default)
        {
            Posts.Add(message);
            return Task.FromResult<ClientResponse?>(new ClientResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                MessageId = "1700000500.000100",
                Channel = "C_ACTIVITY"
            });
        }

        public Task<ClientResponse?> UpdateAsync(string messageId, Message message, CancellationToken cancellationToken = default)
        {
            Updates.Add((messageId, message));
            return Task.FromResult<ClientResponse?>(new ClientResponse
            {
                IsSuccess = true,
                StatusCode = 200,
                MessageId = messageId,
                Channel = "C_ACTIVITY"
            });
        }

        public Task<ClientResponse?> ReadAsync(ReadRequest? request = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<ClientResponse?>(null);
    }

    private sealed class AlwaysConnectedVpnGuard : IVpnGuardService
    {
        public Task<bool> IsVpnConnectedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class StaticDiscoveryProvider(IReadOnlyList<DiscoveryCandidate> items) : IMediaDiscoveryProvider
    {
        public string ProviderName => "Test";
        public Task<IReadOnlyList<DiscoveryCandidate>> GetWantedCandidatesAsync(CancellationToken ct) => Task.FromResult(items);
    }

    private sealed class StaticProwlarrClient(ProwlarrRelease release) : IProwlarrClient
    {
        public bool IsConfigured => true;
        public Task<ProwlarrRelease?> SearchBestReleaseAsync(string query, CategoryFilterConfigOpts filter, CancellationToken ct) =>
            Task.FromResult<ProwlarrRelease?>(release);
    }

    private sealed class MutableQBitClient : IQBitClient
    {
        public IReadOnlyList<QBitTorrentItem> ActiveTorrents { get; set; } = [];
        public IReadOnlyList<QBitTorrentItem> CompletedTorrents { get; set; } = [];
        public bool IsConfigured => true;
        public Task<bool> EnsureAuthenticatedAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<bool> AddTorrentAsync(string downloadUri, MediaCategory category, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> AddTorrentQuarantinedAsync(string downloadUri, MediaCategory category, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> AuditAndQuarantineTorrentAsync(string hash, CancellationToken ct) => Task.FromResult(true);
        public Task AuditPendingQuarantinedTorrentsAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<QBitTorrentItem>> GetActiveTorrentsAsync(CancellationToken ct) => Task.FromResult(ActiveTorrents);
        public Task<IReadOnlyList<QBitTorrentItem>> GetCompletedTorrentsAsync(CancellationToken ct) => Task.FromResult(CompletedTorrents);
        public Task<bool> DeleteTorrentAsync(string hash, bool deleteFiles, CancellationToken ct) => Task.FromResult(true);
        public Task PauseAllAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class AlwaysSuccessTransferService : IMediaTransferService
    {
        public Task<bool> ValidateMediaWithFfprobeAsync(string contentPath, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> TransferAsync(QBitTorrentItem torrent, CancellationToken ct) => Task.FromResult(true);
        public Task CleanupLocalStagingAsync(QBitTorrentItem torrent, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class AlwaysPresentPlexPollingService : IMediaPollingService
    {
        public Task<bool> ForceScanLibraryAsync(string id, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> ForceScanLibraryAsync(MediaCategory category, CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyList<PlexMetadataItem>?> GetCollectionAsync(string id, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PlexMetadataItem>?>([]);
        public Task<bool> IsMediaAlreadyPresentAsync(string title, MediaCategory category, int? year = null, CancellationToken ct = default) =>
            Task.FromResult(true);
        public Task<PlexMetadataItem?> FindExistingMediaAsync(string title, MediaCategory category, int? year = null, CancellationToken ct = default) =>
            Task.FromResult<PlexMetadataItem?>(new PlexMetadataItem { Title = title });
        public Task<IReadOnlyList<PlexMetadataItem>> SearchLibraryAsync(string query, MediaCategory category, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PlexMetadataItem>>([]);
    }

    private sealed class RecordingRadarrClient(Action<string?> onScan) : IRadarrClient
    {
        public bool IsConfigured => true;
        public Task<IReadOnlyList<RadarrMovie>> GetMonitoredMoviesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<RadarrMovie>>([]);
        public Task<bool> TriggerDownloadedMoviesScanAsync(string? path = null, CancellationToken ct = default)
        {
            onScan(path);
            return Task.FromResult(true);
        }
    }

    private sealed class StubPlexClientForOrganizer(IReadOnlyList<PlexMetadataItem> items) : IPlexClient
    {
        public bool RefreshTriggered { get; private set; }
        public PlexClientOptions Options { get; } = new() { ServerUrl = "http://localhost:32400", Token = "token" };
        public Task<PlexServerIdentity?> GetIdentityAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PlexServerCapabilities?> GetServerCapabilitiesAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<PlexLibrarySection>> GetSectionsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<PlexLibrarySection>>([new PlexLibrarySection { Key = "1", Title = "Movies", Type = "movie" }]);
        public Task<PlexLibrarySection?> GetSectionAsync(int sectionId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> RefreshSectionAsync(int sectionId, CancellationToken cancellationToken = default)
        {
            RefreshTriggered = true;
            return Task.FromResult(true);
        }
        public Task<bool> EmptySectionTrashAsync(int sectionId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<PlexMetadataItem>> GetSectionItemsAsync(int sectionId, PlexMetadataType? type = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(items);
        public Task<IReadOnlyList<PlexMetadataItem>> GetAlbumsAsync(int sectionId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<PlexMetadataItem>> GetCollectionsAsync(int sectionId, string? subtype = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<PlexMetadataItem>> GetAlbumCollectionsAsync(int sectionId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<PlexMetadataItem>> GetCollectionItemsAsync(int collectionId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PlexMetadataItem?> CreateCollectionAsync(int sectionId, string title, PlexMetadataType? type = null, bool smart = false, string? searchParams = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> DeleteCollectionAsync(int sectionId, int collectionId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> AddItemToCollectionAsync(int collectionId, string itemUri, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<bool> RemoveItemFromCollectionAsync(int collectionId, int itemId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PlexMetadataItem?> GetMetadataAsync(string ratingKey, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<PlexMetadataItem>> GetMetadataChildrenAsync(string ratingKey, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<PlexMetadataItem>> SearchSectionAsync(int sectionId, string query, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<IReadOnlyList<PlexMetadataItem>> GetActiveSessionsAsync(CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<PlexResponse<T>?> GetAsync<T>(string relativeUri, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }
}
