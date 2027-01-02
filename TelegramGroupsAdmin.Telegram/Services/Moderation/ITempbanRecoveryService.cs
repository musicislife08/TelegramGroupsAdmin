namespace TelegramGroupsAdmin.Telegram.Services.Moderation;

/// <summary>
/// Repairs temp bans whose queued expiry job was lost, so they are still lifted.
/// </summary>
public interface ITempbanRecoveryService
{
    /// <summary>
    /// Queues an expiry job for every stored temp ban that has none: at once for a ban already over,
    /// otherwise at its end. Queued expiry jobs are left as they are.
    /// </summary>
    Task RecoverAsync(CancellationToken cancellationToken = default);
}
