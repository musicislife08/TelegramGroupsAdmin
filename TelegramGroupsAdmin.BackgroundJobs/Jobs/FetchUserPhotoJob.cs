using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Constants;
using TelegramGroupsAdmin.BackgroundJobs.Helpers;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.Configuration;
using TelegramGroupsAdmin.Configuration.Models;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Core.Services;
using TelegramGroupsAdmin.Core.Utilities;
using TelegramGroupsAdmin.Telegram.Extensions;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services;
using TelegramGroupsAdmin.Configuration.Services;

namespace TelegramGroupsAdmin.BackgroundJobs.Jobs;

/// <summary>
/// Job logic to fetch and cache user profile photos in telegram_users table
/// Runs asynchronously after message save with 0s delay for instant execution
/// Provides persistence, retry logic, and proper error handling (replaces fire-and-forget)
/// Phase 4.10: Computes and stores pHash (8 bytes) for fast impersonation detection lookups
/// </summary>
[RetryPolicy(JobRetryDefaults.OnDemandRetries, JobRetryDefaults.OnDemandFirstDelay, JobRetryDefaults.BackoffFactor)]
public class FetchUserPhotoJob(
    ILogger<FetchUserPhotoJob> logger,
    TelegramPhotoService photoService,
    ITelegramUserRepository telegramUserRepository,
    IPhotoHashService photoHashService,
    IConfigService configService,
    IOptions<AppOptions> appOptions,
    JobMetrics jobMetrics) : IJob
{
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        var payload = await JobPayloadHelper.TryGetPayloadAsync<FetchUserPhotoPayload>(context, logger, cancellationToken: cancellationToken);
        if (payload == null) return;

        await ExecuteAsync(payload, cancellationToken);
    }

    /// <summary>
    /// Fetch user profile photo and update telegram_users table
    /// Executed with 0s delay for instant execution
    /// </summary>
    private async Task ExecuteAsync(FetchUserPhotoPayload payload, CancellationToken cancellationToken)
    {
        const string jobName = "FetchUserPhoto";
        var startTimestamp = Stopwatch.GetTimestamp();
        var success = false;

        try
        {
            // Check if bot is enabled before making Telegram API calls
            var botConfig = await configService.GetTelegramBotAsync()
                            ?? TelegramBotConfig.Default;

            if (!botConfig.BotEnabled)
            {
                logger.LogInformation("Skipping user photo fetch - bot is disabled");
                success = true; // Not a failure, just skipped
                return;
            }

            // Get user for logging context and smart cache check
            var user = await telegramUserRepository.GetByTelegramIdAsync(payload.UserId, cancellationToken);
            var knownPhotoId = user?.PhotoFileUniqueId;

            logger.LogDebug(
                "Fetching user photo for {User} (message {MessageId}, known photo: {HasKnown})",
                user.ToLogDebug(payload.UserId),
                payload.MessageId,
                knownPhotoId != null);

            try
            {
                // Fetch user photo with smart caching (skips download if FileUniqueId unchanged)
                var photoResult = await photoService.GetUserPhotoWithMetadataAsync(
                    payload.UserId,
                    knownPhotoId,
                    user,
                    cancellationToken);

                if (photoResult != null)
                {
                    // Phase 4.10: Compute perceptual hash for fast impersonation detection lookups
                    string? photoHashBase64 = null;
                    try
                    {
                        // Resolve relative path to absolute for disk operations
                        var absolutePath = MediaUtilities.ToAbsolutePath(photoResult.RelativePath, appOptions.Value.DataPath);
                        var photoHashBytes = await photoHashService.ComputePhotoHashAsync(absolutePath);
                        if (photoHashBytes != null)
                        {
                            photoHashBase64 = Convert.ToBase64String(photoHashBytes);
                            logger.LogDebug(
                                "Computed pHash for {User} (8 bytes → 12 char Base64)",
                                user.ToLogDebug(payload.UserId));
                        }
                    }
                    catch (Exception hashEx)
                    {
                        // Log but don't fail job if hash computation fails
                        logger.LogWarning(
                            hashEx,
                            "Failed to compute photo hash for {User}, continuing without hash",
                            user.ToLogDebug(payload.UserId));
                    }

                    // Update telegram_users table with photo path, pHash, and FileUniqueId for smart caching
                    await telegramUserRepository.UpdateUserPhotoPathAsync(
                        payload.UserId,
                        photoResult.RelativePath,
                        photoHashBase64,
                        cancellationToken);

                    // Update FileUniqueId for smart cache invalidation on future fetches
                    await telegramUserRepository.UpdatePhotoFileUniqueIdAsync(
                        payload.UserId,
                        photoResult.FileUniqueId,
                        photoResult.RelativePath,
                        cancellationToken);

                    logger.LogDebug(
                        "Cached user photo for {User}: {PhotoPath} (pHash: {HasHash}, uniqueId: {UniqueId})",
                        user.ToLogDebug(payload.UserId),
                        photoResult.RelativePath,
                        photoHashBase64 != null ? "stored" : "none",
                        photoResult.FileUniqueId);
                }
                else
                {
                    logger.LogDebug(
                        "User {User} has no profile photo",
                        user.ToLogDebug(payload.UserId));
                }

                success = true;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to fetch user photo for {User} (message {MessageId})",
                    user.ToLogDebug(payload.UserId),
                    payload.MessageId);
                throw; // Re-throw for retry logic and exception recording
            }
        }
        finally
        {
            var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            jobMetrics.RecordJobExecution(jobName, success, elapsedMs);
        }
    }
}
