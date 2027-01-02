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

namespace TelegramGroupsAdmin.BackgroundJobs.Jobs;

/// <summary>
/// Job logic to delete all messages from a banned user across all chats
/// Phase 4.23: Cross-chat ban message cleanup
/// Respects Telegram's 48-hour deletion window and rate limits
/// </summary>
[RetryPolicy(JobRetryDefaults.OnDemandRetries, JobRetryDefaults.OnDemandFirstDelay, JobRetryDefaults.BackoffFactor)]
public class DeleteUserMessagesJob(
    ILogger<DeleteUserMessagesJob> logger,
    IBotMessageService messageService,
    IMessageHistoryRepository messageHistoryRepository,
    IUserIdentityService identityService,
    JobMetrics jobMetrics) : IJob
{
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        var payload = await JobPayloadHelper.TryGetPayloadAsync<DeleteUserMessagesPayload>(context, logger, cancellationToken: cancellationToken);
        if (payload == null) return;

        await ExecuteAsync(payload, cancellationToken);
    }

    /// <summary>
    /// Execute cross-chat message cleanup for banned user
    /// Deletes all non-deleted messages from the user with rate limiting
    /// </summary>
    private async Task ExecuteAsync(DeleteUserMessagesPayload payload, CancellationToken cancellationToken)
    {
        const string jobName = "DeleteUserMessages";
        var startTimestamp = Stopwatch.GetTimestamp();
        var success = false;
        var deletedCount = 0;

        try
        {
            // The payload holds the identity captured when the job was queued; log the
            // user's current identity
            var user = await identityService.ResolveAsync(payload.User.Id, cancellationToken);

            logger.LogInformation(
                "Starting cross-chat message cleanup for user {UserDisplay} ({UserId})",
                user.DisplayName, user.Id);

            // Fetch all user messages (non-deleted only)
            var userMessages = await messageHistoryRepository.GetUserMessagesAsync(
                user.Id,
                cancellationToken);

            if (userMessages.Count == 0)
            {
                logger.LogInformation(
                    "No messages found for user {UserDisplay} ({UserId}), cleanup complete",
                    user.DisplayName, user.Id);
                success = true;
                return;
            }

            logger.LogInformation(
                "Found {MessageCount} messages to delete for user {UserDisplay} ({UserId})",
                userMessages.Count,
                user.DisplayName, user.Id);

            var failedCount = 0;
            var skippedCount = 0;

            // Delete messages (Telegram.Bot handles 429 rate limiting internally)
            foreach (var message in userMessages)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(
                        "Message cleanup cancelled for user {UserDisplay} ({UserId}) after {DeletedCount} deletions",
                        user.DisplayName, user.Id,
                        deletedCount);
                    break;
                }

                try
                {
                    await messageService.DeleteAndMarkMessageAsync(
                        chatId: message.ChatId,
                        messageId: message.MessageId,
                        deletionSource: "ban_cleanup",
                        cancellationToken: cancellationToken);

                    deletedCount++;

                    logger.LogDebug(
                        "Deleted message {MessageId} in chat {ChatId} for user {UserId}",
                        message.MessageId,
                        message.ChatId,
                        user.Id);
                }
                catch (Exception apiEx) when (
                    apiEx.Message.Contains("message to delete not found") ||
                    apiEx.Message.Contains("message can't be deleted") ||
                    apiEx.Message.Contains("MESSAGE_DELETE_FORBIDDEN") ||
                    apiEx.Message.Contains("Bad Request"))
                {
                    // Expected errors: message already deleted, too old (>48h), or bot lacks permissions
                    skippedCount++;
                    logger.LogDebug(
                        "Skipped message {MessageId} in chat {ChatId} for user {UserId}: {Reason}",
                        message.MessageId,
                        message.ChatId,
                        user.Id,
                        apiEx.Message);
                }
                catch (Exception ex)
                {
                    failedCount++;
                    logger.LogWarning(
                        ex,
                        "Failed to delete message {MessageId} in chat {ChatId} for user {UserId}",
                        message.MessageId,
                        message.ChatId,
                        user.Id);
                    // Continue with other messages, don't throw
                }
            }

            logger.LogInformation(
                "Cross-chat message cleanup complete for user {UserDisplay} ({UserId}): {DeletedCount} deleted, {SkippedCount} skipped, {FailedCount} failed",
                user.DisplayName, user.Id,
                deletedCount,
                skippedCount,
                failedCount);

            success = true;
            // Don't throw - this job is best-effort (48-hour window limitation)
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Unexpected error in DeleteUserMessagesJobLogic");
            throw;
        }
        finally
        {
            var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            jobMetrics.RecordJobExecution(jobName, success, elapsedMs);
            jobMetrics.RecordRowsAffected(jobName, deletedCount);
        }
    }
}
