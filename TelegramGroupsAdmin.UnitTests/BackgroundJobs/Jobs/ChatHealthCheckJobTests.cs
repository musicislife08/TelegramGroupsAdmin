using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Jobs;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.Configuration.Models;
using TelegramGroupsAdmin.Configuration.Services;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Telegram.Services;

namespace TelegramGroupsAdmin.UnitTests.BackgroundJobs.Jobs;

[TestFixture]
public class ChatHealthCheckJobTests
{
    private const long ChatId = -100123;

    private IChatHealthRefreshOrchestrator _orchestrator = null!;
    private ChatHealthCheckJob _job = null!;

    [SetUp]
    public void SetUp()
    {
        _orchestrator = Substitute.For<IChatHealthRefreshOrchestrator>();
        var configService = Substitute.For<IConfigService>();
        configService.GetTelegramBotAsync().Returns(new TelegramBotConfig { BotEnabled = true });
        _job = new ChatHealthCheckJob(
            _orchestrator, configService, NullLogger<ChatHealthCheckJob>.Instance, new JobMetrics());
    }

    [Test]
    public async Task Execute_PayloadOnTheTrigger_ChecksThatChat()
    {
        var context = ContextWith(
            jobData: new JobDataMap(),
            mergedData: PayloadData(new ChatHealthCheckPayload { ChatId = ChatId }));

        await _job.Execute(context);

        await AssertCheckedOnlyThatChat();
    }

    [Test]
    public async Task Execute_PayloadOnTheJob_ChecksThatChat()
    {
        // QuartzJobScheduler puts the payload on the job, and Quartz merges it into the merged map.
        var data = PayloadData(new ChatHealthCheckPayload { ChatId = ChatId });
        var context = ContextWith(jobData: data, mergedData: data);

        await _job.Execute(context);

        await AssertCheckedOnlyThatChat();
    }

    [Test]
    public async Task Execute_EmptyPayload_ChecksAllChats()
    {
        // Run Now sends {} for this job.
        var context = ContextWith(jobData: new JobDataMap(), mergedData: PayloadData(new { }));

        await _job.Execute(context);

        await _orchestrator.Received(1).RefreshAllHealthAsync(Arg.Any<CancellationToken>());
        await _orchestrator.DidNotReceive().RefreshSingleChatAsync(
            Arg.Any<ChatIdentity>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    private static JobDataMap PayloadData(object payload) =>
        new() { { JobDataKeys.PayloadJson, JsonSerializer.Serialize(payload) } };

    private static IJobExecutionContext ContextWith(JobDataMap jobData, JobDataMap mergedData)
    {
        var context = Substitute.For<IJobExecutionContext>();
        context.JobDetail.JobDataMap.Returns(jobData);
        context.MergedJobDataMap.Returns(mergedData);
        return context;
    }

    private async Task AssertCheckedOnlyThatChat()
    {
        await _orchestrator.Received(1).RefreshSingleChatAsync(
            Arg.Is<ChatIdentity>(c => c!.Id == ChatId), true, Arg.Any<CancellationToken>());
        await _orchestrator.DidNotReceive().RefreshAllHealthAsync(Arg.Any<CancellationToken>());
    }
}
