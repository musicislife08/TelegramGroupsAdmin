using System.Text.Json;
using AngleSharp.Dom;
using Bunit;
using Bunit.Rendering;
using HumanCron.Quartz.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MudBlazor;
using NSubstitute;
using TelegramGroupsAdmin.BackgroundJobs.Services;
using BackgroundJobsPage = TelegramGroupsAdmin.Components.Shared.Settings.BackgroundJobs;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Models.BackgroundJobSettings;
using TelegramGroupsAdmin.Core.Services;
using TelegramGroupsAdmin.Telegram.Services.Media;

namespace TelegramGroupsAdmin.ComponentTests.Components;

/// <summary>
/// Component tests for BackgroundJobs.razor: the Profile Rescan job's Name-Only Retry Limit field
/// shows the stored value (3 when the stored settings predate the field) and saves it back, and the
/// retry settings of a job are shown, previewed, validated and saved back.
/// </summary>
[TestFixture]
public class BackgroundJobsTests : MudBlazorTestContext
{
    private readonly IBackgroundJobConfigService _jobConfig;

    public BackgroundJobsTests()
    {
        _jobConfig = Substitute.For<IBackgroundJobConfigService>();
        Services.AddSingleton(_jobConfig);
        Services.AddSingleton(Substitute.For<IMediaRefetchQueueService>());
        Services.AddSingleton(Substitute.For<IJobTriggerService>());
        Services.AddSingleton(Substitute.For<IQuartzScheduleConverter>());
        Services.AddSingleton(Substitute.For<ILogger<BackgroundJobsPage>>());
        JSInterop.SetupVoid("mudPopover.disconnect", _ => true).SetVoidResult();
        this.AddTestWebUser();
    }

    [SetUp]
    public async Task SetUp()
    {
        // The fixture shares its context and substitutes across tests.
        await DisposeComponentsAsync();
        _jobConfig.ClearReceivedCalls();
    }

    private void StoredRescanSettings(ProfileRescanSettings? settings) =>
        _jobConfig.GetAllJobsAsync(Arg.Any<CancellationToken>()).Returns(new Dictionary<string, BackgroundJobConfig>
        {
            [BackgroundJobNames.ProfileRescan] = new()
            {
                JobName = BackgroundJobNames.ProfileRescan,
                DisplayName = "Profile Rescan",
                Description = "Retries incomplete profile scans",
                Schedule = "every 6 hours",
                Enabled = true,
                ProfileRescan = settings
            }
        });

    private IRenderedComponent<ContainerFragment> RenderAndOpenRescanSettings()
    {
        var cut = Render(builder =>
        {
            builder.OpenComponent<MudDialogProvider>(0);
            builder.CloseComponent();
            builder.OpenComponent<BackgroundJobsPage>(1);
            builder.CloseComponent();
        });
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Profile Rescan")), TimeSpan.FromSeconds(2));
        cut.Find("button[title='Configure']").Click();
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Name-Only Retry Limit")), TimeSpan.FromSeconds(2));
        return cut;
    }

    private static IElement RetryLimitInput(IRenderedComponent<ContainerFragment> cut) =>
        cut.FindComponents<MudNumericField<int>>()
            .Single(f => f.Instance.Label == "Name-Only Retry Limit")
            .Find("input");

    [Test]
    public void RetryLimit_ShowsTheStoredValue()
    {
        StoredRescanSettings(new ProfileRescanSettings { NameOnlyRetryLimit = 7 });

        var cut = RenderAndOpenRescanSettings();

        Assert.That(RetryLimitInput(cut).GetAttribute("value"), Is.EqualTo("7"));
    }

    [Test]
    public void RetryLimit_StoredSettingsWithoutTheField_ShowsThree()
    {
        StoredRescanSettings(JsonSerializer.Deserialize<ProfileRescanSettings>("""{"BatchSize":50,"RescanAfter":"1w"}"""));

        var cut = RenderAndOpenRescanSettings();

        Assert.That(RetryLimitInput(cut).GetAttribute("value"), Is.EqualTo("3"));
    }

    [Test]
    public async Task RetryLimit_IsSavedBack()
    {
        StoredRescanSettings(new ProfileRescanSettings { NameOnlyRetryLimit = 3 });
        var cut = RenderAndOpenRescanSettings();

        RetryLimitInput(cut).Change("5");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Save").Click();

        await _jobConfig.Received(1).UpdateJobConfigAsync(
            BackgroundJobNames.ProfileRescan,
            Arg.Is<BackgroundJobConfig>(c => c!.ProfileRescan!.NameOnlyRetryLimit == 5),
            Arg.Any<WebUserIdentity?>(),
            Arg.Any<CancellationToken>());
    }

    private BackgroundJobConfig StoredRetry(JobRetrySettings retry)
    {
        var job = new BackgroundJobConfig
        {
            JobName = BackgroundJobNames.BlocklistSync,
            DisplayName = "Blocklist Sync",
            Description = "Downloads the latest URL blocklists",
            Schedule = "every week",
            Enabled = true,
            Retry = retry
        };
        _jobConfig.GetAllJobsAsync(Arg.Any<CancellationToken>())
            .Returns(new Dictionary<string, BackgroundJobConfig> { [job.JobName] = job });
        return job;
    }

    private IRenderedComponent<ContainerFragment> RenderAndOpenDialog()
    {
        var cut = Render(builder =>
        {
            builder.OpenComponent<MudDialogProvider>(0);
            builder.CloseComponent();
            builder.OpenComponent<BackgroundJobsPage>(1);
            builder.CloseComponent();
        });
        cut.WaitForAssertion(() => cut.Find("button[title='Configure']"), TimeSpan.FromSeconds(2));
        cut.Find("button[title='Configure']").Click();
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Retry on failure")), TimeSpan.FromSeconds(2));
        return cut;
    }

    private static IRenderedComponent<MudNumericField<int>>[] RetryFields(IRenderedComponent<ContainerFragment> cut) =>
        cut.FindComponents<MudNumericField<int>>()
            .Where(f => f.Instance.Label is "Retries" or "First wait (seconds)")
            .ToArray();

    private static IElement NumberInput(IRenderedComponent<ContainerFragment> cut, string label) =>
        RetryFields(cut).Single(f => f.Instance.Label == label).Find("input");

    private static void SetRetryOn(IRenderedComponent<ContainerFragment> cut, bool on) =>
        cut.FindComponents<MudSwitch<bool>>()
            .Single(s => s.Instance.Label == "Retry on failure")
            .Find("input")
            .Change(on);

    private static void ClickSave(IRenderedComponent<ContainerFragment> cut) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Save").Click();

    private Task AssertSavedRetryAsync(JobRetrySettings expected) =>
        _jobConfig.Received(1).UpdateJobConfigAsync(
            BackgroundJobNames.BlocklistSync,
            Arg.Is<BackgroundJobConfig>(c => c!.Retry == expected),
            Arg.Any<WebUserIdentity?>(),
            Arg.Any<CancellationToken>());

    [Test]
    public void Retry_Off_HidesTheFields()
    {
        StoredRetry(new JobRetrySettings { Enabled = false });

        var cut = RenderAndOpenDialog();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(RetryFields(cut), Is.Empty);
            Assert.That(cut.Markup, Does.Not.Contain("Waits "));
        }
    }

    [Test]
    public void Retry_On_ShowsStoredValuesAndWaits()
    {
        StoredRetry(new JobRetrySettings { Enabled = true, MaxRetries = 3, FirstDelaySeconds = 10 });

        var cut = RenderAndOpenDialog();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(NumberInput(cut, "Retries").GetAttribute("value"), Is.EqualTo("3"));
            Assert.That(NumberInput(cut, "First wait (seconds)").GetAttribute("value"), Is.EqualTo("10"));
            Assert.That(cut.Markup, Does.Contain("Waits 10s, 20s, 40s"));
        }
    }

    [Test]
    public void Retry_Waits_FollowTheFieldsAndUseLargerUnits()
    {
        StoredRetry(new JobRetrySettings { Enabled = true });
        var cut = RenderAndOpenDialog();

        NumberInput(cut, "Retries").Input("10");
        NumberInput(cut, "First wait (seconds)").Input("3600");

        cut.WaitForAssertion(() => Assert.That(cut.Markup,
            Does.Contain("Waits 1h, 2h, 4h, 8h, 16h, 1d 8h, 2d 16h, 5d 8h, 10d 16h, 21d 8h")));
    }

    [Test]
    public async Task Retry_IsSavedBack()
    {
        StoredRetry(new JobRetrySettings { Enabled = true });
        var cut = RenderAndOpenDialog();

        NumberInput(cut, "Retries").Input("4");
        NumberInput(cut, "First wait (seconds)").Input("30");
        ClickSave(cut);

        await AssertSavedRetryAsync(new JobRetrySettings { Enabled = true, MaxRetries = 4, FirstDelaySeconds = 30 });
    }

    [Test]
    public async Task Retry_SwitchedOff_KeepsTheNumbers()
    {
        StoredRetry(new JobRetrySettings { Enabled = true, MaxRetries = 4, FirstDelaySeconds = 30 });
        var cut = RenderAndOpenDialog();

        SetRetryOn(cut, false);
        SetRetryOn(cut, true);
        Assert.That(NumberInput(cut, "Retries").GetAttribute("value"), Is.EqualTo("4"));
        SetRetryOn(cut, false);
        ClickSave(cut);

        await AssertSavedRetryAsync(new JobRetrySettings { Enabled = false, MaxRetries = 4, FirstDelaySeconds = 30 });
    }

    [Test]
    public async Task Retry_SwitchedOffWithAnInvalidNumber_SavesTheStoredNumbers()
    {
        StoredRetry(new JobRetrySettings { Enabled = true, MaxRetries = 4, FirstDelaySeconds = 30 });
        var cut = RenderAndOpenDialog();

        NumberInput(cut, "Retries").Input("11");
        SetRetryOn(cut, false);
        ClickSave(cut);

        await AssertSavedRetryAsync(new JobRetrySettings { Enabled = false, MaxRetries = 4, FirstDelaySeconds = 30 });
    }

    [TestCase("Retries", "11")]
    [TestCase("Retries", "0")]
    [TestCase("First wait (seconds)", "0")]
    [TestCase("First wait (seconds)", "3601")]
    public async Task Retry_OutOfRange_IsNotSaved(string label, string value)
    {
        var job = StoredRetry(new JobRetrySettings { Enabled = true });
        var cut = RenderAndOpenDialog();

        cut.FindComponents<MudTextField<string>>().Single(f => f.Instance.Label == "Schedule")
            .Find("input").Input("every day");
        NumberInput(cut, label).Input(value);
        ClickSave(cut);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(NumberInput(cut, label).GetAttribute("value"), Is.EqualTo(value));
            Assert.That(Services.GetRequiredService<ISnackbar>().ShownSnackbars.Select(s => s.Message?.ToString()),
                Has.Some.Contains("Retries must be 1-10"));
            Assert.That(job.Schedule, Is.EqualTo("every week"), "the loaded job must not change");
            Assert.That(job.Retry, Is.EqualTo(new JobRetrySettings { Enabled = true }));
        }
        await _jobConfig.DidNotReceive().UpdateJobConfigAsync(
            Arg.Any<string>(), Arg.Any<BackgroundJobConfig>(),
            Arg.Any<WebUserIdentity?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public void Retry_Cancel_LeavesTheLoadedJobUnchanged()
    {
        var job = StoredRetry(new JobRetrySettings { Enabled = false });
        var cut = RenderAndOpenDialog();

        SetRetryOn(cut, true);
        NumberInput(cut, "Retries").Input("5");
        cut.FindAll("button").Single(b => b.TextContent.Trim() == "Cancel").Click();

        Assert.That(job.Retry, Is.EqualTo(new JobRetrySettings { Enabled = false }));
    }
}
