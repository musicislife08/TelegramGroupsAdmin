namespace TelegramGroupsAdmin.Telegram.Models;

/// <summary>A stored temporary ban and when it ends (past or future).</summary>
public sealed record TempBan(long TelegramUserId, DateTimeOffset ExpiresAt);
