using Microsoft.Extensions.Logging;
using NSubstitute;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using TelegramGroupsAdmin.Configuration;
using TelegramGroupsAdmin.Core.Imaging;
using TelegramGroupsAdmin.Core.Metrics;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Services;
using TelegramGroupsAdmin.Telegram.Metrics;
using TelegramGroupsAdmin.Telegram.Models;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services;
using TelegramGroupsAdmin.Telegram.Services.Bot;
using TelegramGroupsAdmin.Telegram.Services.Bot.Handlers;

namespace TelegramGroupsAdmin.UnitTests.Telegram.Services;

/// <summary>
/// Unit tests for ChatHealthRefreshOrchestrator.
/// Covers the rule that a chat's active flag mirrors what Telegram definitely says about the bot:
/// admin writes active, no access writes inactive, and anything that is not a definite answer
/// (timeouts, transport errors, rate limits, server errors) writes nothing.
/// </summary>
[TestFixture]
public class ChatHealthRefreshOrchestratorTests
{
    private const long ChatAId = 100L;
    private const long ChatBId = 200L;
    private const long BotId = 999L;
    private const string DetectionOffLine = "Spam detection is off for this chat";

    private ITelegramConfigLoader _configLoader = null!;
    private IChatCache _chatCache = null!;
    private IChatHealthCache _healthCache = null!;
    private IManagedChatsRepository _managedChatsRepository = null!;
    private ILinkedChannelsRepository _linkedChannelsRepository = null!;
    private IBotChatHandler _chatHandler = null!;
    private IBotUserHandler _userHandler = null!;
    private IBotUserService _userService = null!;
    private IBotChatService _chatService = null!;
    private TelegramPhotoService _photoService = null!;
    private IPhotoHashService _photoHashService = null!;
    private IAdminNotificationService _notificationService = null!;
    private ChatMetrics _chatMetrics = null!;
    private ILogger<ChatHealthRefreshOrchestrator> _logger = null!;

    private ChatHealthRefreshOrchestrator _orchestrator = null!;

    private static ChatIdentity ChatA => ChatIdentity.FromId(ChatAId);
    private static ChatIdentity ChatB => ChatIdentity.FromId(ChatBId);

    [SetUp]
    public void SetUp()
    {
        _configLoader = Substitute.For<ITelegramConfigLoader>();
        _chatCache = Substitute.For<IChatCache>();
        _healthCache = Substitute.For<IChatHealthCache>();
        _managedChatsRepository = Substitute.For<IManagedChatsRepository>();
        _linkedChannelsRepository = Substitute.For<ILinkedChannelsRepository>();
        _chatHandler = Substitute.For<IBotChatHandler>();
        _userHandler = Substitute.For<IBotUserHandler>();
        _userService = Substitute.For<IBotUserService>();
        _chatService = Substitute.For<IBotChatService>();
        _photoService = Substitute.ForPartsOf<TelegramPhotoService>(
            Substitute.For<ILogger<TelegramPhotoService>>(),
            Substitute.For<IBotMediaService>(),
            Substitute.For<IBotChatService>(),
            new SkiaImageProcessor(),
            Microsoft.Extensions.Options.Options.Create(new AppOptions { DataPath = Path.GetTempPath() }));
        _photoHashService = Substitute.For<IPhotoHashService>();
        _notificationService = Substitute.For<IAdminNotificationService>();
        _chatMetrics = new ChatMetrics(_chatCache);
        _logger = Substitute.For<ILogger<ChatHealthRefreshOrchestrator>>();

        _orchestrator = new ChatHealthRefreshOrchestrator(
            _configLoader,
            _chatCache,
            _healthCache,
            _managedChatsRepository,
            _linkedChannelsRepository,
            _chatHandler,
            _userHandler,
            _userService,
            _chatService,
            _photoService,
            _photoHashService,
            _notificationService,
            _chatMetrics,
            new ApiMetrics(),
            _logger);
    }

    private static ChatFullInfo MakeSupergroup(long chatId) => new()
    {
        Id = chatId,
        Type = ChatType.Supergroup
    };

    private static ChatMemberMember MakeMember(long userId) => new()
    {
        User = new User { Id = userId }
    };

    private static ChatMemberAdministrator MakeAdmin(bool canDelete = true, bool canRestrict = true) => new()
    {
        User = new User { Id = BotId },
        CanDeleteMessages = canDelete,
        CanRestrictMembers = canRestrict
    };

    /// <summary>Chat A is a reachable supergroup and Telegram reports the bot's membership as <paramref name="botMember"/>.</summary>
    private void ArrangeReachable(ChatMember botMember)
    {
        _chatHandler.GetChatAsync(ChatAId, Arg.Any<CancellationToken>()).Returns(MakeSupergroup(ChatAId));
        _userService.GetBotIdAsync(Arg.Any<CancellationToken>()).Returns(BotId);
        _userHandler.GetChatMemberAsync(ChatAId, BotId, Arg.Any<CancellationToken>()).Returns(botMember);
    }

    private void ArrangeGetChatThrows(Exception failure) =>
        _chatHandler.GetChatAsync(ChatAId, Arg.Any<CancellationToken>())
            .Returns<ChatFullInfo>(_ => throw failure);

    private Task Refresh() =>
        _orchestrator.RefreshHealthForChatAsync(ChatA, cancellationToken: CancellationToken.None);

    #region Definite answers write the flag

    [Test]
    public async Task BotIsAdministrator_WritesAdminStateTrue()
    {
        ArrangeReachable(MakeAdmin());

        await Refresh();

        await _managedChatsRepository.Received(1).SetBotAdminStateAsync(ChatA, true, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task BotIsPlainMember_WritesAdminStateFalse()
    {
        ArrangeReachable(MakeMember(BotId));

        await Refresh();

        await _managedChatsRepository.Received(1).SetBotAdminStateAsync(ChatA, false, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task HiddenMembersRefusal_WritesAdminStateFalse()
    {
        _chatHandler.GetChatAsync(ChatAId, Arg.Any<CancellationToken>()).Returns(MakeSupergroup(ChatAId));
        _userService.GetBotIdAsync(Arg.Any<CancellationToken>()).Returns(BotId);
        _userHandler.GetChatMemberAsync(ChatAId, BotId, Arg.Any<CancellationToken>())
            .Returns<ChatMember>(_ => throw new ApiRequestException("Bad Request: member list is hidden", 400));

        await Refresh();

        await _managedChatsRepository.Received(1).SetBotAdminStateAsync(ChatA, false, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Forbidden403_WritesAdminStateFalse()
    {
        ArrangeGetChatThrows(new ApiRequestException("Forbidden: bot was kicked from the supergroup chat", 403));

        await Refresh();

        await _managedChatsRepository.Received(1).SetBotAdminStateAsync(ChatA, false, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ChatNotFound400_WritesAdminStateFalse()
    {
        ArrangeGetChatThrows(new ApiRequestException("Bad Request: chat not found", 400));

        await Refresh();

        await _managedChatsRepository.Received(1).SetBotAdminStateAsync(ChatA, false, Arg.Any<CancellationToken>());
    }

    #endregion

    #region No definite answer writes nothing

    private static IEnumerable<Exception> NoAnswerFailures() =>
    [
        new TaskCanceledException(),
        new HttpRequestException("connection reset"),
        new RequestException("Request timed out", new TaskCanceledException()),
        new ApiRequestException("Too Many Requests: retry after 5", 429),
        new ApiRequestException("Bad Gateway", 502),
        new ApiRequestException("Bad Request: group chat was upgraded to a supergroup chat", 400),
        new InvalidOperationException("unexpected")
    ];

    [TestCaseSource(nameof(NoAnswerFailures))]
    public async Task NoDefiniteAnswer_WritesNothingAndNotifiesNobody(Exception failure)
    {
        ArrangeGetChatThrows(failure);

        await Refresh();

        await _managedChatsRepository.DidNotReceiveWithAnyArgs().SetBotAdminStateAsync(default!, default);
        await _notificationService.DidNotReceiveWithAnyArgs().SendChatHealthWarningAsync(default!, default!, default, default!);
        await _notificationService.DidNotReceiveWithAnyArgs().SendChatDetectionRestoredAsync(default!);
        _healthCache.Received(1).SetHealth(ChatAId, Arg.Is<ChatHealthStatus>(h =>
            !h!.IsReachable && h.Status == ChatHealthStatusType.Error));
    }

    /// <summary>
    /// Regression test for the 2026-11-24 incident: a Bot API outage timed out every health check
    /// and the old three-strike rule marked all chats inactive.
    /// </summary>
    [Test]
    public async Task FiveConsecutiveTimeouts_NeverWriteTheFlag()
    {
        ArrangeGetChatThrows(new TaskCanceledException());

        for (var i = 0; i < 5; i++)
            await Refresh();

        await _managedChatsRepository.DidNotReceiveWithAnyArgs().SetBotAdminStateAsync(default!, default);
    }

    [Test]
    public async Task PrivateChat_WritesNothing()
    {
        _chatHandler.GetChatAsync(ChatAId, Arg.Any<CancellationToken>())
            .Returns(new ChatFullInfo { Id = ChatAId, Type = ChatType.Private });

        await Refresh();

        await _managedChatsRepository.DidNotReceiveWithAnyArgs().SetBotAdminStateAsync(default!, default);
        await _notificationService.DidNotReceiveWithAnyArgs().SendChatHealthWarningAsync(default!, default!, default, default!);
    }

    #endregion

    #region First answer wins

    [Test]
    public async Task AdminAnswerThenAdminListTimesOut_StillWritesTrue()
    {
        ArrangeReachable(MakeAdmin());
        _chatHandler.GetChatAdministratorsAsync(ChatAId, Arg.Any<CancellationToken>())
            .Returns<ChatMember[]>(_ => throw new TaskCanceledException());

        await Refresh();

        await _managedChatsRepository.Received(1).SetBotAdminStateAsync(ChatA, true, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AdminAnswerThenForbiddenOnAdminList_StillWritesTrue()
    {
        ArrangeReachable(MakeAdmin());
        _chatHandler.GetChatAdministratorsAsync(ChatAId, Arg.Any<CancellationToken>())
            .Returns<ChatMember[]>(_ => throw new ApiRequestException("Forbidden: not enough rights", 403));

        await Refresh();

        await _managedChatsRepository.Received(1).SetBotAdminStateAsync(ChatA, true, Arg.Any<CancellationToken>());
        await _managedChatsRepository.DidNotReceive().SetBotAdminStateAsync(ChatA, false, Arg.Any<CancellationToken>());
    }

    #endregion

    #region Notifications follow a change of state

    [Test]
    public async Task Reactivated_SendsRestoredNotificationOnce()
    {
        ArrangeReachable(MakeAdmin());
        _managedChatsRepository.SetBotAdminStateAsync(ChatA, true, Arg.Any<CancellationToken>()).Returns(true);

        await Refresh();

        await _notificationService.Received(1).SendChatDetectionRestoredAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task AdminAndUnchanged_SendsNoNotification()
    {
        ArrangeReachable(MakeAdmin());
        _managedChatsRepository.SetBotAdminStateAsync(ChatA, true, Arg.Any<CancellationToken>()).Returns(false);

        await Refresh();

        await _notificationService.DidNotReceiveWithAnyArgs().SendChatDetectionRestoredAsync(default!);
        await _notificationService.DidNotReceiveWithAnyArgs().SendChatHealthWarningAsync(default!, default!, default, default!);
    }

    [Test]
    public async Task AdminMissingPermissions_SendsHealthWarningWithoutDetectionOffLine()
    {
        ArrangeReachable(MakeAdmin(canDelete: false));

        await Refresh();

        await _notificationService.Received(1).SendChatHealthWarningAsync(
            Arg.Any<string>(), Arg.Any<string>(), true,
            Arg.Is<IReadOnlyList<string>>(w => w!.Contains("Bot cannot delete messages") && !w.Contains(DetectionOffLine)),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Deactivated_HealthWarningCarriesDetectionOffLine()
    {
        ArrangeReachable(MakeMember(BotId));
        _managedChatsRepository.SetBotAdminStateAsync(ChatA, false, Arg.Any<CancellationToken>()).Returns(true);

        await Refresh();

        await _notificationService.Received(1).SendChatHealthWarningAsync(
            Arg.Any<string>(), Arg.Any<string>(), false,
            Arg.Is<IReadOnlyList<string>>(w => w!.Contains(DetectionOffLine)),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A chat that is already inactive (or has no managed_chats row: the repository reports no change
    /// either way) must not notify owners again on every health cycle.
    /// </summary>
    [Test]
    public async Task NoAccessAndAlreadyInactive_SendsNoWarning()
    {
        ArrangeGetChatThrows(new ApiRequestException("Forbidden: bot was kicked from the supergroup chat", 403));
        _managedChatsRepository.SetBotAdminStateAsync(ChatA, false, Arg.Any<CancellationToken>()).Returns(false);

        Assert.DoesNotThrowAsync(Refresh);

        await _notificationService.DidNotReceiveWithAnyArgs().SendChatHealthWarningAsync(default!, default!, default, default!);
    }

    [Test]
    public async Task KickedAndNewlyInactive_SendsWarningWithDetectionOffLine()
    {
        ArrangeGetChatThrows(new ApiRequestException("Forbidden: bot was kicked from the supergroup chat", 403));
        _managedChatsRepository.SetBotAdminStateAsync(ChatA, false, Arg.Any<CancellationToken>()).Returns(true);

        await Refresh();

        await _notificationService.Received(1).SendChatHealthWarningAsync(
            Arg.Any<string>(), Arg.Any<string>(), false,
            Arg.Is<IReadOnlyList<string>>(w => w!.Contains(DetectionOffLine)),
            Arg.Any<CancellationToken>());
    }

    #endregion

    #region Later writes in the same run keep the health check's answer

    /// <summary>
    /// The icon backfill runs after the health checks, from records loaded before them. It must not
    /// write those stale flags back over the answer the health check just stored.
    /// </summary>
    [Test]
    public async Task RefreshAllHealthAsync_IconBackfill_DoesNotUndoReactivation()
    {
        var staleRecord = new ManagedChatRecord(
            Identity: ChatA,
            ChatType: ManagedChatType.Supergroup,
            BotStatus: BotChatStatus.Administrator,
            IsAdmin: true,
            AddedAt: DateTimeOffset.UtcNow,
            IsActive: false,
            IsDeleted: false,
            LastSeenAt: null,
            SettingsJson: null,
            ChatIconPath: null);
        _configLoader.LoadConfigAsync().Returns("token");
        _managedChatsRepository.GetAllChatsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns([staleRecord]);
        ArrangeReachable(MakeAdmin());
        _managedChatsRepository.SetBotAdminStateAsync(ChatA, true, Arg.Any<CancellationToken>()).Returns(true);
        // What the row holds once the health check has reactivated it.
        _managedChatsRepository.GetByChatIdAsync(ChatAId, Arg.Any<CancellationToken>())
            .Returns(staleRecord with { IsActive = true });

        // TelegramPhotoService returns an icon straight from its cache when the file exists.
        var iconFile = Path.Combine(Path.GetTempPath(), "media", "chat_icons", $"{ChatAId}.jpg");
        await File.WriteAllBytesAsync(iconFile, [0xFF]);
        try
        {
            await _orchestrator.RefreshAllHealthAsync(CancellationToken.None);
        }
        finally
        {
            File.Delete(iconFile);
        }

        await _managedChatsRepository.Received(1).UpsertAsync(
            Arg.Is<ManagedChatRecord>(c => c!.IsActive && c.ChatIconPath == $"chat_icons/{ChatAId}.jpg"),
            Arg.Any<CancellationToken>());
        await _managedChatsRepository.DidNotReceive().UpsertAsync(
            Arg.Is<ManagedChatRecord>(c => !c!.IsActive), Arg.Any<CancellationToken>());
    }

    #endregion

    #region One Telegram call for reachability

    [Test]
    public async Task GetChat_IsCalledOncePerCheck()
    {
        ArrangeReachable(MakeAdmin());

        await Refresh();

        await _chatHandler.Received(1).GetChatAsync(ChatAId, Arg.Any<CancellationToken>());
    }

    #endregion
}
