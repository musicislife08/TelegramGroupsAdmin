namespace TelegramGroupsAdmin.Telegram.Services.Moderation;

public sealed record UnbanIntent : ModerationIntent
{
    public bool RestoreTrust { get; init; }

    /// <summary>
    /// Fail, and keep the ban on record, if any chat could not be unbanned, an active chat was missed
    /// because its health is not known, or there are no healthy chats. Deleted accounts and basic
    /// groups, which have no ban to lift, do not count as a failure.
    /// </summary>
    public bool RequireAllChats { get; init; }

    /// <summary>
    /// When set, clear the ban on record only if it is still the temp ban with this end date. A ban
    /// issued in the meantime is kept, and the result has <see cref="ModerationResult.BanReplaced"/> set.
    /// </summary>
    public DateTimeOffset? OnlyIfBanEndsAt { get; init; }
}
