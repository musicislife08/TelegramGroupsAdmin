using Microsoft.Extensions.Logging;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using TelegramGroupsAdmin.Configuration.Services;
using TelegramGroupsAdmin.Core.Extensions;
using TelegramGroupsAdmin.Core.Metrics;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Services;
using TelegramGroupsAdmin.Telegram.Extensions;
using TelegramGroupsAdmin.Telegram.Models;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services.Bot.Handlers;
using TelegramGroupsAdmin.Telegram.Services.Identity;

namespace TelegramGroupsAdmin.Telegram.Services.Bot;

/// <summary>
/// Service layer for Telegram chat operations.
/// Wraps IBotChatHandler with caching and database integration.
/// Scoped service - dependencies injected directly (no internal scope creation).
/// </summary>
public class BotChatService(
    IBotChatHandler chatHandler,
    IChatCache chatCache,
    IChatHealthCache healthCache,
    IConfigService configService,
    IManagedChatsRepository managedChatsRepo,
    IChatAdminsRepository chatAdminsRepo,
    ITelegramUserRepository userRepo,
    IUserIdentityService identityService,
    IUserActionsRepository userActionsRepo,
    IAdminNotificationService notificationService,
    ApiMetrics apiMetrics,
    ILogger<BotChatService> logger) : IBotChatService
{
    public async Task<ChatFullInfo> GetChatAsync(long chatId, CancellationToken ct = default)
    {
        var chat = await chatHandler.GetChatAsync(chatId, ct);
        apiMetrics.RecordTelegramApiCall("get_chat", success: true);
        return chat;
    }

    public async Task<string?> GetInviteLinkAsync(ChatIdentity chat, CancellationToken ct = default)
    {
        try
        {
            // Check database cache first (avoid Telegram API call if cached)
            var cachedLink = await configService.GetInviteLinkAsync(chat.Id, ct);
            if (cachedLink != null)
            {
                logger.LogDebug("Using cached invite link for {Chat}", chat.ToLogDebug());
                return cachedLink;
            }

            // Not cached - fetch and cache
            return await FetchAndCacheInviteLinkAsync(chat, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to get invite link for {Chat}. Bot may lack admin permissions.",
                chat.ToLogDebug());
            return null;
        }
    }

    public async Task<string?> RefreshInviteLinkAsync(ChatIdentity chat, CancellationToken ct = default)
    {
        try
        {
            logger.LogDebug("Refreshing invite link from Telegram for {Chat}", chat.ToLogDebug());
            return await FetchAndCacheInviteLinkAsync(chat, ct);
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to refresh invite link for {Chat}. Bot may lack admin permissions.",
                chat.ToLogDebug());
            return null;
        }
    }

    public async Task LeaveChatAsync(long chatId, CancellationToken ct = default)
    {
        await chatHandler.LeaveChatAsync(chatId, ct);
        apiMetrics.RecordTelegramApiCall("leave_chat", success: true);
    }

    public IReadOnlyList<ChatIdentity> GetHealthyChatIdentities()
    {
        return healthCache.GetHealthyChatIdentities();
    }

    public async Task<IReadOnlyList<ChatIdentity>> GetUndeterminedChatsAsync(
        IReadOnlyCollection<ChatIdentity> actedOnChats, CancellationToken ct = default)
    {
        var actedOnIds = actedOnChats.Select(c => c.Id).ToHashSet();
        var activeChats = await managedChatsRepo.GetActiveChatsAsync(ct);

        return activeChats
            .Select(c => c.Identity)
            .Where(c => !actedOnIds.Contains(c.Id) && IsUndetermined(healthCache.GetCachedHealth(c.Id)))
            .ToList();
    }

    /// <summary>
    /// Healthy counts too: a healthy chat that was not acted on turned healthy after the action took its list.
    /// </summary>
    private static bool IsUndetermined(ChatHealthStatus? health) =>
        health is null or { AccessOutcome: ChatAccessOutcome.NoAnswer } or { Status: ChatHealthStatusType.Healthy };

    /// <summary>
    /// Handle MyChatMember updates (bot added/removed, admin promotion/demotion)
    /// Only tracks groups/supergroups - private chats are not managed
    /// </summary>
    public async Task HandleBotMembershipUpdateAsync(ChatMemberUpdated myChatMember, CancellationToken ct = default)
    {
        try
        {
            var chat = myChatMember.Chat;

            // Skip private chats - only manage groups/supergroups
            if (chat.Type == ChatType.Private)
            {
                logger.LogDebug("Skipping MyChatMember update for private chat {Chat}", chat.ToLogDebug());
                return;
            }

            var oldStatus = myChatMember.OldChatMember.Status;
            var newStatus = myChatMember.NewChatMember.Status;
            var isAdmin = newStatus == ChatMemberStatus.Administrator;
            var isActive = isAdmin; // IsActive = has admin permissions only (not just membership)
            var isDeleted = newStatus is ChatMemberStatus.Left or ChatMemberStatus.Kicked;

            // Map Telegram ChatType to our ManagedChatType enum
            var chatType = chat.Type switch
            {
                ChatType.Private => ManagedChatType.Private,
                ChatType.Group => ManagedChatType.Group,
                ChatType.Supergroup => ManagedChatType.Supergroup,
                ChatType.Channel => ManagedChatType.Channel,
                _ => ManagedChatType.Group
            };

            // Map Telegram ChatMemberStatus to our BotChatStatus enum
            var botStatus = newStatus switch
            {
                ChatMemberStatus.Member => BotChatStatus.Member,
                ChatMemberStatus.Administrator => BotChatStatus.Administrator,
                ChatMemberStatus.Left => BotChatStatus.Left,
                ChatMemberStatus.Kicked => BotChatStatus.Kicked,
                _ => BotChatStatus.Member
            };

            var chatRecord = new ManagedChatRecord(
                Identity: ChatIdentity.From(chat),
                ChatType: chatType,
                BotStatus: botStatus,
                IsAdmin: isAdmin,
                AddedAt: DateTimeOffset.UtcNow,
                IsActive: isActive,
                IsDeleted: isDeleted,
                LastSeenAt: DateTimeOffset.UtcNow,
                SettingsJson: null,
                ChatIconPath: null
            );

            await managedChatsRepo.UpsertAsync(chatRecord, ct);

            // If this is about ANOTHER user (not the bot), update admin cache
            var affectedUser = myChatMember.NewChatMember.User;

            if (affectedUser.IsBot == false) // Admin change for a real user
            {
                var wasAdmin = oldStatus is ChatMemberStatus.Creator or ChatMemberStatus.Administrator;
                var isNowAdmin = newStatus is ChatMemberStatus.Creator or ChatMemberStatus.Administrator;

                if (wasAdmin != isNowAdmin)
                {
                    if (isNowAdmin)
                    {
                        // User promoted to admin - record the user first (chat_admins FK needs the row)
                        await ObserveChatMemberAsync(affectedUser, chat, myChatMember.Date.ToUtcOffset(), ct);

                        var isCreator = newStatus == ChatMemberStatus.Creator;
                        await chatAdminsRepo.UpsertAsync(chat.Id, affectedUser.Id, isCreator, cancellationToken: ct);
                        logger.LogInformation(
                            "✅ {User} promoted to {Role} in {Chat}",
                            affectedUser.ToLogInfo(),
                            isCreator ? "creator" : "admin",
                            chat.ToLogInfo());
                    }
                    else
                    {
                        // User demoted from admin (resolved by id: demotion does not record names)
                        var demotedUser = await identityService.ResolveAsync(affectedUser.Id, ct);
                        await chatAdminsRepo.DeactivateAsync(ChatIdentity.From(chat), demotedUser, ct);
                        logger.LogInformation(
                            "❌ {User} demoted from admin in {Chat}",
                            affectedUser.ToLogInfo(),
                            chat.ToLogInfo());
                    }
                }
            }

            // If bot was just promoted to admin, refresh admin cache for this chat immediately
            var botWasAdmin = oldStatus == ChatMemberStatus.Administrator;
            var botIsNowAdmin = newStatus == ChatMemberStatus.Administrator;

            if (!botWasAdmin && botIsNowAdmin)
            {
                logger.LogInformation(
                    "🎉 Bot promoted to admin in {Chat}, refreshing admin cache immediately",
                    chat.ToLogInfo());

                // Refresh admin cache immediately instead of waiting for periodic health check (30min)
                await RefreshChatAdminsAsync(ChatIdentity.From(chat), ct);
            }

            if (isActive)
            {
                // Cache SDK Chat when bot joins/is promoted
                chatCache.UpdateChat(chat);

                logger.LogInformation(
                    "✅ Bot added to {ChatType} {Chat} as {Status}",
                    chat.Type,
                    chat.ToLogInfo(),
                    newStatus);
            }
            else if (isDeleted)
            {
                // Remove from cache when bot is kicked/left
                chatCache.RemoveChat(chat.Id);

                logger.LogWarning(
                    "❌ Bot removed from {Chat} - status: {Status}",
                    chat.ToLogDebug(),
                    newStatus);
            }
            else
            {
                // Bot demoted but still in chat - keep cache updated
                chatCache.UpdateChat(chat);

                logger.LogWarning(
                    "⚠️ Bot demoted in {Chat} - status: {Status}",
                    chat.ToLogDebug(),
                    newStatus);
            }

            // Note: Health refresh is triggered by UpdateRouter after this method returns
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Error handling MyChatMember update for {Chat}",
                myChatMember.Chat.ToLogDebug());
        }
    }

    /// <summary>
    /// Handle ChatMember updates for admin promotion/demotion (instant permission updates)
    /// Called when any user (not just bot) is promoted/demoted in a managed chat
    /// </summary>
    public async Task HandleAdminStatusChangeAsync(ChatMemberUpdated chatMemberUpdate, CancellationToken ct = default)
    {
        try
        {
            var chat = chatMemberUpdate.Chat;
            var user = chatMemberUpdate.NewChatMember.User;
            var oldStatus = chatMemberUpdate.OldChatMember.Status;
            var newStatus = chatMemberUpdate.NewChatMember.Status;

            // Skip if status didn't involve admin permissions
            var wasAdmin = oldStatus is ChatMemberStatus.Administrator or ChatMemberStatus.Creator;
            var isNowAdmin = newStatus is ChatMemberStatus.Administrator or ChatMemberStatus.Creator;

            if (wasAdmin == isNowAdmin)
            {
                // No admin status change (e.g., just permissions updated, or regular member change)
                return;
            }

            if (isNowAdmin)
            {
                // User promoted to admin - record the user first (chat_admins FK needs the row)
                var promotedUser = await ObserveChatMemberAsync(user, chat, chatMemberUpdate.Date.ToUtcOffset(), ct);

                var isCreator = newStatus == ChatMemberStatus.Creator;
                await chatAdminsRepo.UpsertAsync(chat.Id, user.Id, isCreator, ct);

                logger.LogInformation(
                    "⬆️ INSTANT: {User} promoted to {Role} in {Chat}",
                    user.ToLogInfo(),
                    isCreator ? "creator" : "admin",
                    chat.ToLogInfo());

                // AUTO-TRUST: Trust admins globally to prevent spam detection and cross-chat bans
                try
                {
                    var trustAction = new UserActionRecord(
                        Id: 0,
                        UserId: user.Id,
                        ActionType: UserActionType.Trust,
                        MessageId: null,
                        ChatId: null,
                        IssuedBy: Actor.AutoTrust,
                        IssuedAt: DateTimeOffset.UtcNow,
                        ExpiresAt: null,
                        Reason: $"Admin in {ChatIdentity.From(chat).ToLogInfo()}"
                    );

                    await userActionsRepo.InsertAsync(trustAction, ct);
                    await userRepo.TrustUserAsync(user.Id, ct);

                    logger.LogInformation(
                        "Auto-trusted {User} - admin in {Chat}",
                        user.ToLogInfo(),
                        chat.ToLogInfo());
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to auto-trust admin {User} in {Chat}",
                        user.ToLogDebug(),
                        chat.ToLogDebug());
                }

                // Phase 5.2: Notify admins about admin promotion
                _ = notificationService.SendAdminChangedAsync(
                    chat: ChatIdentity.From(chat),
                    user: promotedUser,
                    promoted: true,
                    isCreator: isCreator,
                    ct: ct);
            }
            else
            {
                // User demoted from admin (resolved by id: demotion does not record names)
                var demotedUser = await identityService.ResolveAsync(user.Id, ct);
                await chatAdminsRepo.DeactivateAsync(ChatIdentity.From(chat), demotedUser, ct);

                logger.LogInformation(
                    "⬇️ INSTANT: {User} demoted from admin in {Chat}",
                    user.ToLogInfo(),
                    chat.ToLogInfo());

                // Phase 5.2: Notify admins about admin demotion
                _ = notificationService.SendAdminChangedAsync(
                    chat: ChatIdentity.From(chat),
                    user: demotedUser,
                    promoted: false,
                    isCreator: false,
                    ct: ct);
            }
        }
        catch (Exception ex)
        {
            var u = chatMemberUpdate.NewChatMember.User;
            var c = chatMemberUpdate.Chat;
            logger.LogError(ex, "Failed to handle admin status change for {User} in {Chat}",
                u.ToLogDebug(),
                c.ToLogDebug());
        }
    }

    /// <summary>
    /// Handle Group → Supergroup migration
    /// When a Group is upgraded to Supergroup (e.g., granting admin), Telegram:
    /// 1. Creates a new Supergroup with different chat ID
    /// 2. Old Group becomes inaccessible (invalid chat ID)
    /// We delete the old chat record and its cached health since the ID is now invalid
    /// </summary>
    public async Task HandleChatMigrationAsync(long oldChatId, long newChatId, CancellationToken ct = default)
    {
        try
        {
            // Full health checks skip a deleted chat, so a healthy entry would stay until a restart and
            // every temp ban expiry would fail on the dead chat ID
            healthCache.RemoveHealth(oldChatId);

            // Delete old chat record (the old chat ID is now invalid)
            var oldChat = await managedChatsRepo.GetByChatIdAsync(oldChatId, ct);
            if (oldChat != null)
            {
                await managedChatsRepo.DeleteAsync(oldChatId, ct);

                logger.LogInformation(
                    "Deleted old Group {OldChatId} record (migrated to Supergroup {NewChatId})",
                    oldChatId,
                    newChatId);
            }

            // The new Supergroup will be added automatically via HandleBotMembershipUpdateAsync
            logger.LogInformation(
                "Chat migration handled: {OldChatId} → {NewChatId}. New chat will be added automatically.",
                oldChatId,
                newChatId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Failed to handle chat migration from {OldChatId} to {NewChatId}",
                oldChatId,
                newChatId);
        }
    }

    /// <summary>
    /// Refresh admin list for a specific chat from Telegram API.
    /// Updates chat_admins table and auto-trusts new admins.
    /// </summary>
    public async Task RefreshChatAdminsAsync(ChatIdentity chat, CancellationToken ct = default)
    {
        try
        {
            // Check if this is a group chat (only groups/supergroups have administrators)
            var sdkChat = await chatHandler.GetChatAsync(chat.Id, ct);
            apiMetrics.RecordTelegramApiCall("get_chat", success: true);
            if (sdkChat.Type != ChatType.Group && sdkChat.Type != ChatType.Supergroup)
            {
                logger.LogDebug("Skipping admin refresh for non-group chat {Chat} (type: {Type})",
                    chat.ToLogDebug(), sdkChat.Type);
                return;
            }

            // Get all administrators from Telegram
            var admins = await chatHandler.GetChatAdministratorsAsync(chat.Id, ct);
            apiMetrics.RecordTelegramApiCall("get_chat_administrators", success: true);

            // Get current admin IDs from Telegram
            var currentAdminIds = admins.Select(a => a.User.Id).ToHashSet();

            // Get cached admins from database
            var cachedAdmins = await chatAdminsRepo.GetChatAdminsAsync(chat.Id, ct);
            var cachedAdminIds = cachedAdmins.Select(a => a.User.Id).ToHashSet();

            // Find demoted admins (in cache but not in current list)
            var demotedAdminIds = cachedAdminIds.Except(currentAdminIds).ToList();

            // Deactivate demoted admins
            foreach (var demotedId in demotedAdminIds)
            {
                var demotedAdmin = cachedAdmins.First(a => a.User.Id == demotedId);
                await chatAdminsRepo.DeactivateAsync(chat, demotedAdmin.User, ct);
                logger.LogInformation(
                    "{Admin} demoted in {Chat}",
                    demotedAdmin.User.ToLogInfo(),
                    chat.ToLogInfo());
            }

            // Upsert current admins (add new, update existing)
            var adminNames = new List<string>();

            foreach (var admin in admins)
            {
                // Record the admin first (chat_admins FK needs the row). getChatAdministrators
                // carries no date, so the names are as of now. No rescan: admins are trusted.
                var adminUser = await ObserveChatMemberAsync(admin.User, chat, DateTimeOffset.UtcNow, ct);

                var isCreator = admin.Status == ChatMemberStatus.Creator;
                var wasNew = !cachedAdminIds.Contains(admin.User.Id);
                var needsTrust = !await userRepo.IsTrustedAsync(admin.User.Id, ct);

                await chatAdminsRepo.UpsertAsync(chat.Id, admin.User.Id, isCreator, ct);

                adminNames.Add(admin.User.ToLogInfo() + (isCreator ? " (creator)" : ""));

                if (wasNew || needsTrust)
                {
                    if (wasNew)
                    {
                        logger.LogInformation(
                            "New admin {Admin} promoted in {Chat}",
                            adminUser.ToLogInfo(),
                            chat.ToLogInfo());
                    }

                    // AUTO-TRUST: Trust admins globally (newly discovered, or reconciling one
                    // that was never back-filled - e.g. promoted before this feature existed,
                    // or whose one-shot trust write previously failed).
                    if (needsTrust)
                    {
                        try
                        {
                            var trustAction = new UserActionRecord(
                                Id: 0,
                                UserId: admin.User.Id,
                                ActionType: UserActionType.Trust,
                                MessageId: null,
                                ChatId: null,
                                IssuedBy: Actor.AutoTrust,
                                IssuedAt: DateTimeOffset.UtcNow,
                                ExpiresAt: null,
                                Reason: $"Admin in {chat.ToLogInfo()}"
                            );

                            await userActionsRepo.InsertAsync(trustAction, ct);
                            await userRepo.TrustUserAsync(admin.User.Id, ct);

                            logger.LogInformation(
                                "Auto-trusted {User} - admin in {Chat}",
                                adminUser.ToLogInfo(),
                                chat.ToLogInfo());
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Failed to auto-trust admin {User} in {Chat}",
                                adminUser.ToLogDebug(),
                                chat.ToLogDebug());
                        }
                    }
                }
            }

            logger.LogDebug(
                "Synced {Count} admins for {Chat}: {Admins}",
                admins.Length,
                chat.ToLogDebug(),
                string.Join(", ", adminNames));
        }
        catch (Exception ex)
        {
            apiMetrics.RecordTelegramApiCall("get_chat_administrators", success: false);
            apiMetrics.RecordTelegramApiError(ex is ApiRequestException apiEx ? apiEx.ErrorCode.ToString() : ex.GetType().Name);
            logger.LogWarning(ex, "Failed to refresh admins for {Chat}", chat.ToLogDebug());
            throw; // Re-throw so caller can track failures
        }
    }

    /// <summary>
    /// Records a chat member's names from a chat-member update or getChatAdministrators result.
    /// Never rescans: this runs only for admins, who are trusted.
    /// </summary>
    private Task<UserIdentity> ObserveChatMemberAsync(User user, Chat chat, DateTimeOffset seenAt, CancellationToken ct) =>
        ObserveChatMemberAsync(user, ChatIdentity.From(chat), seenAt, ct);

    private Task<UserIdentity> ObserveChatMemberAsync(User user, ChatIdentity chat, DateTimeOffset seenAt, CancellationToken ct) =>
        identityService.ObserveAsync(
            new ObservedUser(user.Id, user.FirstName, user.LastName, user.Username, user.IsBot,
                ObservationSource.ChatMember, seenAt),
            new ProfileChangeContext(chat),
            ct);

    /// <summary>
    /// Refresh admin cache for all active managed chats.
    /// Called on startup to warm the admin cache.
    /// </summary>
    public async Task RefreshAllChatAdminsAsync(CancellationToken ct = default)
    {
        try
        {
            var managedChats = await managedChatsRepo.GetActiveChatsAsync(ct);

            logger.LogInformation("Refreshing admin cache for {Count} managed chats", managedChats.Count);

            var refreshedCount = 0;
            foreach (var chat in managedChats)
            {
                try
                {
                    await RefreshChatAdminsAsync(chat.Identity, ct);
                    refreshedCount++;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to refresh admin cache for {Chat}",
                        chat.Identity.ToLogDebug());
                }
            }

            logger.LogInformation("✅ Admin cache refreshed for {Count}/{Total} chats", refreshedCount, managedChats.Count);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to refresh admin cache on startup");
        }
    }

    /// <summary>
    /// Fetch current invite link from Telegram API and cache in database.
    /// Only updates cache if link has changed (reduces unnecessary writes).
    /// </summary>
    private async Task<string?> FetchAndCacheInviteLinkAsync(ChatIdentity chat, CancellationToken ct)
    {
        var sdkChat = await chatHandler.GetChatAsync(chat.Id, ct);
        apiMetrics.RecordTelegramApiCall("get_chat", success: true);
        string? currentLink;

        // Public group - use username link (e.g., https://t.me/groupname)
        if (!string.IsNullOrEmpty(sdkChat.Username))
        {
            currentLink = $"https://t.me/{sdkChat.Username}";
            logger.LogDebug("Got public invite link for {Chat}: {Link}",
                chat.ToLogDebug(), currentLink);

            // Cache public group link too (username could change)
            var cachedLink = await configService.GetInviteLinkAsync(chat.Id, ct);
            if (cachedLink != currentLink)
            {
                await configService.SaveInviteLinkAsync(chat, currentLink, Actor.BotChatService, ct);
                logger.LogDebug("Cached public invite link for {Chat}", chat.ToLogDebug());
            }

            return currentLink;
        }

        // Private group - check if we already have a cached link
        // ExportChatInviteLink GENERATES a new link (revokes old), so we must avoid calling it
        var cachedLinkPrivate = await configService.GetInviteLinkAsync(chat.Id, ct);

        if (cachedLinkPrivate != null)
        {
            // Use cached link - don't call ExportChatInviteLink (it would revoke this one)
            logger.LogDebug("Using existing cached invite link for private {Chat}", chat.ToLogDebug());
            return cachedLinkPrivate;
        }

        // No cached link - export the primary link (this WILL revoke any previous primary link)
        // This should only happen on first setup
        currentLink = await chatHandler.ExportChatInviteLinkAsync(chat.Id, ct);
        apiMetrics.RecordTelegramApiCall("export_chat_invite_link", success: true);
        logger.LogWarning(
            "Exported PRIMARY invite link for private {Chat} - this revokes previous primary link! Link: {Link}",
            chat.ToLogDebug(),
            currentLink);

        // Cache it so we never call ExportChatInviteLink again for this chat
        await configService.SaveInviteLinkAsync(chat, currentLink, Actor.BotChatService, ct);
        return currentLink;
    }

}
