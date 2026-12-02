using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Plex.Core.Http;
using Simple.Sdk.Abstractions;
using Simple.Sdk.Slack;
using Sync.Sharp.Extensions;
using Sync.Sharp.Models.Options;
using Sync.Sharp.Services;

namespace Sync.Sharp.Tests;

public class ServiceCollectionExtensionsTests
{
    [Fact]
    public void AddSyncSharp_ShouldRegisterAllCoreServicesAndOptions()
    {
        var configData = new Dictionary<string, string?>
        {
            ["Schedule:IntervalMinutes"] = "15",
            ["Storage:StateFilePath"] = "/tmp/test-state.json",
            ["Vpn:Provider"] = "nordlynx",
            ["Vpn:RequiredInterface"] = "wg0",
            ["Indexer:BaseUrl"] = "http://127.0.0.1:9696",
            ["Indexer:ApiKey"] = "test-api-key",
            ["Downloader:BaseUrl"] = "http://127.0.0.1:8080",
            ["Downloader:Password"] = "test-pass",
            ["Downloader:StagingDir"] = "/tmp/downloads",
            ["PlexClientOptions:ServerUrl"] = "http://192.168.1.50:32400",
            ["PlexClientOptions:Token"] = "plex-token-123"
        };

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configData)
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSyncSharp(configuration, addHostedWorker: false);

        using var provider = services.BuildServiceProvider();

        provider.GetService<IPlexClient>().Should().NotBeNull();
        provider.GetService<IMediaPollingService>().Should().NotBeNull();
        provider.GetService<VpnGuardService>().Should().NotBeNull();
        provider.GetService<IVpnGuardService>().Should().NotBeNull();
        provider.GetService<JsonStateStore>().Should().NotBeNull();
        provider.GetService<IStateStore>().Should().NotBeNull();
        provider.GetService<IMediaDiscoveryProvider>().Should().BeOfType<RadarrDiscoveryProvider>();
        provider.GetService<IRadarrClient>().Should().NotBeNull();
        provider.GetService<ISonarrClient>().Should().NotBeNull();
        provider.GetService<IJarvisWebhookQueue>().Should().NotBeNull();
        provider.GetService<ProwlarrClient>().Should().NotBeNull();
        provider.GetService<IProwlarrClient>().Should().NotBeNull();
        provider.GetService<IReleaseScorer>().Should().NotBeNull();
        provider.GetService<QBitClient>().Should().NotBeNull();
        provider.GetService<IQBitClient>().Should().NotBeNull();
        provider.GetService<ITorrentSecurityAuditor>().Should().NotBeNull();
        provider.GetService<MediaTransferService>().Should().NotBeNull();
        provider.GetService<IMediaTransferService>().Should().NotBeNull();
        provider.GetService<IMediaValidator>().Should().NotBeNull();
        provider.GetService<IStagingPathResolver>().Should().NotBeNull();
        provider.GetService<IRsyncTransferClient>().Should().NotBeNull();
        provider.GetService<IStagingCleaner>().Should().NotBeNull();
        provider.GetService<SlackClient>().Should().NotBeNull();
        provider.GetService<IClientProvider<SlackClient>>().Should().NotBeNull();

        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetService<SyncOrchestrator>().Should().NotBeNull();

        var indexerOpts = provider.GetRequiredService<IOptions<IndexerConfigOpts>>().Value;
        indexerOpts.ApiKey.Should().Be("test-api-key");

        var scheduleOpts = provider.GetRequiredService<IOptions<SchedulingConfigOpts>>().Value;
        scheduleOpts.IntervalMinutes.Should().Be(15);

        var storageOpts = provider.GetRequiredService<IOptions<StorageConfigOpts>>().Value;
        storageOpts.StateFilePath.Should().Be("/tmp/test-state.json");
    }

    [Fact]
    public void FlexibleStringJsonConverter_ShouldReadNumbersAndBooleansAsStrings()
    {
        var options = new JsonSerializerOptions();
        options.Converters.Add(new FlexibleStringJsonConverter());

        JsonSerializer.Deserialize<string>("65592", options).Should().Be("65592");
        JsonSerializer.Deserialize<string>("true", options).Should().Be("true");
        JsonSerializer.Deserialize<string>("\"hello\"", options).Should().Be("hello");
    }

    [Fact]
    public void AddSyncSharp_WithInvalidOptions_ShouldThrowOptionsValidationException()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSyncSharp(configuration, addHostedWorker: false);

        using var provider = services.BuildServiceProvider();
        var action = () => provider.GetRequiredService<IOptions<IndexerConfigOpts>>().Value;

        action.Should().Throw<OptionsValidationException>();
    }

    [Fact]
    public void AddSyncSharpConfiguration_ShouldMapSlackEnvironmentVariablesToSlackClientOptions()
    {
        var prevWebhook = Environment.GetEnvironmentVariable("SLACK_WEBHOOK_URL");
        var prevToken = Environment.GetEnvironmentVariable("SLACK_BOT_TOKEN");
        var prevChannel = Environment.GetEnvironmentVariable("SLACK_NOTIFICATION_CHANNEL");

        try
        {
            Environment.SetEnvironmentVariable("SLACK_WEBHOOK_URL", "https://hooks.slack.com/services/T00/B00/XXX");
            Environment.SetEnvironmentVariable("SLACK_BOT_TOKEN", "xoxb-test-token");
            Environment.SetEnvironmentVariable("SLACK_NOTIFICATION_CHANNEL", "C01234567");

            var configuration = new ConfigurationBuilder()
                .AddSyncSharpConfiguration(customConfigPath: "/nonexistent/appsettings.json")
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSyncSharp(configuration, addHostedWorker: false);

            using var provider = services.BuildServiceProvider();
            var slackOpts = provider.GetRequiredService<IOptions<SlackClientOptions>>().Value;

            slackOpts.WebhookUrl.Should().Be("https://hooks.slack.com/services/T00/B00/XXX");
            slackOpts.BotToken.Should().Be("xoxb-test-token");
            slackOpts.DefaultChannel.Should().Be("C01234567");
            slackOpts.IsConfigured.Should().BeTrue();
        }
        finally
        {
            Environment.SetEnvironmentVariable("SLACK_WEBHOOK_URL", prevWebhook);
            Environment.SetEnvironmentVariable("SLACK_BOT_TOKEN", prevToken);
            Environment.SetEnvironmentVariable("SLACK_NOTIFICATION_CHANNEL", prevChannel);
        }
    }
}
