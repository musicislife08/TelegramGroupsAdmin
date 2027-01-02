using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.Models.BackgroundJobSettings;

namespace TelegramGroupsAdmin.BackgroundJobs.Constants;

/// <summary>
/// Default retry settings of the scheduled jobs. Retries are off unless a job is listed here, so a
/// job added later has none. On-demand jobs declare theirs with <see cref="Quartz.RetryPolicyAttribute"/>.
/// </summary>
public static class JobRetryDefaults
{
    /// <summary>Each wait is this many times the one before.</summary>
    public const double BackoffFactor = 2;

    /// <summary>Retries of an on-demand job.</summary>
    public const int OnDemandRetries = 3;

    /// <summary>Wait before an on-demand job's first retry (hh:mm:ss): waits of 10, 20 and 40 seconds.</summary>
    public const string OnDemandFirstDelay = "00:00:10";

    /// <summary>More retries than the other on-demand jobs: until one succeeds, the user stays banned.</summary>
    public const int TempbanExpiryRetries = 5;

    /// <summary>Wait before the first temp ban expiry retry (hh:mm:ss): waits of 1, 2, 4, 8 and 16 minutes.</summary>
    public const string TempbanExpiryFirstDelay = "00:01:00";

    /// <summary>A new instance each call, so a caller can change it.</summary>
    public static JobRetrySettings For(string jobName) => new()
    {
        Enabled = jobName is BackgroundJobNames.BlocklistSync or BackgroundJobNames.UserPhotoRefresh
    };
}
