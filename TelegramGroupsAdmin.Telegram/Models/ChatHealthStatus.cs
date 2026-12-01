using TelegramGroupsAdmin.Core.Models;

namespace TelegramGroupsAdmin.Telegram.Models;

/// <summary>
/// Health status for a chat (health-related info only, no chat metadata)
/// </summary>
public class ChatHealthStatus
{
    public required ChatIdentity Chat { get; set; }
    public bool IsReachable { get; set; }
    public string BotStatus { get; set; } = "Unknown";
    public bool IsAdmin { get; set; }
    public bool CanDeleteMessages { get; set; }
    public bool CanRestrictMembers { get; set; }
    public bool CanPromoteMembers { get; set; }
    public bool CanInviteUsers { get; set; }
    public int AdminCount { get; set; }
    public ChatHealthStatusType Status { get; set; } = ChatHealthStatusType.Unknown;
    public List<string> Warnings { get; set; } = [];

    /// <summary>What this check learned about the bot's access; drives the chat's active flag.</summary>
    public ChatAccessOutcome AccessOutcome { get; set; } = ChatAccessOutcome.NoAnswer;
}
