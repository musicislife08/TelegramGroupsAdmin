using System.Text.Json;
using Microsoft.Extensions.Logging;
using Npgsql;
using NSubstitute;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Jobs;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.IntegrationTests.TestHelpers;

namespace TelegramGroupsAdmin.IntegrationTests.Jobs;

/// <summary>
/// Integration tests for DatabaseMaintenanceJob, which needs a real connection to run its commands.
/// </summary>
[TestFixture]
public class DatabaseMaintenanceJobTests
{
    [Test]
    public async Task Execute_PayloadOnTheTrigger_RunsOnlyWhatItAsksFor()
    {
        using var testHelper = new MigrationTestHelper();
        await testHelper.CreateDatabaseFromEmptyTemplateAsync();
        await using var dataSource = NpgsqlDataSource.Create(testHelper.ConnectionString);
        var logger = Substitute.For<ILogger<DatabaseMaintenanceJob>>();
        var job = new DatabaseMaintenanceJob(logger, dataSource, new JobMetrics());

        // A manual trigger puts the payload on the trigger, so only the merged map has it.
        var context = Substitute.For<IJobExecutionContext>();
        context.JobDetail.JobDataMap.Returns(new JobDataMap());
        context.MergedJobDataMap.Returns(new JobDataMap
        {
            {
                JobDataKeys.PayloadJson,
                JsonSerializer.Serialize(new DatabaseMaintenancePayload { RunVacuum = false, RunAnalyze = true })
            }
        });

        await job.Execute(context);

        // The third argument of ILogger.Log is the state, which formats as the message.
        var messages = logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log))
            .Select(call => call.GetArguments()[2]!.ToString())
            .ToList();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(messages, Does.Contain("Running ANALYZE to update query planner statistics"));
            Assert.That(messages, Has.None.Contains("VACUUM"));
        }
    }
}
