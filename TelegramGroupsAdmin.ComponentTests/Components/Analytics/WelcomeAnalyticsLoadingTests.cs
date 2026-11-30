using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;
using NUnit.Framework;
using TelegramGroupsAdmin.Components.Shared.Analytics;
using TelegramGroupsAdmin.Models.Analytics;
using TelegramGroupsAdmin.Repositories;

namespace TelegramGroupsAdmin.ComponentTests.Components.Analytics;

/// <summary>
/// The first load starts only after the browser time zone lookup returns, so the progress bar for
/// that load must already be on screen: nothing renders between the lookup and the end of the load.
/// </summary>
[TestFixture]
public class WelcomeAnalyticsLoadingTests : BunitContext
{
    private readonly IAnalyticsRepository _analytics = Substitute.For<IAnalyticsRepository>();
    private readonly TaskCompletionSource<WelcomeStatsSummary> _summary = new();

    public WelcomeAnalyticsLoadingTests()
    {
        Services.AddSingleton(_analytics);
        Services.AddSingleton(Substitute.For<ISnackbar>());
        Services.AddMudServices(options =>
        {
            options.PopoverOptions.ThrowOnDuplicateProvider = false;
            options.PopoverOptions.CheckForPopoverProvider = false;
        });
        JSInterop.Mode = JSRuntimeMode.Loose;

        _analytics.GetWelcomeStatsSummaryAsync(
                Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_summary.Task);
    }

    [Test]
    public void FirstLoad_AfterTheTimeZoneLookup_ShowsTheProgressBar()
    {
        var timeZone = JSInterop.Setup<string>("eval", _ => true);
        var cut = Render<WelcomeAnalytics>();

        timeZone.SetResult("UTC");

        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".mud-progress-linear"), Is.Not.Empty,
                "the summary query is still running, so the progress bar is showing"));
    }
}
