using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Jobs;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.Configuration.Models;
using TelegramGroupsAdmin.Configuration.Services;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services.Media;

namespace TelegramGroupsAdmin.UnitTests.BackgroundJobs.Jobs;

[TestFixture]
public class RefreshUserPhotosJobTests
{
    [Test]
    public async Task Execute_PayloadOnTheTrigger_UsesItsDaysBack()
    {
        var configService = Substitute.For<IConfigService>();
        configService.GetTelegramBotAsync().Returns(new TelegramBotConfig { BotEnabled = true });
        var users = Substitute.For<ITelegramUserRepository>();
        users.GetActiveUsersAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);

        await using var provider = new ServiceCollection()
            .AddSingleton(configService)
            .AddSingleton(users)
            .AddSingleton(Substitute.For<IMediaRefetchQueueService>())
            .BuildServiceProvider();
        var job = new RefreshUserPhotosJob(
            NullLogger<RefreshUserPhotosJob>.Instance,
            provider.GetRequiredService<IServiceScopeFactory>(),
            new JobMetrics());

        // A manual trigger puts the payload on the trigger, so only the merged map has it.
        var context = Substitute.For<IJobExecutionContext>();
        context.JobDetail.JobDataMap.Returns(new JobDataMap());
        context.MergedJobDataMap.Returns(new JobDataMap
        {
            { JobDataKeys.PayloadJson, JsonSerializer.Serialize(new RefreshUserPhotosPayload { DaysBack = 3 }) }
        });

        await job.Execute(context);

        await users.Received(1).GetActiveUsersAsync(3, Arg.Any<CancellationToken>());
    }
}
