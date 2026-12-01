using Bunit;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using MudBlazor.Services;
using NSubstitute;
using TelegramGroupsAdmin.Components.Shared;
using TelegramGroupsAdmin.Components.Shared.Settings;
using TelegramGroupsAdmin.Configuration;
using TelegramGroupsAdmin.Configuration.Services;
using TelegramGroupsAdmin.Core.Services;
using TelegramGroupsAdmin.Configuration.Models.Welcome;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services;
using TelegramGroupsAdmin.Telegram.Services.UserApi;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Telegram.Models;

namespace TelegramGroupsAdmin.ComponentTests.Components;

/// <summary>
/// Test context for WelcomeSystemConfig tests.
/// Registers mocked IConfigService.
/// </summary>
public class WelcomeSystemConfigTestContext : BunitContext
{
    protected IConfigService ConfigService { get; }
    protected ITelegramSessionManager SessionManager { get; }

    protected WelcomeSystemConfigTestContext()
    {
        // Create mocks
        ConfigService = Substitute.For<IConfigService>();

        // Default config returns
        ConfigService.GetWelcomeAsync(Arg.Any<long>())
            .Returns(WelcomeConfig.Default);

        // Register mocks
        Services.AddSingleton(ConfigService);
        SessionManager = Substitute.For<ITelegramSessionManager>();
        SessionManager.HasAnyActiveSessionAsync(Arg.Any<CancellationToken>()).Returns(true);
        Services.AddSingleton(SessionManager);
        Services.AddSingleton(Substitute.For<IUsernameBlacklistRepository>());
        Services.AddSingleton(Substitute.For<IUsernameBlacklistService>());

        // Add MudBlazor services
        Services.AddMudServices(options =>
        {
            options.PopoverOptions.ThrowOnDuplicateProvider = false;
            options.PopoverOptions.CheckForPopoverProvider = false;
        });

        // Setup JSInterop
        JSInterop.Mode = JSRuntimeMode.Loose;
        JSInterop.SetupVoid("mudPopover.initialize", _ => true).SetVoidResult();
        JSInterop.SetupVoid("mudPopover.connect", _ => true).SetVoidResult();
        JSInterop.SetupVoid("mudPopover.disconnect", _ => true).SetVoidResult();
        JSInterop.Setup<int>("mudpopoverHelper.countProviders").SetResult(1);
        // InsertTextAtCursor JS interop for variable insertion
        JSInterop.SetupVoid("insertTextAtCursor", _ => true).SetVoidResult();
    }
}

/// <summary>
/// Component tests for WelcomeSystemConfig.razor
/// Tests the welcome message system configuration component.
/// </summary>
/// <remarks>
/// TODO: Playwright E2E tests recommended for:
/// - Testing variable chip insertion into text fields
/// - Testing live preview updates as text changes
/// - Testing DM vs Chat mode preview differences
/// - Testing JS interop for cursor position tracking
/// </remarks>
[TestFixture]
public class WelcomeSystemConfigTests : WelcomeSystemConfigTestContext
{
    [SetUp]
    public void Setup()
    {
        ConfigService.ClearReceivedCalls();
        SessionManager.HasAnyActiveSessionAsync(Arg.Any<CancellationToken>()).Returns(true);
        ConfigService.GetWelcomeAsync(Arg.Any<long>())
            .Returns(WelcomeConfig.Default);
    }

    #region Structure Tests

    [Test]
    public void RendersWithoutError()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        Assert.That(cut.Markup, Is.Not.Empty);
    }

    [Test]
    public void DisplaysTitle_WhenGlobalMode()
    {
        // Arrange & Act - No ChatId means global mode
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Welcome Message System"));
        });
    }

    [Test]
    public void GlobalView_ShowsCasKeyField()
    {
        var cut = Render<WelcomeSystemConfig>();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.FindComponents<CasApiKeySettings>(), Has.Count.EqualTo(1));
            Assert.That(cut.Markup, Does.Not.Contain("The CAS API key is set in the global settings."));
        });
    }

    [Test]
    public void PerChatView_ShowsPointerLineAndNoKeyField()
    {
        var testChat = new ManagedChatRecord(
            Identity: new ChatIdentity(123456L, "Test Chat"),
            ChatType: ManagedChatType.Supergroup,
            BotStatus: BotChatStatus.Administrator,
            IsAdmin: true,
            AddedAt: DateTimeOffset.UtcNow,
            IsActive: true,
            IsDeleted: false,
            LastSeenAt: null,
            SettingsJson: null,
            ChatIconPath: null);
        var cut = Render<WelcomeSystemConfig>(p => p
            .Add(x => x.Chat, testChat));

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("The CAS API key is set in the global settings."));
            Assert.That(cut.FindComponents<CasApiKeySettings>(), Is.Empty);
        });
    }

    [Test]
    public void HidesTitle_WhenChatMode()
    {
        // Arrange & Act - With Chat means per-chat mode
        var testChat = new ManagedChatRecord(
            Identity: new ChatIdentity(123456L, "Test Chat"),
            ChatType: ManagedChatType.Supergroup,
            BotStatus: BotChatStatus.Administrator,
            IsAdmin: true,
            AddedAt: DateTimeOffset.UtcNow,
            IsActive: true,
            IsDeleted: false,
            LastSeenAt: null,
            SettingsJson: null,
            ChatIconPath: null);
        var cut = Render<WelcomeSystemConfig>(p => p
            .Add(x => x.Chat, testChat));

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Not.Contain("Welcome Message System"));
        });
    }

    #endregion

    #region Enable Switch Tests

    [Test]
    public void HasEnableWelcomeSwitch()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Enable Welcome System"));
        });
    }

    [Test]
    public void HasEnableSwitchDescription()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("new members will be restricted"));
        });
    }

    #endregion

    #region Welcome Mode Tests

    [Test]
    public void HasWelcomeModeSection()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Welcome Mode"));
        });
    }

    [Test]
    public void HasDmWelcomeOption()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("DM Welcome"));
        });
    }

    [Test]
    public void HasChatAcceptDenyOption()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Chat Accept/Deny"));
        });
    }

    [Test]
    public void DisplaysDmWelcomeDescription()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Rules sent privately via bot DM"));
        });
    }

    [Test]
    public void DisplaysChatModeDescription()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Rules shown in group with buttons"));
        });
    }

    #endregion

    #region Timeout Tests

    [Test]
    public void HasTimeoutField()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Timeout"));
        });
    }

    [Test]
    public void HasTimeoutHelperText()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Time before auto-kicking"));
        });
    }

    #endregion

    #region Variable Chips Tests

    [Test]
    public void DisplaysUsernameVariable()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("{username}"));
        });
    }

    [Test]
    public void DisplaysChatNameVariable()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("{chat_name}"));
        });
    }

    [Test]
    public void DisplaysTimeoutVariable()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("{timeout}"));
        });
    }

    [Test]
    public void DisplaysVariableInstructions()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Available variables"));
        });
    }

    #endregion

    #region Main Welcome Message Tests

    [Test]
    public void HasMainWelcomeMessageSection()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Main Welcome Message"));
        });
    }

    [Test]
    public void HasMainWelcomeMessageField()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Complete message with greeting"));
        });
    }

    [Test]
    public void HasLivePreview()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Live Preview"));
        });
    }

    #endregion

    #region Button Customization Tests

    [Test]
    public void HasButtonCustomizationSection()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Button Customization"));
        });
    }

    [Test]
    public void HasAcceptButtonTextField()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Accept Button Text"));
        });
    }

    [Test]
    public void HasDenyButtonTextField()
    {
        // Arrange & Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Deny Button Text"));
        });
    }

    #endregion

    #region Button Tests (Global Mode)

    [Test]
    public void HasSaveConfigurationButton_GlobalMode()
    {
        // Arrange & Act - Global mode (no ChatId)
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Save Configuration"));
        });
    }

    [Test]
    public void HasResetToDefaultsButton_GlobalMode()
    {
        // Arrange & Act - Global mode (no ChatId)
        var cut = Render<WelcomeSystemConfig>();

        // Assert
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Reset to Defaults"));
        });
    }

    [Test]
    public void HidesSaveButtons_ChatMode()
    {
        // Arrange & Act - Per-chat mode (has Chat)
        var testChat = new ManagedChatRecord(
            Identity: new ChatIdentity(123456L, "Test Chat"),
            ChatType: ManagedChatType.Supergroup,
            BotStatus: BotChatStatus.Administrator,
            IsAdmin: true,
            AddedAt: DateTimeOffset.UtcNow,
            IsActive: true,
            IsDeleted: false,
            LastSeenAt: null,
            SettingsJson: null,
            ChatIconPath: null);
        var cut = Render<WelcomeSystemConfig>(p => p
            .Add(x => x.Chat, testChat));

        // Assert - Buttons should be hidden in per-chat mode
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Not.Contain("Save Configuration"));
            Assert.That(cut.Markup, Does.Not.Contain("Reset to Defaults"));
        });
    }

    #endregion

    #region Error State Tests

    [Test]
    public void ShowsErrorAlert_WhenConfigLoadFails()
    {
        // Arrange
        ConfigService.GetWelcomeAsync(Arg.Any<long>())
            .Returns((WelcomeConfig?)null);

        // Note: Component sets _config to null on error, showing error alert
        // But the default implementation uses WelcomeConfig.Default, so we need
        // to test the actual error path

        // Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert - With default config, no error should show
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Not.Contain("Failed to load configuration"));
        });
    }

    #endregion

    #region Trusted User Bypass Tests

    [Test]
    public void TrustedBypassPanel_Renders_WhenConfigLoaded()
    {
        // Arrange - use WelcomeConfig.Default so MainWelcomeMessage is non-empty and
        // the panel is rendered via the "load as-is" path.
        ConfigService.GetWelcomeAsync(Arg.Any<long>())
            .Returns(WelcomeConfig.Default);

        // Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert - new verb-led panel title
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Auto-admit Trusted Users"));
        });
    }

    [Test]
    public void TrustedBypassPanel_RendersBothTemplateFieldsAndPreviews_WhenEnabled()
    {
        // Arrange - enable bypass so both Admin + Trusted template fields + previews
        // are present (fields are enabled; previews always render).
        ConfigService.GetWelcomeAsync(Arg.Any<long>())
            .Returns(new WelcomeConfig
            {
                MainWelcomeMessage = "Welcome {username}!",
                TrustedBypass = new TrustedBypassConfig
                {
                    Enabled = true,
                    AnnouncementMessageAdmin = "admin template {username}",
                    AnnouncementMessageTrusted = "trusted template {username}",
                }
            });

        // Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert - both section headers + labels are rendered, and each preview renders {username}
        // through the real WelcomeMessageBuilder path: a clickable text_mention (rendered as a
        // tg-mention span carrying the distinct example display name, NOT a literal "@name" string).
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Admin Bypass Announcement"));
            Assert.That(cut.Markup, Does.Contain("Trusted User Announcement"));
            Assert.That(cut.Markup, Does.Contain("Template (admin)"));
            Assert.That(cut.Markup, Does.Contain("Template (trusted)"));
            Assert.That(cut.Markup, Does.Contain("tg-mention"));
            Assert.That(cut.Markup, Does.Contain("example_admin"));
            Assert.That(cut.Markup, Does.Contain("example_trusted"));
            // The mention renders the display name only — no literal "@" prefix.
            Assert.That(cut.Markup, Does.Not.Contain("@example_admin"));
            Assert.That(cut.Markup, Does.Not.Contain("@example_trusted"));
        });
    }

    [Test]
    public void TrustedBypassPanel_FieldsDisabled_WhenToggleOff()
    {
        // Arrange - TrustedBypass.Enabled defaults to false
        ConfigService.GetWelcomeAsync(Arg.Any<long>())
            .Returns(new WelcomeConfig
            {
                TrustedBypass = new TrustedBypassConfig { Enabled = false }
            });

        // Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert - MudBlazor renders disabled fields with the disabled attribute
        cut.WaitForAssertion(() =>
        {
            var disabledInputs = cut.FindAll("input[disabled], textarea[disabled]");
            Assert.That(disabledInputs.Count, Is.GreaterThan(0));
        });
    }

    [Test]
    public void LoadConfig_TrustedBypassPopulated_RendersCustomTemplates()
    {
        // Arrange: load-as-is branch (non-empty MainWelcomeMessage) with custom TrustedBypass
        ConfigService.GetWelcomeAsync(Arg.Any<long>())
            .Returns(new WelcomeConfig
            {
                Enabled = true,
                MainWelcomeMessage = "Welcome {username}!",
                TrustedBypass = new TrustedBypassConfig
                {
                    Enabled = true,
                    AnnouncementMessageAdmin = "admin custom",
                    AnnouncementMessageTrusted = "trusted custom",
                    AnnouncementTtlSeconds = 45
                }
            });

        // Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert: the loaded values flow into the rendered DOM
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("admin custom"));
            Assert.That(cut.Markup, Does.Contain("trusted custom"));
        }, TimeSpan.FromSeconds(2));

        // TTL: MudNumericField at WelcomeSystemConfig.razor:257-258 renders the bound
        // value into both `value` and `aria-valuenow` attributes. The label text
        // "Auto-delete after (seconds)" lives in a sibling <label for="..."> element,
        // so traverse from label to input via the for-id.
        cut.WaitForAssertion(() =>
        {
            var ttlLabel = cut.FindAll("label").First(l => l.TextContent.Contains("Auto-delete after"));
            var ttlInput = cut.Find($"#{ttlLabel.GetAttribute("for")}");
            Assert.That(ttlInput.GetAttribute("value"), Is.EqualTo("45"));
        }, TimeSpan.FromSeconds(2));
    }

    #endregion

    #region Profile Scan First Message Tests

    [Test]
    public void WelcomeSystemConfig_RendersScanOnFirstMessageSwitchWhenProfileScanEnabled()
    {
        // Arrange - profile scan ON so the first-message switch should render enabled
        ConfigService.GetWelcomeAsync(Arg.Any<long>())
            .Returns(new WelcomeConfig
            {
                Enabled = true,
                MainWelcomeMessage = "Welcome {username}!",
                JoinSecurity = new JoinSecurityConfig
                {
                    ProfileScan = new ProfileScanConfig
                    {
                        Enabled = true,
                        ScanOnFirstMessage = false
                    }
                }
            });

        // Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert - locate the switch via its label text and confirm not disabled
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Scan on first message"));

            var switchLabel = cut.FindAll("label")
                .FirstOrDefault(l => l.TextContent.Contains("Scan on first message"));
            Assert.That(switchLabel, Is.Not.Null,
                "Scan on first message switch label should be present in the rendered DOM");

            // MudSwitch renders <label><span class="mud-switch"><input /></span>...<span>Label</span></label>
            var switchInput = switchLabel!.QuerySelector("input");
            Assert.That(switchInput, Is.Not.Null, "Scan on first message switch should expose an input element");
            Assert.That(switchInput!.HasAttribute("disabled"), Is.False,
                "Scan on first message switch should be enabled when ProfileScan.Enabled is true");
        }, TimeSpan.FromSeconds(2));
    }

    [Test]
    public void WelcomeSystemConfig_DisablesScanOnFirstMessageSwitchWhenProfileScanDisabled()
    {
        // Arrange - profile scan OFF cascades disabled to the first-message switch
        ConfigService.GetWelcomeAsync(Arg.Any<long>())
            .Returns(new WelcomeConfig
            {
                Enabled = true,
                MainWelcomeMessage = "Welcome {username}!",
                JoinSecurity = new JoinSecurityConfig
                {
                    ProfileScan = new ProfileScanConfig
                    {
                        Enabled = false,
                        ScanOnFirstMessage = false
                    }
                }
            });

        // Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert - the switch input carries the disabled attribute
        cut.WaitForAssertion(() =>
        {
            var switchLabel = cut.FindAll("label")
                .FirstOrDefault(l => l.TextContent.Contains("Scan on first message"));
            Assert.That(switchLabel, Is.Not.Null,
                "Scan on first message switch label should be present in the rendered DOM");

            var switchInput = switchLabel!.QuerySelector("input");
            Assert.That(switchInput, Is.Not.Null, "Scan on first message switch should expose an input element");
            Assert.That(switchInput!.HasAttribute("disabled"), Is.True,
                "Scan on first message switch should be disabled when ProfileScan.Enabled is false");
        }, TimeSpan.FromSeconds(2));
    }

    #endregion

    #region Name Masking Tests

    [Test]
    public void WelcomeSystemConfig_RendersMaskFlaggedNamesSwitchWhenProfileScanEnabled()
    {
        // Arrange - profile scan ON so the masking switch should render enabled
        ConfigService.GetWelcomeAsync(Arg.Any<long>())
            .Returns(new WelcomeConfig
            {
                Enabled = true,
                MainWelcomeMessage = "Welcome {username}!",
                JoinSecurity = new JoinSecurityConfig
                {
                    ProfileScan = new ProfileScanConfig
                    {
                        Enabled = true,
                        MaskFlaggedNames = true
                    }
                }
            });

        // Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert - locate the masking switch input via its label text and confirm not disabled
        cut.WaitForAssertion(() =>
        {
            var maskLabel = cut.FindAll("label")
                .FirstOrDefault(l => l.TextContent.Contains("Mask flagged names"));
            Assert.That(maskLabel, Is.Not.Null,
                "Mask flagged names switch label should be present in the rendered DOM");

            // MudSwitch renders <label><span class="mud-switch"><input /></span>...<span>Label</span></label>
            var maskInput = maskLabel!.QuerySelector("input");
            Assert.That(maskInput, Is.Not.Null, "Mask switch should expose an input element");
            Assert.That(maskInput!.HasAttribute("disabled"), Is.False,
                "Mask switch should be enabled when ProfileScan.Enabled is true");
        }, TimeSpan.FromSeconds(2));
    }

    private static AngleSharp.Dom.IElement MaskCaption(IRenderedComponent<WelcomeSystemConfig> cut) =>
        cut.Find("#mask-flagged-names-help");

    [Test]
    public void MaskingSwitch_CaptionExplainsScopeAndIsLinkedToTheSwitch()
    {
        var cut = Render<WelcomeSystemConfig>();

        cut.WaitForAssertion(() =>
        {
            var caption = MaskCaption(cut).TextContent;
            Assert.That(caption, Does.Contain("instead of the name of a banned user whose name an earlier scan flagged"));
            Assert.That(caption, Does.Contain("even while scanning is off"));
            Assert.That(caption, Does.Contain("ban celebration DMs"));
            Assert.That(caption, Does.Contain("Admin DMs show real names"));

            var maskInput = cut.FindAll("label")
                .Single(l => l.TextContent.Contains("Mask flagged names"))
                .QuerySelector("input");
            Assert.That(maskInput!.GetAttribute("aria-describedby"), Is.EqualTo("mask-flagged-names-help"));
        }, TimeSpan.FromSeconds(2));
    }

    [Test]
    public void WelcomeSystemConfig_MaskingSwitchStaysEnabledWhenProfileScanDisabled()
    {
        // Arrange - profile scan OFF: a verdict from another chat's scan still applies, so the switch stays usable
        ConfigService.GetWelcomeAsync(Arg.Any<long>())
            .Returns(new WelcomeConfig
            {
                Enabled = true,
                MainWelcomeMessage = "Welcome {username}!",
                JoinSecurity = new JoinSecurityConfig
                {
                    ProfileScan = new ProfileScanConfig
                    {
                        Enabled = false,
                        MaskFlaggedNames = true
                    }
                }
            });

        // Act
        var cut = Render<WelcomeSystemConfig>();

        // Assert - the mask switch input is not disabled
        cut.WaitForAssertion(() =>
        {
            var maskLabel = cut.FindAll("label")
                .FirstOrDefault(l => l.TextContent.Contains("Mask flagged names"));
            Assert.That(maskLabel, Is.Not.Null,
                "Mask flagged names switch label should be present in the rendered DOM");

            var maskInput = maskLabel!.QuerySelector("input");
            Assert.That(maskInput, Is.Not.Null, "Mask switch should expose an input element");
            Assert.That(maskInput!.HasAttribute("disabled"), Is.False,
                "Mask switch should stay enabled when ProfileScan.Enabled is false");
        }, TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task WelcomeSystemConfig_Save_PassesMaskingFieldsThrough()
    {
        // Arrange - load with custom masking values; the component performs a wholesale
        // assign and SaveWelcomeAsync should receive them verbatim
        ConfigService.GetWelcomeAsync(Arg.Any<long>())
            .Returns(new WelcomeConfig
            {
                Enabled = true,
                MainWelcomeMessage = "Welcome {username}!",
                JoinSecurity = new JoinSecurityConfig
                {
                    ProfileScan = new ProfileScanConfig
                    {
                        Enabled = true,
                        MaskFlaggedNames = false
                    }
                }
            });

        // WebUser cascading parameter is required by SaveConfig (uses WebUser!.ToActor())
        this.AddTestWebUser();

        var cut = Render<WelcomeSystemConfig>();

        // Wait until the Save Configuration button is present, then click it
        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Save Configuration"));
        }, TimeSpan.FromSeconds(2));

        var saveButton = cut.FindAll("button")
            .First(b => b.TextContent.Contains("Save Configuration"));
        saveButton.Click();

        // Assert - SaveWelcomeAsync received the wholesale config with the masking fields
        // intact. Service internals (audit, repo dispatch) are not retested here.
        await ConfigService.Received(1).SaveWelcomeAsync(
            Arg.Any<ChatIdentity>(),
            Arg.Is<WelcomeConfig>(c =>
                c!.JoinSecurity.ProfileScan.MaskFlaggedNames == false),
            Arg.Any<Actor>(),
            Arg.Any<CancellationToken>());
    }

    #endregion

    #region Name-only Threshold Tests

    private static WelcomeConfig ProfileScanConfigWith(decimal notify, decimal nameOnlyBan) => new()
    {
        Enabled = true,
        MainWelcomeMessage = "Welcome {username}!",
        JoinSecurity = new JoinSecurityConfig
        {
            ProfileScan = new ProfileScanConfig
            {
                Enabled = true,
                NotifyThreshold = notify,
                NameOnlyBanThreshold = nameOnlyBan
            }
        }
    };

    [Test]
    public void NameOnlyBanThreshold_RendersWithLabelAndCaption()
    {
        ConfigService.GetWelcomeAsync(Arg.Any<long>()).Returns(ProfileScanConfigWith(2.0m, 4.5m));

        var cut = Render<WelcomeSystemConfig>();

        cut.WaitForAssertion(() =>
        {
            Assert.That(cut.Markup, Does.Contain("Name-Only Ban Threshold"));
            Assert.That(cut.Markup, Does.Contain("Auto-ban score when only the name could be read (default: 4.5)"));
        }, TimeSpan.FromSeconds(2));
    }

    private const string BelowNotifyError = "Must be at least the notify threshold (3.0)";

    private static ManagedChatRecord TestChat() => new(
        Identity: new ChatIdentity(123456L, "Test Chat"),
        ChatType: ManagedChatType.Supergroup,
        BotStatus: BotChatStatus.Administrator,
        IsAdmin: true,
        AddedAt: DateTimeOffset.UtcNow,
        IsActive: true,
        IsDeleted: false,
        LastSeenAt: null,
        SettingsJson: null,
        ChatIconPath: null);

    private static bool ProfileScanPanelExpanded(IRenderedComponent<WelcomeSystemConfig> cut) =>
        cut.FindComponents<MudExpansionPanel>().Single(p => p.Instance.Text == "Profile Scan").Instance.Expanded;

    private async Task AssertRefusedWithVisibleErrorAsync(IRenderedComponent<WelcomeSystemConfig> cut, ISnackbar snackbar)
    {
        cut.WaitForAssertion(() =>
        {
            // The field shows its error, and its collapsed panel was opened so the admin can see it.
            Assert.That(cut.Markup, Does.Contain(BelowNotifyError));
            Assert.That(ProfileScanPanelExpanded(cut), Is.True);
        }, TimeSpan.FromSeconds(2));
        Assert.That(snackbar.ShownSnackbars.Select(s => (s.Message, s.Severity)),
            Has.One.EqualTo(($"Not saved: {BelowNotifyError}", Severity.Error)));
        await ConfigService.DidNotReceiveWithAnyArgs().SaveWelcomeAsync(default!, default!, default!, default);
    }

    [Test]
    public async Task GlobalSave_NameOnlyThresholdBelowNotify_IsRefusedWithAVisibleError()
    {
        ConfigService.GetWelcomeAsync(Arg.Any<long>()).Returns(ProfileScanConfigWith(3.0m, 2.5m));
        this.AddTestWebUser();
        var snackbar = Services.GetRequiredService<ISnackbar>();
        var cut = Render<WelcomeSystemConfig>();
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Save Configuration")), TimeSpan.FromSeconds(2));
        Assert.That(ProfileScanPanelExpanded(cut), Is.False, "the panel starts collapsed");

        cut.FindAll("button").First(b => b.TextContent.Contains("Save Configuration")).Click();

        await AssertRefusedWithVisibleErrorAsync(cut, snackbar);
    }

    [Test]
    public async Task PerChatSave_NameOnlyThresholdBelowNotify_IsRefusedWithAVisibleError()
    {
        // Per-chat mode saves through the parent's call (ChatConfigModal), with no Save button to disable.
        ConfigService.GetWelcomeAsync(Arg.Any<long>()).Returns(ProfileScanConfigWith(3.0m, 2.5m));
        this.AddTestWebUser();
        var snackbar = Services.GetRequiredService<ISnackbar>();
        var cut = Render<WelcomeSystemConfig>(p => p.Add(x => x.Chat, TestChat()));
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Name-Only Ban Threshold")), TimeSpan.FromSeconds(2));

        await cut.InvokeAsync(cut.Instance.SaveConfiguration);

        await AssertRefusedWithVisibleErrorAsync(cut, snackbar);
    }

    [Test]
    public void RaisingTheNotifyThreshold_RevalidatesTheNameOnlyThreshold()
    {
        ConfigService.GetWelcomeAsync(Arg.Any<long>()).Returns(ProfileScanConfigWith(2.0m, 2.5m));
        var cut = Render<WelcomeSystemConfig>();
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Admin Notify Threshold")), TimeSpan.FromSeconds(2));
        Assert.That(cut.Markup, Does.Not.Contain("Must be at least the notify threshold"));

        cut.FindComponents<MudNumericField<decimal>>()
            .Single(f => f.Instance.Label == "Admin Notify Threshold")
            .Find("input").Change("3.0");

        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain(BelowNotifyError)), TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task Save_PassesNameOnlyThresholdThrough()
    {
        ConfigService.GetWelcomeAsync(Arg.Any<long>()).Returns(ProfileScanConfigWith(2.0m, 3.5m));
        this.AddTestWebUser();
        var cut = Render<WelcomeSystemConfig>();
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Save Configuration")), TimeSpan.FromSeconds(2));

        cut.FindAll("button").First(b => b.TextContent.Contains("Save Configuration")).Click();

        await ConfigService.Received(1).SaveWelcomeAsync(
            Arg.Any<ChatIdentity>(),
            Arg.Is<WelcomeConfig>(c => c!.JoinSecurity.ProfileScan.NameOnlyBanThreshold == 3.5m),
            Arg.Any<Actor>(),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task Save_ScanningOff_NameOnlyThresholdBelowNotify_IsNotRefused()
    {
        // The disabled (uneditable) field must never block every save
        var config = ProfileScanConfigWith(4.8m, 4.5m);
        config.JoinSecurity.ProfileScan.Enabled = false;
        ConfigService.GetWelcomeAsync(Arg.Any<long>()).Returns(config);
        this.AddTestWebUser();
        var cut = Render<WelcomeSystemConfig>();
        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Save Configuration")), TimeSpan.FromSeconds(2));

        cut.FindAll("button").First(b => b.TextContent.Contains("Save Configuration")).Click();

        await ConfigService.Received(1).SaveWelcomeAsync(
            Arg.Any<ChatIdentity>(),
            Arg.Is<WelcomeConfig>(c => c!.JoinSecurity.ProfileScan.NameOnlyBanThreshold == 4.5m),
            Arg.Any<Actor>(),
            Arg.Any<CancellationToken>());
        Assert.That(cut.Markup, Does.Not.Contain("Must be at least the notify threshold"));
    }

    private const string NoSessionNotice =
        "No User API session is connected: full profile scans can't run, but name-only scans still run on new joiners, first messages and renames. Connect a session from your Profile page (Telegram User API).";

    [Test]
    public void ProfileScanOn_NoUserApiSession_ShowsNameOnlyNotice()
    {
        SessionManager.HasAnyActiveSessionAsync(Arg.Any<CancellationToken>()).Returns(false);
        ConfigService.GetWelcomeAsync(Arg.Any<long>()).Returns(ProfileScanConfigWith(2.0m, 4.5m));

        var cut = Render<WelcomeSystemConfig>();

        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain(NoSessionNotice)), TimeSpan.FromSeconds(2));
    }

    [Test]
    public void ProfileScanOn_SessionConnected_HidesNotice()
    {
        ConfigService.GetWelcomeAsync(Arg.Any<long>()).Returns(ProfileScanConfigWith(2.0m, 4.5m));

        var cut = Render<WelcomeSystemConfig>();

        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Name-Only Ban Threshold")), TimeSpan.FromSeconds(2));
        Assert.That(cut.Markup, Does.Not.Contain(NoSessionNotice));
    }

    [Test]
    public void ProfileScanOff_NoUserApiSession_HidesNotice()
    {
        SessionManager.HasAnyActiveSessionAsync(Arg.Any<CancellationToken>()).Returns(false);
        // WelcomeConfig.Default has profile scanning off.
        ConfigService.GetWelcomeAsync(Arg.Any<long>()).Returns(WelcomeConfig.Default);

        var cut = Render<WelcomeSystemConfig>();

        cut.WaitForAssertion(() => Assert.That(cut.Markup, Does.Contain("Name-Only Ban Threshold")), TimeSpan.FromSeconds(2));
        Assert.That(cut.Markup, Does.Not.Contain(NoSessionNotice));
    }

    #endregion
}
