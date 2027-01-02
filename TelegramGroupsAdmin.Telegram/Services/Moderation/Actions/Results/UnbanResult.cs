namespace TelegramGroupsAdmin.Telegram.Services.Moderation.Actions.Results;

/// <summary>
/// Result of an unban action.
/// </summary>
/// <param name="Success">Whether the unban succeeded in at least one chat.</param>
/// <param name="ChatsAffected">Number of chats where unban succeeded.</param>
/// <param name="ChatsFailed">Number of chats where unban failed.</param>
/// <param name="ErrorMessage">Error message if the action failed completely.</param>
/// <param name="BanReplaced">The record no longer held the ban to lift, so it was left as it is.</param>
public record UnbanResult(
    bool Success,
    int ChatsAffected,
    int ChatsFailed,
    string? ErrorMessage = null,
    bool BanReplaced = false)
{
    /// <summary>
    /// Create a successful unban result.
    /// </summary>
    public static UnbanResult Succeeded(int chatsAffected, int chatsFailed = 0) =>
        new(true, chatsAffected, chatsFailed);

    /// <summary>
    /// Create a result for an unban that left the record alone, because it no longer held the ban to lift.
    /// </summary>
    public static UnbanResult KeptReplacedBan(int chatsAffected, int chatsFailed) =>
        new(true, chatsAffected, chatsFailed, BanReplaced: true);

    /// <summary>
    /// Create a failed unban result.
    /// </summary>
    public static UnbanResult Failed(string errorMessage) =>
        new(false, 0, 0, errorMessage);
}
