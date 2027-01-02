using System.Text.Json;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.Configuration;
using TelegramGroupsAdmin.Configuration.Models;
using TelegramGroupsAdmin.Core.Services;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Telegram.Services;
using TelegramGroupsAdmin.Configuration.Services;

namespace TelegramGroupsAdmin.BackgroundJobs.Jobs;

/// <summary>
/// Job logic for periodic chat health monitoring
/// Monitors chat permissions, admin lists, invite links
/// </summary>
[DisallowConcurrentExecution]
public class ChatHealthCheckJob : IJob
{
    private readonly IChatHealthRefreshOrchestrator _chatHealthRefreshOrchestrator;
    private readonly IConfigService _configService;
    private readonly ILogger<ChatHealthCheckJob> _logger;
    private readonly JobMetrics _jobMetrics;

    public ChatHealthCheckJob(
        IChatHealthRefreshOrchestrator chatHealthRefreshOrchestrator,
        IConfigService configService,
        ILogger<ChatHealthCheckJob> logger,
        JobMetrics jobMetrics)
    {
        _chatHealthRefreshOrchestrator = chatHealthRefreshOrchestrator;
        _configService = configService;
        _logger = logger;
        _jobMetrics = jobMetrics;
    }

    /// <summary>
    /// Execute chat health check (Quartz.NET entry point)
    /// </summary>
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        // Extract payload from merged job data map (covers both trigger and job-level data)
        // Scheduled triggers don't have payloads, manual triggers do
        ChatHealthCheckPayload payload;

        if (context.MergedJobDataMap.ContainsKey(JobDataKeys.PayloadJson))
        {
            // Manual trigger - deserialize provided payload
            var payloadJson = context.MergedJobDataMap.GetString(JobDataKeys.PayloadJson)!;
            payload = JsonSerializer.Deserialize<ChatHealthCheckPayload>(payloadJson)
                ?? throw new InvalidOperationException("Failed to deserialize ChatHealthCheckPayload");
        }
        else
        {
            // Scheduled trigger - use default payload (check all chats)
            payload = new ChatHealthCheckPayload { ChatId = null };
        }

        await ExecuteAsync(payload, cancellationToken);
    }

    /// <summary>
    /// Execute chat health check (business logic)
    /// </summary>
    private async Task ExecuteAsync(
        ChatHealthCheckPayload payload,
        CancellationToken cancellationToken)
    {
        const string jobName = "ChatHealthCheck";
        var startTimestamp = Stopwatch.GetTimestamp();
        var success = false;

        try
        {
            // Check if bot is enabled before running health checks
            var botConfig = await _configService.GetTelegramBotAsync()
                           ?? TelegramBotConfig.Default;

            if (!botConfig.BotEnabled)
            {
                _logger.LogDebug("Skipping chat health check - bot is disabled");
                success = true; // Not a failure, just skipped
                return;
            }

            try
            {
                if (payload.ChatId.HasValue)
                {
                    // Single chat refresh (from manual UI button)
                    // Job payload only carries raw ID (serialization boundary) — orchestrator enriches internally
                    var chat = ChatIdentity.FromId(payload.ChatId.Value);
                    _logger.LogDebug("Running single-chat health check for {ChatId}", payload.ChatId.Value);
                    await _chatHealthRefreshOrchestrator.RefreshSingleChatAsync(chat, includeIcon: true, cancellationToken);
                }
                else
                {
                    // All chats refresh (from recurring job)
                    _logger.LogInformation("Running health check for all chats");
                    await _chatHealthRefreshOrchestrator.RefreshAllHealthAsync(cancellationToken);
                }

                _logger.LogInformation("Chat health check completed successfully");
                success = true;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Chat health check failed");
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
