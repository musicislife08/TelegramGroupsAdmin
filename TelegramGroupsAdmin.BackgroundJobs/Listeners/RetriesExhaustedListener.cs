using Microsoft.Extensions.Logging;
using Quartz;

namespace TelegramGroupsAdmin.BackgroundJobs.Listeners;

/// <summary>
/// Logs an error when a job with retries fails for the last time. Quartz itself logs that only as information.
/// </summary>
public class RetriesExhaustedListener(ILogger<RetriesExhaustedListener> logger) : ITriggerListener
{
    public ValueTask TriggerRetriesExhausted(
        ITrigger trigger,
        IJobExecutionContext context,
        JobExecutionException exception,
        CancellationToken cancellationToken = default)
    {
        logger.LogError(
            exception,
            "Job {JobName} failed after {RetryCount} retries, giving up",
            context.JobDetail.Key.Name,
            context.RetryAttempt);
        return ValueTask.CompletedTask;
    }
}
