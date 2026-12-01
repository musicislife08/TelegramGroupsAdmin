using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor.Services;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using TelegramGroupsAdmin.Components.Shared.Settings;
using TelegramGroupsAdmin.Configuration.Services;
using TelegramGroupsAdmin.Core.Models;

namespace TelegramGroupsAdmin.ComponentTests.Components;

/// <summary>
/// Test context for CasApiKeySettings tests.
/// Registers a mocked IConfigService and a signed-in web user.
/// </summary>
public class CasApiKeySettingsTestContext : BunitContext
{
    protected IConfigService ConfigService { get; }

    protected CasApiKeySettingsTestContext()
    {
        ConfigService = Substitute.For<IConfigService>();
        Services.AddSingleton(ConfigService);

        Services.AddMudServices(options =>
        {
            options.PopoverOptions.ThrowOnDuplicateProvider = false;
            options.PopoverOptions.CheckForPopoverProvider = false;
        });

        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupVoid("mudPopover.initialize", _ => true).SetVoidResult();
        JSInterop.SetupVoid("mudPopover.connect", _ => true).SetVoidResult();
        JSInterop.SetupVoid("mudPopover.disconnect", _ => true).SetVoidResult();
        JSInterop.Setup<int>("mudpopoverHelper.countProviders").SetResult(1);

        this.AddTestWebUser();
    }
}

/// <summary>
/// Component tests for CasApiKeySettings.razor: the Combot API key field in the CAS join-security panel.
/// </summary>
[TestFixture]
public class CasApiKeySettingsTests : CasApiKeySettingsTestContext
{
    private const string NotRunningWarning = "CAS checks are not running: no API key is saved.";

    [SetUp]
    public void Setup()
    {
        ConfigService.ClearReceivedCalls();
        ConfigService.GetCasApiKeyAsync(Arg.Any<CancellationToken>()).Returns((string?)null);
        ConfigService.SaveCasApiKeyAsync(Arg.Any<string?>(), Arg.Any<Actor>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
    }

    [Test]
    public void EnabledWithNoKey_ShowsNotRunningWarning()
    {
        var cut = Render<CasApiKeySettings>(p => p.Add(x => x.CasEnabled, true));

        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain(NotRunningWarning)));
    }

    [Test]
    public void EnabledWithKey_ShowsNoWarning()
    {
        ConfigService.GetCasApiKeyAsync(Arg.Any<CancellationToken>()).Returns("k");

        var cut = Render<CasApiKeySettings>(p => p.Add(x => x.CasEnabled, true));

        cut.WaitForAssertion(() => Assert.That(cut.Find("input").GetAttribute("value"), Is.EqualTo("k")));
        Assert.That(cut.Markup, Does.Not.Contain("CAS checks are not running"));
    }

    [Test]
    public void DisabledWithNoKey_ShowsNoWarning()
    {
        var cut = Render<CasApiKeySettings>(p => p.Add(x => x.CasEnabled, false));

        cut.WaitForAssertion(() => ConfigService.Received(1).GetCasApiKeyAsync(Arg.Any<CancellationToken>()));
        Assert.That(cut.Markup, Does.Not.Contain("CAS checks are not running"));
    }

    [Test]
    public void KeyField_IsMaskedByDefault()
    {
        var cut = Render<CasApiKeySettings>(p => p.Add(x => x.CasEnabled, true));

        Assert.That(cut.Find("input").GetAttribute("type"), Is.EqualTo("password"));
    }

    [Test]
    public void KeyField_ShowsHelperText()
    {
        var cut = Render<CasApiKeySettings>(p => p.Add(x => x.CasEnabled, true));

        Assert.That(cut.Markup, Does.Contain("Combot API key. Get one at https://cas.chat/api"));
    }

    [Test]
    public async Task Save_CallsServiceWithTypedKeyAndActor()
    {
        var cut = Render<CasApiKeySettings>(p => p.Add(x => x.CasEnabled, true));

        cut.Find("input").Change("new-key");
        await cut.Find("button.cas-api-key-save").ClickAsync(new());

        await ConfigService.Received(1).SaveCasApiKeyAsync(
            "new-key",
            Arg.Is<Actor>(a => a!.DisplayName == WebUserRenderHelper.TestWebUser.DisplayName),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Save_ClearsTheWarningOnceAKeyIsStored()
    {
        var cut = Render<CasApiKeySettings>(p => p.Add(x => x.CasEnabled, true));
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain(NotRunningWarning)));

        // After the save, the service reports the stored key.
        ConfigService.GetCasApiKeyAsync(Arg.Any<CancellationToken>()).Returns("new-key");
        cut.Find("input").Change("new-key");
        await cut.Find("button.cas-api-key-save").ClickAsync(new());

        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Not.Contain("CAS checks are not running")));
    }

    /// <summary>
    /// If the stored key could not be loaded the field is empty; saving then would clear a key that
    /// may well exist. Save stays disabled until a load has succeeded.
    /// </summary>
    [Test]
    public void LoadFails_SaveIsDisabled()
    {
        ConfigService.GetCasApiKeyAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("database unavailable"));

        var cut = Render<CasApiKeySettings>(p => p.Add(x => x.CasEnabled, true));

        cut.WaitForAssertion(() => ConfigService.Received(1).GetCasApiKeyAsync(Arg.Any<CancellationToken>()));
        Assert.That(cut.Find("button.cas-api-key-save").HasAttribute("disabled"), Is.True);
    }

    [Test]
    public void LoadSucceeds_SaveIsEnabled()
    {
        var cut = Render<CasApiKeySettings>(p => p.Add(x => x.CasEnabled, true));

        cut.WaitForAssertion(() =>
            Assert.That(cut.Find("button.cas-api-key-save").HasAttribute("disabled"), Is.False));
    }

    [Test]
    public async Task Save_ServiceThrows_ShowsNoCrashAndKeepsWarning()
    {
        ConfigService.SaveCasApiKeyAsync(Arg.Any<string?>(), Arg.Any<Actor>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Stored API keys cannot be read; refusing to overwrite them."));
        var cut = Render<CasApiKeySettings>(p => p.Add(x => x.CasEnabled, true));

        cut.Find("input").Change("new-key");
        Assert.DoesNotThrowAsync(async () => await cut.Find("button.cas-api-key-save").ClickAsync(new()));

        Assert.That(cut.Markup, Does.Contain(NotRunningWarning));
    }
}
