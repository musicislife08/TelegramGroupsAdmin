using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Listeners;
using TelegramGroupsAdmin.BackgroundJobs.Services;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Models.BackgroundJobSettings;
using TelegramGroupsAdmin.UnitTests.TestHelpers;

namespace TelegramGroupsAdmin.UnitTests.BackgroundJobs.Services;

/// <summary>
/// Retries of failing jobs, run on a real scheduler with an in-memory store.
/// </summary>
[TestFixture]
public class JobRetryTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly RetryPolicy ThreeQuickRetries = RetryPolicy.Fixed(3, TimeSpan.FromMilliseconds(50));

    private ServiceProvider _provider = null!;
    private IScheduler _scheduler = null!;
    private CapturingLogger<RetriesExhaustedListener> _logger = null!;
    private PayloadsSeen _payloadsSeen = null!;
    private FinalRunListener _finalRun = null!;
    private IBackgroundJobConfigService _jobConfigService = null!;

    [SetUp]
    public async Task SetUp()
    {
        _logger = new CapturingLogger<RetriesExhaustedListener>();
        _payloadsSeen = new PayloadsSeen();
        _finalRun = new FinalRunListener();
        _jobConfigService = Substitute.For<IBackgroundJobConfigService>();

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<ILogger<RetriesExhaustedListener>>(_logger)
            .AddSingleton(_payloadsSeen);
        services.AddQuartz(q =>
        {
            q.UseInMemoryStore();
            q.AddTriggerListener<RetriesExhaustedListener>();
            q.AddTriggerListener(_finalRun);
        });

        _provider = services.BuildServiceProvider();
        _scheduler = await _provider.GetRequiredService<ISchedulerFactory>().GetScheduler();
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

    [Test]
    public async Task FailingJob_WithRetries_RunsFourTimesThenStops()
    {
        await _scheduler.Start();

        await _scheduler.ScheduleJob(
            JobBuilder.Create<AlwaysFailingJob>().WithIdentity("Failing").Build(),
            TriggerBuilder.Create().StartNow().WithRetryPolicy(ThreeQuickRetries).Build());
        await _finalRun.Completed.WaitAsync(Timeout);

        Assert.That(_payloadsSeen, Has.Count.EqualTo(4));
        var entry = _logger.Entries.Single();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(entry.Level, Is.EqualTo(LogLevel.Error));
            Assert.That(entry.Message, Does.Contain("Failing"));
        }
    }

    [Test]
    public async Task FailingJob_WithoutAPolicy_RunsOnce()
    {
        await _scheduler.Start();

        await _scheduler.ScheduleJob(
            JobBuilder.Create<AlwaysFailingJob>().WithIdentity("Failing").Build(),
            TriggerBuilder.Create().StartNow().Build());
        await _finalRun.Completed.WaitAsync(Timeout);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_payloadsSeen, Has.Count.EqualTo(1));
            Assert.That(_logger.Entries, Is.Empty);
        }
    }

    [TestCase(BackgroundJobNames.BlocklistSync, 3)]
    [TestCase(BackgroundJobNames.DatabaseMaintenance, 0)]
    public async Task TriggerNowAsync_ScheduledJobWithoutAStoredSetting_UsesItsDefault(
        string jobName, int expectedRetries)
    {
        GivenStoredConfig(jobName, retry: null);

        var trigger = await TriggerNowAsync<AlwaysFailingJob>(jobName, new { });

        Assert.That(trigger.RetryPolicy?.MaxAttempts, Is.EqualTo(expectedRetries));
    }

    [Test]
    public async Task TriggerNowAsync_ScheduledJob_UsesItsStoredSetting()
    {
        GivenStoredConfig(
            BackgroundJobNames.DatabaseMaintenance, new JobRetrySettings { Enabled = true, MaxRetries = 7 });

        var trigger = await TriggerNowAsync<AlwaysFailingJob>(BackgroundJobNames.DatabaseMaintenance, new { });

        Assert.That(trigger.RetryPolicy?.MaxAttempts, Is.EqualTo(7));
    }

    // A policy on the trigger, even one without retries, would replace the one the job's class declares.
    [Test]
    public async Task TriggerNowAsync_JobWithoutAStoredConfig_LeavesRetriesToTheJobClass()
    {
        var trigger = await TriggerNowAsync<AlwaysFailingJob>(BackgroundJobNames.DeleteMessage, new { });

        Assert.That(trigger.RetryPolicy, Is.Null);
    }

    [Test]
    public async Task TriggerNowAsync_FirstRunFails_RetryGetsTheSamePayload()
    {
        var payload = new DatabaseMaintenancePayload { RunVacuum = false };

        // Only the wait is shortened. The scheduler has not started, so nothing has run yet.
        var trigger = await TriggerNowAsync<FailsOnceJob>(BackgroundJobNames.DatabaseMaintenance, payload);
        await _scheduler.UpdateTriggerDetails(trigger.Key, new TriggerDetailsUpdate().WithRetryPolicy(ThreeQuickRetries));

        await _scheduler.Start();
        await _finalRun.Completed.WaitAsync(Timeout);

        Assert.That(
            _payloadsSeen.Select(json => JsonSerializer.Deserialize<DatabaseMaintenancePayload>(json!)),
            Is.EqualTo(new[] { payload, payload }));
    }

    // With no policy of its own, a trigger retries the way the job's class declares.
    [Test]
    public async Task ScheduleJobAsync_LeavesRetriesToTheJobClass()
    {
        var scheduler = new QuartzJobScheduler(
            _provider.GetRequiredService<ISchedulerFactory>(), NullLogger<QuartzJobScheduler>.Instance);

        var jobId = await scheduler.ScheduleJobAsync(
            BackgroundJobNames.DeleteMessage, new DeleteMessagePayload(1, 2, "test"), delaySeconds: 3600);

        var trigger = (await _scheduler.GetTriggersOfJob(new JobKey(jobId, JobGroups.AdHoc))).Single();
        Assert.That(trigger.RetryPolicy, Is.Null);
    }

    private async Task<ITrigger> TriggerNowAsync<TJob>(string jobName, object payload) where TJob : class, IJob
    {
        var jobKey = new JobKey(jobName);
        await _scheduler.AddJob(JobBuilder.Create<TJob>().WithIdentity(jobKey).StoreDurably().Build());

        var service = new JobTriggerService(
            NullLogger<JobTriggerService>.Instance,
            _provider.GetRequiredService<ISchedulerFactory>(),
            _jobConfigService);
        await service.TriggerNowAsync(jobName, payload);

        return (await _scheduler.GetTriggersOfJob(jobKey)).Single();
    }

    private void GivenStoredConfig(string jobName, JobRetrySettings? retry) =>
        _jobConfigService
            .GetJobConfigAsync(jobName, Arg.Any<CancellationToken>())
            .Returns(new BackgroundJobConfig
            {
                JobName = jobName,
                DisplayName = jobName,
                Description = "",
                Schedule = "every day",
                Retry = retry
            });

    /// <summary>The payload of every run so far, in order; null for a run without one.</summary>
    private sealed class PayloadsSeen : ConcurrentQueue<string?>;

    private sealed class AlwaysFailingJob(PayloadsSeen payloadsSeen) : IJob
    {
        public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
        {
            payloadsSeen.Enqueue(null);
            throw new InvalidOperationException("Always fails");
        }
    }

    private sealed class FailsOnceJob(PayloadsSeen payloadsSeen) : IJob
    {
        public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
        {
            payloadsSeen.Enqueue(context.MergedJobDataMap.GetString(JobDataKeys.PayloadJson));
            return payloadsSeen.Count == 1
                ? throw new InvalidOperationException("Fails the first time")
                : ValueTask.CompletedTask;
        }
    }

    /// <summary>Completes after the run that is not followed by a retry.</summary>
    private sealed class FinalRunListener : ITriggerListener
    {
        private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Completed => _completed.Task;

        public ValueTask TriggerComplete(
            ITrigger trigger,
            IJobExecutionContext context,
            SchedulerInstruction triggerInstructionCode,
            CancellationToken cancellationToken = default)
        {
            if (triggerInstructionCode != SchedulerInstruction.RetryTrigger)
                _completed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
