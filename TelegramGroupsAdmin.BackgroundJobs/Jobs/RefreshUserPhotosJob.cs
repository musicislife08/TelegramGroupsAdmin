using System.Text.Json;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.Configuration;
using TelegramGroupsAdmin.Configuration.Models;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Core.Services;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services.Media;
using TelegramGroupsAdmin.Configuration.Services;

namespace TelegramGroupsAdmin.BackgroundJobs.Jobs;

/// <summary>
/// Nightly job to refresh user photos for all active users (seen in last 30 days)
/// Queues refetch requests for smart cache invalidation
/// </summary>
[DisallowConcurrentExecution]
public class RefreshUserPhotosJob : IJob
{
    private readonly ILogger<RefreshUserPhotosJob> _logger;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly JobMetrics _jobMetrics;

    public RefreshUserPhotosJob(
        ILogger<RefreshUserPhotosJob> logger,
        IServiceScopeFactory scopeFactory,
        JobMetrics jobMetrics)
    {
        _logger = logger;
        _scopeFactory = scopeFactory;
        _jobMetrics = jobMetrics;
    }

    /// <summary>
    /// Execute user photo refresh (Quartz.NET entry point)
    /// </summary>
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        // Extract payload from merged job data map (covers both trigger and job-level data)
        // Scheduled triggers don't have payloads, manual triggers do
        RefreshUserPhotosPayload payload;

        if (context.MergedJobDataMap.ContainsKey(JobDataKeys.PayloadJson))
        {
            // Manual trigger - deserialize provided payload
            var payloadJson = context.MergedJobDataMap.GetString(JobDataKeys.PayloadJson)!;
            payload = JsonSerializer.Deserialize<RefreshUserPhotosPayload>(payloadJson)
                ?? throw new InvalidOperationException("Failed to deserialize RefreshUserPhotosPayload");
        }
        else
        {
            // Scheduled trigger - use default payload (30 days lookback)
            payload = new RefreshUserPhotosPayload { DaysBack = 30 };
        }

        await ExecuteAsync(payload, cancellationToken);
    }

    /// <summary>
    /// Execute user photo refresh (business logic)
    /// </summary>
    private async Task ExecuteAsync(RefreshUserPhotosPayload payload, CancellationToken cancellationToken)
    {
        const string jobName = "RefreshUserPhotos";
        var startTimestamp = Stopwatch.GetTimestamp();
        var success = false;

        try
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();

                // Check if bot is enabled before queueing work
                var configService = scope.ServiceProvider.GetRequiredService<IConfigService>();
                var botConfig = await configService.GetTelegramBotAsync()
                                ?? TelegramBotConfig.Default;

                if (!botConfig.BotEnabled)
                {
                    _logger.LogInformation("Skipping user photo refresh - bot is disabled");
                    success = true;
                    return;
                }

                _logger.LogInformation("Starting user photo refresh for users active in last {Days} days", payload.DaysBack);

                var userRepo = scope.ServiceProvider.GetRequiredService<ITelegramUserRepository>();
                var queueService = scope.ServiceProvider.GetRequiredService<IMediaRefetchQueueService>();

                // Get all users active in the last N days
                var activeUsers = await userRepo.GetActiveUsersAsync(payload.DaysBack, cancellationToken);
                _logger.LogInformation("Found {Count} active users to refresh", activeUsers.Count);

                var queuedCount = 0;
                foreach (var user in activeUsers)
                {
                    // Enqueue photo refetch (deduplication handled by queue service)
                    var wasQueued = await queueService.EnqueueUserPhotoAsync(user.TelegramUserId);
                    if (wasQueued)
                    {
                        queuedCount++;
                    }
                }

                _logger.LogInformation("Queued {QueuedCount}/{TotalCount} user photo refetch requests", queuedCount, activeUsers.Count);

                success = true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error refreshing user photos");
                throw; // Re-throw for retry logic and exception recording
            }
        }
        finally
        {
            var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            _jobMetrics.RecordJobExecution(jobName, success, elapsedMs);
        }
    }
}
