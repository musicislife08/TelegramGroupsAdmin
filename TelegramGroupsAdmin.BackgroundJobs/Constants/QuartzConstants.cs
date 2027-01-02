namespace TelegramGroupsAdmin.BackgroundJobs.Constants;

/// <summary>
/// Constants for Quartz.NET configuration.
/// </summary>
public static class QuartzConstants
{
    /// <summary>
    /// Scheduler name that Quartz stores on every row. It only sees rows under its own name, so
    /// changing this leaves an existing install with an empty schedule.
    /// </summary>
    public const string SchedulerName = "QuartzScheduler";

    /// <summary>
    /// Maximum number of concurrent jobs in the Quartz.NET thread pool.
    /// </summary>
    public const int MaxConcurrency = 4;
}
