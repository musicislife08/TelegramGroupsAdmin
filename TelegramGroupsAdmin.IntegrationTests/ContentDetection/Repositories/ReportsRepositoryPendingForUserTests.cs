using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Repositories;
using TelegramGroupsAdmin.Data;
using TelegramGroupsAdmin.IntegrationTests.TestHelpers;
using TelegramGroupsAdmin.Testing.Golden;

namespace TelegramGroupsAdmin.IntegrationTests.ContentDetection.Repositories;

/// <summary>
/// Canonical-dataset tests for cross-type pending lookups.
/// Uses the golden template because the assertion is about the view's four
/// subject-user joins resolving against real report/message/user rows.
/// </summary>
[TestFixture]
public class ReportsRepositoryPendingForUserTests
{
    private const long SubjectUserId = GoldenDatasetConstants.Reports.PendingFixturesTelegramUserId;

    private MigrationTestHelper? _testHelper;
    private IServiceProvider? _serviceProvider;
    private IServiceScope? _scope;
    private IReportsRepository? _repository;

    [SetUp]
    public async Task SetUp()
    {
        _testHelper = new MigrationTestHelper();
        await _testHelper.CreateDatabaseFromGoldenTemplateAsync();

        var services = new ServiceCollection();
        services.AddDbContextFactory<AppDbContext>(options => options.UseNpgsql(_testHelper.ConnectionString));
        services.AddLogging(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Warning));
        services.AddScoped<IReportsRepository, ReportsRepository>();

        _serviceProvider = services.BuildServiceProvider();
        _scope = _serviceProvider.CreateScope();
        _repository = _scope.ServiceProvider.GetRequiredService<IReportsRepository>();
    }

    [TearDown]
    public void TearDown()
    {
        _scope?.Dispose();
        (_serviceProvider as IDisposable)?.Dispose();
        _testHelper?.Dispose();
    }

    [Test]
    public async Task GetPendingForUserAsync_ReturnsEveryTypeAcrossChats()
    {
        var pending = await _repository!.GetPendingForUserAsync(SubjectUserId);

        Assert.That(pending.Select(r => r.Type), Is.EquivalentTo(new[]
        {
            ReportType.ContentReport,
            ReportType.ExamResult,
            ReportType.ProfileScanAlert
        }));
    }


    [Test]
    public async Task GetPendingForUserAsync_ExcludesAlreadyReviewedReports()
    {
        var pending = await _repository!.GetPendingForUserAsync(SubjectUserId);

        Assert.That(pending.Select(r => r.Status), Is.All.EqualTo(ReportStatus.Pending));
    }
}
