using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;
using TelegramGroupsAdmin.Components.Pages;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Repositories;
using TelegramGroupsAdmin.Telegram.Models;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services;
using TelegramGroupsAdmin.Telegram.Services.ReportActions;

namespace TelegramGroupsAdmin.ComponentTests.Components;

/// <summary>
/// After a report action the queue reloads. The action has already awaited the moderation call by
/// then, so the progress bar for the reload has to be drawn explicitly; it does not come from the
/// event's own render.
/// </summary>
[TestFixture]
public class ReportsPageLoadingTests : BunitContext
{
    private readonly IReportsRepository _reports = Substitute.For<IReportsRepository>();
    private readonly IReportActionsService _actions = Substitute.For<IReportActionsService>();
    private readonly IManagedChatsRepository _chats = Substitute.For<IManagedChatsRepository>();
    private readonly ITelegramUserRepository _users = Substitute.For<ITelegramUserRepository>();

    public ReportsPageLoadingTests()
    {
        Services.AddSingleton(_reports);
        Services.AddSingleton(_actions);
        Services.AddSingleton(_chats);
        Services.AddSingleton(_users);
        Services.AddSingleton(Substitute.For<ISnackbar>());
        Services.AddMudServices(options =>
        {
            options.PopoverOptions.ThrowOnDuplicateProvider = false;
            options.PopoverOptions.CheckForPopoverProvider = false;
        });
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.AddTestWebUser();

        _reports.GetContentReportsAsync(Arg.Any<long?>(), Arg.Any<ReportStatus?>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(new List<Report>());
        _reports.GetImpersonationAlertsAsync(Arg.Any<long?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<ImpersonationAlertRecord>());
        _reports.GetExamResultsAsync(Arg.Any<long?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<ExamResultRecord>());
        _reports.GetProfileScanAlertsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<ProfileScanAlertRecord> { PendingGlobalAlert() });
        _users.GetByTelegramIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns((TelegramUser?)null);
        _chats.GetActiveChatsAsync(Arg.Any<CancellationToken>())
            .Returns(new List<ManagedChatRecord>());
    }

    [Test]
    public async Task ReloadAfterAnAction_ShowsTheProgressBar()
    {
        var ban = new TaskCompletionSource<ReviewActionResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _actions.HandleProfileScanBanAsync(Arg.Any<long>(), Arg.Any<Actor>(), Arg.Any<CancellationToken>())
            .Returns(ban.Task);
        // First load returns at once; the reload after the action stays in flight.
        _chats.GetUserAccessibleChatsAsync(Arg.Any<string>(), Arg.Any<PermissionLevel>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<ManagedChatRecord>()), new TaskCompletionSource<List<ManagedChatRecord>>().Task);

        var cut = Render<Reports>();
        cut.WaitForAssertion(() => Assert.That(cut.FindAll(".mud-progress-linear"), Is.Empty, "first load finished"));

        var banButton = cut.FindAll("button").First(b => b.TextContent.Contains("Ban"));
        var click = banButton.ClickAsync(new MouseEventArgs());
        ban.SetResult(new ReviewActionResult(true, "User banned"));

        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".mud-progress-linear"), Is.Not.Empty,
                "the queue is reloading, so the progress bar is showing"));
        Assert.That(click.IsCompleted, Is.False, "the reload is still in flight");
    }

    private static ProfileScanAlertRecord PendingGlobalAlert() => new()
    {
        Id = 1,
        User = UserIdentity.ForTest(7123456789, "John", "Doe", "crypto_promo"),
        Chat = new ChatIdentity(0, null),
        Score = 3.5m,
        Outcome = ProfileScanOutcome.HeldForReview,
        AiReason = "Suspicious bio",
        AiSignalsDetected = ["spam bio"],
        DetectedAt = DateTimeOffset.UtcNow.AddHours(-2)
    };
}
