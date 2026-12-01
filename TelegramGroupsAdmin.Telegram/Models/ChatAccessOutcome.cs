namespace TelegramGroupsAdmin.Telegram.Models;

/// <summary>
/// What one chat health check learned about the bot's access to a chat. A chat's active flag
/// follows this and nothing else: only a definite answer from Telegram may change it.
/// </summary>
public enum ChatAccessOutcome
{
    /// <summary>
    /// Telegram gave no definite answer (timeout, transport error, rate limit, server error, or any
    /// unrecognised failure). The active flag is left exactly as it was.
    /// </summary>
    NoAnswer = 0,

    /// <summary>Telegram reported the bot as an administrator of the chat. The chat is active.</summary>
    BotIsAdmin = 1,

    /// <summary>
    /// Telegram definitely said the bot is not an administrator, or cannot reach the chat at all
    /// (kicked, not a member, chat not found). The chat is inactive.
    /// </summary>
    NoAccess = 2,

    /// <summary>The chat is a private chat; health checks and the active flag do not apply.</summary>
    NotApplicable = 3
}
