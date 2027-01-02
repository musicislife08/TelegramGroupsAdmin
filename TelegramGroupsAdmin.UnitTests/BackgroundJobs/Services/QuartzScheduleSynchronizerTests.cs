using HumanCron.Quartz.Abstractions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Services;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.UnitTests.TestHelpers;

namespace TelegramGroupsAdmin.UnitTests.BackgroundJobs.Services;

/// <summary>
/// Orphan cleanup of queued on-demand jobs: they are removed only when their job class no longer
/// exists. Any other failure to load them keeps them.
/// </summary>
[TestFixture]
public class QuartzScheduleSynchronizerTests
{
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
}
