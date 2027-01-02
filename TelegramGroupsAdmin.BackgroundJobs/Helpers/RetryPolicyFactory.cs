using Quartz;
using TelegramGroupsAdmin.Core.Models.BackgroundJobSettings;

namespace TelegramGroupsAdmin.BackgroundJobs.Helpers;

/// <summary>
/// Turns a job's retry settings into the Quartz policy for its triggers.
/// </summary>
public static class RetryPolicyFactory
{
    private const double BackoffFactor = 2;
    private const int MinRetries = 1;
    private const int MaxRetries = 10;
    private const int MinFirstDelaySeconds = 1;
    private const int MaxFirstDelaySeconds = 3600;

    /// <summary>
    /// Stored values outside the allowed ranges are clamped, so they cannot stop a job from
    /// being scheduled.
    /// </summary>
    public static RetryPolicy Create(JobRetrySettings settings) =>
        settings.Enabled
            ? RetryPolicy.Exponential(
                Math.Clamp(settings.MaxRetries, MinRetries, MaxRetries),
                TimeSpan.FromSeconds(
                    Math.Clamp(settings.FirstDelaySeconds, MinFirstDelaySeconds, MaxFirstDelaySeconds)),
                BackoffFactor,
                null)
            : RetryPolicy.None;
}
