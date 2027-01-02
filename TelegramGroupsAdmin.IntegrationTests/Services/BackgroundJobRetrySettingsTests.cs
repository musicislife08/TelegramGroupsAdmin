using HumanCron;
using HumanCron.Quartz.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Constants;
using TelegramGroupsAdmin.BackgroundJobs.Services;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Models.BackgroundJobSettings;
using TelegramGroupsAdmin.Data;
using TelegramGroupsAdmin.IntegrationTests.TestHelpers;

namespace TelegramGroupsAdmin.IntegrationTests.Services;

/// <summary>
/// The retry setting of scheduled jobs, on the canonical global config. Every job there has one:
/// Database Maintenance a customized one, the others their defaults.
/// </summary>
[TestFixture]
public class BackgroundJobRetrySettingsTests
{
    private MigrationTestHelper _testHelper = null!;
    private ServiceProvider _provider = null!;
    private IScheduleResyncSignal _resyncSignal = null!;
    private BackgroundJobConfigService _configService = null!;

    [SetUp]
    public async Task SetUp()
    {
        _testHelper = new MigrationTestHelper();
        await _testHelper.CreateDatabaseFromGoldenTemplateAsync();

        var services = new ServiceCollection().AddHumanCron();
        services.AddDbContextFactory<AppDbContext>(options => options.UseNpgsql(_testHelper.ConnectionString));
        _provider = services.BuildServiceProvider();

        _resyncSignal = Substitute.For<IScheduleResyncSignal>();
        _configService = new BackgroundJobConfigService(
            _provider.GetRequiredService<IDbContextFactory<AppDbContext>>(),
            NullLogger<BackgroundJobConfigService>.Instance,
            _provider.GetRequiredService<IQuartzScheduleConverter>(),
            _resyncSignal);

        var stored = await _configService.GetAllJobsAsync();
        Assert.That(stored, Is.Not.Empty);
        Assert.That(stored.Values.Select(job => job.Retry), Is.All.Not.Null, "Precondition: a stored retry setting");
    }

    [TearDown]
    public async Task TearDown()
    {
        await _provider.DisposeAsync();
        _testHelper.Dispose();
    }

    [Test]
    public async Task EnsureDefaults_JobsWithoutRetry_GetTheirDefaults()
    {
        await RemoveRetrySettingsAsync();
        var before = await _configService.GetAllJobsAsync();

        await _configService.EnsureDefaultConfigsAsync();

        var blocklistSync = await GetJobAsync(BackgroundJobNames.BlocklistSync);
        var dataCleanup = await GetJobAsync(BackgroundJobNames.DataCleanup);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(blocklistSync.Retry, Is.EqualTo(new JobRetrySettings { Enabled = true, MaxRetries = 3, FirstDelaySeconds = 10 }));
            Assert.That(dataCleanup.Retry?.Enabled, Is.False);
            foreach (var job in new[] { blocklistSync, dataCleanup })
            {
                Assert.That(job.Schedule, Is.EqualTo(before[job.JobName].Schedule));
                Assert.That(job.Enabled, Is.EqualTo(before[job.JobName].Enabled));
            }
        }
    }

    // Filling in a default changes nothing about how the job runs.
    [Test]
    public async Task EnsureDefaults_FillingInDefaults_DoesNotRequestResync()
    {
        await RemoveRetrySettingsAsync();

        await _configService.EnsureDefaultConfigsAsync();
        await _configService.EnsureDefaultConfigsAsync();

        _resyncSignal.DidNotReceive().RequestResync();
    }

    [Test]
    public async Task EnsureDefaults_KeepsASavedRetrySetting()
    {
        var saved = (await GetJobAsync(BackgroundJobNames.DatabaseMaintenance)).Retry;
        Assert.That(saved, Is.Not.EqualTo(JobRetryDefaults.For(BackgroundJobNames.DatabaseMaintenance)),
            "Precondition: canonical customizes this job's retries");

        await _configService.EnsureDefaultConfigsAsync();

        Assert.That((await GetJobAsync(BackgroundJobNames.DatabaseMaintenance)).Retry, Is.EqualTo(saved));
    }

    [Test]
    public async Task SavingARetrySetting_UpdatesTheStoredTrigger()
    {
        await using var factory = QuartzSchedulerBuilder.Create(q => q.UseInMemoryStore()).Build();
        var scheduler = await factory.GetScheduler();
        await scheduler.AddJob(
            JobBuilder.Create<NoOpJob>().WithIdentity(BackgroundJobNames.BlocklistSync).StoreDurably().Build());
        var synchronizer = new QuartzScheduleSynchronizer(
            NullLogger<QuartzScheduleSynchronizer>.Instance,
            _configService,
            _provider.GetRequiredService<IQuartzScheduleConverter>());
        var triggerKey = new TriggerKey($"{BackgroundJobNames.BlocklistSync}_Trigger", "ScheduledJobs");

        await EnableJobAsync(BackgroundJobNames.BlocklistSync);
        var job = await GetJobAsync(BackgroundJobNames.BlocklistSync);
        await synchronizer.SyncAsync(scheduler, CancellationToken.None);
        var before = await scheduler.GetTrigger(triggerKey);

        job.Retry = new JobRetrySettings { Enabled = true, MaxRetries = 5 };
        await _configService.UpdateJobConfigAsync(job.JobName, job);
        await synchronizer.SyncAsync(scheduler, CancellationToken.None);
        await synchronizer.UpdateNextRunTimesAsync(scheduler, CancellationToken.None);

        var after = await scheduler.GetTrigger(triggerKey);
        var saved = await GetJobAsync(BackgroundJobNames.BlocklistSync);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before!.RetryPolicy?.MaxAttempts, Is.EqualTo(3));
            Assert.That(after!.RetryPolicy?.MaxAttempts, Is.EqualTo(5));
            Assert.That(after.NextFireTimeUtc, Is.EqualTo(before.NextFireTimeUtc));
            Assert.That(after.JobDataMap.GetString("NaturalLanguageSchedule"), Is.EqualTo(job.Schedule));
            Assert.That(saved.Retry, Is.EqualTo(job.Retry));
        }
    }

    [Test]
    public async Task UpdateJobConfig_RetryChanged_RequestsResync()
    {
        var job = await GetJobAsync(BackgroundJobNames.BlocklistSync);
        job.Retry = new JobRetrySettings { Enabled = true, FirstDelaySeconds = 60 };

        await _configService.UpdateJobConfigAsync(job.JobName, job);

        _resyncSignal.Received(1).RequestResync();
    }

    [Test]
    public async Task UpdateJobConfig_OnlyNextRunChanged_DoesNotRequestResync()
    {
        var job = await GetJobAsync(BackgroundJobNames.BlocklistSync);
        job.NextRunAt = DateTimeOffset.UtcNow.AddDays(1);

        await _configService.UpdateJobConfigAsync(job.JobName, job);

        _resyncSignal.DidNotReceive().RequestResync();
    }

    // A caller may hold a config it loaded before the setting was stored.
    [Test]
    public async Task UpdateJobConfig_WithoutARetrySetting_KeepsTheStoredOne()
    {
        var stale = await GetJobAsync(BackgroundJobNames.BlocklistSync);
        stale.Retry = null;

        await _configService.UpdateJobConfigAsync(stale.JobName, stale);

        Assert.That((await GetJobAsync(BackgroundJobNames.BlocklistSync)).Retry?.Enabled, Is.True);
        _resyncSignal.DidNotReceive().RequestResync();
    }

    // TEST-DATA RULE EXCEPTION: canonical holds the current shape, where every job has a retry setting,
    // so it cannot also hold an install from before the setting existed.
    private Task RemoveRetrySettingsAsync() =>
        _testHelper.ExecuteSqlAsync(
            """
            UPDATE configs SET background_jobs_config = jsonb_set(background_jobs_config, '{Jobs}',
                (SELECT jsonb_object_agg(key, value - 'Retry') FROM jsonb_each(background_jobs_config -> 'Jobs')))
            WHERE chat_id = 0
            """);

    // TEST-DATA RULE EXCEPTION: every canonical job is disabled. Enabling one there would make each
    // test that starts the app on canonical data schedule it.
    private Task EnableJobAsync(string jobName) =>
        _testHelper.ExecuteSqlAsync(
            $$"""
            UPDATE configs SET background_jobs_config =
                jsonb_set(background_jobs_config, '{Jobs,{{jobName}},Enabled}', 'true', false)
            WHERE chat_id = 0
            """);

    private async Task<BackgroundJobConfig> GetJobAsync(string jobName) =>
        await _configService.GetJobConfigAsync(jobName)
        ?? throw new InvalidOperationException($"No stored config for {jobName}");

    private sealed class NoOpJob : IJob
    {
        public ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default) =>
            ValueTask.CompletedTask;
    }
}
