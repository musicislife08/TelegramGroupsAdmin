namespace TelegramGroupsAdmin.Telegram.Services.Moderation;

public sealed record UnbanIntent : ModerationIntent
{
    public bool RestoreTrust { get; init; }

    /// <summary>
    /// Fail, and keep the ban on record, if any healthy chat could not be unbanned or there are no
    /// healthy chats. Deleted accounts do not count as a failure.
    /// </summary>
    public bool RequireAllChats { get; init; }
}
