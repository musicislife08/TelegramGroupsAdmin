using Quartz;
using TelegramGroupsAdmin.Core.Models.BackgroundJobSettings;

namespace TelegramGroupsAdmin.BackgroundJobs.Helpers;

/// <summary>
/// Turns a job's retry settings into the Quartz policy for its triggers.
/// </summary>
public static class RetryPolicyFactory
{
    private const double BackoffFactor = 2;

    /// <summary>
    /// Stored values outside the allowed ranges are clamped, so they cannot stop a job from
    /// being scheduled.
    /// </summary>
    public static RetryPolicy Create(JobRetrySettings settings) =>
        settings.Enabled
            ? RetryPolicy.Exponential(
                Math.Clamp(settings.MaxRetries, JobRetrySettings.MinRetries, JobRetrySettings.MaxAllowedRetries),
                TimeSpan.FromSeconds(
                    Math.Clamp(settings.FirstDelaySeconds,
                        JobRetrySettings.MinFirstDelaySeconds, JobRetrySettings.MaxFirstDelaySeconds)),
                BackoffFactor,
                null)
            : RetryPolicy.None;
}
