using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Data;
using TelegramGroupsAdmin.IntegrationTests.TestHelpers;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Testing.Golden;

namespace TelegramGroupsAdmin.IntegrationTests.Telegram.Repositories;

/// <summary>
/// Integration tests for <see cref="IManagedChatsRepository.SetBotAdminStateAsync"/>, the write the chat
/// health check uses to make a chat's active flag mirror what Telegram says about the bot.
/// Uses the golden template clone. Every write below is the assertion subject; there are no setup writes.
///
/// Canonical anchors (03_managed_chats.sql, pinned in <see cref="GoldenDatasetConstants.ChatActivity"/>):
///   Offroad Crew    (-100083453792205): is_active=false, is_admin=true  (canonical edit 2026-11-30)
///   Travelers Group (-100064232965393): is_active=true,  is_admin=true  (untouched)
///   Test Group      (-100086877127767): is_deleted=true, is_active=false (untouched)
/// </summary>
[TestFixture]
public class ManagedChatsRepositoryBotAdminStateTests
{
    private MigrationTestHelper? _testHelper;
    private ServiceProvider? _serviceProvider;
    private IServiceScope? _scope;
    private IManagedChatsRepository _repository = null!;
    private IDbContextFactory<AppDbContext> _contextFactory = null!;

    [SetUp]
    public async Task SetUp()
    {
        _testHelper = new MigrationTestHelper();
        await _testHelper.CreateDatabaseFromGoldenTemplateAsync();

        var services = new ServiceCollection();
        services.AddDbContextFactory<AppDbContext>(options =>
            options.UseNpgsql(_testHelper.ConnectionString));
        services.AddLogging(builder =>
            builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        services.AddScoped<IManagedChatsRepository, ManagedChatsRepository>();

        _serviceProvider = services.BuildServiceProvider();
        _scope = _serviceProvider.CreateScope();
        _repository = _scope.ServiceProvider.GetRequiredService<IManagedChatsRepository>();
        _contextFactory = _scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
    }

    [TearDown]
    public void TearDown()
    {
        _scope?.Dispose();
        _serviceProvider?.Dispose();
        _testHelper?.Dispose();
    }

    [Test]
    public async Task SetBotAdminStateAsync_InactiveAdminChat_ReactivatesAndReportsChange()
    {
        var before = await _repository.GetByChatIdAsync(GoldenDatasetConstants.ChatActivity.InactiveAdminChatId);
        Assert.That(before, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            // Guard the edited canonical row: the shape the outage left behind.
            Assert.That(before!.IsActive, Is.False);
            Assert.That(before.IsAdmin, Is.True);
            Assert.That(before.IsDeleted, Is.False);
        }

        var changed = await _repository.SetBotAdminStateAsync(before.Identity, isAdmin: true);

        var after = await _repository.GetByChatIdAsync(GoldenDatasetConstants.ChatActivity.InactiveAdminChatId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Is.True);
            Assert.That(after!.IsActive, Is.True);
            Assert.That(after.IsAdmin, Is.True);
            Assert.That(after.BotStatus, Is.EqualTo(before.BotStatus));
            Assert.That(after.IsDeleted, Is.False);
        }
    }

    [Test]
    public async Task SetBotAdminStateAsync_ActiveChat_DeactivatesBothFlags()
    {
        var before = await _repository.GetByChatIdAsync(GoldenDatasetConstants.ChatActivity.ActiveAdminChatId);
        Assert.That(before, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before!.IsActive, Is.True);
            Assert.That(before.IsAdmin, Is.True);
        }

        var changed = await _repository.SetBotAdminStateAsync(before.Identity, isAdmin: false);

        var after = await _repository.GetByChatIdAsync(GoldenDatasetConstants.ChatActivity.ActiveAdminChatId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Is.True);
            Assert.That(after!.IsActive, Is.False);
            Assert.That(after.IsAdmin, Is.False);
            Assert.That(after.BotStatus, Is.EqualTo(before.BotStatus));
            Assert.That(after.IsDeleted, Is.EqualTo(before.IsDeleted));
        }
    }

    [Test]
    public async Task SetBotAdminStateAsync_AlreadyInThatState_ReportsNoChange()
    {
        var before = await _repository.GetByChatIdAsync(GoldenDatasetConstants.ChatActivity.ActiveAdminChatId);
        Assert.That(before, Is.Not.Null);
        Assert.That(before!.IsActive && before.IsAdmin, Is.True);

        var changed = await _repository.SetBotAdminStateAsync(before.Identity, isAdmin: true);

        var after = await _repository.GetByChatIdAsync(GoldenDatasetConstants.ChatActivity.ActiveAdminChatId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Is.False);
            Assert.That(after, Is.EqualTo(before));
        }
    }

    /// <summary>
    /// A soft-deleted chat is no longer managed: an answer about the bot's access must not bring it back.
    /// Anchor: Test Group (canonical soft-deleted row, untouched).
    /// </summary>
    [Test]
    public async Task SetBotAdminStateAsync_SoftDeletedChat_ReportsNoChangeAndLeavesRowAlone()
    {
        var before = await _repository.GetByChatIdAsync(GoldenDatasetConstants.ChatActivity.SoftDeletedChatId);
        Assert.That(before, Is.Not.Null);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(before!.IsDeleted, Is.True);
            Assert.That(before.IsActive, Is.False);
        }

        var changed = await _repository.SetBotAdminStateAsync(before.Identity, isAdmin: true);

        var after = await _repository.GetByChatIdAsync(GoldenDatasetConstants.ChatActivity.SoftDeletedChatId);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Is.False);
            Assert.That(after, Is.EqualTo(before));
        }
    }

    [Test]
    public async Task SetBotAdminStateAsync_UnknownChat_ReportsNoChangeAndCreatesNothing()
    {
        const long unknownChatId = -1009999999999L;
        await using var ctx = await _contextFactory.CreateDbContextAsync();
        Assert.That(await ctx.ManagedChats.AnyAsync(c => c.ChatId == unknownChatId), Is.False);
        var countBefore = await ctx.ManagedChats.CountAsync();

        var changed = await _repository.SetBotAdminStateAsync(ChatIdentity.FromId(unknownChatId), isAdmin: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(changed, Is.False);
            Assert.That(await ctx.ManagedChats.CountAsync(), Is.EqualTo(countBefore));
        }
    }
}
