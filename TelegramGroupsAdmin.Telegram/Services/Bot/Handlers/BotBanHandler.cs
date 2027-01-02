using Microsoft.Extensions.Logging;
using Telegram.Bot.Exceptions;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.JobPayloads;
using static TelegramGroupsAdmin.Core.BackgroundJobs.DeduplicationKeys;
using TelegramGroupsAdmin.Core.Extensions;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services.Moderation.Actions;
using TelegramGroupsAdmin.Telegram.Services.Moderation.Actions.Results;

namespace TelegramGroupsAdmin.Telegram.Services.Bot.Handlers;

/// <summary>
/// Low-level handler for ban operations (ban, temp-ban, unban, kick).
/// Handles Telegram API calls across all managed chats and database updates.
/// Does NOT know about trust, warnings, or notifications (orchestrator composes those).
/// This is the ONLY layer that should touch ITelegramBotClientFactory for ban operations.
/// </summary>
public class BotBanHandler : IBotBanHandler
{
    private readonly IBotChatService _chatService;
    private readonly ITelegramBotClientFactory _botClientFactory;
    private readonly IJobScheduler _jobScheduler;
    private readonly ITelegramUserRepository _userRepository;
    private readonly ILogger<BotBanHandler> _logger;

    public BotBanHandler(
        IBotChatService chatService,
        ITelegramBotClientFactory botClientFactory,
        IJobScheduler jobScheduler,
        ITelegramUserRepository userRepository,
        ILogger<BotBanHandler> logger)
    {
        _chatService = chatService;
        _botClientFactory = botClientFactory;
        _jobScheduler = jobScheduler;
        _userRepository = userRepository;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<BanResult> BanAsync(
        UserIdentity user,
        Actor executor,
        string? reason,
        int? triggeredByMessageId = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "Executing ban for user {User} by {Executor}",
            user.ToLogDebug(), executor.GetDisplayText());

        try
        {
            var apiClient = await _botClientFactory.GetApiClientAsync();
            var healthyChats = _chatService.GetHealthyChatIdentities();

            var successCount = 0;
            var failCount = 0;

            await Parallel.ForEachAsync(healthyChats, cancellationToken, async (chat, ct) =>
            {
                try
                {
                    await apiClient.BanChatMemberAsync(chat.Id, user.Id, ct: ct);
                    Interlocked.Increment(ref successCount);
                }
                catch (ApiRequestException ex) when (ex.Message.Contains("PARTICIPANT_ID_INVALID"))
                {
                    _logger.LogDebug("Cannot ban {User} in {Chat}: user ID no longer valid (deleted account?)",
                        user.ToLogDebug(), chat.ToLogDebug());
                    Interlocked.Increment(ref failCount);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to ban {User} in {Chat}", user.ToLogDebug(), chat.ToLogDebug());
                    Interlocked.Increment(ref failCount);
                }
            });

            // Update source of truth: is_banned column on telegram_users
            await _userRepository.SetBanStatusAsync(user.Id, isBanned: true, expiresAt: null, cancellationToken);

            _logger.LogInformation(
                "Ban completed for {User}: {Success} succeeded, {Failed} failed",
                user.ToLogInfo(), successCount, failCount);

            return BanResult.Succeeded(successCount, failCount);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to execute ban for user {User}", user.ToLogDebug());
            return BanResult.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task<BanResult> BanInChatAsync(
        UserIdentity user,
        ChatIdentity chat,
        Actor executor,
        string? reason,
        int? triggeredByMessageId = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "Executing single-chat ban for {User} in {Chat} by {Executor}",
            user.ToLogDebug(), chat.ToLogDebug(), executor.GetDisplayText());

        try
        {
            var apiClient = await _botClientFactory.GetApiClientAsync();
            await apiClient.BanChatMemberAsync(chat.Id, user.Id, ct: cancellationToken);

            // A temp ban's record is left alone, even once ended: the expiry job or temp ban recovery
            // ends it, and rewriting it here could make it permanent or undo a newer permanent ban
            if (await _userRepository.GetTempBanExpiryAsync(user.Id, cancellationToken) == null)
            {
                // Ensure global ban status is set (idempotent if already banned)
                await _userRepository.SetBanStatusAsync(user.Id, isBanned: true, expiresAt: null, cancellationToken);
            }

            _logger.LogInformation(
                "Single-chat ban completed for {User} in {Chat} (lazy sync)",
                user.ToLogInfo(), chat.ToLogInfo());

            return BanResult.Succeeded(chatsAffected: 1);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to execute single-chat ban for {User} in {Chat}",
                user.ToLogDebug(), chat.ToLogDebug());
            return BanResult.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task<TempBanResult> TempBanAsync(
        UserIdentity user,
        Actor executor,
        TimeSpan duration,
        string? reason,
        int? triggeredByMessageId = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "Executing temp ban for user {User} for {Duration} by {Executor}",
            user.ToLogDebug(), duration, executor.GetDisplayText());

        try
        {
            // The only cancellation check: from here on the ban is carried through
            cancellationToken.ThrowIfCancellationRequested();

            var expiresAt = DateTimeOffset.UtcNow.Add(duration);

            // Ban globally (permanent in Telegram, lifted by background job)
            var apiClient = await _botClientFactory.GetApiClientAsync();
            var healthyChats = _chatService.GetHealthyChatIdentities();

            // Update source of truth: is_banned column with expiry. Stored before anyone is banned, so a
            // shutdown or crash at any later point leaves a record that temp ban recovery can find.
            await _userRepository.SetBanStatusAsync(user.Id, isBanned: true, expiresAt: expiresAt, CancellationToken.None);

            var successCount = 0;
            var failCount = 0;

            await Parallel.ForEachAsync(healthyChats, CancellationToken.None, async (chat, ct) =>
            {
                try
                {
                    await apiClient.BanChatMemberAsync(chat.Id, user.Id, ct: ct);
                    Interlocked.Increment(ref successCount);
                }
                catch (ApiRequestException ex) when (ex.Message.Contains("PARTICIPANT_ID_INVALID"))
                {
                    _logger.LogDebug("Cannot temp ban {User} in {Chat}: user ID no longer valid (deleted account?)",
                        user.ToLogDebug(), chat.ToLogDebug());
                    Interlocked.Increment(ref failCount);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to temp ban {User} in {Chat}", user.ToLogDebug(), chat.ToLogDebug());
                    Interlocked.Increment(ref failCount);
                }
            });

            // Schedule automatic unban via Quartz.NET
            try
            {
                var payload = new TempbanExpiryJobPayload(
                    User: user,
                    Reason: reason ?? "Temporary ban",
                    ExpiresAt: expiresAt);

                // Rounded up: a job that fires early would find the ban still running
                var delaySeconds = (int)Math.Ceiling((expiresAt - DateTimeOffset.UtcNow).TotalSeconds);
                var expiryKey = TempbanExpiry(user.Id);

                // The scheduler skips a key that is already queued, so an earlier ban's job goes first
                await _jobScheduler.CancelJobAsync(expiryKey, CancellationToken.None);
                var jobId = await _jobScheduler.ScheduleJobAsync(
                    "TempbanExpiry",
                    payload,
                    delaySeconds: delaySeconds,
                    deduplicationKey: expiryKey,
                    CancellationToken.None);

                _logger.LogInformation(
                    "Temp ban completed for {User}: {Success} succeeded, {Failed} failed. " +
                    "Expires at {ExpiresAt} (JobId: {JobId})",
                    user.ToLogInfo(), successCount, failCount, expiresAt, jobId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Temp ban of {User} stands and its end date {ExpiresAt} is stored, but queueing the expiry " +
                    "failed; it is queued after the next full chat health check, or at the next bot start",
                    user.ToLogDebug(), expiresAt);
            }

            return TempBanResult.Succeeded(successCount, expiresAt, failCount);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to execute temp ban for user {User}", user.ToLogDebug());
            return TempBanResult.Failed(ex.Message);
        }
    }

    /// <inheritdoc />
    public async Task<UnbanResult> UnbanAsync(
        UserIdentity user,
        Actor executor,
        string? reason,
        bool requireAllChats = false,
        DateTimeOffset? onlyIfBanEndsAt = null,
        CancellationToken cancellationToken = default)
    {
        _logger.LogDebug(
            "Executing unban for user {User} by {Executor}",
            user.ToLogDebug(), executor.GetDisplayText());

        try
        {
            // Unban from all Telegram chats
            var apiClient = await _botClientFactory.GetApiClientAsync();
            var healthyChats = _chatService.GetHealthyChatIdentities();

            var successCount = 0;
            var failCount = 0;
            var nothingToLiftCount = 0;

            await Parallel.ForEachAsync(healthyChats, cancellationToken, async (chat, ct) =>
            {
                try
                {
                    await apiClient.UnbanChatMemberAsync(chat.Id, user.Id, onlyIfBanned: true, ct: ct);
                    Interlocked.Increment(ref successCount);
                }
                catch (ApiRequestException ex) when (ex.Message.Contains("PARTICIPANT_ID_INVALID"))
                {
                    _logger.LogDebug("Cannot unban {User} in {Chat}: user ID no longer valid (deleted account?)",
                        user.ToLogDebug(), chat.ToLogDebug());
                    Interlocked.Increment(ref nothingToLiftCount);
                }
                catch (ApiRequestException ex) when (requireAllChats && IsBasicGroupRefusal(ex))
                {
                    _logger.LogDebug("Cannot unban {User} in {Chat}: a basic group keeps no ban to lift",
                        user.ToLogDebug(), chat.ToLogDebug());
                    Interlocked.Increment(ref nothingToLiftCount);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to unban {User} in {Chat}", user.ToLogDebug(), chat.ToLogDebug());
                    Interlocked.Increment(ref failCount);
                }
            });

            if (requireAllChats)
            {
                // Looked up after the unbans, so a failed lookup does not stop them
                var undeterminedChats = await _chatService.GetUndeterminedChatsAsync(healthyChats, cancellationToken);

                if (failCount > 0 || undeterminedChats.Count > 0 || healthyChats.Count == 0)
                {
                    var error = healthyChats.Count == 0
                        ? "No healthy chats to unban in"
                        : $"Unban failed in {failCount} of {healthyChats.Count} healthy chats, " +
                          $"and {undeterminedChats.Count} more could not be tried because their health is not known";
                    _logger.LogWarning("Keeping ban status for {User}: {Error}", user.ToLogDebug(), error);
                    return UnbanResult.Failed(error);
                }
            }

            var chatsFailed = failCount + nothingToLiftCount;

            // Update source of truth: clear is_banned flag
            if (onlyIfBanEndsAt is { } banEndsAt)
            {
                if (!await _userRepository.ClearTempBanAsync(user.Id, banEndsAt, cancellationToken))
                {
                    _logger.LogWarning(
                        "Leaving ban status for {User} as it is: the record no longer holds the ban ending at {BanEndsAt}",
                        user.ToLogDebug(), banEndsAt);
                    return UnbanResult.KeptReplacedBan(successCount, chatsFailed);
                }
            }
            else
            {
                await _userRepository.SetBanStatusAsync(user.Id, isBanned: false, expiresAt: null, cancellationToken);
            }

            _logger.LogInformation(
                "Unban completed for {User}: {Success} succeeded, {Failed} failed",
                user.ToLogInfo(), successCount, chatsFailed);

            return UnbanResult.Succeeded(successCount, chatsFailed);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to execute unban for user {User}", user.ToLogDebug());
            return UnbanResult.Failed(ex.Message);
        }
    }

    /// <summary>
    /// Telegram's refusal to unban in a basic group. Only supergroups and channels keep a list of banned users.
    /// </summary>
    private static bool IsBasicGroupRefusal(ApiRequestException ex) =>
        ex.ErrorCode == 400
        && ex.Message.Contains("method is available only in supergroup and channel chats", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    public async Task<BanResult> KickFromChatAsync(
        UserIdentity user,
        ChatIdentity chat,
        Actor executor,
        string? reason,
        KickOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new KickOptions();

        _logger.LogDebug(
            "Executing kick for user {User} from chat {Chat} by {Executor}",
            user.ToLogDebug(), chat.ToLogDebug(), executor.GetDisplayText());

        try
        {
            var apiClient = await _botClientFactory.GetApiClientAsync();
            var untilDate = DateTime.UtcNow.Add(options.Duration);

            // Temporary ban — removes user and prevents rejoin until untilDate.
            // Telegram auto-unbans after expiry. No explicit unban needed.
            await apiClient.BanChatMemberAsync(chat.Id, user.Id,
                untilDate: untilDate, revokeMessages: options.RevokeMessages, ct: cancellationToken);

            _logger.LogInformation(
                "Kicked {User} from chat {Chat} (temp ban for {Duration})",
                user.ToLogInfo(), chat.ToLogInfo(), options.Duration);

            // NOTE: No database state change - kick is a one-time action, not a persistent ban
            return BanResult.Succeeded(chatsAffected: 1);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to kick user {User} from chat {Chat}",
                user.ToLogDebug(), chat.ToLogDebug());
            return BanResult.Failed(ex.Message);
        }
    }
}
