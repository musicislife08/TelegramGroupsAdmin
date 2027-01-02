using Microsoft.Extensions.Logging;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.Extensions;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Telegram.Models;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services.Identity;

namespace TelegramGroupsAdmin.Telegram.Services.Moderation;

/// <inheritdoc />
public sealed class TempbanRecoveryService(
    ITelegramUserRepository userRepository,
    IUserIdentityService identityService,
    IJobScheduler jobScheduler,
    TimeProvider timeProvider,
    ILogger<TempbanRecoveryService> logger) : ITempbanRecoveryService
{
    public async Task RecoverAsync(CancellationToken cancellationToken = default)
    {
        var bans = await userRepository.GetTempBansAsync(cancellationToken);
        var users = await identityService.ResolveManyAsync(
            bans.Select(b => b.TelegramUserId).ToList(), cancellationToken);
        var now = timeProvider.GetUtcNow();

        foreach (var (ban, user) in bans.Zip(users))
        {
            await QueueExpiryAsync(ban, user, now, cancellationToken);
        }

        var overdue = bans.Count(b => b.ExpiresAt <= now);
        logger.Log(
            overdue > 0 ? LogLevel.Information : LogLevel.Debug,
            "Temp ban recovery found {Overdue} overdue and {Running} running temp bans",
            overdue, bans.Count - overdue);
    }

    /// <summary>A failure is logged and left for the next recovery, so it does not cost the other users theirs.</summary>
    private async Task QueueExpiryAsync(
        TempBan ban, UserIdentity user, DateTimeOffset now, CancellationToken cancellationToken)
    {
        try
        {
            // Rounded up: a job that fires early would find the ban still running
            var delaySeconds = Math.Max(0, (int)Math.Ceiling((ban.ExpiresAt - now).TotalSeconds));

            // The scheduler skips a key that is already queued, so existing expiries are left alone
            await jobScheduler.ScheduleJobAsync(
                BackgroundJobNames.TempbanExpiry,
                new TempbanExpiryJobPayload(User: user, Reason: "Temporary ban", ExpiresAt: ban.ExpiresAt),
                delaySeconds,
                DeduplicationKeys.TempbanExpiry(ban.TelegramUserId),
                cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogError(ex, "Failed to queue the temp ban expiry for {User}", user.ToLogDebug());
        }
    }
}
