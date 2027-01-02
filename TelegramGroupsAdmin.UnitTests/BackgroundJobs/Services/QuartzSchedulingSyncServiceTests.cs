using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Services;

namespace TelegramGroupsAdmin.UnitTests.BackgroundJobs.Services;

/// <summary>
/// Shutdown behavior of the sync worker. Since .NET 11 the host rethrows any exception a
/// BackgroundService ends with from StopAsync/RunAsync, so a shutdown race must not
/// surface as a failure.
/// </summary>
[TestFixture]
public class QuartzSchedulingSyncServiceTests
{
    private ISchedulerFactory _schedulerFactory = null!;
    private IScheduler _scheduler = null!;
    private IBackgroundJobConfigService _jobConfigService = null!;
    private IQuartzScheduleSynchronizer _synchronizer = null!;
    private IScheduleResyncSignal _resyncSignal = null!;

    [SetUp]
    public void SetUp()
    {
        _scheduler = Substitute.For<IScheduler>();
        _schedulerFactory = Substitute.For<ISchedulerFactory>();
        _schedulerFactory.GetScheduler(Arg.Any<CancellationToken>()).Returns(_scheduler);
        _jobConfigService = Substitute.For<IBackgroundJobConfigService>();
        _synchronizer = Substitute.For<IQuartzScheduleSynchronizer>();
        _resyncSignal = Substitute.For<IScheduleResyncSignal>();
    }

    [TearDown]
    public async Task TearDown() => await _scheduler.DisposeAsync();

    private QuartzSchedulingSyncService CreateService() => new(
        Substitute.For<ILogger<QuartzSchedulingSyncService>>(),
        _schedulerFactory,
        _jobConfigService,
        _synchronizer,
        _resyncSignal);

    [TestCase(SchedulerStatus.ShuttingDown)]
    [TestCase(SchedulerStatus.Shutdown)]
    public async Task InitialSync_SchedulerShutDownMidSync_EndsWithoutFault(SchedulerStatus status)
    {
        // The Quartz hosted service stopped first and shut the scheduler down under the sync.
        // Quartz refuses calls from the moment the shutdown begins.
        _scheduler.Status.Returns(status);
        _synchronizer.SyncAsync(_scheduler, Arg.Any<CancellationToken>())
            .ThrowsAsync(new SchedulerException("The Scheduler has been Shutdown."));

        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);

        Assert.That(async () => await service.ExecuteTask!, Throws.Nothing);
    }

    [Test]
    public async Task InitialSync_SchedulerExceptionWhileRunning_StillFails()
    {
        // Control: a scheduler error while the scheduler is up is a real startup failure.
        _scheduler.Status.Returns(SchedulerStatus.Running);
        _synchronizer.SyncAsync(_scheduler, Arg.Any<CancellationToken>())
            .ThrowsAsync(new SchedulerException("boom"));

        using var service = CreateService();
        await service.StartAsync(CancellationToken.None);

        Assert.That(async () => await service.ExecuteTask!, Throws.TypeOf<SchedulerException>());
    }
}
