using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TelegramGroupsAdmin.Configuration.Services;
using TelegramGroupsAdmin.Core.Metrics;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Services;
using TelegramGroupsAdmin.Telegram.Models;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services;
using TelegramGroupsAdmin.Telegram.Services.Bot;
using TelegramGroupsAdmin.Telegram.Services.Bot.Handlers;
using TelegramGroupsAdmin.Telegram.Services.Identity;

namespace TelegramGroupsAdmin.UnitTests.Telegram.Services.Bot;

/// <summary>
/// Which active chats an action missed for a reason that may pass. A temp ban is kept while there are any.
/// </summary>
[TestFixture]
public class BotChatServiceUndeterminedChatsTests
{
    private static readonly ChatIdentity ActedOn = new(-100001, "Acted on");
    private static readonly ChatIdentity Other = new(-100002, "Other");

    private ChatHealthCache _healthCache = null!;
    private BotChatService _sut = null!;

    [SetUp]
    public void SetUp()
    {
        _healthCache = new ChatHealthCache(NullLogger<ChatHealthCache>.Instance, new CacheMetrics());
        SetHealth(ActedOn, ChatHealthStatusType.Healthy, ChatAccessOutcome.BotIsAdmin);
        var managedChats = Substitute.For<IManagedChatsRepository>();
        managedChats.GetActiveChatsAsync(Arg.Any<CancellationToken>()).Returns([ActiveChat(ActedOn), ActiveChat(Other)]);

        _sut = new BotChatService(
            Substitute.For<IBotChatHandler>(),
            Substitute.For<IChatCache>(),
            _healthCache,
            Substitute.For<IConfigService>(),
            managedChats,
            Substitute.For<IChatAdminsRepository>(),
            Substitute.For<ITelegramUserRepository>(),
            Substitute.For<IUserIdentityService>(),
            Substitute.For<IUserActionsRepository>(),
            Substitute.For<IAdminNotificationService>(),
            new ApiMetrics(),
            NullLogger<BotChatService>.Instance);
    }

    [Test]
    public async Task ChatNotCheckedYet_IsUndetermined()
    {
        Assert.That(await _sut.GetUndeterminedChatsAsync([ActedOn]), Is.EqualTo([Other]));
    }

    [Test]
    public async Task ChatWithNoAnswer_IsUndetermined()
    {
        SetHealth(Other, ChatHealthStatusType.Error, ChatAccessOutcome.NoAnswer);

        Assert.That(await _sut.GetUndeterminedChatsAsync([ActedOn]), Is.EqualTo([Other]));
    }

    [Test]
    public async Task ChatThatTurnedHealthyAfterTheAction_IsUndetermined()
    {
        SetHealth(Other, ChatHealthStatusType.Healthy, ChatAccessOutcome.BotIsAdmin);

        Assert.That(await _sut.GetUndeterminedChatsAsync([ActedOn]), Is.EqualTo([Other]));
    }

    [TestCase(ChatHealthStatusType.Error, ChatAccessOutcome.NoAccess)]
    [TestCase(ChatHealthStatusType.Warning, ChatAccessOutcome.NoAccess)]
    [TestCase(ChatHealthStatusType.Warning, ChatAccessOutcome.BotIsAdmin)]
    [TestCase(ChatHealthStatusType.NotApplicable, ChatAccessOutcome.NotApplicable)]
    public async Task ChatWithADefiniteAnswer_IsLeftOut(ChatHealthStatusType status, ChatAccessOutcome outcome)
    {
        SetHealth(Other, status, outcome);

        Assert.That(await _sut.GetUndeterminedChatsAsync([ActedOn]), Is.Empty);
    }

    [Test]
    public async Task ActedOnChatThatNoLongerAnswers_IsLeftOut()
    {
        SetHealth(ActedOn, ChatHealthStatusType.Error, ChatAccessOutcome.NoAnswer);
        SetHealth(Other, ChatHealthStatusType.Error, ChatAccessOutcome.NoAccess);

        Assert.That(await _sut.GetUndeterminedChatsAsync([ActedOn]), Is.Empty);
    }

    private void SetHealth(ChatIdentity chat, ChatHealthStatusType status, ChatAccessOutcome outcome) =>
        _healthCache.SetHealth(chat.Id, new ChatHealthStatus { Chat = chat, Status = status, AccessOutcome = outcome });

    private static ManagedChatRecord ActiveChat(ChatIdentity chat) => new(
        chat, ManagedChatType.Supergroup, BotChatStatus.Administrator, IsAdmin: true, AddedAt: default,
        IsActive: true, IsDeleted: false, LastSeenAt: null, SettingsJson: null, ChatIconPath: null);
}
