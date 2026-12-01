using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NUnit.Framework;
using TelegramGroupsAdmin.Configuration;
using TelegramGroupsAdmin.Configuration.Models;
using TelegramGroupsAdmin.Configuration.Models.ContentDetection;
using TelegramGroupsAdmin.Configuration.Models.Welcome;
using TelegramGroupsAdmin.Configuration.Repositories;
using TelegramGroupsAdmin.Configuration.Services;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Services;

namespace TelegramGroupsAdmin.UnitTests.Configuration;

/// <summary>
/// Unit tests for the typed ConfigService.
/// Verifies repo delegation, audit emission, and cache invalidation paths.
/// </summary>
[TestFixture]
public class ConfigServiceTests
{
    private IConfigRepository _repo = null!;
    private IContentDetectionConfigRepository _cdRepo = null!;
    private ISystemConfigRepository _systemRepo = null!;
    private IAuditService _audit = null!;
    private HybridCache _cache = null!;
    private ServiceProvider _serviceProvider = null!;
    private ConfigService _sut = null!;

    [SetUp]
    public void SetUp()
    {
        _repo = Substitute.For<IConfigRepository>();
        _cdRepo = Substitute.For<IContentDetectionConfigRepository>();
        _systemRepo = Substitute.For<ISystemConfigRepository>();
        _audit = Substitute.For<IAuditService>();

        var services = new ServiceCollection();
        services.AddHybridCache();
        _serviceProvider = services.BuildServiceProvider();
        _cache = _serviceProvider.GetRequiredService<HybridCache>();

        _sut = new ConfigService(_repo, _cdRepo, _systemRepo, _audit, _cache, NullLogger<ConfigService>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _serviceProvider.Dispose();
    }

    // ------------------------------------------------------------------
    // Welcome
    // ------------------------------------------------------------------

    [Test]
    public async Task SaveWelcomeAsync_DelegatesToRepoAndEmitsAudit()
    {
        var chat = new ChatIdentity(42, "Test Chat");
        var config = new WelcomeConfig { Enabled = true };
        var actor = Actor.FromWebUser("user-1", "test@example.com");

        await _sut.SaveWelcomeAsync(chat, config, actor);

        await _repo.Received(1).SaveWelcomeAsync(chat, config, Arg.Any<CancellationToken>());
        await _audit.Received(1).LogEventAsync(
            AuditEventType.ConfigurationChanged,
            actor,
            target: null,
            value: Arg.Is<string>(v => v!.Contains("Welcome") && v.Contains("Test Chat")),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteWelcomeAsync_EmitsDeletedAudit()
    {
        var chat = new ChatIdentity(42, "Test Chat");
        var actor = Actor.FromWebUser("user-1", "u@e.com");

        await _sut.DeleteWelcomeAsync(chat, actor);

        await _repo.Received(1).DeleteWelcomeAsync(chat, Arg.Any<CancellationToken>());
        await _audit.Received(1).LogEventAsync(
            AuditEventType.ConfigurationChanged,
            actor,
            target: null,
            value: Arg.Is<string>(v => v!.Contains("deleted")),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task SaveWelcomeAsync_GlobalScope_StillEmitsAudit()
    {
        var chat = new ChatIdentity(0, "global");
        var config = new WelcomeConfig();
        var actor = Actor.SystemSeed;

        await _sut.SaveWelcomeAsync(chat, config, actor);

        await _repo.Received(1).SaveWelcomeAsync(chat, config, Arg.Any<CancellationToken>());
        await _audit.Received(1).LogEventAsync(
            AuditEventType.ConfigurationChanged,
            actor,
            Arg.Any<Actor?>(),
            Arg.Is<string>(v => v!.Contains("Welcome")),
            Arg.Any<CancellationToken>());
    }

    // ------------------------------------------------------------------
    // Log
    // ------------------------------------------------------------------

    [Test]
    public async Task SaveLogAsync_DelegatesToRepoAndEmitsAudit()
    {
        var chat = ChatIdentity.FromId(0);
        var config = new LogConfig();
        var actor = Actor.FromSystem("runtime_logging");

        await _sut.SaveLogAsync(chat, config, actor);

        await _repo.Received(1).SaveLogAsync(chat, config, Arg.Any<CancellationToken>());
        await _audit.Received(1).LogEventAsync(
            AuditEventType.ConfigurationChanged,
            actor,
            target: null,
            value: Arg.Is<string>(v => v!.Contains("Log")),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteLogAsync_EmitsDeletedAudit()
    {
        var chat = ChatIdentity.FromId(0);
        var actor = Actor.FromSystem("runtime_logging");

        await _sut.DeleteLogAsync(chat, actor);

        await _repo.Received(1).DeleteLogAsync(chat, Arg.Any<CancellationToken>());
        await _audit.Received(1).LogEventAsync(
            AuditEventType.ConfigurationChanged,
            actor,
            target: null,
            value: Arg.Is<string>(v => v!.Contains("deleted")),
            Arg.Any<CancellationToken>());
    }

    // ------------------------------------------------------------------
    // BotProtection
    // ------------------------------------------------------------------

    [Test]
    public async Task SaveBotProtectionAsync_DelegatesToRepoAndEmitsAudit()
    {
        var chat = new ChatIdentity(99, "Some Chat");
        var config = new BotProtectionConfig { Enabled = true };
        var actor = Actor.FromWebUser("u", "u@e.com");

        await _sut.SaveBotProtectionAsync(chat, config, actor);

        await _repo.Received(1).SaveBotProtectionAsync(chat, config, Arg.Any<CancellationToken>());
        await _audit.Received(1).LogEventAsync(
            AuditEventType.ConfigurationChanged,
            actor,
            target: null,
            value: Arg.Is<string>(v => v!.Contains("BotProtection")),
            Arg.Any<CancellationToken>());
    }

    // ------------------------------------------------------------------
    // BanCelebration
    // ------------------------------------------------------------------

    [Test]
    public async Task SaveBanCelebrationAsync_DelegatesToRepoAndEmitsAudit()
    {
        var chat = new ChatIdentity(123, "Chat A");
        var config = new BanCelebrationConfig { Enabled = true };
        var actor = Actor.FromWebUser("u", "u@e.com");

        await _sut.SaveBanCelebrationAsync(chat, config, actor);

        await _repo.Received(1).SaveBanCelebrationAsync(chat, config, Arg.Any<CancellationToken>());
        await _audit.Received(1).LogEventAsync(
            AuditEventType.ConfigurationChanged,
            actor,
            target: null,
            value: Arg.Is<string>(v => v!.Contains("BanCelebration")),
            Arg.Any<CancellationToken>());
    }

    // ------------------------------------------------------------------
    // Bot token (security-critical: plaintext must not appear in audit)
    // ------------------------------------------------------------------

    [Test]
    public async Task SaveBotTokenAsync_AuditValueDoesNotContainPlaintext()
    {
        var actor = Actor.FromWebUser("user-1", "u@e.com");
        const string secret = "1234567890:SECRET-TOKEN-VALUE";

        await _sut.SaveBotTokenAsync(secret, actor);

        await _repo.Received(1).SaveBotTokenAsync(secret, Arg.Any<CancellationToken>());
        await _audit.Received(1).LogEventAsync(
            AuditEventType.ConfigurationChanged,
            actor,
            target: null,
            value: Arg.Is<string>(v => v == "TelegramBotToken" && !v.Contains(secret)),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public void SaveBotTokenAsync_WithBlankToken_Throws()
    {
        var actor = Actor.SystemSeed;

        Assert.ThrowsAsync<ArgumentException>(async () =>
            await _sut.SaveBotTokenAsync(string.Empty, actor));
    }

    // ------------------------------------------------------------------
    // CAS API key (stored in the encrypted key store; plaintext must not appear in audit)
    // ------------------------------------------------------------------

    [Test]
    public async Task GetCasApiKeyAsync_ReturnsStoredKey()
    {
        _systemRepo.GetApiKeysAsync(Arg.Any<CancellationToken>())
            .Returns(new ApiKeysConfig { Cas = "cas-key" });

        Assert.That(await _sut.GetCasApiKeyAsync(), Is.EqualTo("cas-key"));
    }

    [TestCase(null)]
    [TestCase("   ")]
    public async Task GetCasApiKeyAsync_NoUsableKey_ReturnsNull(string? stored)
    {
        _systemRepo.GetApiKeysAsync(Arg.Any<CancellationToken>())
            .Returns(new ApiKeysConfig { Cas = stored });

        Assert.That(await _sut.GetCasApiKeyAsync(), Is.Null);
    }

    [Test]
    public async Task GetCasApiKeyAsync_NothingStored_ReturnsNull()
    {
        _systemRepo.GetApiKeysAsync(Arg.Any<CancellationToken>())
            .Returns((ApiKeysConfig?)null);

        Assert.That(await _sut.GetCasApiKeyAsync(), Is.Null);
    }

    [Test]
    public async Task SaveCasApiKeyAsync_TrimsAndPreservesOtherKeys()
    {
        var actor = Actor.FromWebUser("user-1", "u@e.com");
        _systemRepo.ReadApiKeysAsync(Arg.Any<CancellationToken>())
            .Returns(ApiKeysReadResult.Decrypted(new ApiKeysConfig { VirusTotal = "vt" }));

        await _sut.SaveCasApiKeyAsync("  cas-key\n", actor);

        await _systemRepo.Received(1).SaveApiKeysAsync(
            Arg.Is<ApiKeysConfig>(k => k!.Cas == "cas-key" && k.VirusTotal == "vt"),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task SaveCasApiKeyAsync_NothingStoredYet_CreatesKeys()
    {
        var actor = Actor.FromWebUser("user-1", "u@e.com");
        _systemRepo.ReadApiKeysAsync(Arg.Any<CancellationToken>())
            .Returns(ApiKeysReadResult.NotStored());

        await _sut.SaveCasApiKeyAsync("cas-key", actor);

        await _systemRepo.Received(1).SaveApiKeysAsync(
            Arg.Is<ApiKeysConfig>(k => k!.Cas == "cas-key"),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task SaveCasApiKeyAsync_Blank_ClearsKey()
    {
        var actor = Actor.FromWebUser("user-1", "u@e.com");
        _systemRepo.ReadApiKeysAsync(Arg.Any<CancellationToken>())
            .Returns(ApiKeysReadResult.Decrypted(new ApiKeysConfig { Cas = "old" }));

        await _sut.SaveCasApiKeyAsync("  ", actor);

        await _systemRepo.Received(1).SaveApiKeysAsync(
            Arg.Is<ApiKeysConfig>(k => k!.Cas == null),
            Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The key goes straight into an HTTP Authorization header. A key that cannot form a valid header
    /// would make every CAS check fail open, so it is refused at save time instead of stored.
    /// </summary>
    [TestCase("cas key")]
    [TestCase("cas\nkey")]
    [TestCase("cas\tkey")]
    [TestCase("ключ")]
    public void SaveCasApiKeyAsync_KeyThatCannotFormAHeader_ThrowsAndDoesNotSave(string apiKey)
    {
        var actor = Actor.FromWebUser("user-1", "u@e.com");
        _systemRepo.ReadApiKeysAsync(Arg.Any<CancellationToken>())
            .Returns(ApiKeysReadResult.NotStored());

        var ex = Assert.ThrowsAsync<ArgumentException>(async () =>
            await _sut.SaveCasApiKeyAsync(apiKey, actor));

        Assert.That(ex!.Message, Does.Not.Contain(apiKey), "the rejected key must not be echoed");
        _systemRepo.DidNotReceiveWithAnyArgs().SaveApiKeysAsync(default!);
        _audit.DidNotReceiveWithAnyArgs().LogEventAsync(default, default!, default, default);
    }

    /// <summary>
    /// Control characters, as its own test: the test adapter silently drops a TestCase whose
    /// argument contains one.
    /// </summary>
    [Test]
    public void SaveCasApiKeyAsync_KeyWithControlCharacter_ThrowsAndDoesNotSave()
    {
        var actor = Actor.FromWebUser("user-1", "u@e.com");
        var apiKey = "cas" + (char)1 + "key";

        Assert.ThrowsAsync<ArgumentException>(async () =>
            await _sut.SaveCasApiKeyAsync(apiKey, actor));

        _systemRepo.DidNotReceiveWithAnyArgs().SaveApiKeysAsync(default!);
    }

    [Test]
    public void SaveCasApiKeyAsync_StoredKeysUndecryptable_ThrowsAndDoesNotSave()
    {
        var actor = Actor.FromWebUser("user-1", "u@e.com");
        _systemRepo.ReadApiKeysAsync(Arg.Any<CancellationToken>())
            .Returns(ApiKeysReadResult.Undecryptable());

        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await _sut.SaveCasApiKeyAsync("cas-key", actor));

        _systemRepo.DidNotReceiveWithAnyArgs().SaveApiKeysAsync(default!);
        _audit.DidNotReceiveWithAnyArgs().LogEventAsync(default, default!, default, default);
    }

    [Test]
    public async Task SaveCasApiKeyAsync_AuditValueDoesNotContainPlaintext()
    {
        var actor = Actor.FromWebUser("user-1", "u@e.com");
        _systemRepo.ReadApiKeysAsync(Arg.Any<CancellationToken>())
            .Returns(ApiKeysReadResult.NotStored());

        await _sut.SaveCasApiKeyAsync("cas-key", actor);

        await _audit.Received(1).LogEventAsync(
            AuditEventType.ConfigurationChanged,
            actor,
            target: null,
            value: Arg.Is<string>(v => v == "cas_api_key:configured=True" && !v.Contains("cas-key")),
            Arg.Any<CancellationToken>());
    }

    // ------------------------------------------------------------------
    // ContentDetection
    // ------------------------------------------------------------------

    [Test]
    public async Task SaveContentDetectionAsync_DelegatesAndEmitsAudit()
    {
        var chat = new ChatIdentity(-1001234567890L, "Test Chat");
        var config = new ContentDetectionConfig();
        var actor = Actor.FromSystem("test");

        await _sut.SaveContentDetectionAsync(chat, config, actor);

        // Verify the repo got the chat-specific update
        await _cdRepo.Received(1).UpdateChatConfigAsync(chat.Id, config, Arg.Any<string?>(), Arg.Any<CancellationToken>());

        // Verify audit was emitted with ContentDetection in the value and the chat display name
        await _audit.Received(1).LogEventAsync(
            AuditEventType.ConfigurationChanged,
            actor,
            target: null,
            value: Arg.Is<string>(v => v!.Contains("ContentDetection") && v.Contains(chat.DisplayName)),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DeleteContentDetectionAsync_DelegatesAndEmitsAudit()
    {
        var chat = new ChatIdentity(-1001234567890L, "Test Chat");
        var actor = Actor.FromSystem("test");

        await _sut.DeleteContentDetectionAsync(chat, actor);

        await _cdRepo.Received(1).DeleteChatConfigAsync(chat.Id, Arg.Any<CancellationToken>());

        await _audit.Received(1).LogEventAsync(
            AuditEventType.ConfigurationChanged,
            actor,
            target: null,
            value: Arg.Is<string>(v => v!.Contains("ContentDetection (deleted)") && v.Contains(chat.DisplayName)),
            Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task SaveContentDetectionAsync_ChatIdZero_RoutesToGlobalUpdate()
    {
        var chat = new ChatIdentity(0, "Global");
        var config = new ContentDetectionConfig();
        var actor = Actor.FromSystem("test");

        await _sut.SaveContentDetectionAsync(chat, config, actor);

        // Global path
        await _cdRepo.Received(1).UpdateGlobalConfigAsync(config, Arg.Any<string?>(), Arg.Any<CancellationToken>());

        // Should NOT have called the chat-specific update
        await _cdRepo.DidNotReceive().UpdateChatConfigAsync(Arg.Any<long>(), Arg.Any<ContentDetectionConfig>(), Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    // ------------------------------------------------------------------
    // ContentDetection helper delegates
    // ------------------------------------------------------------------

    [Test]
    public async Task GetCriticalCheckNamesAsync_DelegatesToContentDetectionRepo()
    {
        var expected = new HashSet<string> { "UrlBlocklist", "FileScanning" };
        _cdRepo.GetCriticalCheckNamesAsync(7, Arg.Any<CancellationToken>()).Returns(expected);

        var actual = await _sut.GetCriticalCheckNamesAsync(7);

        Assert.That(actual, Is.EqualTo(expected));
    }
}
