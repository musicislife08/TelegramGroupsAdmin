using Quartz;
using TelegramGroupsAdmin.Core.Models.BackgroundJobSettings;

namespace TelegramGroupsAdmin.BackgroundJobs.Helpers;

/// <summary>
/// Turns a job's retry settings into the Quartz policy for its triggers.
/// </summary>
public static class RetryPolicyFactory
{
    private const double BackoffFactor = 2;

    public static RetryPolicy Create(JobRetrySettings settings) =>
        settings.Enabled
            ? RetryPolicy.Exponential(
                settings.MaxRetries, TimeSpan.FromSeconds(settings.FirstDelaySeconds), BackoffFactor, null)
            : RetryPolicy.None;
}
