using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Plex.Core.Http;
using Plex.Core.Http.Extensions;
using Simple.Sdk.Extensions;
using Sync.Sharp.Models.Options;
using Sync.Sharp.Services;
using Sync.Sharp.Workers;

namespace Sync.Sharp.Extensions;

/// <summary>
/// Dependency injection and configuration extensions for registering Sync.Sharp services.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Adds Sync.Sharp external configuration overlays and flat environment variable mappings to the <see cref="IConfigurationBuilder"/>.
    /// </summary>
    public static IConfigurationBuilder AddSyncSharpConfiguration(
        this IConfigurationBuilder configuration,
        string? customConfigPath = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        customConfigPath ??= Environment.GetEnvironmentVariable("CONFIG_PATH");
        if (string.IsNullOrWhiteSpace(customConfigPath))
        {
            var candidates = new[]
            {
                "appsettings.local.json",
                "../appsettings.local.json",
                "../../appsettings.local.json",
                Path.Combine(AppContext.BaseDirectory, "appsettings.local.json")
            };

            customConfigPath = candidates.FirstOrDefault(File.Exists);
        }

        if (!string.IsNullOrWhiteSpace(customConfigPath) && File.Exists(customConfigPath))
        {
            customConfigPath = Path.GetFullPath(customConfigPath);
            Console.WriteLine($"Loaded external configuration overlay from '{customConfigPath}'.");
            configuration.AddJsonFile(customConfigPath, optional: true, reloadOnChange: true);
        }

        var flatEnvMappings = new Dictionary<string, string?>
        {
            ["Indexer:ApiKey"] = Environment.GetEnvironmentVariable("PROWLARR_API_KEY"),
            ["Indexer:BaseUrl"] = Environment.GetEnvironmentVariable("PROWLARR_BASE_URL"),
            ["Downloader:Password"] = Environment.GetEnvironmentVariable("QBIT_PASSWORD"),
            ["Downloader:Username"] = Environment.GetEnvironmentVariable("QBIT_USERNAME"),
            ["Downloader:BaseUrl"] = Environment.GetEnvironmentVariable("QBIT_BASE_URL"),
            ["Schedule:WebhookSecretToken"] = Environment.GetEnvironmentVariable("WEBHOOK_SECRET_TOKEN"),
            ["PlexClientOptions:ServerUrl"] = Environment.GetEnvironmentVariable("PLEX_SERVER_URL"),
            ["PlexClientOptions:Token"] = Environment.GetEnvironmentVariable("PLEX_TOKEN"),
            ["Trending:Enabled"] = Environment.GetEnvironmentVariable("ENABLE_TRENDING_FEEDS"),
            ["Trending:PopularMoviesUrl"] = Environment.GetEnvironmentVariable("POPULAR_MOVIES_URL"),
            ["Trending:PopularTvUrl"] = Environment.GetEnvironmentVariable("POPULAR_TV_URL"),
            ["Slack:WebhookUrl"] = Environment.GetEnvironmentVariable("SLACK_WEBHOOK_URL"),
            ["Slack:BotToken"] = Environment.GetEnvironmentVariable("SLACK_BOT_TOKEN"),
            ["Slack:DefaultChannel"] = Environment.GetEnvironmentVariable("SLACK_NOTIFICATION_CHANNEL"),
            ["Discovery:Radarr:ApiKey"] = Environment.GetEnvironmentVariable("RADARR_API_KEY"),
            ["Discovery:Radarr:BaseUrl"] = Environment.GetEnvironmentVariable("RADARR_BASE_URL"),
            ["Discovery:Sonarr:ApiKey"] = Environment.GetEnvironmentVariable("SONARR_API_KEY"),
            ["Discovery:Sonarr:BaseUrl"] = Environment.GetEnvironmentVariable("SONARR_BASE_URL")
        };

        var activeOverrides = flatEnvMappings
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        if (activeOverrides.Count > 0)
        {
            configuration.AddInMemoryCollection(activeOverrides!);
        }

        return configuration;
    }

    /// <summary>
    /// Registers all Sync.Sharp options, HTTP clients, orchestrator services, and background worker into the <see cref="IServiceCollection"/>.
    /// </summary>
    public static IServiceCollection AddSyncSharp(
        this IServiceCollection services,
        IConfiguration configuration,
        bool addHostedWorker = true)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<SchedulingConfigOpts>()
            .Bind(configuration.GetSection(SchedulingConfigOpts.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<StorageConfigOpts>()
            .Bind(configuration.GetSection(StorageConfigOpts.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<VpnConfigOpts>()
            .Bind(configuration.GetSection(VpnConfigOpts.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<TrendingConfigOpts>()
            .Bind(configuration.GetSection(TrendingConfigOpts.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<DiscoveryConfigOpts>()
            .Bind(configuration.GetSection(DiscoveryConfigOpts.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<IndexerConfigOpts>()
            .Bind(configuration.GetSection(IndexerConfigOpts.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<FiltersConfigOpts>()
            .Bind(configuration.GetSection(FiltersConfigOpts.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<DownloaderConfigOpts>()
            .Bind(configuration.GetSection(DownloaderConfigOpts.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<RsyncConfigOpts>()
            .Bind(configuration.GetSection(RsyncConfigOpts.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddOptions<PlexClientOptions>()
            .Bind(configuration.GetSection("PlexClientOptions"));

        var flexibleStringConverter = new FlexibleStringJsonConverter();
        if (!PlexClient.DefaultJsonOptions.Converters.Any(c => c is FlexibleStringJsonConverter))
        {
            PlexClient.DefaultJsonOptions.Converters.Add(flexibleStringConverter);
        }

        var jsonSerializerOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower,
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
            WriteIndented = true,
            Converters =
            {
                flexibleStringConverter,
                new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower)
            }
        };
        services.AddSingleton(jsonSerializerOptions);

        services.AddSingleton<VpnGuardService>();
        services.AddSingleton<IVpnGuardService>(sp => sp.GetRequiredService<VpnGuardService>());
        services.AddSingleton<JsonStateStore>();
        services.AddSingleton<IStateStore>(sp => sp.GetRequiredService<JsonStateStore>());
        services.AddSingleton<ITorrentSecurityAuditor, TorrentSecurityAuditor>();
        services.AddSingleton<IReleaseScorer, ReleaseScorer>();
        services.AddSingleton<IMediaValidator, MediaValidator>();
        services.AddSingleton<IStagingPathResolver, StagingPathResolver>();
        services.AddSingleton<IRsyncTransferClient, RsyncTransferClient>();
        services.AddSingleton<IStagingCleaner, StagingCleaner>();

        services.AddPlexClient(options =>
        {
            var serverUrl = configuration["PlexClientOptions:ServerUrl"];
            if (!string.IsNullOrWhiteSpace(serverUrl))
            {
                options.ServerUrl = serverUrl;
            }

            var token = configuration["PlexClientOptions:Token"];
            if (!string.IsNullOrWhiteSpace(token))
            {
                options.Token = token;
            }

            options.ClientIdentifier = configuration["PlexClientOptions:ClientIdentifier"] ?? "plex-media-polling-client";
            options.Product = "Sync.Sharp";
            options.Version = typeof(ServiceCollectionExtensions).Assembly.GetName().Version?.ToString(3) ?? "0.0.2";
        });

        services.AddSlackClient(configuration);

        // services.AddHttpClient<TrendingFeedClient>(client =>
        // {
        //     client.Timeout = TimeSpan.FromSeconds(20);
        //     client.DefaultRequestHeaders.UserAgent.ParseAdd("Sync.Sharp/1.0");
        // }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        // {
        //     AutomaticDecompression = DecompressionMethods.All
        // });

        services.AddHttpClient<RadarrClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddTransient<IRadarrClient>(sp => sp.GetRequiredService<RadarrClient>());

        services.AddHttpClient<SonarrClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
        });
        services.AddTransient<ISonarrClient>(sp => sp.GetRequiredService<SonarrClient>());

        services.AddTransient<RadarrDiscoveryProvider>();
        services.AddTransient<SonarrDiscoveryProvider>();
        services.AddSingleton<JarvisWebhookDiscoveryProvider>();
        services.AddSingleton<IJarvisWebhookQueue>(sp => sp.GetRequiredService<JarvisWebhookDiscoveryProvider>());
        services.AddTransient<CompositeMediaDiscoveryProvider>();
        services.AddTransient<IPlexLibraryOrganizer, PlexLibraryOrganizer>();

        services.AddTransient<IMediaDiscoveryProvider>(sp =>
        {
            var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<DiscoveryConfigOpts>>().Value;
            return opts.Provider.Trim().ToLowerInvariant() switch
            {
                "composite" => sp.GetRequiredService<CompositeMediaDiscoveryProvider>(),
                "sonarr" => sp.GetRequiredService<SonarrDiscoveryProvider>(),
                "jarvis" => sp.GetRequiredService<JarvisWebhookDiscoveryProvider>(),
                _ => sp.GetRequiredService<RadarrDiscoveryProvider>()
            };
        });

        services.AddHttpClient<ProwlarrClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddTransient<IProwlarrClient>(sp => sp.GetRequiredService<ProwlarrClient>());

        services.AddHttpClient<QBitClient>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(20);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            UseCookies = true,
            CookieContainer = new CookieContainer()
        });
        services.AddTransient<IQBitClient>(sp => sp.GetRequiredService<QBitClient>());

        services.AddSingleton<MediaTransferService>();
        services.AddSingleton<IMediaTransferService>(sp => sp.GetRequiredService<MediaTransferService>());
        services.AddSingleton<MediaPollingService>();
        services.AddSingleton<IMediaPollingService>(sp => sp.GetRequiredService<MediaPollingService>());
        services.AddScoped<SyncOrchestrator>();

        if (addHostedWorker)
        {
            services.AddHostedService<SyncSchedulerWorker>();
        }

        return services;
    }
}
