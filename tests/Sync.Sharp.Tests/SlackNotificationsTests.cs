using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Plex.Core.Http.Models;
using Simple.Sdk.Abstractions;
using Simple.Sdk.Models;
using Simple.Sdk.Slack;
using Sync.Sharp.Models;
using Sync.Sharp.Models.Options;
using Sync.Sharp.Services;

namespace Sync.Sharp.Tests;

public sealed class SlackNotificationsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _stateFilePath;
    private readonly string _lockFilePath;

    public SlackNotificationsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"sync-sharp-slack-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _stateFilePath = Path.Combine(_tempDir, "state.json");
        _lockFilePath = Path.Combine(_tempDir, "sync.lock");
    }

    [Fact]
    public async Task RunCycleAsync_WhenCandidatesGrabbed_PostsDownloadStartedNotificationsForMoviesAndTv()
    {
        var stateStore = await CreateInitializedStateStoreAsync();

        var candidates = new[]
        {
            new DiscoveryCandidate("jarvis:imdb:tt1375666", "Inception 2010", MediaCategory.Movies, "U0123ABCD"),
            new DiscoveryCandidate("sonarr:42:s02e03", "Severance S02E03", MediaCategory.Tv, "slack:manny")
        };

        var releasesByQuery = new Dictionary<string, ProwlarrRelease>(StringComparer.OrdinalIgnoreCase)
        {
            ["Inception 2010"] = new ProwlarrRelease(
                Guid: "guid-movie-1",
                Title: "Inception.2010.2160p.UHD.BluRay.x265",
                Size: 12_884_901_888, // 12.00 GB
                IndexerId: 1,
                Indexer: "TestIndexer",
                InfoHash: "aaaa1111aaaa1111aaaa1111aaaa1111aaaa1111",
                MagnetUrl: "magnet:?xt=urn:btih:aaaa1111aaaa1111aaaa1111aaaa1111aaaa1111",
                DownloadUrl: null,
                Seeders: 50,
                Leechers: 5,
                PublishDate: DateTimeOffset.UtcNow,
                Categories: []),
            ["Severance S02E03"] = new ProwlarrRelease(
                Guid: "guid-tv-1",
                Title: "Severance.S02E03.1080p.ATVP.WEB-DL",
                Size: 2_684_354_560, // 2.50 GB
                IndexerId: 1,
                Indexer: "TestIndexer",
                InfoHash: "bbbb2222bbbb2222bbbb2222bbbb2222bbbb2222",
                MagnetUrl: "magnet:?xt=urn:btih:bbbb2222bbbb2222bbbb2222bbbb2222bbbb2222",
                DownloadUrl: null,
                Seeders: 80,
                Leechers: 2,
                PublishDate: DateTimeOffset.UtcNow,
                Categories: [])
        };

        var slackMock = new FakeSlackClientProvider(_ => Task.FromResult<ClientResponse?>(new ClientResponse
        {
            IsSuccess = true,
            StatusCode = 200
        }));

        var logger = new RecordingLogger<SyncOrchestrator>();
        var orchestrator = CreateOrchestrator(
            stateStore,
            completedTorrents: [],
            transferResult: true,
            slackClient: slackMock,
            logger: logger,
            wantedCandidates: candidates,
            releasesByQuery: releasesByQuery);

        await orchestrator.RunCycleAsync(CancellationToken.None);

        slackMock.PostedMessages.Should().HaveCount(2);

        var movieMsg = slackMock.PostedMessages[0];
        movieMsg.Text.Should().Contain("*Download Started* (Movies)");
        movieMsg.Text.Should().Contain("Inception.2010.2160p.UHD.BluRay.x265");
        movieMsg.Text.Should().Contain("Inception 2010");
        movieMsg.Text.Should().Contain("12.00 GB");
        movieMsg.Text.Should().Contain("<@U0123ABCD>");
        movieMsg.Metadata.Should().NotBeNull();
        movieMsg.Metadata!["event"].Should().Be("download_started");
        movieMsg.Metadata["category"].Should().Be("movies");
        movieMsg.Metadata["requested_by"].Should().Be("U0123ABCD");

        var tvMsg = slackMock.PostedMessages[1];
        tvMsg.Text.Should().Contain("*Download Started* (TV)");
        tvMsg.Text.Should().Contain("Severance.S02E03.1080p.ATVP.WEB-DL");
        tvMsg.Text.Should().Contain("Severance S02E03");
        tvMsg.Text.Should().Contain("2.50 GB");
        tvMsg.Text.Should().Contain("`slack:manny`");
        tvMsg.Metadata.Should().NotBeNull();
        tvMsg.Metadata!["event"].Should().Be("download_started");
        tvMsg.Metadata["category"].Should().Be("tv");
        tvMsg.Metadata["requested_by"].Should().Be("slack:manny");
    }

    [Fact]
    public async Task RunCycleAsync_DuringTransfer_PostsTransferStartedAndTransferCompletedNotifications()
    {
        var stateStore = await CreateInitializedStateStoreAsync();
        const string movieHash = "0123456789abcdef0123456789abcdef01234567";
        const string tvHash = "89abcdef0123456789abcdef0123456789abcdef";

        await stateStore.RecordGrabbedAsync(
            externalId: "jarvis:imdb:tt1375666",
            infoHash: movieHash,
            title: "Inception 2010",
            category: MediaCategory.Movies,
            ct: CancellationToken.None,
            requestedBy: "U0123ABCD");

        await stateStore.RecordGrabbedAsync(
            externalId: "sonarr:42:s02e03",
            infoHash: tvHash,
            title: "Severance S02E03",
            category: MediaCategory.Tv,
            ct: CancellationToken.None);

        var completedTorrents = new[]
        {
            new QBitTorrentItem(
                Hash: movieHash,
                Name: "Inception.2010.2160p.UHD.BluRay.x265.mkv",
                State: "uploading",
                Progress: 1.0,
                Size: 12_884_901_888,
                Ratio: 0.5,
                SeedingTime: 600,
                Category: "movies"),
            new QBitTorrentItem(
                Hash: tvHash,
                Name: "Severance.S02E03.1080p.ATVP.WEB-DL.mkv",
                State: "uploading",
                Progress: 1.0,
                Size: 2_684_354_560,
                Ratio: 0.3,
                SeedingTime: 300,
                Category: "tv")
        };

        var slackMock = new FakeSlackClientProvider(_ => Task.FromResult<ClientResponse?>(new ClientResponse
        {
            IsSuccess = true,
            StatusCode = 200,
            MessageId = "1700000000.000100"
        }));

        var eventsAtTransferMoment = new List<string>();
        var logger = new RecordingLogger<SyncOrchestrator>();
        var orchestrator = CreateOrchestrator(
            stateStore,
            completedTorrents: completedTorrents,
            transferResult: true,
            slackClient: slackMock,
            logger: logger,
            onTransfer: () => eventsAtTransferMoment.Add(slackMock.PostedMessages.Last().Metadata!["event"]));

        await orchestrator.RunCycleAsync(CancellationToken.None);

        stateStore.IsHashSynced(movieHash).Should().BeTrue();
        stateStore.IsHashSynced(tvHash).Should().BeTrue();

        // TransferStarted must have been sent right before each TransferAsync invocation
        eventsAtTransferMoment.Should().Equal("transfer_started", "transfer_started");
        slackMock.PostedMessages.Should().HaveCount(4);

        var movieStart = slackMock.PostedMessages[0];
        movieStart.Text.Should().Contain("*Transfer Started* (Movies)");
        movieStart.Text.Should().Contain("Inception.2010.2160p.UHD.BluRay.x265.mkv");
        movieStart.Text.Should().Contain("/mnt/storage/movies");
        movieStart.Text.Should().Contain("<@U0123ABCD>");
        movieStart.Metadata!["event"].Should().Be("transfer_started");

        var movieDone = slackMock.PostedMessages[1];
        movieDone.Text.Should().Contain("*Transfer Completed* (Movies)");
        movieDone.Text.Should().Contain("Inception.2010.2160p.UHD.BluRay.x265.mkv");
        movieDone.Text.Should().Contain("Inception 2010");
        movieDone.Text.Should().Contain("/mnt/storage/movies");
        movieDone.Text.Should().Contain("<@U0123ABCD>");
        movieDone.Metadata!["event"].Should().Be("transfer_completed");

        var tvStart = slackMock.PostedMessages[2];
        tvStart.Text.Should().Contain("*Transfer Started* (TV)");
        tvStart.Text.Should().Contain("Severance.S02E03.1080p.ATVP.WEB-DL.mkv");
        tvStart.Text.Should().Contain("/mnt/storage/tv");
        tvStart.Metadata!["event"].Should().Be("transfer_started");

        var tvDone = slackMock.PostedMessages[3];
        tvDone.Text.Should().Contain("*Transfer Completed* (TV)");
        tvDone.Text.Should().Contain("Severance.S02E03.1080p.ATVP.WEB-DL.mkv");
        tvDone.Text.Should().Contain("/mnt/storage/tv");
        tvDone.Metadata!["event"].Should().Be("transfer_completed");

        // Second cycle should not re-transfer or send duplicate Slack notifications
        await orchestrator.RunCycleAsync(CancellationToken.None);
        slackMock.PostedMessages.Should().HaveCount(4);
        logger.Entries.Where(e => e.Level >= LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task RunCycleAsync_WhenSlackUnconfigured_GracefullyNoOpsWithoutWarnings()
    {
        var stateStore = await CreateInitializedStateStoreAsync();
        const string hash = "fedcba9876543210fedcba9876543210fedcba98";
        var completedTorrent = new QBitTorrentItem(
            Hash: hash,
            Name: "Severance.S02E03.1080p.WEB-DL.mkv",
            State: "stalledUP",
            Progress: 1.0,
            Size: 3_200_000_000,
            Ratio: 1.0,
            SeedingTime: 1200,
            Category: "tv");

        // Real unconfigured SlackClient from Simple.Sdk returns null on PostAsync
        var unconfiguredSlack = new SlackClient(
            new HttpClient(new MockHttpMessageHandler(_ => throw new InvalidOperationException("HTTP should not be invoked when unconfigured"))),
            Options.Create(new SlackClientOptions()));

        var logger = new RecordingLogger<SyncOrchestrator>();
        var orchestrator = CreateOrchestrator(
            stateStore,
            completedTorrents: [completedTorrent],
            transferResult: true,
            slackClient: unconfiguredSlack,
            logger: logger);

        await orchestrator.RunCycleAsync(CancellationToken.None);

        stateStore.IsHashSynced(hash).Should().BeTrue();
        logger.Entries.Where(e => e.Level >= LogLevel.Warning).Should().BeEmpty();
    }

    [Fact]
    public async Task RunCycleAsync_WhenSlackThrowsOrReturnsFailure_LogsWarningAndDoesNotFailOrRetryTransfer()
    {
        var stateStore = await CreateInitializedStateStoreAsync();
        const string hash = "1111111111111111111111111111111111111111";

        var torrents = new[]
        {
            new QBitTorrentItem(hash, "Dune.Part.Two.2024.1080p.mkv", "uploading", 1.0, 8_000_000_000, 0.2, 120, "movies")
        };

        var callCount = 0;
        var slackMock = new FakeSlackClientProvider(_ =>
        {
            callCount++;
            if (callCount == 1)
            {
                // Fails on TransferStarted
                throw new HttpRequestException("Simulated Slack outage");
            }

            // Fails on TransferCompleted
            return Task.FromResult<ClientResponse?>(new ClientResponse
            {
                IsSuccess = false,
                StatusCode = 500,
                Error = "internal_error"
            });
        });

        var transferCalls = 0;
        var logger = new RecordingLogger<SyncOrchestrator>();
        var orchestrator = CreateOrchestrator(
            stateStore,
            completedTorrents: torrents,
            transferResult: true,
            slackClient: slackMock,
            logger: logger,
            onTransfer: () => transferCalls++);

        var act = () => orchestrator.RunCycleAsync(CancellationToken.None);
        await act.Should().NotThrowAsync();

        transferCalls.Should().Be(1);
        stateStore.IsHashSynced(hash).Should().BeTrue();
        logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(2);

        // Subsequent sweep must NOT retry already-synced transfers despite prior Slack failures
        await orchestrator.RunCycleAsync(CancellationToken.None);
        transferCalls.Should().Be(1);
        callCount.Should().Be(2);
    }

    [Fact]
    public async Task RunCycleAsync_WhenTransferFails_PostsTransferStartedButNotTransferCompleted()
    {
        var stateStore = await CreateInitializedStateStoreAsync();
        const string hash = "3333333333333333333333333333333333333333";
        var completedTorrent = new QBitTorrentItem(hash, "Corrupt.Release.2026.mkv", "uploading", 1.0, 1_000_000, 0.0, 10, "movies");

        var slackMock = new FakeSlackClientProvider(_ => Task.FromResult<ClientResponse?>(new ClientResponse { IsSuccess = true, StatusCode = 200 }));
        var logger = new RecordingLogger<SyncOrchestrator>();
        var orchestrator = CreateOrchestrator(
            stateStore,
            completedTorrents: [completedTorrent],
            transferResult: false,
            slackClient: slackMock,
            logger: logger);

        await orchestrator.RunCycleAsync(CancellationToken.None);

        stateStore.IsHashSynced(hash).Should().BeFalse();
        slackMock.PostedMessages.Should().ContainSingle();
        slackMock.PostedMessages[0].Metadata!["event"].Should().Be("transfer_started");
    }

    private async Task<JsonStateStore> CreateInitializedStateStoreAsync()
    {
        var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
        };

        var store = new JsonStateStore(
            Options.Create(new StorageConfigOpts { StateFilePath = _stateFilePath, LockFile = _lockFilePath }),
            jsonOpts,
            new RecordingLogger<JsonStateStore>());

        await store.InitializeAsync(CancellationToken.None);
        return store;
    }

    private SyncOrchestrator CreateOrchestrator(
        IStateStore stateStore,
        IReadOnlyList<QBitTorrentItem> completedTorrents,
        bool transferResult,
        IClientProvider<SlackClient>? slackClient,
        ILogger<SyncOrchestrator> logger,
        Action? onTransfer = null,
        IReadOnlyList<DiscoveryCandidate>? wantedCandidates = null,
        IReadOnlyDictionary<string, ProwlarrRelease>? releasesByQuery = null)
    {
        return new SyncOrchestrator(
            storageOptions: Options.Create(new StorageConfigOpts { StateFilePath = _stateFilePath, LockFile = _lockFilePath }),
            vpnOptions: Options.Create(new VpnConfigOpts { RequiredInterface = "wg0", PauseTorrentsWhenDisconnected = true }),
            indexerOptions: Options.Create(new IndexerConfigOpts { BaseUrl = "http://localhost:9696", ApiKey = "key", MaxGrabPerRun = 5 }),
            filtersOptions: Options.Create(new FiltersConfigOpts()),
            downloaderOptions: Options.Create(new DownloaderConfigOpts { BaseUrl = "http://localhost:8080", StagingDir = _tempDir }),
            rsyncOptions: Options.Create(new RsyncConfigOpts
            {
                Enabled = true,
                DestMoviesDir = "/mnt/storage/movies",
                DestTvDir = "/mnt/storage/tv",
                RemoveLocalAfterSync = false
            }),
            vpnGuard: new StubVpnGuardService(),
            stateStore: stateStore,
            discoveryProvider: new StubDiscoveryProvider(wantedCandidates ?? []),
            prowlarrClient: new StubProwlarrClient(releasesByQuery),
            qBitClient: new StubQBitClient(completedTorrents),
            rsyncService: new StubMediaTransferService(transferResult, onTransfer),
            plexPollingService: new StubMediaPollingService(),
            logger: logger,
            slackClient: slackClient);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class FakeSlackClientProvider(Func<Message, Task<ClientResponse?>> handler) : IClientProvider<SlackClient>
    {
        public List<Message> PostedMessages { get; } = [];

        public Task<ClientResponse?> PostAsync(Message message, CancellationToken cancellationToken = default)
        {
            PostedMessages.Add(message);
            return handler(message);
        }

        public Task<ClientResponse?> ReadAsync(ReadRequest? request = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<ClientResponse?>(null);
    }

    private sealed class StubVpnGuardService : IVpnGuardService
    {
        public Task<bool> IsVpnConnectedAsync(CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class StubDiscoveryProvider(IReadOnlyList<DiscoveryCandidate> candidates) : IMediaDiscoveryProvider
    {
        public string ProviderName => "Test";
        public Task<IReadOnlyList<DiscoveryCandidate>> GetWantedCandidatesAsync(CancellationToken ct) =>
            Task.FromResult(candidates);
    }

    private sealed class StubProwlarrClient(IReadOnlyDictionary<string, ProwlarrRelease>? releasesByQuery) : IProwlarrClient
    {
        public bool IsConfigured => true;

        public Task<ProwlarrRelease?> SearchBestReleaseAsync(string query, CategoryFilterConfigOpts filter, CancellationToken ct) =>
            Task.FromResult(releasesByQuery is not null && releasesByQuery.TryGetValue(query, out var r) ? r : null);
    }

    private sealed class StubQBitClient(IReadOnlyList<QBitTorrentItem> completed) : IQBitClient
    {
        public bool IsConfigured => true;
        public Task<bool> EnsureAuthenticatedAsync(CancellationToken ct) => Task.FromResult(true);
        public Task<bool> AddTorrentAsync(string downloadUri, MediaCategory category, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> AddTorrentQuarantinedAsync(string downloadUri, MediaCategory category, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> AuditAndQuarantineTorrentAsync(string hash, CancellationToken ct) => Task.FromResult(true);
        public Task AuditPendingQuarantinedTorrentsAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<IReadOnlyList<QBitTorrentItem>> GetCompletedTorrentsAsync(CancellationToken ct) => Task.FromResult(completed);
        public Task<bool> DeleteTorrentAsync(string hash, bool deleteFiles, CancellationToken ct) => Task.FromResult(true);
        public Task PauseAllAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class StubMediaTransferService(bool result, Action? onTransfer) : IMediaTransferService
    {
        public Task<bool> ValidateMediaWithFfprobeAsync(string contentPath, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> TransferAsync(QBitTorrentItem torrent, CancellationToken ct)
        {
            onTransfer?.Invoke();
            return Task.FromResult(result);
        }

        public Task CleanupLocalStagingAsync(QBitTorrentItem torrent, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubMediaPollingService : IMediaPollingService
    {
        public Task<bool> ForceScanLibraryAsync(string id, CancellationToken ct = default) => Task.FromResult(true);
        public Task<bool> ForceScanLibraryAsync(MediaCategory category, CancellationToken ct = default) => Task.FromResult(true);
        public Task<IReadOnlyList<PlexMetadataItem>?> GetCollectionAsync(string id, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PlexMetadataItem>?>([]);
        public Task<bool> IsMediaAlreadyPresentAsync(string title, MediaCategory category, int? year = null, CancellationToken ct = default) =>
            Task.FromResult(false);
        public Task<PlexMetadataItem?> FindExistingMediaAsync(string title, MediaCategory category, int? year = null, CancellationToken ct = default) =>
            Task.FromResult<PlexMetadataItem?>(null);
        public Task<IReadOnlyList<PlexMetadataItem>> SearchLibraryAsync(string query, MediaCategory category, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<PlexMetadataItem>>([]);
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }
}
