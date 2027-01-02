using System.Reflection;
using Microsoft.EntityFrameworkCore.Migrations;
using TelegramGroupsAdmin.Data.Migrations;
using TelegramGroupsAdmin.IntegrationTests.TestHelpers;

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

    private MigrationTestHelper _helper = null!;

    private static string MigrationId<T>() where T : Migration =>
        typeof(T).GetCustomAttribute<MigrationAttribute>()!.Id;

    private static readonly string Previous = MigrationId<AddMessagesUserForeignKey>();
    private static readonly string AppAny063 = MigrationId<_20270102004017_UpdateQuartzTablesToAppAny063>();

    [SetUp]
    public async Task SetUp()
    {
        _helper = new MigrationTestHelper();
        await _helper.CreateDatabaseAndMigrateToAsync(Previous);
        await _helper.ExecuteSqlAsync(await ReadStoredJobsAsync());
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
}
