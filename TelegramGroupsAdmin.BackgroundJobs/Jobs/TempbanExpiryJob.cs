using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Constants;
using TelegramGroupsAdmin.BackgroundJobs.Helpers;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services.Bot;
using TelegramGroupsAdmin.Telegram.Services.Identity;
using TelegramGroupsAdmin.Telegram.Services.Moderation;

namespace TelegramGroupsAdmin.BackgroundJobs.Jobs;

/// <summary>
/// Job logic to handle tempban expiry - completely removes user from "Removed users" list
/// Scheduled when tempban is issued, runs at expiry time
/// Calls UnbanChatMember() across all managed chats to allow invite link rejoining
/// Phase 4.6: Tempban with auto-unrestrict
/// </summary>
[RetryPolicy(JobRetryDefaults.TempbanExpiryRetries, JobRetryDefaults.TempbanExpiryFirstDelay, JobRetryDefaults.BackoffFactor)]
public class TempbanExpiryJob(
    ILogger<TempbanExpiryJob> logger,
    IBotModerationService moderationService,
    IUserIdentityService identityService,
    ITelegramUserRepository userRepository,
    TimeProvider timeProvider,
    JobMetrics jobMetrics) : IJob
{
    // The job is scheduled in whole seconds, so it can fire slightly before the ban ends
    private static readonly TimeSpan DueTolerance = TimeSpan.FromSeconds(5);

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        var payload = await JobPayloadHelper.TryGetPayloadAsync<TempbanExpiryJobPayload>(context, logger, cancellationToken: cancellationToken);
        if (payload == null) return;

        await ExecuteAsync(payload, cancellationToken);
    }

    /// <summary>
    /// Execute tempban expiry - unban user from all managed chats
    /// Completely removes user from Telegram's "Removed users" list
    /// Allows user to use invite links to rejoin
    /// </summary>
    private async Task ExecuteAsync(TempbanExpiryJobPayload payload, CancellationToken cancellationToken)
    {
        const string jobName = "TempbanExpiry";
        var startTimestamp = Stopwatch.GetTimestamp();
        var success = false;

        try
        {
            // The payload holds the identity captured when the tempban was issued; act on the
            // user's current identity
            var user = await identityService.ResolveAsync(payload.User.Id, cancellationToken);

            logger.LogInformation(
                "Processing tempban expiry for {User}. Reason: {Reason}, Expired at: {ExpiresAt}",
                user.DisplayName,
                payload.Reason,
                payload.ExpiresAt);

            try
            {
                // The ban may have been made permanent or replaced by a longer one since this job was scheduled
                var expiresAt = await userRepository.GetTempBanExpiryAsync(payload.User.Id, cancellationToken);
                if (expiresAt == null)
                {
                    logger.LogInformation(
                        "Skipping tempban expiry for {User}: no temporary ban on record",
                        user.DisplayName);
                    success = true;
                    return;
                }

                if (expiresAt > timeProvider.GetUtcNow() + DueTolerance)
                {
                    logger.LogInformation(
                        "Skipping tempban expiry for {User}: the ban does not end until {ExpiresAt}",
                        user.DisplayName,
                        expiresAt);
                    success = true;
                    return;
                }

                // Unban user across all managed chats via moderation service
                var result = await moderationService.UnbanUserAsync(
                    new UnbanIntent
                    {
                        User = user,
                        Executor = Core.Models.Actor.TempbanExpiry,
                        Reason = $"Tempban expired (original reason: {payload.Reason})",
                        RestoreTrust = false,
                        RequireAllChats = true,
                        OnlyIfBanEndsAt = expiresAt
                    },
                    cancellationToken);

                if (!result.Success)
                {
                    throw new InvalidOperationException(
                        $"Tempban expiry did not finish for user {user.Id}: {result.ErrorMessage}");
                }

                if (result.BanReplaced)
                {
                    logger.LogInformation(
                        "Tempban expiry for {User} left the record alone: the ban changed while the expiry ran",
                        user.DisplayName);
                    success = true;
                    return;
                }

                logger.LogInformation(
                    "Completed tempban expiry for {User}. Unbanned from {ChatsAffected} chats",
                    user.DisplayName,
                    result.ChatsAffected);
                success = true;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to process tempban expiry for {User}",
                    user.DisplayName);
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
