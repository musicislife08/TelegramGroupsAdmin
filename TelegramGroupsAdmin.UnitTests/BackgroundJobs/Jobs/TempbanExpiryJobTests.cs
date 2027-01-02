using System.Text.Json;
using NSubstitute;
using Quartz;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.BackgroundJobs.Jobs;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services.Bot;
using TelegramGroupsAdmin.Telegram.Services.Identity;
using TelegramGroupsAdmin.Telegram.Services.Moderation;
using TelegramGroupsAdmin.UnitTests.TestHelpers;

namespace TelegramGroupsAdmin.UnitTests.BackgroundJobs.Jobs;

[TestFixture]
public class TempbanExpiryJobTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private IBotModerationService _moderation = null!;
    private IUserIdentityService _identities = null!;
    private ITelegramUserRepository _users = null!;
    private CapturingLogger<TempbanExpiryJob> _logger = null!;
    private TempbanExpiryJob _job = null!;

    [SetUp]
    public void SetUp()
    {
        _moderation = Substitute.For<IBotModerationService>();
        _identities = Substitute.For<IUserIdentityService>();
        _users = Substitute.For<ITelegramUserRepository>();
        _logger = new CapturingLogger<TempbanExpiryJob>();
        _job = new TempbanExpiryJob(
            _logger, _moderation, _identities, _users, new FixedTimeProvider(Now), new JobMetrics());
    }

    private static IJobExecutionContext ContextWith(TempbanExpiryJobPayload payload)
    {
        var context = Substitute.For<IJobExecutionContext>();
        context.MergedJobDataMap.Returns(new JobDataMap { { JobDataKeys.PayloadJson, JsonSerializer.Serialize(payload) } });
        return context;
    }

    [Test]
    public async Task Execute_ResolvesUserByIdBeforeUnbanning()
    {
        // The payload holds the identity captured when the tempban was issued; the unban
        // uses the identity re-resolved by id.
        _identities.ResolveAsync(7, Arg.Any<CancellationToken>()).Returns(UserIdentity.ForTest(7, "Current"));
        _moderation.UnbanUserAsync(Arg.Any<UnbanIntent>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = true });
        _users.GetTempBanExpiryAsync(7, Arg.Any<CancellationToken>()).Returns(Now);

        await _job.Execute(ContextWith(new TempbanExpiryJobPayload(UserIdentity.ForTest(7, "Stale"), "spam", Now)));

        await _moderation.Received(1).UnbanUserAsync(
            Arg.Is<UnbanIntent>(i => i!.User.Id == 7 && i.User.DisplayName == "Current"), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Execute_PermanentlyBanned_DoesNotUnban()
    {
        GivenBanEnding(null);

        await _job.Execute(DueContext());

        await _moderation.DidNotReceive().UnbanUserAsync(Arg.Any<UnbanIntent>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Execute_BanNotDueYet_DoesNotUnban()
    {
        GivenBanEnding(Now.AddHours(1));

        await _job.Execute(DueContext());

        await _moderation.DidNotReceive().UnbanUserAsync(Arg.Any<UnbanIntent>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Execute_FiresJustBeforeTheEndDate_Unbans()
    {
        var banEndsAt = Now.AddMilliseconds(900);
        GivenBanEnding(banEndsAt);
        _moderation.UnbanUserAsync(Arg.Any<UnbanIntent>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = true });

        await _job.Execute(DueContext());

        await _moderation.Received(1).UnbanUserAsync(
            Arg.Is<UnbanIntent>(i => i!.User.Id == 7 && i.RequireAllChats && i.OnlyIfBanEndsAt == banEndsAt), Arg.Any<CancellationToken>());
    }

    [Test]
    public void Execute_UnbanFails_Throws()
    {
        GivenBanEnding(Now.AddMinutes(-1));
        _moderation.UnbanUserAsync(Arg.Any<UnbanIntent>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = false, ErrorMessage = "1 chat failed" });

        Assert.ThrowsAsync<InvalidOperationException>(() => _job.Execute(DueContext()).AsTask());
    }

    [Test]
    public void Execute_BanReplacedMeanwhile_FinishesWithoutAnError()
    {
        GivenBanEnding(Now.AddMinutes(-1));
        _moderation.UnbanUserAsync(Arg.Any<UnbanIntent>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = true, BanReplaced = true });

        Assert.DoesNotThrowAsync(() => _job.Execute(DueContext()).AsTask());
        Assert.That(_logger.Entries.Select(e => e.Message), Has.None.Contain("Completed tempban expiry"));
    }

    private void GivenBanEnding(DateTimeOffset? expiresAt)
    {
        _identities.ResolveAsync(7, Arg.Any<CancellationToken>()).Returns(UserIdentity.ForTest(7, "Current"));
        _users.GetTempBanExpiryAsync(7, Arg.Any<CancellationToken>()).Returns(expiresAt);
    }

    private static IJobExecutionContext DueContext() =>
        ContextWith(new TempbanExpiryJobPayload(UserIdentity.ForTest(7, "Stale"), "spam", Now));
}
