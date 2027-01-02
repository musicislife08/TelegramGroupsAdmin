using System.Text.Json;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Jobs;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.Configuration.Models;
using TelegramGroupsAdmin.Configuration.Services;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Telegram.Services;
using TelegramGroupsAdmin.Telegram.Services.Moderation;
using TelegramGroupsAdmin.UnitTests.TestHelpers;

namespace TelegramGroupsAdmin.UnitTests.BackgroundJobs.Jobs;

[TestFixture]
public class ChatHealthCheckJobTests
{
    private const long ChatId = -100123;

    private IChatHealthRefreshOrchestrator _orchestrator = null!;
    private ITempbanRecoveryService _recovery = null!;
    private IConfigService _configService = null!;
    private CapturingLogger<ChatHealthCheckJob> _logger = null!;
    private ChatHealthCheckJob _job = null!;

    [SetUp]
    public void SetUp()
    {
        _orchestrator = Substitute.For<IChatHealthRefreshOrchestrator>();
        _recovery = Substitute.For<ITempbanRecoveryService>();
        _configService = Substitute.For<IConfigService>();
        _configService.GetTelegramBotAsync().Returns(new TelegramBotConfig { BotEnabled = true });
        _logger = new CapturingLogger<ChatHealthCheckJob>();
        _job = new ChatHealthCheckJob(
            _orchestrator, _recovery, _configService, _logger, new JobMetrics());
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

    [Test]
    public async Task Execute_AllChats_RecoversTempBansAfterTheCheck()
    {
        await _job.Execute(AllChatsContext());

        Received.InOrder(() =>
        {
            _orchestrator.RefreshAllHealthAsync(Arg.Any<CancellationToken>());
            _recovery.RecoverAsync(Arg.Any<CancellationToken>());
        });
    }

    [Test]
    public async Task Execute_SingleChat_DoesNotRecoverTempBans()
    {
        await _job.Execute(ContextWith(
            jobData: new JobDataMap(),
            mergedData: PayloadData(new ChatHealthCheckPayload { ChatId = ChatId })));

        await AssertCheckedOnlyThatChat();
        await _recovery.DidNotReceive().RecoverAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Execute_BotDisabled_DoesNothing()
    {
        _configService.GetTelegramBotAsync().Returns(new TelegramBotConfig { BotEnabled = false });

        await _job.Execute(AllChatsContext());

        Assert.That(_orchestrator.ReceivedCalls(), Is.Empty);
        Assert.That(_recovery.ReceivedCalls(), Is.Empty);
    }

    [Test]
    public void Execute_RecoveryFails_TheCheckStillSucceeds()
    {
        _recovery.RecoverAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("database unavailable"));

        Assert.DoesNotThrowAsync(() => _job.Execute(AllChatsContext()).AsTask());

        using (Assert.EnterMultipleScope())
        {
            Assert.That(_logger.Entries.Count(e => e.Level == LogLevel.Error), Is.EqualTo(1));
            Assert.That(_logger.Entries.Select(e => e.Message), Has.Some.EqualTo("Chat health check completed successfully"));
        }
    }

    [Test]
    public async Task Execute_ShutdownDuringRecovery_IsNotAnError()
    {
        using var shutdown = new CancellationTokenSource();
        _recovery.RecoverAsync(Arg.Any<CancellationToken>()).Returns(_ =>
        {
            shutdown.Cancel();
            return Task.FromCanceled(shutdown.Token);
        });

        await _job.Execute(AllChatsContext(), shutdown.Token);

        await _recovery.Received(1).RecoverAsync(shutdown.Token);
        Assert.That(_logger.Entries.Select(e => e.Level), Has.None.EqualTo(LogLevel.Error));
    }

    private static IJobExecutionContext AllChatsContext() =>
        ContextWith(jobData: new JobDataMap(), mergedData: new JobDataMap());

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
