using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Jobs;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.Configuration.Services;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Services;
using TelegramGroupsAdmin.Data;
using TelegramGroupsAdmin.IntegrationTests.TestHelpers;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services;
using TelegramGroupsAdmin.Telegram.Services.Bot;
using TelegramGroupsAdmin.Telegram.Services.Bot.Handlers;
using TelegramGroupsAdmin.Telegram.Services.DmCelebrations;
using TelegramGroupsAdmin.Telegram.Services.Identity;
using TelegramGroupsAdmin.Telegram.Services.Moderation;
using TelegramGroupsAdmin.Telegram.Services.Moderation.Actions;
using TelegramGroupsAdmin.Telegram.Services.Moderation.Handlers;
using TelegramGroupsAdmin.Telegram.Services.UserApi;

namespace TelegramGroupsAdmin.IntegrationTests.Telegram;

/// <summary>
/// A temp ban whose expiry job was lost: startup recovery queues a new one and the job lifts the ban.
/// Real repository, ban handler, moderation service and job on a golden clone; only Telegram, the
/// scheduler and the moderation collaborators an unban does not depend on are substituted.
/// </summary>
[TestFixture]
public class TempbanRecoveryTests
{
    private const long UserId = GoldenDatasetConstants.UsersPage.ExpiredBanUserId;

    private MigrationTestHelper _testHelper = null!;
    private ServiceProvider _serviceProvider = null!;
    private TelegramUserRepository _users = null!;
    private ITelegramApiClient _apiClient = null!;
    private IJobScheduler _scheduler = null!;
    private BotBanHandler _banHandler = null!;
    private TempbanRecoveryService _recovery = null!;
    private TempbanExpiryJob _job = null!;

    [SetUp]
    public async Task SetUp()
    {
        _testHelper = new MigrationTestHelper();
        await _testHelper.CreateDatabaseFromGoldenTemplateAsync();

        var services = new ServiceCollection();
        services.AddDbContextFactory<AppDbContext>(options => options.UseNpgsql(_testHelper.ConnectionString));
        _serviceProvider = services.BuildServiceProvider();

        _users = new TelegramUserRepository(
            _serviceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>(),
            NullLogger<TelegramUserRepository>.Instance);

        var chatService = Substitute.For<IBotChatService>();
        chatService.GetHealthyChatIdentities()
            .Returns([ChatIdentity.FromId(GoldenDatasetConstants.Chats.MainChatId)]);
        _apiClient = Substitute.For<ITelegramApiClient>();
        var clientFactory = Substitute.For<ITelegramBotClientFactory>();
        clientFactory.GetApiClientAsync().Returns(_apiClient);
        _scheduler = Substitute.For<IJobScheduler>();

        _banHandler = new BotBanHandler(
            chatService, clientFactory, _scheduler, _users, NullLogger<BotBanHandler>.Instance);
        var identities = new UserIdentityService(
            _users,
            Substitute.For<IProfileScanGate>(),
            Substitute.For<IUserActionsRepository>(),
            NullLogger<UserIdentityService>.Instance);
        var moderation = new BotModerationService(
            _banHandler,
            Substitute.For<ITrustHandler>(),
            Substitute.For<IWarnHandler>(),
            Substitute.For<IBotModerationMessageHandler>(),
            Substitute.For<IBotRestrictHandler>(),
            Substitute.For<IReportCleanupHandler>(),
            Substitute.For<IWelcomeCleanupHandler>(),
            Substitute.For<IAuditHandler>(),
            Substitute.For<INotificationHandler>(),
            Substitute.For<ITrainingHandler>(),
            Substitute.For<IBanCelebrationService>(),
            Substitute.For<IBanCelebrationSubscriptionService>(),
            Substitute.For<IReportService>(),
            Substitute.For<IAdminNotificationService>(),
            _users,
            Substitute.For<IConfigService>(),
            NullLogger<BotModerationService>.Instance);

        _recovery = new TempbanRecoveryService(
            _users, identities, _scheduler, TimeProvider.System, NullLogger<TempbanRecoveryService>.Instance);
        _job = new TempbanExpiryJob(
            NullLogger<TempbanExpiryJob>.Instance, moderation, identities, _users, TimeProvider.System, new JobMetrics());
    }

    [TearDown]
    public async Task TearDown()
    {
        await _serviceProvider.DisposeAsync();
        _testHelper.Dispose();
    }

    [Test]
    public async Task OverdueTempBan_IsLifted()
    {
        await AssertOverdueTempBanAsync();
        long permanentlyBannedId;
        await using (var ctx = await OpenContextAsync())
        {
            permanentlyBannedId = await ctx.TelegramUsers
                .Where(u => u.IsBanned && u.BanExpiresAt == null)
                .OrderBy(u => u.TelegramUserId)
                .Select(u => u.TelegramUserId)
                .FirstAsync();
        }

        var payload = await RecoverExpiryPayloadAsync();
        await _job.Execute(ContextWith(payload));

        await _apiClient.Received(1).UnbanChatMemberAsync(
            GoldenDatasetConstants.Chats.MainChatId, UserId, true, Arg.Any<CancellationToken>());
        await using var after = await OpenContextAsync();
        var row = await after.TelegramUsers.AsNoTracking().SingleAsync(u => u.TelegramUserId == UserId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(row.IsBanned, Is.False);
            Assert.That(row.BanExpiresAt, Is.Null);
            Assert.That(QueuedUserIds(), Does.Not.Contain(permanentlyBannedId), "a permanent ban gets no expiry");
        }
    }

    [Test]
    public async Task OverdueTempBan_ChatFails_KeepsTheBan()
    {
        var storedExpiry = await AssertOverdueTempBanAsync();
        _apiClient.UnbanChatMemberAsync(
                Arg.Any<long>(), Arg.Any<long>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("Telegram unreachable"));

        var payload = await RecoverExpiryPayloadAsync();

        Assert.ThrowsAsync<InvalidOperationException>(() => _job.Execute(ContextWith(payload)).AsTask());
        await using var after = await OpenContextAsync();
        var row = await after.TelegramUsers.AsNoTracking().SingleAsync(u => u.TelegramUserId == UserId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(row.IsBanned, Is.True);
            Assert.That(row.BanExpiresAt, Is.EqualTo(storedExpiry));
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task OverdueTempBan_NewBanWhileUnbanning_IsKept(bool permanent)
    {
        await AssertOverdueTempBanAsync();
        var payload = await RecoverExpiryPayloadAsync();
        DateTimeOffset? newExpiry = null;

        // What is under test: an admin bans the user again while the job is calling Telegram
        _apiClient.UnbanChatMemberAsync(
                Arg.Any<long>(), UserId, Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                var user = UserIdentity.ForTest(UserId);
                if (permanent)
                    await _banHandler.BanAsync(user, Actor.FromSystem("test"), "Banned again");
                else
                    newExpiry = (await _banHandler.TempBanAsync(
                        user, Actor.FromSystem("test"), TimeSpan.FromDays(1), "Banned again")).ExpiresAt;
            });

        await _job.Execute(ContextWith(payload));

        await using var after = await OpenContextAsync();
        var row = await after.TelegramUsers.AsNoTracking().SingleAsync(u => u.TelegramUserId == UserId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(row.IsBanned, Is.True);
            Assert.That(row.BanExpiresAt, Is.EqualTo(newExpiry).Within(TimeSpan.FromMicroseconds(1)));
            Assert.That(newExpiry.HasValue, Is.EqualTo(!permanent));
        }
    }

    private Task<AppDbContext> OpenContextAsync() =>
        _serviceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();

    /// <summary>Precondition guard: canonical must still carry the edited shape.</summary>
    private async Task<DateTimeOffset?> AssertOverdueTempBanAsync()
    {
        await using var ctx = await OpenContextAsync();
        var row = await ctx.TelegramUsers.AsNoTracking().SingleAsync(u => u.TelegramUserId == UserId);
        Assert.That(row.IsBanned && row.BanExpiresAt < DateTimeOffset.UtcNow, Is.True,
            "canonical anchor must be is_banned=true with an expired ban_expires_at");
        return row.BanExpiresAt;
    }

    private async Task<TempbanExpiryJobPayload> RecoverExpiryPayloadAsync()
    {
        await _recovery.RecoverAsync();

        return _scheduler.ReceivedCalls()
            .Select(call => call.GetArguments()[1])
            .OfType<TempbanExpiryJobPayload>()
            .Single(p => p.User.Id == UserId);
    }

    private IEnumerable<long> QueuedUserIds() =>
        _scheduler.ReceivedCalls()
            .Select(call => call.GetArguments()[1])
            .OfType<TempbanExpiryJobPayload>()
            .Select(p => p.User.Id);

    private static IJobExecutionContext ContextWith(TempbanExpiryJobPayload payload)
    {
        var context = Substitute.For<IJobExecutionContext>();
        context.MergedJobDataMap.Returns(new JobDataMap { { JobDataKeys.PayloadJson, JsonSerializer.Serialize(payload) } });
        return context;
    }
}
