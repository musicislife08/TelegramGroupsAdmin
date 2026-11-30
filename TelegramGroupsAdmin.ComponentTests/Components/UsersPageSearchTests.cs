using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;
using TelegramGroupsAdmin.Components.Pages;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Telegram.Models;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services;

namespace TelegramGroupsAdmin.ComponentTests.Components;

/// <summary>
/// The search box narrows the tab counts once its debounce elapses. The counts arrive after the
/// handler awaits the count query, so they only show if Blazor renders when the handler finishes.
/// The debounce callback is raised directly, so the test does not depend on MudBlazor's timer.
/// </summary>
[TestFixture]
public class UsersPageSearchTests : BunitContext
{
    private const string Search = "crypto";

    private readonly ITelegramUserManagementService _users = Substitute.For<ITelegramUserManagementService>();
    private readonly IManagedChatsRepository _chats = Substitute.For<IManagedChatsRepository>();
    private readonly TaskCompletionSource<UserTabCounts> _searchCounts = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public UsersPageSearchTests()
    {
        Services.AddSingleton(_users);
        Services.AddSingleton(_chats);
        Services.AddSingleton(Substitute.For<ISnackbar>());
        Services.AddMudServices(options =>
        {
            options.PopoverOptions.ThrowOnDuplicateProvider = false;
            options.PopoverOptions.CheckForPopoverProvider = false;
        });
        JSInterop.Mode = JSRuntimeMode.Loose;
        this.AddTestWebUser();

        _chats.GetUserAccessibleChatsAsync(Arg.Any<string>(), Arg.Any<PermissionLevel>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(new List<ManagedChatRecord>());
        _users.GetUserTabCountsAsync(Arg.Any<List<long>?>(), null, Arg.Any<CancellationToken>())
            .Returns(new UserTabCounts { AllCount = 40 });
        _users.GetUserTabCountsAsync(Arg.Any<List<long>?>(), Search, Arg.Any<CancellationToken>())
            .Returns(_searchCounts.Task);
        _users.GetPagedUsersAsync(Arg.Any<UserListFilter>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string?>(),
                Arg.Any<List<long>?>(), Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns((new List<TelegramUserListItem>(), 0));
        _users.GetPagedBannedUsersWithDetailsAsync(Arg.Any<int>(), Arg.Any<int>(), Arg.Any<string?>(),
                Arg.Any<string?>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns((new List<BannedUserListItem>(), 0));
    }

    [Test]
    public async Task Search_NarrowsTheAllTabCount()
    {
        var cut = Render<Users>();
        cut.WaitForAssertion(() => Assert.That(AllTabBadge(cut), Is.EqualTo("40")));

        var field = cut.FindComponent<MudTextField<string>>().Instance;
        await cut.InvokeAsync(() => field.ValueChanged.InvokeAsync(Search));
        var debounce = cut.InvokeAsync(() => field.OnDebounceIntervalElapsed.InvokeAsync(Search));
        _searchCounts.SetResult(new UserTabCounts { AllCount = 3 });
        await debounce;

        cut.WaitForAssertion(() => Assert.That(AllTabBadge(cut), Is.EqualTo("3")));
    }

    private static string AllTabBadge(IRenderedComponent<Users> cut) =>
        cut.FindAll(".mud-tab").First(t => t.TextContent.Contains("All")).QuerySelector(".mud-badge")?.TextContent.Trim() ?? "";
}
