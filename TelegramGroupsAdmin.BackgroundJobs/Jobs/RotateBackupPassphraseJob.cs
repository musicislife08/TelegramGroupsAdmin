using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Helpers;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.BackgroundJobs.Services.Backup;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Data.Services;

namespace TelegramGroupsAdmin.BackgroundJobs.Jobs;

/// <summary>
/// Job for rotating the backup encryption passphrase. Re-encrypts the database entry inside every
/// backup archive with the new passphrase, then stores the new passphrase only if no file failed.
/// Backups damaged by older versions of this job (whole archive encrypted) are not rotated, but their
/// outer layer moves to the new passphrase so the rotation dialog can still repair them later.
/// The whole run holds <see cref="BackupFileLock"/>, so no backup is written mid-rotation.
/// </summary>
[DisallowConcurrentExecution]
public class RotateBackupPassphraseJob(
    IBackupArchiveRotator rotator,
    IPassphraseManagementService passphraseService,
    IDataProtectionService dataProtection,
    BackupFileLock fileLock,
    IServiceScopeFactory scopeFactory,
    ILogger<RotateBackupPassphraseJob> logger,
    JobMetrics jobMetrics) : IJob
{
    /// <summary>
    /// Execute passphrase rotation (Quartz.NET entry point)
    /// </summary>
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        var payload = await JobPayloadHelper.TryGetPayloadAsync<RotateBackupPassphrasePayload>(context, logger, cancellationToken: cancellationToken);
        if (payload == null) return;

        await ExecuteAsync(payload, cancellationToken);
    }

    /// <summary>
    /// Execute passphrase rotation (business logic)
    /// </summary>
    private async Task ExecuteAsync(RotateBackupPassphrasePayload payload, CancellationToken cancellationToken)
    {
        const string jobName = "RotateBackupPassphrase";
        var startTimestamp = Stopwatch.GetTimestamp();
        var success = false;

        try
        {
            if (string.IsNullOrEmpty(payload.ProtectedNewPassphrase))
            {
                logger.LogError("Passphrase rotation job was queued by an older version and carries no protected passphrase. " +
                                "Nothing was changed; start the rotation again from Settings → Backup & Restore");
                return;
            }

            var userId = payload.UserId; // Web user GUID string
            var backupDirectory = payload.BackupDirectory;
            var newPassphrase = dataProtection.Unprotect(payload.ProtectedNewPassphrase);

            logger.LogInformation("Starting passphrase rotation for user {UserId} in directory {Directory}", userId, backupDirectory);

            try
            {
                using var heldLock = await fileLock.AcquireAsync(cancellationToken);
                var oldPassphrase = await passphraseService.GetDecryptedPassphraseAsync();

                if (!Directory.Exists(backupDirectory))
                {
                    logger.LogWarning("Backup directory {Directory} does not exist, creating it", backupDirectory);
                    Directory.CreateDirectory(backupDirectory);
                }

                // Classify every file before changing any, so a failure the job can predict never
                // leaves some backups on the new passphrase while the old one stays stored.
                List<(string Path, BackupFileState State)> backupFiles = [];
                foreach (var path in Directory.GetFiles(backupDirectory, "*.tar.gz"))
                    backupFiles.Add((path, await rotator.InspectAsync(path, cancellationToken)));

                logger.LogInformation("Found {Count} backup files to re-encrypt", backupFiles.Count);

                var unreadable = backupFiles.Where(f => f.State == BackupFileState.Unreadable).Select(f => Path.GetFileName(f.Path)).ToList();
                if (unreadable.Count > 0)
                {
                    throw new InvalidOperationException(
                        $"Cannot rotate: {unreadable.Count} file(s) in {backupDirectory} are not readable backups ({string.Join(", ", unreadable)}). " +
                        "No backup was changed and the old passphrase is still stored. Delete or move them, then retry.");
                }

                int reencryptedCount = 0;
                int currentCount = 0;
                int skippedCount = 0;
                int failedCount = 0;

                foreach (var (backupFile, state) in backupFiles)
                {
                    var fileName = Path.GetFileName(backupFile);
                    try
                    {
                        if (state == BackupFileState.Wrapped)
                        {
                            skippedCount++;
                            await RewrapDamagedAsync(backupFile, oldPassphrase, newPassphrase, cancellationToken);
                            continue;
                        }

                        var outcome = await rotator.ReencryptAsync(backupFile, oldPassphrase, newPassphrase, cancellationToken);
                        if (outcome == ReencryptOutcome.AlreadyCurrent)
                            currentCount++;
                        else
                            reencryptedCount++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failedCount++;
                        logger.LogError(ex, "❌ Failed to re-encrypt backup: {FileName}", fileName);
                    }
                }

                // Update config with new passphrase ONLY if no backup failed.
                // Fail-fast: preserve old passphrase in DB; files already rotated count as current on retry.
                if (failedCount > 0)
                {
                    logger.LogError("❌ Passphrase rotation failed: {Success} rotated, {Failed} failed - keeping old passphrase in database",
                        reencryptedCount + currentCount, failedCount);
                    throw new InvalidOperationException($"Failed to re-encrypt {failedCount} backup file(s). Old passphrase preserved in database. Resolve underlying issues and retry the job.");
                }

                await passphraseService.UpdateEncryptionConfigAsync(newPassphrase);
                logger.LogInformation("✅ Passphrase rotation complete: {Reencrypted} re-encrypted, {Current} already current, {Skipped} damaged skipped",
                    reencryptedCount, currentCount, skippedCount);

                success = true;
                await AuditRotationAsync(userId,
                    $"Re-encrypted {reencryptedCount}, already current {currentCount}, skipped {skippedCount} damaged backup(s) in {backupDirectory}",
                    cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "❌ Passphrase rotation failed");
                throw; // Re-throw for retry logic and exception recording
            }
        }
        finally
        {
            var elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            jobMetrics.RecordJobExecution(jobName, success, elapsedMs);
        }
    }

    /// <summary>
    /// Records the finished rotation. The backups and the stored passphrase have already changed, so a
    /// failed audit write is logged rather than thrown: failing the job now would retry a completed rotation.
    /// </summary>
    private async Task AuditRotationAsync(string userId, string value, CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var auditService = scope.ServiceProvider.GetService<TelegramGroupsAdmin.Core.Services.IAuditService>();
            if (auditService == null)
            {
                logger.LogWarning("IAuditService not available, skipping audit log");
                return;
            }

            await auditService.LogEventAsync(
                AuditEventType.BackupPassphraseRotated,
                actor: Actor.FromWebUser(userId),
                target: null,
                value: value,
                cancellationToken: cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Passphrase rotation completed but its audit entry could not be written: {Value}", value);
        }
    }

    /// <summary>
    /// Keeps a damaged backup repairable: its outer layer follows the stored passphrase. A file whose
    /// outer layer is not on the old passphrase was left behind by an earlier version and stays as is.
    /// </summary>
    private async Task RewrapDamagedAsync(string backupFile, string oldPassphrase, string newPassphrase, CancellationToken cancellationToken)
    {
        var fileName = Path.GetFileName(backupFile);
        try
        {
            await rotator.RewrapAsync(backupFile, oldPassphrase, newPassphrase, cancellationToken);
            logger.LogWarning("Backup {FileName} is damaged by an earlier rotation and was not rotated. " +
                              "Repair or delete it from the rotation dialog", fileName);
        }
        catch (CryptographicException)
        {
            logger.LogWarning("Backup {FileName} is damaged and its outer layer is not on the stored passphrase; " +
                              "it can no longer be repaired from the app", fileName);
        }
    }
}
