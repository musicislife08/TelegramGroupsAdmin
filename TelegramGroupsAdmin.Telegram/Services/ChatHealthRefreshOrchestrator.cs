using Microsoft.Extensions.Logging;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using TelegramGroupsAdmin.Core.Extensions;
using TelegramGroupsAdmin.Core.Metrics;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Services;
using TelegramGroupsAdmin.Telegram.Extensions;
using TelegramGroupsAdmin.Telegram.Metrics;
using TelegramGroupsAdmin.Telegram.Models;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services.Bot;
using TelegramGroupsAdmin.Telegram.Services.Bot.Handlers;

namespace TelegramGroupsAdmin.Telegram.Services;

/// <summary>
/// Orchestrates chat health refresh operations.
/// Scoped service that performs health checks and updates IChatHealthCache.
/// For reading cached health state, inject IChatHealthCache directly.
/// </summary>
public class ChatHealthRefreshOrchestrator(
    ITelegramConfigLoader configLoader,
    IChatCache chatCache,
    IChatHealthCache healthCache,
    IManagedChatsRepository managedChatsRepository,
    ILinkedChannelsRepository linkedChannelsRepository,
    IBotChatHandler chatHandler,
    IBotUserHandler userHandler,
    IBotUserService userService,
    IBotChatService chatService,
    TelegramPhotoService photoService,
    IPhotoHashService photoHashService,
    IAdminNotificationService notificationService,
    ChatMetrics chatMetrics,
    ApiMetrics apiMetrics,
    ILogger<ChatHealthRefreshOrchestrator> logger) : IChatHealthRefreshOrchestrator
{
    /// <summary>Warning line added when a health check turns a chat inactive, so the owner learns detection stopped.</summary>
    private const string DetectionOffWarning = "Spam detection is off for this chat";

    /// <summary>
    /// Perform health check on a specific chat, update the cache, and make the chat's active flag
    /// mirror what Telegram definitely said: admin means active, no access means inactive, and a
    /// check that got no definite answer (timeout, transport error, rate limit, server error) leaves
    /// the flag alone. A network or Bot API outage can therefore never switch a chat off.
    /// </summary>
    public async Task RefreshHealthForChatAsync(ChatIdentity chat, CancellationToken cancellationToken = default)
    {
        try
        {
            var health = await PerformHealthCheckAsync(chat, cancellationToken);

            var deactivated = await ApplyAccessOutcomeAsync(chat, health, cancellationToken);
            healthCache.SetHealth(chat.Id, health);
            NotifyHealthWarning(chat, health, deactivated);

            // Record health check result as metric
            var healthResult = health.Status switch
            {
                ChatHealthStatusType.Healthy or ChatHealthStatusType.NotApplicable => "healthy",
                ChatHealthStatusType.Warning => "degraded",
                _ => "unreachable"
            };
            chatMetrics.RecordHealthCheck(healthResult);

            // Update chat name in database if Telegram returned a fresher name
            var freshName = health.Chat.ChatName;
            if (health.IsReachable && !string.IsNullOrEmpty(freshName))
            {
                var existingChat = await managedChatsRepository.GetByChatIdAsync(chat.Id, cancellationToken);

                if (existingChat != null && existingChat.Identity.ChatName != freshName)
                {
                    var updatedChat = existingChat with { Identity = existingChat.Identity with { ChatName = freshName } };
                    await managedChatsRepository.UpsertAsync(updatedChat, cancellationToken);
                    logger.LogDebug("Updated chat name: {OldName} -> {NewName} for {Chat}",
                        existingChat.Identity.ChatName, freshName, health.Chat.ToLogDebug());
                }
            }

            logger.LogDebug("Health check completed for {Chat}: {Status}",
                health.Chat.ToLogDebug(), health.Status);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to perform health check for {Chat}",
                chat.ToLogDebug());
        }
    }

    /// <summary>
    /// Write the check's access outcome to the chat's active flag. Only a definite answer writes;
    /// <see cref="ChatAccessOutcome.NoAnswer"/> and <see cref="ChatAccessOutcome.NotApplicable"/> do nothing.
    /// </summary>
    /// <returns>True when this check turned an active chat inactive.</returns>
    private async Task<bool> ApplyAccessOutcomeAsync(ChatIdentity chat, ChatHealthStatus health, CancellationToken cancellationToken)
    {
        switch (health.AccessOutcome)
        {
            case ChatAccessOutcome.BotIsAdmin:
                if (await managedChatsRepository.SetBotAdminStateAsync(chat, true, cancellationToken))
                {
                    chatMetrics.RecordChatReactivated();
                    logger.LogInformation("Chat {Chat} is active again: Telegram reports the bot is admin",
                        health.Chat.ToLogInfo());
                    _ = notificationService.SendChatDetectionRestoredAsync(
                        chatName: health.Chat.ChatName ?? chat.Id.ToString(),
                        cancellationToken: CancellationToken.None);
                }
                break;

            case ChatAccessOutcome.NoAccess:
                if (await managedChatsRepository.SetBotAdminStateAsync(chat, false, cancellationToken))
                {
                    chatMetrics.RecordChatMarkedInactive();
                    logger.LogWarning("Chat {Chat} marked inactive: Telegram reports the bot has no admin access",
                        health.Chat.ToLogDebug());
                    health.Warnings.Add(DetectionOffWarning);
                    return true;
                }
                break;
        }

        return false;
    }

    /// <summary>
    /// Notify owners about a chat's health, but only for what Telegram definitely said: the bot just
    /// lost access (told once, when the chat turns inactive, not again on every cycle while it stays
    /// that way), or it is admin with missing permissions. A check with no answer never notifies.
    /// </summary>
    private void NotifyHealthWarning(ChatIdentity chat, ChatHealthStatus health, bool deactivated)
    {
        var shouldNotify = deactivated
            || (health.AccessOutcome == ChatAccessOutcome.BotIsAdmin && health.Warnings.Count > 0);
        if (!shouldNotify)
            return;

        _ = notificationService.SendChatHealthWarningAsync(
            chatName: health.Chat.ChatName ?? chat.Id.ToString(),
            status: health.Status.ToString(),
            isAdmin: health.IsAdmin,
            warnings: health.Warnings,
            cancellationToken: CancellationToken.None);
    }

    /// <summary>
    /// Telegram's definite "the bot cannot reach this chat": 403 (kicked / not a member) or
    /// 400 "chat not found". Every other failure is not an answer about access.
    /// </summary>
    private static bool IsAccessLost(ApiRequestException ex) =>
        ex.ErrorCode == 403
        || (ex.ErrorCode == 400 && ex.Message.Contains("chat not found", StringComparison.OrdinalIgnoreCase));

    /// <summary>Set the overall status and permission warnings from what the check learned about the bot.</summary>
    private static void SetStatusFromPermissions(ChatHealthStatus health)
    {
        health.Status = ChatHealthStatusType.Healthy;
        health.Warnings.Clear();

        if (!health.IsAdmin)
        {
            health.Status = ChatHealthStatusType.Warning;
            health.Warnings.Add("Bot is not an admin in this chat");
            return;
        }

        if (!health.CanDeleteMessages)
            health.Warnings.Add("Bot cannot delete messages");
        if (!health.CanRestrictMembers)
            health.Warnings.Add("Bot cannot ban/restrict users");

        if (health.Warnings.Count > 0)
            health.Status = ChatHealthStatusType.Warning;
    }

    /// <summary>
    /// Perform health check on a chat (reachability, bot membership, permissions) and record what it
    /// learned about the bot's access in <see cref="ChatHealthStatus.AccessOutcome"/>. The outcome is
    /// set the moment an answer is known, and a later failure in the same check never overwrites it.
    /// Sends no notifications; the caller does.
    /// </summary>
    private async Task<ChatHealthStatus> PerformHealthCheckAsync(ChatIdentity chat, CancellationToken cancellationToken = default)
    {
        var health = new ChatHealthStatus
        {
            Chat = chat,
            IsReachable = false,
            Status = ChatHealthStatusType.Unknown
        };

        try
        {
            // Try to get chat info (may return fresher name than what we have).
            // This is the one reachability call per check.
            var sdkChat = await GetChatWithMetricsAsync(chat.Id, cancellationToken);
            health.IsReachable = true;
            health.Chat = ChatIdentity.From(sdkChat);

            // Cache SDK Chat for use by other services (e.g., NotificationHandler)
            chatCache.UpdateChat(sdkChat);

            // Skip health check for private chats (only relevant for groups)
            if (sdkChat.Type == ChatType.Private)
            {
                health.Status = ChatHealthStatusType.NotApplicable;
                health.AccessOutcome = ChatAccessOutcome.NotApplicable;
                health.Warnings.Add("Health checks not applicable to private chats");
                logger.LogDebug("Skipping health check for private chat {Chat}",
                    health.Chat.ToLogDebug());
                return health;
            }

            // Get bot's member status (may fail if chat has hidden members and bot isn't admin)
            try
            {
                var botId = await userService.GetBotIdAsync(cancellationToken);
                var botMember = await userHandler.GetChatMemberAsync(chat.Id, botId, cancellationToken);
                health.BotStatus = botMember.Status.ToString();
                health.IsAdmin = botMember.Status == ChatMemberStatus.Administrator;
                health.AccessOutcome = health.IsAdmin ? ChatAccessOutcome.BotIsAdmin : ChatAccessOutcome.NoAccess;

                // Check permissions if admin
                if (botMember.Status == ChatMemberStatus.Administrator && botMember is ChatMemberAdministrator admin)
                {
                    health.CanDeleteMessages = admin.CanDeleteMessages;
                    health.CanRestrictMembers = admin.CanRestrictMembers;
                    health.CanPromoteMembers = admin.CanPromoteMembers;
                    health.CanInviteUsers = admin.CanInviteUsers;
                }
            }
            catch (ApiRequestException ex) when (ex.Message.Contains("hidden"))
            {
                // Hidden members enabled and bot isn't admin - can't check own status
                logger.LogDebug("{Chat} has hidden members and bot is not admin",
                    health.Chat.ToLogDebug());
                health.BotStatus = "Unknown (hidden members)";
                health.IsAdmin = false;
                health.AccessOutcome = ChatAccessOutcome.NoAccess;
            }

            // The answer about access is known from here on; set the status now so a failure in the
            // admin-only calls below cannot leave it undetermined.
            SetStatusFromPermissions(health);

            // Get admin count and refresh admin cache (only if bot is admin - these APIs require admin privileges)
            if (health.IsAdmin)
            {
                var admins = await chatHandler.GetChatAdministratorsAsync(chat.Id, cancellationToken);
                health.AdminCount = admins.Length;

                // Refresh admin cache in database (for permission checks in commands)
                await chatService.RefreshChatAdminsAsync(health.Chat, cancellationToken);

                // Validate and refresh cached invite link (all groups - public and private)
                if (sdkChat.Type is ChatType.Supergroup or ChatType.Group)
                {
                    await ValidateInviteLinkAsync(sdkChat, cancellationToken);
                }
            }
            else
            {
                health.AdminCount = 0;
            }
        }
        catch (Exception ex) when (health.AccessOutcome != ChatAccessOutcome.NoAnswer)
        {
            // The answer about access was already obtained; a later call failed. First answer wins.
            logger.LogWarning(ex, "Health check for {Chat} failed after the bot's access was determined ({Outcome})",
                health.Chat.ToLogDebug(), health.AccessOutcome);
        }
        catch (ApiRequestException ex) when (IsAccessLost(ex))
        {
            // Telegram definitely refused: bot kicked, not a member, or the chat is gone.
            logger.LogWarning(ex, "Health check for {Chat}: Telegram reports the bot has no access",
                health.Chat.ToLogDebug());
            health.IsReachable = false;
            health.Status = ChatHealthStatusType.Error;
            health.AccessOutcome = ChatAccessOutcome.NoAccess;
            health.Warnings.Add("Bot may have been removed or lost permissions");
        }
        catch (Exception ex)
        {
            // No definite answer: timeout, transport error, rate limit, server error, or anything
            // unrecognised. Not evidence about the bot's access, so the active flag is not touched.
            if (ex is OperationCanceledException or HttpRequestException or RequestException)
            {
                logger.LogWarning(ex, "No answer from Telegram during health check for {Chat} - will retry on next cycle",
                    health.Chat.ToLogDebug());
            }
            else
            {
                logger.LogError(ex, "Unexpected failure during health check for {Chat} - will retry on next cycle",
                    health.Chat.ToLogDebug());
            }

            health.IsReachable = false;
            health.Status = ChatHealthStatusType.Error;
            health.Warnings.Add("No answer from Telegram - will retry on next cycle");
        }

        return health;
    }

    /// <summary>getChat with the Telegram API call metrics recorded around it.</summary>
    private async Task<ChatFullInfo> GetChatWithMetricsAsync(long chatId, CancellationToken cancellationToken)
    {
        try
        {
            var sdkChat = await chatHandler.GetChatAsync(chatId, cancellationToken);
            apiMetrics.RecordTelegramApiCall("get_chat", success: true);
            return sdkChat;
        }
        catch (Exception ex)
        {
            apiMetrics.RecordTelegramApiCall("get_chat", success: false);
            apiMetrics.RecordTelegramApiError(ex is ApiRequestException apiEx ? apiEx.ErrorCode.ToString() : ex.GetType().Name);
            throw;
        }
    }

    /// <summary>
    /// Refresh health for all active managed chats (excludes chats where bot was removed)
    /// Also backfills missing chat icons to ensure they're fetched eventually
    /// </summary>
    public async Task RefreshAllHealthAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // Check if bot is configured
            var botToken = await configLoader.LoadConfigAsync();
            if (string.IsNullOrEmpty(botToken))
            {
                logger.LogWarning("No bot token configured, skipping health check");
                return;
            }

            // Check all non-deleted chats (active + inactive) for health status
            var chats = await managedChatsRepository.GetAllChatsAsync(cancellationToken: cancellationToken);

            foreach (var chat in chats)
            {
                await RefreshHealthForChatAsync(chat.Identity, cancellationToken);
            }

            logger.LogDebug("Completed health check for {Count} chats", chats.Count);

            // Backfill missing chat icons (only fetches for chats without icons)
            var chatsWithoutIcons = chats.Where(c => string.IsNullOrEmpty(c.ChatIconPath)).ToList();
            if (chatsWithoutIcons.Count > 0)
            {
                logger.LogInformation("Backfilling {Count} missing chat icons", chatsWithoutIcons.Count);
                foreach (var chat in chatsWithoutIcons)
                {
                    await FetchChatIconAsync(chat, cancellationToken);
                }
            }

            // Sync linked channels for all managed chats (impersonation detection)
            // This handles: new links, changed links, and removed links
            logger.LogInformation("Syncing linked channels for {Count} managed chats", chats.Count);
            foreach (var chat in chats)
            {
                await FetchLinkedChannelAsync(chat.Identity, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to refresh health for all chats");
        }
    }

    /// <summary>
    /// Refresh a single chat (for manual UI refresh button)
    /// Includes admin list, health check, and optionally chat icon
    /// </summary>
    public async Task RefreshSingleChatAsync(
        ChatIdentity chat,
        bool includeIcon = true,
        CancellationToken cancellationToken = default)
    {
        try
        {
            logger.LogDebug("Refreshing single chat {Chat}", chat.ToLogDebug());

            // Refresh admin list
            await chatService.RefreshChatAdminsAsync(chat, cancellationToken);

            // Refresh health check
            await RefreshHealthForChatAsync(chat, cancellationToken);

            // Optionally fetch fresh chat icon
            if (includeIcon)
            {
                var chatRecord = await managedChatsRepository.GetByChatIdAsync(chat.Id, cancellationToken);
                if (chatRecord != null)
                {
                    await FetchChatIconAsync(chatRecord, cancellationToken);
                }
            }

            logger.LogDebug("Single chat refresh completed for {Chat}", chat.ToLogDebug());
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to refresh single chat {Chat}", chat.ToLogDebug());
            throw;
        }
    }

    /// <summary>
    /// Fetch and cache chat icon (profile photo)
    /// Only called on bot join or manual refresh
    /// Extracted from periodic health check to reduce API calls
    /// </summary>
    private async Task FetchChatIconAsync(
        ManagedChatRecord chat,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var iconPath = await photoService.GetChatIconAsync(chat.Identity);

            if (iconPath != null)
            {
                // Save icon path to database. Re-read the row first: UpsertAsync rewrites the whole
                // record, and the one passed in may predate this run's health check, whose answer
                // about the bot's access must not be written back over.
                var current = await managedChatsRepository.GetByChatIdAsync(chat.Identity.Id, cancellationToken);
                if (current == null)
                    return;

                await managedChatsRepository.UpsertAsync(current with { ChatIconPath = iconPath }, cancellationToken);
                logger.LogInformation("Cached chat icon for {Chat}", chat.Identity.ToLogInfo());
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to fetch chat icon for {Chat} (non-fatal)",
                chat.Identity.ToLogDebug());
            // Non-fatal - don't throw
        }
    }

    /// <summary>
    /// Validate and update cached invite link from Telegram
    /// Applies to all groups (public and private)
    /// - Public groups: Caches https://t.me/{username} link
    /// - Private groups: Fetches/caches primary invite link (only exports if not cached)
    /// </summary>
    private async Task ValidateInviteLinkAsync(Chat chat, CancellationToken cancellationToken = default)
    {
        try
        {
            // Refresh from Telegram API to validate and update if needed
            // This fetches the current primary link and only writes to DB if it changed
            var inviteLink = await chatService.RefreshInviteLinkAsync(ChatIdentity.From(chat), cancellationToken);

            if (inviteLink != null)
            {
                logger.LogDebug("Validated invite link for {Chat}", chat.ToLogDebug());
            }
            else
            {
                logger.LogWarning("Could not validate invite link for {Chat} - bot may lack admin permissions",
                    chat.ToLogDebug());
            }
        }
        catch (Exception ex)
        {
            // Non-fatal - invite link validation failure shouldn't fail health check
            logger.LogWarning(ex, "Failed to validate invite link for {Chat}", chat.ToLogDebug());
        }
    }

    /// <summary>
    /// Fetch and sync linked channel information for a managed chat.
    /// Linked channels are used for impersonation detection (comparing user names/photos against channel).
    /// Creates/updates the linked channel record if chat has one, deletes stale record if channel was unlinked.
    /// </summary>
    private async Task FetchLinkedChannelAsync(
        ChatIdentity chat,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Get chat info to check for linked channel
            var sdkChat = await chatHandler.GetChatAsync(chat.Id, cancellationToken);

            if (sdkChat.LinkedChatId.HasValue)
            {
                // Chat has a linked channel - fetch channel info
                var linkedChannelId = sdkChat.LinkedChatId.Value;

                try
                {
                    var linkedChannel = await chatHandler.GetChatAsync(linkedChannelId, cancellationToken);
                    var linkedChannelIdentity = ChatIdentity.From(linkedChannel);

                    // Fetch and save channel icon
                    string? iconPath = null;
                    try
                    {
                        iconPath = await photoService.GetChatIconAsync(linkedChannelIdentity);
                    }
                    catch (Exception iconEx)
                    {
                        logger.LogWarning(iconEx, "Failed to fetch channel icon for {Channel} (non-fatal)",
                            linkedChannelIdentity.ToLogDebug());
                    }

                    // Compute photo hash for impersonation comparison
                    byte[]? photoHash = null;
                    if (!string.IsNullOrEmpty(iconPath))
                    {
                        try
                        {
                            photoHash = await photoHashService.ComputePhotoHashAsync(iconPath);
                        }
                        catch (Exception hashEx)
                        {
                            logger.LogWarning(hashEx, "Failed to compute photo hash for {Channel} (non-fatal)",
                                linkedChannelIdentity.ToLogDebug());
                        }
                    }

                    // Upsert linked channel record
                    var record = new LinkedChannelRecord(
                        Id: 0, // DB will assign or upsert will match existing
                        ManagedChatId: chat.Id,
                        ChannelId: linkedChannelId,
                        ChannelName: linkedChannel.Title,
                        ChannelIconPath: iconPath,
                        PhotoHash: photoHash,
                        LastSynced: DateTimeOffset.UtcNow
                    );

                    await linkedChannelsRepository.UpsertAsync(record, cancellationToken);

                    logger.LogDebug(
                        "Synced linked channel {Channel} for {Chat}",
                        linkedChannelIdentity.ToLogDebug(),
                        chat.ToLogDebug());
                }
                catch (ApiRequestException apiEx) when (apiEx.ErrorCode == 403)
                {
                    logger.LogDebug(
                        "Linked channel {ChannelId} for {Chat} is inaccessible (private channel, bot not a member)",
                        linkedChannelId,
                        chat.ToLogDebug());
                }
                catch (Exception channelEx)
                {
                    logger.LogWarning(channelEx,
                        "Failed to fetch linked channel {ChannelId} for {Chat}",
                        linkedChannelId,
                        chat.ToLogDebug());
                }
            }
            else
            {
                // No linked channel - remove any stale record
                await linkedChannelsRepository.DeleteByChatIdAsync(chat.Id, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to sync linked channel for {Chat} (non-fatal)", chat.ToLogDebug());
            // Non-fatal - don't throw
        }
    }
}
