using System.Reflection;
using System.Text.Json;
using HumanCron;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Extensions;
using TelegramGroupsAdmin.BackgroundJobs.Jobs;
using TelegramGroupsAdmin.BackgroundJobs.Listeners;
using TelegramGroupsAdmin.BackgroundJobs.Services;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Data.Migrations;
using TelegramGroupsAdmin.IntegrationTests.TestHelpers;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services.Bot;
using TelegramGroupsAdmin.Telegram.Services.Identity;
using TelegramGroupsAdmin.Telegram.Services.Moderation;

namespace TelegramGroupsAdmin.IntegrationTests.Migrations;

/// <summary>
/// Upgrades of the Quartz tables, run against rows that Quartz 3.20.1 stored: a weekly cron job and
/// a queued temp ban expiry. Migration fixture on an empty schema, since canonical holds no Quartz rows.
/// </summary>
[TestFixture]
public class QuartzUpgradeMigrationTests
{
    private const string StoredJobsResource =
        "TelegramGroupsAdmin.IntegrationTests.Migrations.Fixtures.quartz3-stored-jobs.sql";

    private static readonly TriggerKey CronTriggerKey = new("BlocklistSyncJob_Trigger", "ScheduledJobs");
    private static readonly JobKey QueuedJobKey = new("TempbanExpiry_7", JobGroups.AdHoc);
    private static readonly TriggerKey QueuedTriggerKey = new("TempbanExpiry_7_trigger", JobGroups.AdHoc);

    // What the app compares with its settings to decide whether a stored trigger is still right.
    private const string StoredSchedule = "every week on sunday at 3am";

    private static readonly DateTimeOffset NextCronRun = new(2100, 1, 3, 3, 0, 0, TimeSpan.Zero);

    private MigrationTestHelper _helper = null!;

    private static string MigrationId<T>() where T : Migration =>
        typeof(T).GetCustomAttribute<MigrationAttribute>()!.Id;

    private static readonly string Previous = MigrationId<AddMessagesUserForeignKey>();
    private static readonly string AppAny063 = MigrationId<_20270102004017_UpdateQuartzTablesToAppAny063>();
    private static readonly string OfficialPackage = MigrationId<_20270102005203_MoveQuartzTablesToOfficialPackage>();

    [SetUp]
    public async Task SetUp()
    {
        _helper = new MigrationTestHelper();
        await _helper.CreateDatabaseAndMigrateToAsync(Previous);
        await _helper.ExecuteSqlAsync(await ReadStoredJobsAsync());

        // The recorded next run is in January 2027. Once that has passed, Quartz would treat it as
        // missed and run the job or move the date, so put it far in the future.
        await _helper.ExecuteSqlAsync(
            $"UPDATE quartz.qrtz_triggers SET next_fire_time = {NextCronRun.Ticks} WHERE trigger_name = '{CronTriggerKey.Name}'");
    }

    [TearDown]
    public void TearDown() => _helper.Dispose();

    private static async Task<string> ReadStoredJobsAsync()
    {
        await using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(StoredJobsResource)!;
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    [Test]
    public async Task Update_KeepsStoredJobsAndTriggers()
    {
        await _helper.ApplyNextMigrationAsync(AppAny063);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await _helper.ExecuteScalarAsync<long>("SELECT count(*) FROM quartz.qrtz_job_details"), Is.EqualTo(2));
            Assert.That(await _helper.ExecuteScalarAsync<long>("SELECT count(*) FROM quartz.qrtz_triggers"), Is.EqualTo(2));
            Assert.That(await _helper.ExecuteScalarAsync<string>(
                "SELECT cron_expression FROM quartz.qrtz_cron_triggers WHERE trigger_name = 'BlocklistSyncJob_Trigger'"),
                Is.EqualTo("0 0 3 ? * SUN"));
        }
    }

    [Test]
    public async Task Upgrade_StoredJobsLoadAndRunOnQuartz4()
    {
        await UpgradeAsync();

        var unbanned = new TaskCompletionSource<UnbanIntent>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var provider = BuildAppScheduler(unbanned);
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        var cronTrigger = await scheduler.GetTrigger(CronTriggerKey) as ICronTrigger;
        var queuedJob = await scheduler.GetJobDetail(QueuedJobKey);
        var queuedTrigger = await scheduler.GetTrigger(QueuedTriggerKey);

        Assert.That(cronTrigger, Is.Not.Null);
        Assert.That(queuedJob, Is.Not.Null);
        Assert.That(queuedTrigger, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(cronTrigger!.CronExpressionString, Is.EqualTo("0 0 3 ? * SUN"));
            Assert.That(cronTrigger.NextFireTimeUtc, Is.EqualTo(NextCronRun));
            Assert.That(cronTrigger.JobDataMap.GetString("NaturalLanguageSchedule"), Is.EqualTo(StoredSchedule));
            Assert.That(queuedJob!.JobType.Type, Is.EqualTo(typeof(TempbanExpiryJob)));
            Assert.That(
                JsonSerializer.Deserialize<TempbanExpiryJobPayload>(queuedJob.JobDataMap.GetString(JobDataKeys.PayloadJson)!),
                Is.EqualTo(new TempbanExpiryJobPayload(
                    UserIdentity.ForTest(7, "Fixture"), "Temporary ban", new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero))));
        }

        await scheduler.Start();
        await scheduler.RescheduleJob(QueuedTriggerKey, queuedTrigger!.GetTriggerBuilder().StartNow().Build());

        var intent = await unbanned.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await scheduler.Shutdown(waitForJobsToComplete: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(intent.User.Id, Is.EqualTo(7));
            Assert.That(intent.Reason, Does.Contain("Temporary ban"));
            Assert.That(
                await _helper.ExecuteScalarAsync<long>("SELECT count(*) FROM quartz.qrtz_job_details WHERE job_group = 'AdHoc'"),
                Is.Zero, "the finished job should have left the store");
        }
    }

    [Test]
    public async Task Upgrade_FirstSyncKeepsTriggerWithUnchangedSchedule()
    {
        await UpgradeAsync();

        await using var provider = BuildAppScheduler(new TaskCompletionSource<UnbanIntent>());
        provider.GetRequiredService<IBackgroundJobConfigService>()
            .GetAllJobsAsync(Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, BackgroundJobConfig>
            {
                [BackgroundJobNames.BlocklistSync] = new()
                {
                    JobName = BackgroundJobNames.BlocklistSync,
                    DisplayName = "URL Blocklist Sync",
                    Description = "",
                    Enabled = true,
                    Schedule = StoredSchedule
                }
            });
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        await provider.GetRequiredService<IQuartzScheduleSynchronizer>().SyncAsync(scheduler, CancellationToken.None);

        // A recreated trigger would run next Sunday instead.
        var trigger = await scheduler.GetTrigger(CronTriggerKey);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(trigger?.NextFireTimeUtc, Is.EqualTo(NextCronRun));
            Assert.That(trigger?.RetryPolicy?.MaxAttempts, Is.EqualTo(3));
        }
    }

    // Here because the app's scheduler checks its tables before it is handed out.
    [Test]
    public async Task Upgrade_SchedulerReportsExhaustedRetries()
    {
        await UpgradeAsync();

        await using var provider = BuildAppScheduler(new TaskCompletionSource<UnbanIntent>());
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        Assert.That(scheduler.ListenerManager.GetTriggerListeners(), Has.Some.InstanceOf<RetriesExhaustedListener>());
    }

    [TestCase("TempbanExpiryJob", true)]
    [TestCase("GoneJob", false)]
    public async Task Upgrade_CleanupRemovesQueuedJobOnlyWhenItsClassIsGone(string className, bool kept)
    {
        await _helper.ExecuteSqlAsync(
            "UPDATE quartz.qrtz_job_details SET job_class_name = " +
            $"'TelegramGroupsAdmin.BackgroundJobs.Jobs.{className}, TelegramGroupsAdmin.BackgroundJobs' " +
            $"WHERE job_name = '{QueuedJobKey.Name}'");
        await UpgradeAsync();

        await using var provider = BuildAppScheduler(new TaskCompletionSource<UnbanIntent>());
        var scheduler = await provider.GetRequiredService<ISchedulerFactory>().GetScheduler();

        await provider.GetRequiredService<IQuartzScheduleSynchronizer>().SyncAsync(scheduler, CancellationToken.None);

        Assert.That(await scheduler.Exists(QueuedJobKey), Is.EqualTo(kept));
    }

    private async Task UpgradeAsync()
    {
        await _helper.ApplyNextMigrationAsync(AppAny063);
        await _helper.ApplyNextMigrationAsync(OfficialPackage);
    }

    /// <summary>
    /// The app's own Quartz registration on this test's database, with the services the temp ban
    /// expiry job needs substituted. User 7's ban has ended, so the job lifts it.
    /// </summary>
    private ServiceProvider BuildAppScheduler(TaskCompletionSource<UnbanIntent> unbanned)
    {
        var identities = Substitute.For<IUserIdentityService>();
        identities.ResolveAsync(7, Arg.Any<CancellationToken>()).Returns(UserIdentity.ForTest(7, "Current"));

        var users = Substitute.For<ITelegramUserRepository>();
        users.GetTempBanExpiryAsync(7, Arg.Any<CancellationToken>()).Returns(DateTimeOffset.UtcNow.AddMinutes(-1));

        var moderation = Substitute.For<IBotModerationService>();
        moderation.UnbanUserAsync(Arg.Any<UnbanIntent>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = true })
            .AndDoes(call => unbanned.TrySetResult(call.Arg<UnbanIntent>()));

        var jobConfigs = Substitute.For<IBackgroundJobConfigService>();
        jobConfigs.GetAllJobsAsync(Arg.Any<CancellationToken>()).Returns(new Dictionary<string, BackgroundJobConfig>());

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:PostgreSQL"] = _helper.ConnectionString })
            .Build();

        return new ServiceCollection()
            .AddLogging()
            .AddHumanCron()
            .AddBackgroundJobs(configuration)
            .AddSingleton(TimeProvider.System)
            .AddSingleton(identities)
            .AddSingleton(users)
            .AddSingleton(moderation)
            .AddSingleton(jobConfigs)
            .BuildServiceProvider();
    }
}
