using Bunit;
using Microsoft.AspNetCore.Components;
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
/// WelcomeAnalytics reads the viewer's time zone from the value MainLayout cascades, like the
/// other analytics components. The first load waits for that value, and its progress bar is
/// showing from the first render.
/// </summary>
[TestFixture]
public class WelcomeAnalyticsLoadingTests : BunitContext
{
    private static readonly TimeZoneInfo Tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");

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

    // NUnit reuses this fixture instance (bUnit locks services after the first render), so the
    // substitute's received calls are cleared per test.
    [SetUp]
    public void ClearCalls() => _analytics.ClearReceivedCalls();

    [Test]
    public void FirstLoad_ShowsTheProgressBar()
    {
        var (cut, _) = RenderWithTimeZone(Tokyo);

        cut.WaitForAssertion(() =>
            Assert.That(cut.FindAll(".mud-progress-linear"), Is.Not.Empty,
                "the summary query is still running, so the progress bar is showing"));
    }

    [Test]
    public async Task Queries_UseTheCascadedTimeZone()
    {
        RenderWithTimeZone(Tokyo);

        await _analytics.Received(1).GetWelcomeStatsSummaryAsync(
            Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Tokyo.Id, Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task TimeZoneArrivingLater_StartsTheFirstLoad()
    {
        var (_, host) = RenderWithTimeZone(null);
        await _analytics.DidNotReceiveWithAnyArgs().GetWelcomeStatsSummaryAsync(default, default, default!, default);

        await host.InvokeAsync(() => host.Instance.SetParametersAsync(ParameterView.FromDictionary(
            new Dictionary<string, object?>
            {
                [nameof(TimezoneCascadeHost.Tz)] = Tokyo,
                [nameof(TimezoneCascadeHost.ChildContent)] = WelcomeAnalyticsContent
            })));

        await _analytics.Received(1).GetWelcomeStatsSummaryAsync(
            Arg.Any<DateTimeOffset>(), Arg.Any<DateTimeOffset>(), Tokyo.Id, Arg.Any<CancellationToken>());
    }

    private static readonly RenderFragment WelcomeAnalyticsContent = builder =>
    {
        builder.OpenComponent<WelcomeAnalytics>(0);
        builder.CloseComponent();
    };

    private (IRenderedComponent<WelcomeAnalytics> Cut, IRenderedComponent<TimezoneCascadeHost> Host) RenderWithTimeZone(TimeZoneInfo? timeZone)
    {
        var host = Render<TimezoneCascadeHost>(p => p
            .Add(h => h.Tz, timeZone)
            .Add(h => h.ChildContent, WelcomeAnalyticsContent));
        return (host.FindComponent<WelcomeAnalytics>(), host);
    }
}
