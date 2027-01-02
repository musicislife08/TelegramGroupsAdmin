using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Jobs;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.ContentDetection.Services.Blocklists;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.JobPayloads;

namespace TelegramGroupsAdmin.UnitTests.BackgroundJobs.Jobs;

[TestFixture]
public class BlocklistSyncJobTests
{
    [Test]
    public async Task Execute_PayloadOnTheTrigger_RebuildsTheCache()
    {
        var syncService = Substitute.For<IBlocklistSyncService>();
        var job = new BlocklistSyncJob(syncService, NullLogger<BlocklistSyncJob>.Instance, new JobMetrics());

        // A manual trigger puts the payload on the trigger, so only the merged map has it.
        var context = Substitute.For<IJobExecutionContext>();
        context.JobDetail.JobDataMap.Returns(new JobDataMap());
        context.MergedJobDataMap.Returns(new JobDataMap
        {
            { JobDataKeys.PayloadJson, JsonSerializer.Serialize(new BlocklistSyncJobPayload(ChatId: 0, ForceRebuild: true)) }
        });

        await job.Execute(context);

        await syncService.Received(1).RebuildCacheAsync(0, Arg.Any<CancellationToken>());
        await syncService.DidNotReceive().SyncAllAsync(Arg.Any<CancellationToken>());
    }
}
