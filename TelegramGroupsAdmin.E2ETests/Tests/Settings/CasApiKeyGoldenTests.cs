using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using TelegramGroupsAdmin.Configuration.Services;
using TelegramGroupsAdmin.E2ETests.PageObjects;
using TelegramGroupsAdmin.Testing.Golden;
using static Microsoft.Playwright.Assertions;

namespace TelegramGroupsAdmin.E2ETests.Tests.Settings;

/// <summary>
/// The CAS API key field in Settings → Telegram → Bot Configuration → Welcome System → CAS, as the
/// Owner, on canonical as it is. Canonical's global welcome config has CAS enabled and
/// <c>04_configs.api_keys.json</c> carries no CAS key, so the panel opens with the "not running"
/// warning. The key the Owner saves is the assertion subject and is read back from this test's clone.
/// </summary>
[TestFixture]
public class CasApiKeyGoldenTests : GoldenE2ETestBase
{
    private const string WelcomeSettingsUrl = "/settings/telegram/bot-config#telegram-welcome";
    private const string NotRunningWarning = "CAS checks are not running: no API key is saved.";
    private const string TestKey = "e2e-cas-key-1234";

    private ILocator CasPanelHeader => Page.Locator(".mud-expand-panel-header").Filter(new() { HasText = "CAS (Combot Anti-Spam)" });
    private ILocator KeyField => Page.GetByLabel("API Key", new() { Exact = true });
    private ILocator SaveButton => Page.Locator("button.cas-api-key-save");
    private ILocator Warning => Page.GetByText(NotRunningWarning);

    /// <summary>Guard the canonical preconditions through the app's own reads: CAS on, no key stored.</summary>
    private async Task AssertCanonicalHasCasEnabledAndNoKeyAsync()
    {
        using var scope = Factory.Services.CreateScope();
        var config = scope.ServiceProvider.GetRequiredService<IConfigService>();
        var welcome = await config.GetWelcomeAsync(GoldenDatasetConstants.SystemConfig.GlobalChatId);
        Assert.That(welcome?.JoinSecurity.Cas.Enabled, Is.True, "canonical global welcome config has CAS enabled");
        Assert.That(await config.GetCasApiKeyAsync(), Is.Null, "canonical api_keys carries no CAS key");
    }

    /// <summary>Expands the CAS panel, which every fresh page load renders collapsed.</summary>
    private async Task OpenCasPanelAsync()
    {
        await Page.WaitForInteractiveAsync();
        await CasPanelHeader.ClickAsync();
        await Expect(KeyField).ToBeVisibleAsync();
    }

    [Test]
    public async Task OwnerSavesCasKey_WarningClears_AndKeyPersistsMasked()
    {
        await AssertCanonicalHasCasEnabledAndNoKeyAsync();
        await LoginAsOwnerAsync();
        await Page.GotoAsync(WelcomeSettingsUrl);
        await OpenCasPanelAsync();

        await Expect(Warning).ToBeVisibleAsync();
        await Expect(KeyField).ToHaveAttributeAsync("type", "password");

        await KeyField.FillAsync(TestKey);
        await KeyField.BlurAsync();
        await SaveButton.ClickAsync();

        // The warning leaving is the post-save settle point.
        await Expect(Warning).ToHaveCountAsync(0);

        using (var scope = Factory.Services.CreateScope())
        {
            var config = scope.ServiceProvider.GetRequiredService<IConfigService>();
            Assert.That(await config.GetCasApiKeyAsync(), Is.EqualTo(TestKey), "the key is stored in the encrypted key store");
        }

        // A fresh load shows the stored key, still masked, and no warning. It has to be a reload:
        // going to the same URL again only re-applies the #fragment, which leaves the panel open.
        await Page.ReloadAsync();
        await OpenCasPanelAsync();
        await Expect(KeyField).ToHaveValueAsync(TestKey);
        await Expect(KeyField).ToHaveAttributeAsync("type", "password");
        await Expect(Warning).ToHaveCountAsync(0);
    }
}
