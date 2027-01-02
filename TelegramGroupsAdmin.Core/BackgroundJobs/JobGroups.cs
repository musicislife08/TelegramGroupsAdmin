namespace TelegramGroupsAdmin.Core.BackgroundJobs;

/// <summary>
/// Quartz job and trigger group names.
/// </summary>
public static class JobGroups
{
    /// <summary>
    /// One-time jobs queued on demand. Their names are job ids or deduplication keys,
    /// not <see cref="BackgroundJobNames"/> entries.
    /// </summary>
    public const string AdHoc = "AdHoc";
}
