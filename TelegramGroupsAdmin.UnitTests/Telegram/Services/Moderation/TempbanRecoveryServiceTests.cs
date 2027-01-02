using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Telegram.Models;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services.Identity;
using TelegramGroupsAdmin.Telegram.Services.Moderation;
using TelegramGroupsAdmin.UnitTests.TestHelpers;

namespace TelegramGroupsAdmin.UnitTests.Telegram.Services.Moderation;

[TestFixture]
public class TempbanRecoveryServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private ITelegramUserRepository _users = null!;
    private IUserIdentityService _identities = null!;
    private IJobScheduler _scheduler = null!;
    private CapturingLogger<TempbanRecoveryService> _logger = null!;
    private TempbanRecoveryService _service = null!;

    [SetUp]
    public void SetUp()
    {
        _users = Substitute.For<ITelegramUserRepository>();
        _identities = Substitute.For<IUserIdentityService>();
        _identities.ResolveManyAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<long>>().Select(id => UserIdentity.ForTest(id)).ToList());
        _scheduler = Substitute.For<IJobScheduler>();
        _logger = new CapturingLogger<TempbanRecoveryService>();
        _service = new TempbanRecoveryService(
            _users, _identities, _scheduler, new FixedTimeProvider(Now), _logger);
    }

    private void GivenTempBans(params TempBan[] bans) =>
        _users.GetTempBansAsync(Arg.Any<CancellationToken>()).Returns(bans);

    private Task AssertQueued(TempBan ban, int delaySeconds) =>
        _scheduler.Received(1).ScheduleJobAsync(
            "TempbanExpiry",
            Arg.Is<TempbanExpiryJobPayload>(p =>
                p!.User.Id == ban.TelegramUserId && p.ExpiresAt == ban.ExpiresAt && p.Reason == "Temporary ban"),
            delaySeconds,
            $"TempbanExpiry_{ban.TelegramUserId}",
            Arg.Any<CancellationToken>());

    [Test]
    public async Task RecoverAsync_OverdueBan_QueuesExpiryNow()
    {
        var ban = new TempBan(7, Now.AddHours(-1));
        GivenTempBans(ban);

        await _service.RecoverAsync();

        await AssertQueued(ban, delaySeconds: 0);
    }

    [Test]
    public async Task RecoverAsync_RunningBan_QueuesExpiryAtItsEnd()
    {
        // Rounded up: a job that fires early would find the ban still running
        var ban = new TempBan(7, Now.AddSeconds(90.5));
        GivenTempBans(ban);

        await _service.RecoverAsync();

        await AssertQueued(ban, delaySeconds: 91);
    }

    [Test]
    public async Task RecoverAsync_OneUserFails_StillQueuesTheOthers()
    {
        var failing = new TempBan(7, Now.AddHours(-1));
        var other = new TempBan(8, Now.AddHours(-1));
        GivenTempBans(failing, other);
        _scheduler.ScheduleJobAsync(
                Arg.Any<string>(),
                Arg.Any<TempbanExpiryJobPayload>(),
                Arg.Any<int>(),
                $"TempbanExpiry_{failing.TelegramUserId}",
                Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("scheduler unavailable"));

        await _service.RecoverAsync();

        await AssertQueued(other, delaySeconds: 0);
    }

    [TestCase(-1, LogLevel.Information)]
    [TestCase(1, LogLevel.Debug)]
    public async Task RecoverAsync_LogsTheSummaryAsInformationOnlyWhenABanIsOverdue(int endsInHours, LogLevel expected)
    {
        GivenTempBans(new TempBan(7, Now.AddHours(endsInHours)));

        await _service.RecoverAsync();

        Assert.That(_logger.Entries.Single().Level, Is.EqualTo(expected));
    }

    [Test]
    public async Task RecoverAsync_NoTempBans_LogsTheSummaryAtDebug()
    {
        GivenTempBans();

        await _service.RecoverAsync();

        Assert.That(_logger.Entries.Single().Level, Is.EqualTo(LogLevel.Debug));
    }
}
