using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Telegram.Bot;
using TelegramGroupsAdmin.Configuration.Models;
using TelegramGroupsAdmin.Configuration.Services;
using TelegramGroupsAdmin.Telegram.Metrics;
using TelegramGroupsAdmin.Telegram.Services;
using TelegramGroupsAdmin.Telegram.Services.BackgroundServices;
using TelegramGroupsAdmin.Telegram.Services.BotCommands;
using TelegramGroupsAdmin.UnitTests.TestHelpers;

namespace TelegramGroupsAdmin.UnitTests.Telegram.Services.BackgroundServices;

/// <summary>
/// Bot startup failures. The polling task runs detached from ExecuteAsync, so a failure must be
/// reported when it happens and must not resurface at shutdown: since .NET 11 the host rethrows
/// whatever a BackgroundService ends with, which would turn a stop into a failed exit.
/// </summary>
[TestFixture]
public class TelegramBotPollingHostTests
{
    private ITelegramBotClientFactory _botFactory = null!;
    private CapturingLogger<TelegramBotPollingHost> _logger = null!;
    private ServiceProvider _provider = null!;
    private TaskCompletionSource _clientRequested = null!;

    [SetUp]
    public void SetUp()
    {
        var configService = Substitute.For<IConfigService>();
        configService.GetTelegramBotAsync(Arg.Any<CancellationToken>())
            .Returns(new TelegramBotConfig { BotEnabled = true });

        var services = new ServiceCollection();
        services.AddSingleton(configService);
        _provider = services.BuildServiceProvider();

        _clientRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _botFactory = Substitute.For<ITelegramBotClientFactory>();
        _botFactory.GetBotClientAsync().Returns(_ =>
        {
            _clientRequested.TrySetResult();
            return Task.FromException<ITelegramBotClient>(new InvalidOperationException("bot token rejected"));
        });

        _logger = new CapturingLogger<TelegramBotPollingHost>();
    }

    [TearDown]
    public void TearDown()
    {
        _botFactory.Dispose();
        _provider.Dispose();
    }

    private TelegramBotPollingHost CreateHost() => new(
        _botFactory,
        Substitute.For<IUpdateRouter>(),
        Substitute.For<ITelegramBotService>(),
        new CommandRouter(NullLogger<CommandRouter>.Instance, _provider, new PipelineMetrics()),
        _provider.GetRequiredService<IServiceScopeFactory>(),
        _logger);

    [Test]
    public async Task BotStartupFails_LogsErrorAndStopsCleanly()
    {
        using var host = CreateHost();
        await host.StartAsync(CancellationToken.None);
        await _clientRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await host.StopAsync(CancellationToken.None);

        Assert.Multiple(() =>
        {
            Assert.That(async () => await host.ExecuteTask!, Throws.Nothing,
                "a failed bot start must not fault the hosted service at shutdown");
            Assert.That(_logger.Entries.Count(e => e.Level == LogLevel.Error), Is.EqualTo(1),
                "the startup failure is logged once, when it happens");
        });
    }
}
