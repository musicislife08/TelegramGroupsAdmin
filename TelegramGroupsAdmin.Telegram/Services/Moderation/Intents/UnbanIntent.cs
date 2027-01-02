namespace TelegramGroupsAdmin.Telegram.Services.Moderation;

public sealed record UnbanIntent : ModerationIntent
{
    public bool RestoreTrust { get; init; }

    /// <summary>
    /// Fail, and keep the ban on record, unless every managed chat was unbanned.
    /// </summary>
    public bool RequireAllChats { get; init; }
}
