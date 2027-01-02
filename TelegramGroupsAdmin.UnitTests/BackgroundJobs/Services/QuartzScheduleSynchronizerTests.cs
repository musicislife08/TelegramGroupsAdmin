using HumanCron;
using HumanCron.Quartz.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Services;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Models.BackgroundJobSettings;
using TelegramGroupsAdmin.UnitTests.TestHelpers;

namespace TelegramGroupsAdmin.UnitTests.BackgroundJobs.Services;

/// <summary>
/// Orphan cleanup of queued on-demand jobs: they are removed only when their job class no longer
/// exists. Any other failure to load them keeps them. Also the retry policy that scheduled
/// triggers get, run on a real scheduler with an in-memory store.
/// </summary>
[TestFixture]
public class QuartzScheduleSynchronizerTests
{
    private const string Schedule = "every week on sunday at 3am";

    private static readonly JobKey QueuedKey = new("Gone_1", "AdHoc");

    private IScheduler _scheduler = null!;
    private CapturingLogger<QuartzScheduleSynchronizer> _logger = null!;
    private QuartzScheduleSynchronizer _synchronizer = null!;

    [SetUp]
    public void SetUp()
    {
        _scheduler = Substitute.For<IScheduler>();
        GivenStoredJob(QueuedKey);

        var jobConfigService = Substitute.For<IBackgroundJobConfigService>();
        jobConfigService
            .GetAllJobsAsync(Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, BackgroundJobConfig>());

        _logger = new CapturingLogger<QuartzScheduleSynchronizer>();
        _synchronizer = new QuartzScheduleSynchronizer(
            _logger,
            jobConfigService,
            Substitute.For<IQuartzScheduleConverter>());
    }

    [TearDown]
    public async Task TearDown() => await _scheduler.DisposeAsync();

    [TestCase("TelegramGroupsAdmin.BackgroundJobs.Jobs.GoneJob, TelegramGroupsAdmin.BackgroundJobs")]
    [TestCase("Gone.Job, GoneAssembly")]
    public async Task SyncAsync_RemovesQueuedJob_WhoseClassIsGone(string storedClassName)
    {
        GivenJobStoredWithClass(storedClassName);

        await _synchronizer.SyncAsync(_scheduler, CancellationToken.None);

        await _scheduler.Received(1).DeleteJob(QueuedKey, Arg.Any<CancellationToken>());
        AssertRemovalLogged("Gone_1", "job type no longer exists");
    }

    [Test]
    public async Task SyncAsync_RemovesJobOutsideAdHoc_WhoseNameIsNotRegistered()
    {
        var unregistered = new JobKey("RenamedJob");
        GivenStoredJob(unregistered);

        await _synchronizer.SyncAsync(_scheduler, CancellationToken.None);

        await _scheduler.Received(1).DeleteJob(unregistered, Arg.Any<CancellationToken>());
        AssertRemovalLogged("RenamedJob", "job name no longer registered");
    }

    [Test]
    public async Task SyncAsync_KeepsQueuedJob_WhoseClassCannotBeLoadedForAnotherReason()
    {
        // The malformed version makes the runtime fail the load instead of finding nothing.
        GivenJobStoredWithClass("Any.Job, TelegramGroupsAdmin.BackgroundJobs, Version=x");

        await _synchronizer.SyncAsync(_scheduler, CancellationToken.None);

        await _scheduler.DidNotReceive().DeleteJob(Arg.Any<JobKey>(), Arg.Any<CancellationToken>());
    }

    // Quartz wraps a TypeLoadException when the job's data, not its class, cannot be read.
    [TestCase(typeof(TimeoutException))]
    [TestCase(typeof(TypeLoadException))]
    public async Task SyncAsync_KeepsQueuedJob_WhenReadingItFails(Type cause)
    {
        _scheduler
            .GetJobDetail(QueuedKey, Arg.Any<CancellationToken>())
            .ThrowsAsync(new JobPersistenceException("x", (Exception)Activator.CreateInstance(cause)!));

        await _synchronizer.SyncAsync(_scheduler, CancellationToken.None);

        await _scheduler.DidNotReceive().DeleteJob(Arg.Any<JobKey>(), Arg.Any<CancellationToken>());
    }

    [TestCase(BackgroundJobNames.BlocklistSync, 3)]
    [TestCase(BackgroundJobNames.DataCleanup, 0)]
    public async Task SyncAsync_NewTrigger_GetsTheJobsPolicy(string jobName, int expectedRetries)
    {
        await using var factory = await CreateSchedulerWithJobAsync(jobName);
        var scheduler = await factory.GetScheduler();

        await CreateSynchronizerFor(jobName).SyncAsync(scheduler, CancellationToken.None);

        // RetryPolicy.None is the one policy without attempts; no policy at all would be null.
        var trigger = await scheduler.GetTrigger(ScheduledTriggerKey(jobName));
        Assert.That(trigger?.RetryPolicy?.MaxAttempts, Is.EqualTo(expectedRetries));
    }

    // The second setting is outside the allowed range; the job must still be scheduled.
    [TestCase(5, 5)]
    [TestCase(0, 1)]
    public async Task SyncAsync_NewTrigger_GetsTheStoredSetting(int storedRetries, int expectedRetries)
    {
        const string jobName = BackgroundJobNames.DataCleanup;
        await using var factory = await CreateSchedulerWithJobAsync(jobName);
        var scheduler = await factory.GetScheduler();
        var synchronizer = CreateSynchronizerFor(
            jobName, new JobRetrySettings { Enabled = true, MaxRetries = storedRetries });

        await synchronizer.SyncAsync(scheduler, CancellationToken.None);

        var trigger = await scheduler.GetTrigger(ScheduledTriggerKey(jobName));
        Assert.That(trigger?.RetryPolicy?.MaxAttempts, Is.EqualTo(expectedRetries));
    }

    [Test]
    public async Task SyncAsync_StoredTriggerWithSameSchedule_GetsThePolicyAndKeepsItsNextRun()
    {
        const string jobName = BackgroundJobNames.BlocklistSync;
        await using var factory = await CreateSchedulerWithJobAsync(jobName);
        var scheduler = await factory.GetScheduler();

        // Starts later than the schedule's first run, so a recreated trigger would run earlier.
        await scheduler.ScheduleJob(TriggerBuilder.Create()
            .WithIdentity(ScheduledTriggerKey(jobName))
            .ForJob(jobName)
            .StartAt(DateTimeOffset.UtcNow.AddDays(30))
            .WithCronSchedule("0 0 3 ? * SUN", cron => cron.WithMisfireInstruction(CronTriggerMisfireInstruction.DoNothing))
            .UsingJobData("NaturalLanguageSchedule", Schedule)
            .Build());
        var stored = await scheduler.GetTrigger(ScheduledTriggerKey(jobName));

        await CreateSynchronizerFor(jobName).SyncAsync(scheduler, CancellationToken.None);

        var synced = await scheduler.GetTrigger(ScheduledTriggerKey(jobName));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(stored!.RetryPolicy, Is.Null);
            Assert.That(synced!.RetryPolicy?.MaxAttempts, Is.EqualTo(3));
            Assert.That(synced.NextFireTimeUtc, Is.EqualTo(stored.NextFireTimeUtc));
            Assert.That(synced.MisfireInstructionCode, Is.EqualTo(stored.MisfireInstructionCode));
        }
    }

    private void AssertRemovalLogged(string jobName, string reason)
    {
        var warning = _logger.Entries.Single(e => e.Level == LogLevel.Warning);
        Assert.That(warning.Message, Does.Contain(jobName).And.Contain(reason));
    }

    private void GivenStoredJob(JobKey key) =>
        _scheduler
            .QueryJobs(Arg.Any<JobQuery>(), Arg.Any<CancellationToken>())
            .Returns(new PagedResult<JobHeader>(
                [new JobHeader(key, null, "Any.Job, Any", false, false, false, false)], HasMore: false));

    private void GivenJobStoredWithClass(string storedClassName) =>
        _scheduler
            .GetJobDetail(QueuedKey, Arg.Any<CancellationToken>())
            .Returns(JobBuilder.Create().OfType((JobType)storedClassName).WithIdentity(QueuedKey).Build());

    private static TriggerKey ScheduledTriggerKey(string jobName) => new($"{jobName}_Trigger", "ScheduledJobs");

    private static async Task<StandaloneSchedulerFactory> CreateSchedulerWithJobAsync(string jobName)
    {
        var factory = QuartzSchedulerBuilder.Create(q => q.UseInMemoryStore()).Build();
        var scheduler = await factory.GetScheduler();
        await scheduler.AddJob(JobBuilder.Create<NoOpJob>().WithIdentity(jobName).StoreDurably().Build());
        return factory;
    }

    private static QuartzScheduleSynchronizer CreateSynchronizerFor(string jobName, JobRetrySettings? retry = null)
    {
        var jobConfigService = Substitute.For<IBackgroundJobConfigService>();
        jobConfigService
            .GetAllJobsAsync(Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, BackgroundJobConfig>
            {
                [jobName] = new()
                {
                    JobName = jobName,
                    DisplayName = jobName,
                    Description = "",
                    Enabled = true,
                    Schedule = Schedule,
                    Retry = retry
                }
            });

        using var provider = new ServiceCollection().AddHumanCron().BuildServiceProvider();
        return new QuartzScheduleSynchronizer(
            NullLogger<QuartzScheduleSynchronizer>.Instance,
            jobConfigService,
            provider.GetRequiredService<IQuartzScheduleConverter>());
    }

    private sealed class NoOpJob : IJob
    {
        public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }
}
