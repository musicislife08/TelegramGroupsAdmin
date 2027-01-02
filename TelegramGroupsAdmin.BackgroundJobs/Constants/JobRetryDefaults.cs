using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.Models.BackgroundJobSettings;

namespace TelegramGroupsAdmin.BackgroundJobs.Constants;

/// <summary>
/// Default retry settings of the scheduled jobs. Retries are off unless a job is listed here, so a
/// job added later has none. On-demand jobs declare theirs with <see cref="Quartz.RetryPolicyAttribute"/>.
/// </summary>
public static class JobRetryDefaults
{
    /// <summary>A new instance each call, so a caller can change it.</summary>
    public static JobRetrySettings For(string jobName) => new()
    {
        Enabled = jobName is BackgroundJobNames.BlocklistSync or BackgroundJobNames.UserPhotoRefresh
    };
}
