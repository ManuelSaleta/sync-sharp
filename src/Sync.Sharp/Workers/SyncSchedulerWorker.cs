using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sync.Sharp.Models;
using Sync.Sharp.Models.Options;
using Sync.Sharp.Services;

namespace Sync.Sharp.Workers;

public sealed class SyncSchedulerWorker(
    IOptions<SchedulingConfigOpts> scheduleOptions,
    IServiceScopeFactory scopeFactory,
    ILogger<SyncSchedulerWorker> logger,
    IOptions<DiscoveryConfigOpts>? discoveryOptions = null,
    IJarvisWebhookQueue? jarvisQueue = null,
    JsonSerializerOptions? jsonOptions = null) : BackgroundService
{
    private readonly SchedulingConfigOpts _config = scheduleOptions?.Value ?? throw new ArgumentNullException(nameof(scheduleOptions));
    private readonly DiscoveryConfigOpts _discoveryConfig = discoveryOptions?.Value ?? new DiscoveryConfigOpts();
    private readonly JsonSerializerOptions _jsonOptions = jsonOptions ?? new JsonSerializerOptions(JsonSerializerDefaults.Web);

    private readonly Channel<string> _triggerChannel = Channel.CreateBounded<string>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest
    });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var fullInterval = TimeSpan.FromMinutes(Math.Max(1, _config.IntervalMinutes));
        var activePollInterval = TimeSpan.FromSeconds(Math.Clamp(_config.ActiveDownloadPollSeconds, 5, 3600));
        var webhookPort = _config.WebhookPort > 0 ? _config.WebhookPort : _discoveryConfig.Jarvis.WebhookPort;

        logger.LogInformation(
            "Starting sync-sharp daemon loop (interval: {Minutes} minutes, active download poll: {PollSeconds}s, webhook port: {WebhookPort}).",
            fullInterval.TotalMinutes,
            activePollInterval.TotalSeconds,
            webhookPort);

        if (webhookPort > 0)
        {
            _ = RunWebhookListenerAsync(webhookPort, stoppingToken);
        }

        // Initial full cycle on startup
        var activeDownloads = await ExecuteFullCycleSafelyAsync("startup", stoppingToken);
        var lastFullCycleUtc = DateTimeOffset.UtcNow;

        while (!stoppingToken.IsCancellationRequested)
        {
            var nextWait = activeDownloads > 0 ? activePollInterval : fullInterval;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeoutCts.CancelAfter(nextWait);

            string triggerSource;
            var isWebhookTrigger = false;
            try
            {
                if (await _triggerChannel.Reader.WaitToReadAsync(timeoutCts.Token))
                {
                    _triggerChannel.Reader.TryRead(out var reason);
                    triggerSource = $"webhook ({reason})";
                    isWebhookTrigger = true;
                }
                else
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
            {
                triggerSource = activeDownloads > 0 ? "active-download progress poll" : "periodic timer";
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            // Drain any buffered triggers so we don't immediately repeat the exact same run
            while (_triggerChannel.Reader.TryRead(out _)) { }

            var fullIntervalElapsed = DateTimeOffset.UtcNow - lastFullCycleUtc >= fullInterval;
            if (isWebhookTrigger || activeDownloads == 0 || fullIntervalElapsed)
            {
                logger.LogInformation("Starting media sync cycle via {Source}.", triggerSource);
                activeDownloads = await ExecuteFullCycleSafelyAsync(triggerSource, stoppingToken);
                lastFullCycleUtc = DateTimeOffset.UtcNow;
            }
            else
            {
                activeDownloads = await ExecuteProgressPollSafelyAsync(stoppingToken);
            }
        }

        logger.LogInformation("sync-sharp daemon loop stopped gracefully.");
    }

    private async Task<int> ExecuteFullCycleSafelyAsync(string source, CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var orchestrator = scope.ServiceProvider.GetRequiredService<SyncOrchestrator>();
            await orchestrator.RunCycleAsync(ct);
            return await orchestrator.GetActiveDownloadCountAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unhandled exception during media sync cycle ({Source}).", source);
            return 0;
        }
    }

    private async Task<int> ExecuteProgressPollSafelyAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var orchestrator = scope.ServiceProvider.GetRequiredService<SyncOrchestrator>();
            return await orchestrator.PollActiveProgressAndSweepAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 0;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unhandled exception during active download progress poll.");
            return 0;
        }
    }

    private async Task RunWebhookListenerAsync(int port, CancellationToken ct)
    {
        var container = Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true";
        var root = Environment.UserName == "root";

        var localDebugging = !container && !root;
        var specific = $"http://127.0.0.1:{port}/";
        var permissive = $"http://*:{port}/";
        var prefix = localDebugging ? specific : permissive;

        using var listener = new HttpListener();
        listener.Prefixes.Add(prefix);

        try
        {
            listener.Start();
            logger.LogInformation("Webhook listener started on {Prefix}", prefix);

            using var cancelTokenRegistration = ct.Register(() => { try { listener.Stop(); } catch { } });

            while (!ct.IsCancellationRequested)
            {
                var context = await listener.GetContextAsync();
                _ = ProcessWebhookContextAsync(context, ct);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Normal graceful shutdown
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Webhook listener stopped unexpectedly on port {Port}.", port);
        }
    }

    private async Task ProcessWebhookContextAsync(HttpListenerContext context, CancellationToken ct)
    {
        try
        {
            var req = context.Request;
            var path = req.Url?.AbsolutePath ?? "/";

            // 1. Unauthenticated Kubernetes health probe endpoint
            if (string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) &&
                (path.Equals("/health", StringComparison.OrdinalIgnoreCase) ||
                 path.Equals("/healthz", StringComparison.OrdinalIgnoreCase) ||
                 path.Equals("/")))
            {
                await WriteJsonResponseAsync(context, HttpStatusCode.OK, "{\"status\":\"ok\",\"healthy\":true}\n", ct);
                return;
            }

            // Read raw body bytes for HMAC-SHA256 verification and payload parsing
            byte[] bodyBytes = [];
            if (req.HasEntityBody)
            {
                using var ms = new MemoryStream();
                await req.InputStream.CopyToAsync(ms, ct);
                bodyBytes = ms.ToArray();
            }

            // 2. Authenticated GET /api/v1/sync/status (for Jarvis.Sharp /progress command)
            if (string.Equals(req.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase) &&
                path.Equals("/api/v1/sync/status", StringComparison.OrdinalIgnoreCase))
            {
                if (!IsRequestAuthorized(req, bodyBytes))
                {
                    logger.LogWarning("Unauthorized status query attempt from {RemoteEndPoint}.", req.RemoteEndPoint);
                    await WriteJsonResponseAsync(context, HttpStatusCode.Unauthorized, "{\"error\":\"Unauthorized\"}\n", ct);
                    return;
                }

                var statusJson = await BuildSyncStatusJsonAsync(ct);
                await WriteJsonResponseAsync(context, HttpStatusCode.OK, statusJson, ct);
                return;
            }

            // 3. Remaining endpoints require HTTP POST
            if (!string.Equals(req.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
            {
                await WriteJsonResponseAsync(
                    context,
                    HttpStatusCode.MethodNotAllowed,
                    "{\"error\":\"Method Not Allowed. Sync and organize endpoints require HTTP POST.\"}\n",
                    ct);
                return;
            }

            if (!IsRequestAuthorized(req, bodyBytes))
            {
                logger.LogWarning("Unauthorized webhook invocation attempt from {RemoteEndPoint}.", req.RemoteEndPoint);
                await WriteJsonResponseAsync(
                    context,
                    HttpStatusCode.Unauthorized,
                    "{\"error\":\"Unauthorized: invalid or missing webhook secret token or signature\"}\n",
                    ct);
                return;
            }

            // 4. Authenticated POST /api/v1/library/organize?dryRun=true|false
            if (path.Equals("/api/v1/library/organize", StringComparison.OrdinalIgnoreCase))
            {
                var dryRunParam = req.QueryString["dryRun"];
                var dryRun = string.IsNullOrWhiteSpace(dryRunParam) ||
                             !bool.TryParse(dryRunParam, out var parsedDryRun) ||
                             parsedDryRun;
                var overrideRoot = req.QueryString["rootPath"];

                await using var scope = scopeFactory.CreateAsyncScope();
                var organizer = scope.ServiceProvider.GetRequiredService<IPlexLibraryOrganizer>();
                var result = await organizer.OrganizeMoviesAsync(dryRun, overrideRoot, ct);
                var resultJson = JsonSerializer.Serialize(result, _jsonOptions) + "\n";
                await WriteJsonResponseAsync(context, HttpStatusCode.OK, resultJson, ct);
                return;
            }

            // 5. Authenticated POST /api/v1/sync/trigger | /webhook* | /sync*
            if (path.Equals("/api/v1/sync/trigger", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/webhook", StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith("/sync", StringComparison.OrdinalIgnoreCase))
            {
                var enqueued = 0;
                if (bodyBytes.Length > 0 && jarvisQueue is not null)
                {
                    try
                    {
                        var payload = JsonSerializer.Deserialize<JarvisTriggerPayload>(bodyBytes, _jsonOptions);
                        if (payload is not null)
                        {
                            enqueued = jarvisQueue.EnqueueBatch(payload);
                        }
                    }
                    catch (JsonException ex)
                    {
                        logger.LogDebug(ex, "Webhook body on '{Path}' was not a JarvisTriggerPayload; triggering standard cycle.", path);
                    }
                }

                _triggerChannel.Writer.TryWrite($"HTTP POST {path}");
                await WriteJsonResponseAsync(
                    context,
                    HttpStatusCode.OK,
                    $"{{\"status\":\"ok\",\"triggered\":true,\"enqueued\":{enqueued}}}\n",
                    ct);
                return;
            }

            await WriteJsonResponseAsync(context, HttpStatusCode.NotFound, "{\"status\":\"not_found\"}\n", ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error handling webhook HTTP request.");
        }
    }

    private bool IsRequestAuthorized(HttpListenerRequest req, byte[] bodyBytes)
    {
        var secretToken = !string.IsNullOrWhiteSpace(_discoveryConfig.Jarvis.WebhookSecret)
            ? _discoveryConfig.Jarvis.WebhookSecret
            : (!string.IsNullOrWhiteSpace(_config.WebhookSecretToken)
                ? _config.WebhookSecretToken
                : Environment.GetEnvironmentVariable("WEBHOOK_SECRET_TOKEN"));

        if (string.IsNullOrWhiteSpace(secretToken))
        {
            return true;
        }

        var signatureHeader = req.Headers["X-Signature-SHA256"];
        if (!string.IsNullOrWhiteSpace(signatureHeader) &&
            HmacSignatureValidator.VerifySignature(secretToken, bodyBytes, signatureHeader))
        {
            return true;
        }

        var receivedToken = req.Headers["X-Webhook-Token"] ?? req.Headers["X-Webhook-Secret"];
        if (string.IsNullOrWhiteSpace(receivedToken) && !string.IsNullOrWhiteSpace(req.Headers["Authorization"]))
        {
            var authHeader = req.Headers["Authorization"]!;
            if (authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                receivedToken = authHeader[7..].Trim();
            }
        }

        return !string.IsNullOrWhiteSpace(receivedToken) &&
               CryptographicOperations.FixedTimeEquals(
                   Encoding.UTF8.GetBytes(secretToken),
                   Encoding.UTF8.GetBytes(receivedToken));
    }

    private async Task<string> BuildSyncStatusJsonAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var qBit = scope.ServiceProvider.GetRequiredService<IQBitClient>();
        var stateStore = scope.ServiceProvider.GetRequiredService<IStateStore>();
        await stateStore.InitializeAsync(ct);

        var active = await qBit.GetActiveTorrentsAsync(ct);
        var completed = await qBit.GetCompletedTorrentsAsync(ct);
        var pendingTransfers = completed.Where(t => !stateStore.IsHashSynced(t.Hash)).ToList();

        var activeDtos = active.Select(t =>
        {
            var entry = stateStore.GetByHash(t.Hash);
            return new
            {
                hash = t.Hash,
                name = !string.IsNullOrWhiteSpace(t.Name) ? t.Name : (entry?.Title ?? t.Hash),
                state = t.State,
                category = t.MediaCategory.ToNormalizedString(),
                progress_percent = Math.Round(t.Progress * 100.0, 1),
                size_bytes = t.Size,
                download_speed_bps = t.DownloadSpeedBytesPerSec,
                eta_seconds = t.EtaSeconds,
                is_upgrade = entry?.IsUpgrade ?? false,
                previous_quality = entry?.PreviousQuality,
                requested_by = entry?.RequestedBy
            };
        }).ToList();

        var transferringDtos = pendingTransfers.Select(t =>
        {
            var entry = stateStore.GetByHash(t.Hash);
            return new
            {
                hash = t.Hash,
                name = t.Name,
                category = t.MediaCategory.ToNormalizedString(),
                size_bytes = t.Size,
                is_upgrade = entry?.IsUpgrade ?? false,
                requested_by = entry?.RequestedBy
            };
        }).ToList();

        var recentSynced = stateStore.GetRecentEntries(5)
            .Where(e => e.Status == Models.MediaSyncStatus.Synced)
            .Select(e => new
            {
                title = e.Title,
                category = e.Category.ToNormalizedString(),
                synced_at = e.SyncedAt,
                is_upgrade = e.IsUpgrade,
                previous_quality = e.PreviousQuality
            })
            .ToList();

        var payload = new
        {
            status = "ok",
            active_downloads = activeDtos,
            pending_transfers = transferringDtos,
            recent_synced = recentSynced
        };

        return JsonSerializer.Serialize(payload, _jsonOptions) + "\n";
    }

    private static async Task WriteJsonResponseAsync(
        HttpListenerContext context,
        HttpStatusCode statusCode,
        string json,
        CancellationToken ct)
    {
        var responseBytes = Encoding.UTF8.GetBytes(json);
        context.Response.StatusCode = (int)statusCode;
        context.Response.ContentType = "application/json";
        context.Response.ContentLength64 = responseBytes.Length;
        await context.Response.OutputStream.WriteAsync(responseBytes, ct);
        context.Response.Close();
    }
}
