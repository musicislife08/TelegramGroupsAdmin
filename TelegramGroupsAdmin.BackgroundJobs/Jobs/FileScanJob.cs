using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Quartz;
using Telegram.Bot.Exceptions;
using TelegramGroupsAdmin.BackgroundJobs.Constants;
using TelegramGroupsAdmin.BackgroundJobs.Helpers;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.ContentDetection.Abstractions;
using TelegramGroupsAdmin.ContentDetection.Constants;
using TelegramGroupsAdmin.ContentDetection.Models;
using TelegramGroupsAdmin.ContentDetection.Repositories;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Utilities;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services.Bot;
using TelegramGroupsAdmin.Telegram.Services.Identity;

namespace TelegramGroupsAdmin.BackgroundJobs.Jobs;

/// <summary>
/// Job logic to scan file attachments for malware using two-tier architecture:
/// - Tier 1: ClamAV (local, fast, unlimited)
/// - Tier 2: VirusTotal (cloud, slower, quota-limited)
///
/// Phase 4.14: Critical Checks Infrastructure
/// Runs asynchronously after message save with 0s delay for instant scanning
/// Provides persistence, retry logic for transient failures (ClamAV restart, VT rate limit)
/// If infected: Deletes message, DMs user (or fallback to chat reply), logs to audit
/// </summary>
[RetryPolicy(JobRetryDefaults.OnDemandRetries, JobRetryDefaults.OnDemandFirstDelay, JobRetryDefaults.BackoffFactor)]
public class FileScanJob(
    ILogger<FileScanJob> logger,
    IBotMediaService mediaService,
    IBotMessageService messageService,
    IBotDmService dmService,
    IEnumerable<IContentCheckV2> contentChecks,
    IUserIdentityService identityService,
    IMessageHistoryRepository messageHistoryRepository,
    IDetectionResultsRepository detectionResultsRepository,
    JobMetrics jobMetrics) : IJob
{
    private readonly IContentCheckV2 _fileScanningCheck = contentChecks.First(c => c.CheckName == CheckName.FileScanning);

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        var payload = await JobPayloadHelper.TryGetPayloadAsync<FileScanJobPayload>(context, logger, cancellationToken: cancellationToken);
        if (payload == null) return;

        await ExecuteAsync(payload, cancellationToken);
    }

    /// <summary>
    /// Download file, scan for malware, take action if infected
    /// Scheduled with 0s delay for instant execution
    /// </summary>
    private async Task ExecuteAsync(FileScanJobPayload payload, CancellationToken cancellationToken)
    {
        const string jobName = "FileScan";
        var startTimestamp = Stopwatch.GetTimestamp();
        var success = false;

        try
        {
            // The payload holds the identity captured when the job was queued; act on the
            // user's current identity
            var user = await identityService.ResolveAsync(payload.User.Id, cancellationToken);

            logger.LogInformation(
                "Scanning file '{FileName}' ({FileSize} bytes) from {User} in {Chat} (message {MessageId})",
                payload.FileName ?? "unknown",
                payload.FileSize,
                user.DisplayName,
                payload.Chat.DisplayName,
                payload.MessageId);

            string? tempFilePath = null;

            try
            {
                // Step 1: Download file from Telegram to temporary location
                tempFilePath = Path.Combine(Path.GetTempPath(), $"tg_scan_{Guid.NewGuid():N}_{payload.FileName ?? "file"}");

                logger.LogDebug("Downloading file {FileId} to {TempPath}", payload.FileId, tempFilePath);

                // First get file info to get the file path
                var fileInfo = await mediaService.GetFileAsync(payload.FileId, cancellationToken);

                if (fileInfo.FilePath == null)
                {
                    logger.LogError("File path is null for file ID {FileId}", payload.FileId);
                    return; // Can't download without file path
                }

                // Download file to temp location
                await using (var fileStream = File.Create(tempFilePath))
                {
                    await mediaService.DownloadFileAsync(fileInfo.FilePath, fileStream, cancellationToken);
                }

                // Step 2: Calculate SHA256 hash for cache lookup and audit trail
                string fileHash;
                await using (var fileStream = File.OpenRead(tempFilePath))
                {
                    fileHash = await HashUtilities.ComputeSHA256Async(fileStream, cancellationToken);
                }

                logger.LogDebug("File hash: {FileHash}", fileHash);

                // Step 3: Create scan request and execute
                // Phase 6: Pass file path instead of loading entire file into memory
                // Scanners will open their own streams to enable parallel scanning without memory duplication
                var scanRequest = new FileScanCheckRequest
                {
                    Message = $"File attachment: {payload.FileName ?? "unknown"}",
                    User = user,
                    Chat = payload.Chat,
                    FilePath = tempFilePath,
                    FileName = payload.FileName ?? "unknown",
                    FileSize = payload.FileSize,
                    FileHash = fileHash,
                    CancellationToken = cancellationToken
                };

                var scanResult = await _fileScanningCheck.CheckAsync(scanRequest);

                // V2 scoring: 5.0 = malware detected, 0.0 = clean/abstained
                bool isInfected = !scanResult.Abstained && scanResult.Score >= FileScanConstants.InfectedScoreThreshold;

                logger.LogInformation(
                    "File scan complete for message {MessageId}: Score={Score}, Abstained={Abstained}, Infected={Infected}, Details={Details}",
                    payload.MessageId,
                    scanResult.Score,
                    scanResult.Abstained,
                    isInfected,
                    scanResult.Details);

                // Step 5: Save detection history (for both clean and infected files)
                await detectionResultsRepository.RecordFileScanAsync(
                    payload.MessageId, payload.Chat.Id, isInfected, scanResult.Score, scanResult.Details, cancellationToken);

                logger.LogInformation(
                    "Created detection history record for file scan: message {MessageId}, infected={Infected}",
                    payload.MessageId,
                    isInfected);

                // Step 6: Take action if file is infected
                if (isInfected)
                {
                    await HandleInfectedFileAsync(payload, user, scanResult, cancellationToken);
                }
            }
            catch (ApiRequestException ex) when (ex.Message.Contains("file is too big"))
            {
                logger.LogWarning(
                    "Skipping file scan for message {MessageId}: File '{FileName}' exceeds Telegram Bot API 20MB limit. " +
                    "File ID: {FileId}, Size: {FileSize} bytes. " +
                    "To scan files >20MB, configure self-hosted Bot API server (Settings → Telegram Bot → API Server URL).",
                    payload.MessageId,
                    payload.FileName ?? "unknown",
                    payload.FileId,
                    payload.FileSize);
                // Return without re-throwing - file scan skipped gracefully
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(
                    ex,
                    "Failed to scan file for message {MessageId} ({User} in {Chat})",
                    payload.MessageId,
                    user.DisplayName,
                    payload.Chat.DisplayName);

                // Re-throw for retry logic and exception recording
                // Retriable scenarios: ClamAV daemon restart, VirusTotal rate limit, network timeout
                throw;
            }
            finally
            {
                // Step 6: Clean up temporary file
                if (tempFilePath != null && File.Exists(tempFilePath))
                {
                    try
                    {
                        File.Delete(tempFilePath);
                        logger.LogDebug("Deleted temporary file {TempPath}", tempFilePath);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Failed to delete temporary file {TempPath}", tempFilePath);
                    }
                }
            }

            success = true;
        }
        finally
        {
            var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            jobMetrics.RecordJobExecution(jobName, success, elapsedMs);
        }
    }

    /// <summary>
    /// Handle infected file: delete message, DM user (or fallback to chat reply), log to audit
    /// Policy: Delete + DM notice for ALL users (trusted/admin included per Phase 4.14)
    /// No ban/warn for trusted/admin users (handled by ContentActionService in future)
    /// </summary>
    private async Task HandleInfectedFileAsync(
        FileScanJobPayload payload,
        UserIdentity user,
        ContentCheckResponseV2 scanResult,
        CancellationToken cancellationToken)
    {
        logger.LogWarning(
            "INFECTED FILE DETECTED: {User} in {Chat}, message {MessageId} - {Details}",
            user.DisplayName,
            payload.Chat.DisplayName,
            payload.MessageId,
            scanResult.Details);

        try
        {
            // Delete the message containing infected file
            await messageService.DeleteAndMarkMessageAsync(payload.Chat.Id, payload.MessageId, "file_scan_infected", cancellationToken);

            logger.LogWarning(
                "Deleted infected file message {MessageId} from {Chat}",
                payload.MessageId,
                payload.Chat.DisplayName);

            // Mark message as deleted in database for audit trail
            await messageHistoryRepository.MarkMessageAsDeletedAsync(
                payload.MessageId,
                payload.Chat.Id,
                "file_scan_infected",
                cancellationToken);
        }
        catch (Exception ex) when (
            ex.Message.Contains("message to delete not found") ||
            ex.Message.Contains("message can't be deleted") ||
            ex.Message.Contains("MESSAGE_DELETE_FORBIDDEN") ||
            ex.Message.Contains("Bad Request"))
        {
            // Expected errors: message already deleted by user/admin, or bot lacks permissions
            logger.LogDebug(
                "Skipped deletion of message {MessageId} in {Chat} (likely already deleted): {Reason}",
                payload.MessageId,
                payload.Chat.DisplayName,
                ex.Message);

            // Still mark as deleted in DB for audit trail
            await messageHistoryRepository.MarkMessageAsDeletedAsync(
                payload.MessageId,
                payload.Chat.Id,
                "file_scan_infected_already_deleted",
                cancellationToken);
        }
        catch (Exception ex)
        {
            // Unexpected error - log and continue (detection record is accurate, user will be notified)
            logger.LogError(
                ex,
                "Unexpected error deleting infected file message {MessageId} in {Chat}",
                payload.MessageId,
                payload.Chat.DisplayName);
        }

        // Notify user via DM (or fallback to chat if DM blocked)
        await NotifyUserAsync(payload, user, scanResult, cancellationToken);
    }

    /// <summary>
    /// Send DM to user about infected file, fallback to chat reply if DM blocked
    /// Phase 4.14: Implements bot_dm_enabled check and fallback pattern
    /// </summary>
    private async Task NotifyUserAsync(
        FileScanJobPayload payload,
        UserIdentity user,
        ContentCheckResponseV2 scanResult,
        CancellationToken cancellationToken)
    {
        var notificationText = $"⚠️ **Malware Detected**\n\n" +
            $"Your file `{payload.FileName ?? "unknown"}` was detected as malware and has been removed from the chat.\n\n" +
            $"**Detection Details:**\n{scanResult.Details}\n\n" +
            $"If you believe this is a false positive, please contact the chat administrators.";

        try
        {
            // Try to send DM using IBotDmService with fallback to chat
            // IBotDmService handles the fallback automatically when fallbackChatId is provided
            var dmResult = await dmService.SendDmAsync(
                user,
                notificationText,
                fallbackChatId: payload.Chat.Id, // Fallback to chat if DM fails
                cancellationToken: cancellationToken);

            if (!dmResult.Failed)
            {
                logger.LogInformation(
                    "Sent malware notification to {User} (DM: {WasDm}, Fallback: {UsedFallback})",
                    user.DisplayName,
                    dmResult.DmSent,
                    dmResult.FallbackUsed);
            }
            else
            {
                logger.LogWarning(
                    "Failed to notify {User} about infected file. Error: {Error}",
                    user.DisplayName,
                    dmResult.ErrorMessage);
            }

            logger.LogInformation(
                "Sent malware notification in {Chat} (DM not available for {User})",
                payload.Chat.DisplayName,
                user.DisplayName);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to notify {User} about infected file (both DM and chat reply failed)",
                user.DisplayName);
        }
    }
}
