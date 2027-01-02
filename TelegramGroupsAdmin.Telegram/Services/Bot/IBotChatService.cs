using Telegram.Bot.Types;
using TelegramGroupsAdmin.Core.Models;

namespace TelegramGroupsAdmin.Telegram.Services.Bot;

/// <summary>
/// Service layer for Telegram chat operations.
/// Orchestrates IBotChatHandler with caching and database integration.
/// Application code should use this, not IBotChatHandler directly.
/// </summary>
public interface IBotChatService
{
    /// <summary>Get information about a chat.</summary>
    Task<ChatFullInfo> GetChatAsync(long chatId, CancellationToken ct = default);

    /// <summary>
    /// Get invite link for a chat (from cache or Telegram API).
    /// For public groups, returns t.me/username.
    /// For private groups, returns cached link or exports primary link on first call.
    /// </summary>
    Task<string?> GetInviteLinkAsync(ChatIdentity chat, CancellationToken ct = default);

    /// <summary>
    /// Refresh invite link from Telegram API and update cache.
    /// For public groups, checks if username changed.
    /// For private groups, returns cached link (doesn't revoke).
    /// </summary>
    Task<string?> RefreshInviteLinkAsync(ChatIdentity chat, CancellationToken ct = default);

    /// <summary>
    /// Leave a chat (group, supergroup, or channel).
    /// </summary>
    Task LeaveChatAsync(long chatId, CancellationToken ct = default);

    /// <summary>
    /// Get identities of all active managed chats where the bot has confirmed permissions.
    /// Used by moderation services for cross-chat operations.
    /// </summary>
    IReadOnlyList<ChatIdentity> GetHealthyChatIdentities();

    /// <summary>
    /// Get the active managed chats an action missed for a reason that may pass: they are not in
    /// <paramref name="actedOnChats"/>, and no health check has yet given a definite answer that the bot
    /// cannot act there. Chats where the bot has no access, or lacks a permission, are left out.
    /// </summary>
    /// <param name="actedOnChats">The healthy chats the action was attempted in.</param>
    Task<IReadOnlyList<ChatIdentity>> GetUndeterminedChatsAsync(
        IReadOnlyCollection<ChatIdentity> actedOnChats, CancellationToken ct = default);

    /// <summary>
    /// Handle MyChatMember updates (bot added/removed, admin promotion/demotion).
    /// Only tracks groups/supergroups - private chats are not managed.
    /// </summary>
    Task HandleBotMembershipUpdateAsync(ChatMemberUpdated myChatMember, CancellationToken ct = default);

    /// <summary>
    /// Handle ChatMember updates for admin promotion/demotion (instant permission updates).
    /// Called when any user (not just bot) is promoted/demoted in a managed chat.
    /// </summary>
    Task HandleAdminStatusChangeAsync(ChatMemberUpdated chatMemberUpdate, CancellationToken ct = default);

    /// <summary>
    /// Handle Group to Supergroup migration.
    /// When a Group is upgraded to Supergroup, Telegram creates a new chat ID.
    /// </summary>
    Task HandleChatMigrationAsync(long oldChatId, long newChatId, CancellationToken ct = default);

    /// <summary>
    /// Refresh admin list for a specific chat from Telegram API.
    /// Updates chat_admins table and auto-trusts new admins.
    /// </summary>
    Task RefreshChatAdminsAsync(ChatIdentity chat, CancellationToken ct = default);

    /// <summary>
    /// Refresh admin cache for all active managed chats.
    /// Called on startup to warm the admin cache.
    /// </summary>
    Task RefreshAllChatAdminsAsync(CancellationToken ct = default);
}
