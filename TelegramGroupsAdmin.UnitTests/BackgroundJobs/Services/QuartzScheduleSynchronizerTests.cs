using HumanCron.Quartz.Abstractions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Quartz;
using Quartz.Impl.Matchers;
using TelegramGroupsAdmin.BackgroundJobs.Services;
using TelegramGroupsAdmin.Core.Models;

namespace TelegramGroupsAdmin.UnitTests.BackgroundJobs.Services;

/// <summary>
/// Orphan cleanup of queued on-demand jobs: they are removed only when their job class can
/// no longer be loaded, which a RAM store cannot simulate.
/// </summary>
[TestFixture]
public class QuartzScheduleSynchronizerTests
{
    private static readonly JobKey QueuedKey = new("Gone_1", "AdHoc");

    private IScheduler _scheduler = null!;
    private QuartzScheduleSynchronizer _synchronizer = null!;

    [SetUp]
    public void SetUp()
    {
        _scheduler = Substitute.For<IScheduler>();
        _scheduler
            .GetJobKeys(Arg.Any<GroupMatcher<JobKey>>(), Arg.Any<CancellationToken>())
            .Returns(new[] { QueuedKey });

        var jobConfigService = Substitute.For<IBackgroundJobConfigService>();
        jobConfigService
            .GetAllJobsAsync(Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, BackgroundJobConfig>());

        _synchronizer = new QuartzScheduleSynchronizer(
            Substitute.For<ILogger<QuartzScheduleSynchronizer>>(),
            jobConfigService,
            Substitute.For<IQuartzScheduleConverter>());
    }

    [TestCase(typeof(TypeLoadException))]
    [TestCase(typeof(FileNotFoundException))]
    public async Task SyncAsync_RemovesQueuedJob_WhoseClassIsGone(Type loadFailure)
    {
        GivenLoadingTheJobFailsWith((Exception)Activator.CreateInstance(loadFailure)!);

        await _synchronizer.SyncAsync(_scheduler, CancellationToken.None);

        await _scheduler.Received(1).DeleteJob(QueuedKey, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task SyncAsync_KeepsQueuedJob_WhenLoadingFailsForAnotherReason()
    {
        GivenLoadingTheJobFailsWith(new TimeoutException());

        await _synchronizer.SyncAsync(_scheduler, CancellationToken.None);

        await _scheduler.DidNotReceive().DeleteJob(Arg.Any<JobKey>(), Arg.Any<CancellationToken>());
    }

    private void GivenLoadingTheJobFailsWith(Exception cause) =>
        _scheduler
            .GetJobDetail(QueuedKey, Arg.Any<CancellationToken>())
            .ThrowsAsync(new JobPersistenceException("x", cause));
}
