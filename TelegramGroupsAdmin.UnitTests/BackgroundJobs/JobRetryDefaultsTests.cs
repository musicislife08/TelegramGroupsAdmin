using System.Reflection;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Constants;
using TelegramGroupsAdmin.BackgroundJobs.Helpers;
using TelegramGroupsAdmin.BackgroundJobs.Jobs;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.Models.BackgroundJobSettings;

namespace TelegramGroupsAdmin.UnitTests.BackgroundJobs;

/// <summary>
/// How every job retries by default. On-demand jobs declare it on their class, scheduled jobs get it
/// from <see cref="JobRetryDefaults"/>.
/// </summary>
[TestFixture]
public class JobRetryDefaultsTests
{
    private sealed record OnDemandJob(Type JobClass, RetryPolicy? Retries);

    private sealed record ScheduledJob(Type JobClass, bool Enabled);

    private static readonly RetryPolicy ThreeFromTenSeconds =
        RetryPolicy.Exponential(3, TimeSpan.FromSeconds(10), 2, null);

    private static readonly RetryPolicy FiveFromOneMinute =
        RetryPolicy.Exponential(5, TimeSpan.FromMinutes(1), 2, null);

    private static readonly Dictionary<string, OnDemandJob> OnDemandJobs = new()
    {
        [BackgroundJobNames.DeleteMessage] = new(typeof(DeleteMessageJob), ThreeFromTenSeconds),
        [BackgroundJobNames.DeleteUserMessages] = new(typeof(DeleteUserMessagesJob), ThreeFromTenSeconds),
        [BackgroundJobNames.FileScan] = new(typeof(FileScanJob), ThreeFromTenSeconds),
        [BackgroundJobNames.FetchUserPhoto] = new(typeof(FetchUserPhotoJob), ThreeFromTenSeconds),
        [BackgroundJobNames.TempbanExpiry] = new(typeof(TempbanExpiryJob), FiveFromOneMinute),
        [BackgroundJobNames.WelcomeTimeout] = new(typeof(WelcomeTimeoutJob), null),
        [BackgroundJobNames.RotateBackupPassphrase] = new(typeof(RotateBackupPassphraseJob), null)
    };

    private static readonly Dictionary<string, ScheduledJob> ScheduledJobs = new()
    {
        [BackgroundJobNames.BlocklistSync] = new(typeof(BlocklistSyncJob), true),
        [BackgroundJobNames.UserPhotoRefresh] = new(typeof(RefreshUserPhotosJob), true),
        [BackgroundJobNames.ScheduledBackup] = new(typeof(ScheduledBackupJob), false),
        [BackgroundJobNames.DatabaseMaintenance] = new(typeof(DatabaseMaintenanceJob), false),
        [BackgroundJobNames.DataCleanup] = new(typeof(DataCleanupJob), false),
        [BackgroundJobNames.ChatHealthCheck] = new(typeof(ChatHealthCheckJob), false),
        [BackgroundJobNames.ProfileRescan] = new(typeof(ProfileRescanJob), false),
        [BackgroundJobNames.ClassifierRetraining] = new(typeof(ClassifierRetrainingJob), false)
    };

    [Test]
    public void EveryRegisteredJob_HasAnExpectedRetryDefault() =>
        Assert.That(
            OnDemandJobs.Keys.Concat(ScheduledJobs.Keys),
            Is.EquivalentTo(BackgroundJobNames.AllRegisteredNames));

    [TestCaseSource(nameof(OnDemandJobNames))]
    public void OnDemandJob_DeclaresItsRetries(string jobName)
    {
        var (jobClass, retries) = OnDemandJobs[jobName];

        Assert.That(DeclaredPolicy(jobClass), Is.EqualTo(retries));
    }

    [TestCaseSource(nameof(ScheduledJobNames))]
    public void For_ScheduledJob_ReturnsItsDefault(string jobName)
    {
        var settings = JobRetryDefaults.For(jobName);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(settings.Enabled, Is.EqualTo(ScheduledJobs[jobName].Enabled));
            Assert.That(settings.MaxRetries, Is.EqualTo(3));
            Assert.That(settings.FirstDelaySeconds, Is.EqualTo(10));
        }
    }

    // Some are also queued on demand with no policy on the trigger, where an attribute would apply.
    [TestCaseSource(nameof(ScheduledJobNames))]
    public void ScheduledJob_DeclaresNoRetries(string jobName) =>
        Assert.That(DeclaredPolicy(ScheduledJobs[jobName].JobClass), Is.Null);

    [Test]
    public void For_UnknownJob_HasRetriesOff() =>
        Assert.That(JobRetryDefaults.For("JobAddedLater").Enabled, Is.False);

    [Test]
    public void For_ReturnsANewInstanceEachCall() =>
        Assert.That(
            JobRetryDefaults.For(BackgroundJobNames.BlocklistSync),
            Is.Not.SameAs(JobRetryDefaults.For(BackgroundJobNames.BlocklistSync)));

    [Test]
    public void Create_RetriesOn_DoublesTheDelayEachTime()
    {
        var policy = RetryPolicyFactory.Create(
            new JobRetrySettings { Enabled = true, MaxRetries = 4, FirstDelaySeconds = 30 });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(policy.MaxAttempts, Is.EqualTo(4));
            Assert.That(
                Enumerable.Range(1, 4).Select(attempt => policy.DelayFor(attempt).TotalSeconds),
                Is.EqualTo(new[] { 30, 60, 120, 240 }));
        }
    }

    [TestCase(0, 0, 1, 1)]
    [TestCase(-5, -5, 1, 1)]
    [TestCase(11, 3601, 10, 3600)]
    [TestCase(int.MaxValue, int.MaxValue, 10, 3600)]
    [TestCase(1, 1, 1, 1)]
    [TestCase(10, 3600, 10, 3600)]
    public void Create_ValuesOutsideTheAllowedRange_AreClamped(
        int maxRetries, int firstDelaySeconds, int expectedRetries, int expectedDelaySeconds)
    {
        var policy = RetryPolicyFactory.Create(
            new JobRetrySettings { Enabled = true, MaxRetries = maxRetries, FirstDelaySeconds = firstDelaySeconds });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(policy.MaxAttempts, Is.EqualTo(expectedRetries));
            Assert.That(policy.DelayFor(1), Is.EqualTo(TimeSpan.FromSeconds(expectedDelaySeconds)));
        }
    }

    [Test]
    public void Create_RetriesOff_ReturnsNone() =>
        Assert.That(RetryPolicyFactory.Create(new JobRetrySettings { Enabled = false }), Is.EqualTo(RetryPolicy.None));

    private static IEnumerable<string> OnDemandJobNames => OnDemandJobs.Keys;

    private static IEnumerable<string> ScheduledJobNames => ScheduledJobs.Keys;

    private static RetryPolicy? DeclaredPolicy(Type jobClass) =>
        jobClass.GetCustomAttribute<RetryPolicyAttribute>()?.Policy;
}
