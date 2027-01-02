using HumanCron.Quartz.Abstractions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Services;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.Models;

namespace TelegramGroupsAdmin.IntegrationTests.Services.BackgroundJobs;

/// <summary>
/// Integration tests for <see cref="QuartzScheduleSynchronizer"/>. Exercises the orphan-cleanup
/// behavior introduced for #459: the synchronizer must use BackgroundJobNames.AllRegisteredNames
/// (CLR-registered set), not the DB-config keyset, when deciding which Quartz jobs are orphans.
/// </summary>
[TestFixture]
public class QuartzScheduleSynchronizerOrphanCleanupTests
{
    private StandaloneSchedulerFactory _schedulerFactory = null!;
    private IScheduler _scheduler = null!;
    private QuartzScheduleSynchronizer _synchronizer = null!;

    [SetUp]
    public async Task SetUp()
    {
        // A stand-alone scheduler with an in-memory store.
        // No DI/host needed — the synchronizer takes the scheduler as a method parameter.
        _schedulerFactory = QuartzSchedulerBuilder.Create(q => q.UseInMemoryStore()).Build();
        _scheduler = await _schedulerFactory.GetScheduler();
        await _scheduler.Start();

        // Seed all CLR-registered jobs into the scheduler so orphan detection has something to find
        // (this mirrors what AddBackgroundJobs.RegisterJobs does in production).
        foreach (var name in BackgroundJobNames.AllRegisteredNames)
        {
            var job = JobBuilder.Create<NoOpJob>()
                .WithIdentity(name)
                .StoreDurably()
                .Build();
            await _scheduler.AddJob(job, AddJobOptions.Replacing);
        }

        // Mocked IBackgroundJobConfigService — returns an empty job map. This simulates the
        // DB-config keyset being a strict subset of all registered jobs, which is exactly the
        // scenario that exposed the bug: passing allJobs.Keys (empty) to RemoveOrphanedJobsAsync
        // would delete every Quartz-registered job.
        var mockConfigService = Substitute.For<IBackgroundJobConfigService>();
        mockConfigService
            .GetAllJobsAsync(Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, BackgroundJobConfig>());

        var mockScheduleConverter = Substitute.For<IQuartzScheduleConverter>();

        _synchronizer = new QuartzScheduleSynchronizer(
            NullLogger<QuartzScheduleSynchronizer>.Instance,
            mockConfigService,
            mockScheduleConverter);
    }

    [TearDown]
    public async Task TearDown() => await _schedulerFactory.DisposeAsync();

    [Test]
    public async Task SyncAsync_DoesNotDeleteAdHocJobs()
    {
        // Pre-condition (from SetUp): all CLR-registered ad-hoc jobs are present in the scheduler.

        await _synchronizer.SyncAsync(_scheduler, CancellationToken.None);

        var allKeys = await _scheduler.GetJobKeys(GroupMatcher<JobKey>.AnyGroup());
        var jobNames = allKeys.Select(k => k.Name).ToHashSet();

        Assert.That(jobNames, Does.Contain(BackgroundJobNames.DeleteMessage));
        Assert.That(jobNames, Does.Contain(BackgroundJobNames.FileScan));
        Assert.That(jobNames, Does.Contain(BackgroundJobNames.WelcomeTimeout));
        Assert.That(jobNames, Does.Contain(BackgroundJobNames.TempbanExpiry));
        Assert.That(jobNames, Does.Contain(BackgroundJobNames.FetchUserPhoto));
        Assert.That(jobNames, Does.Contain(BackgroundJobNames.DeleteUserMessages));
        Assert.That(jobNames, Does.Contain(BackgroundJobNames.RotateBackupPassphrase));
    }

    [Test]
    public async Task SyncAsync_DeletesGenuineOrphans()
    {
        // SetUp already seeds every BackgroundJobNames entry (including DeleteMessage); seeding
        // the ghost here makes it the only orphan in the scheduler when SyncAsync runs.
        var ghostKey = new JobKey("GhostJobThatNoLongerExists");
        await _scheduler.AddJob(
            JobBuilder.Create<NoOpJob>().WithIdentity(ghostKey).StoreDurably().Build(),
            AddJobOptions.Replacing);

        Assert.That(await _scheduler.Exists(ghostKey), Is.True);
        Assert.That(
            await _scheduler.Exists(new JobKey(BackgroundJobNames.DeleteMessage)),
            Is.True,
            "Precondition: SetUp should have seeded DeleteMessage alongside every other CLR job.");

        await _synchronizer.SyncAsync(_scheduler, CancellationToken.None);

        // Belt-and-suspenders against #459 regression. Without the second assertion this test would
        // pass even if AllRegisteredNames were reverted to allJobs.Keys (which would delete every
        // CLR job alongside the ghost — including DeleteMessage).
        var remaining = (await _scheduler.GetJobKeys(GroupMatcher<JobKey>.AnyGroup()))
            .Select(k => k.Name)
            .ToHashSet();
        Assert.That(remaining, Does.Not.Contain(ghostKey.Name));
        Assert.That(remaining, Does.Contain(BackgroundJobNames.DeleteMessage));
    }

    [TestCase("TempbanExpiry_0123456789abcdef0123456789abcdef")]
    [TestCase("WelcomeTimeout_-1001_42")]
    public async Task SyncAsync_KeepsQueuedAdHocJobs(string jobName)
    {
        await QueueAdHocAsync(jobName);

        await _synchronizer.SyncAsync(_scheduler, CancellationToken.None);

        Assert.That(await _scheduler.Exists(new JobKey(jobName, "AdHoc")), Is.True);
    }

    private async Task QueueAdHocAsync(string name)
    {
        // Mirrors QuartzJobScheduler: a non-durable job in the AdHoc group with a delayed trigger.
        var job = JobBuilder.Create<NoOpJob>()
            .WithIdentity(name, "AdHoc")
            .Build();
        var trigger = TriggerBuilder.Create()
            .WithIdentity($"{name}_trigger", "AdHoc")
            .StartAt(DateTimeOffset.UtcNow.AddHours(1))
            .Build();

        await _scheduler.ScheduleJob(job, trigger);
    }

    private sealed class NoOpJob : IJob
    {
        public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }
}
