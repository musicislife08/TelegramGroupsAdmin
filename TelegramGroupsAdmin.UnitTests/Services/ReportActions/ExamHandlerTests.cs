using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Repositories;
using TelegramGroupsAdmin.Core.Services;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services;
using TelegramGroupsAdmin.Telegram.Services.Moderation;
using TelegramGroupsAdmin.Telegram.Services.ReportActions;
using ModerationResult = TelegramGroupsAdmin.Telegram.Services.Moderation.ModerationResult;
using ReportStatus = TelegramGroupsAdmin.Core.Models.ReportStatus;

namespace TelegramGroupsAdmin.UnitTests.Services.ReportActions;

[TestFixture]
public class ExamHandlerTests
{
    private const long TestExamId = 700L;
    private const long TestUserId = 800L;
    private const long TestChatId = -100555666777L;
    private static readonly Actor TestExecutor = Actor.FromWebUser("admin-id", "admin@test.com");

    private IReportsRepository _mockReportsRepo = null!;
    private IExamFlowService _mockExamFlowService = null!;
    private IReportCallbackContextRepository _mockCallbackContextRepo = null!;
    private IAuditService _mockAuditService = null!;

    private ExamHandler _handler = null!;

    [SetUp]
    public void SetUp()
    {
        _mockReportsRepo = Substitute.For<IReportsRepository>();
        _mockExamFlowService = Substitute.For<IExamFlowService>();
        _mockCallbackContextRepo = Substitute.For<IReportCallbackContextRepository>();
        _mockAuditService = Substitute.For<IAuditService>();

        _mockReportsRepo.TryUpdateStatusAsync(
                Arg.Any<long>(), Arg.Any<ReportStatus>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        _mockReportsRepo.TryOverrideAutoDecisionAsync(
                Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(true);

        _handler = new ExamHandler(
            _mockReportsRepo,
            _mockExamFlowService,
            _mockAuditService,
            NullLogger<ExamHandler>.Instance);
    }

    #region ApproveAsync Tests

    [Test]
    public async Task ApproveAsync_Success_ReturnsSuccessAndDoesNotDeleteCallbackContextsByReportId()
    {
        var exam = CreateTestExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam);
        _mockExamFlowService.ApproveExamResultAsync(
                Arg.Any<UserIdentity>(), Arg.Any<ChatIdentity>(),
                TestExamId, Arg.Any<Actor>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = true });

        var result = await _handler.ApproveAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.True);
        Assert.That(result.ActionName, Is.EqualTo("Approve"));
        Assert.That(result.Message, Does.Contain("permissions restored"));

        await _mockCallbackContextRepo.DidNotReceive()
            .DeleteByReportIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task ApproveAsync_ExamNotFound_ReturnsFailure()
    {
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns((ExamResultRecord?)null);

        var result = await _handler.ApproveAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.False);
        Assert.That(result.Message, Does.Contain("not found"));
    }

    [Test]
    public async Task ApproveAsync_AlreadyHandled_ReturnsFailureWithAttribution()
    {
        var exam = CreateTestExam(reviewed: true);
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam);

        var result = await _handler.ApproveAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.False);
        Assert.That(result.Message, Does.Contain("Already handled"));
        Assert.That(result.Message, Does.Contain("other@test.com"));
        Assert.That(result.IsAlreadyHandled, Is.True);
    }

    [Test]
    public async Task ApproveAsync_ExamFlowFails_ReturnsFailure()
    {
        var exam = CreateTestExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam);
        _mockExamFlowService.ApproveExamResultAsync(
                Arg.Any<UserIdentity>(), Arg.Any<ChatIdentity>(),
                TestExamId, Arg.Any<Actor>(), Arg.Any<CancellationToken>())
            .Returns(ModerationResult.Failed("User already left"));

        var result = await _handler.ApproveAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.False);
        Assert.That(result.Message, Does.Contain("User already left"));
    }

    #endregion

    #region DenyAsync Tests

    [Test]
    public async Task DenyAsync_Success_ReturnsSuccessAndDoesNotDeleteCallbackContextsByReportId()
    {
        var exam = CreateTestExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam);
        _mockExamFlowService.DenyExamResultAsync(
                Arg.Any<UserIdentity>(), Arg.Any<ChatIdentity>(),
                Arg.Any<Actor>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = true });

        var result = await _handler.DenyAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.True);
        Assert.That(result.ActionName, Is.EqualTo("Deny"));
        Assert.That(result.Message, Does.Contain("kicked"));

        await _mockCallbackContextRepo.DidNotReceive()
            .DeleteByReportIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// A kick no longer sweeps the user's open reports, so Deny must close the exam review it was
    /// pressed on itself.
    /// </summary>
    [Test]
    public async Task DenyAsync_Success_ClosesItsOwnReview()
    {
        var exam = CreateTestExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam);
        _mockExamFlowService.DenyExamResultAsync(
                Arg.Any<UserIdentity>(), Arg.Any<ChatIdentity>(),
                Arg.Any<Actor>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = true });

        await _handler.DenyAsync(TestExamId, TestExecutor, CancellationToken.None);

        await _mockReportsRepo.Received(1).TryUpdateStatusAsync(
            TestExamId, ReportStatus.Reviewed, Arg.Any<string>(),
            "deny", Arg.Any<string?>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DenyAsync_AlreadyHandled_ReturnsFailure()
    {
        var exam = CreateTestExam(reviewed: true);
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam);

        var result = await _handler.DenyAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.False);
        Assert.That(result.IsAlreadyHandled, Is.True);
    }

    [Test]
    public async Task DenyAsync_FlowFails_ReturnsFailure()
    {
        var exam = CreateTestExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam);
        _mockExamFlowService.DenyExamResultAsync(
                Arg.Any<UserIdentity>(), Arg.Any<ChatIdentity>(),
                Arg.Any<Actor>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(ModerationResult.Failed("Chat not found"));

        var result = await _handler.DenyAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.False);
        Assert.That(result.Message, Does.Contain("Chat not found"));
    }

    #endregion

    #region DenyAndBanAsync Tests

    [Test]
    public async Task DenyAndBanAsync_Success_ReturnsSuccessAndDoesNotDeleteCallbackContextsByReportId()
    {
        var exam = CreateTestExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam);
        _mockExamFlowService.DenyAndBanExamResultAsync(
                Arg.Any<UserIdentity>(), Arg.Any<ChatIdentity>(),
                Arg.Any<Actor>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = true });

        var result = await _handler.DenyAndBanAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.True);
        Assert.That(result.ActionName, Is.EqualTo("DenyAndBan"));
        Assert.That(result.Message, Does.Contain("banned"));

        await _mockCallbackContextRepo.DidNotReceive()
            .DeleteByReportIdAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DenyAndBanAsync_AlreadyHandled_ReturnsFailure()
    {
        var exam = CreateTestExam(reviewed: true);
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam);

        var result = await _handler.DenyAndBanAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.False);
        Assert.That(result.IsAlreadyHandled, Is.True);
    }

    [Test]
    public async Task DenyAndBanAsync_FlowFails_ReturnsFailure()
    {
        var exam = CreateTestExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam);
        _mockExamFlowService.DenyAndBanExamResultAsync(
                Arg.Any<UserIdentity>(), Arg.Any<ChatIdentity>(),
                Arg.Any<Actor>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(ModerationResult.Failed("Ban API error"));

        var result = await _handler.DenyAndBanAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.False);
        Assert.That(result.Message, Does.Contain("Ban API error"));
    }

    #endregion

    #region Race Condition Tests

    [Test]
    public async Task ApproveAsync_RaceCondition_TryUpdateFails_ReturnsFailureWithAttribution()
    {
        var exam = CreateTestExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam);
        _mockExamFlowService.ApproveExamResultAsync(
                Arg.Any<UserIdentity>(), Arg.Any<ChatIdentity>(),
                TestExamId, Arg.Any<Actor>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = true });

        _mockReportsRepo.TryUpdateStatusAsync(
                Arg.Any<long>(), Arg.Any<ReportStatus>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        // Re-fetch shows handled
        var handled = CreateTestExam(reviewed: true);
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam, handled);

        var result = await _handler.ApproveAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.False);
        Assert.That(result.Message, Does.Contain("Already handled"));
        Assert.That(result.IsAlreadyHandled, Is.True);
    }

    [Test]
    public async Task DenyAsync_RaceCondition_TryUpdateFails_ReturnsFailureWithAttribution()
    {
        var exam = CreateTestExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam);
        _mockExamFlowService.DenyExamResultAsync(
                Arg.Any<UserIdentity>(), Arg.Any<ChatIdentity>(),
                Arg.Any<Actor>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = true });

        _mockReportsRepo.TryUpdateStatusAsync(
                Arg.Any<long>(), Arg.Any<ReportStatus>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var handled = CreateTestExam(reviewed: true);
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam, handled);

        var result = await _handler.DenyAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.False);
        Assert.That(result.Message, Does.Contain("Already handled"));
        Assert.That(result.IsAlreadyHandled, Is.True);
    }

    [Test]
    public async Task DenyAndBanAsync_RaceCondition_TryUpdateFails_ReturnsFailureWithAttribution()
    {
        var exam = CreateTestExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam);
        _mockExamFlowService.DenyAndBanExamResultAsync(
                Arg.Any<UserIdentity>(), Arg.Any<ChatIdentity>(),
                Arg.Any<Actor>(), Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = true });

        _mockReportsRepo.TryUpdateStatusAsync(
                Arg.Any<long>(), Arg.Any<ReportStatus>(), Arg.Any<string>(),
                Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var handled = CreateTestExam(reviewed: true);
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>())
            .Returns(exam, handled);

        var result = await _handler.DenyAndBanAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.False);
        Assert.That(result.Message, Does.Contain("Already handled"));
        Assert.That(result.IsAlreadyHandled, Is.True);
    }

    #endregion

    #region Dismiss / Outcome-Aware Routing Tests

    [Test]
    public async Task DismissAsync_PassedRecord_StampsOverrideWithoutModerationAction()
    {
        var exam = CreateTestPassedExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>()).Returns(exam);

        var result = await _handler.DismissAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.True);
        await _mockReportsRepo.Received(1).TryOverrideAutoDecisionAsync(
            TestExamId, Arg.Any<string>(),
            Arg.Is<string>(a => a!.StartsWith("dismissed")), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await _mockExamFlowService.DidNotReceiveWithAnyArgs().DenyExamResultAsync(default!, default!, default!, default, default);
        await _mockAuditService.Received(1).LogEventAsync(
            AuditEventType.ReportReviewed, TestExecutor, Arg.Any<Actor?>(),
            Arg.Is<string>(v => v!.Contains("Dismissed")), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DismissAsync_FailedRecord_Rejected()
    {
        var exam = CreateTestExam(); // Outcome = Failed, pending
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>()).Returns(exam);

        var result = await _handler.DismissAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.False, "a failed exam must be resolved, never dismissed");
        await _mockReportsRepo.DidNotReceiveWithAnyArgs()
            .TryOverrideAutoDecisionAsync(default, default!, default!, default, default);
        await _mockAuditService.DidNotReceiveWithAnyArgs()
            .LogEventAsync(default, default!, default, default, default);
    }

    [Test]
    public async Task ApproveAsync_PassedRecord_Rejected()
    {
        var exam = CreateTestPassedExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>()).Returns(exam);

        var result = await _handler.ApproveAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.False, "nothing to approve on an auto-approved pass");
        await _mockExamFlowService.DidNotReceiveWithAnyArgs().ApproveExamResultAsync(default!, default!, default, default!, default);
    }

    [Test]
    public async Task DenyAsync_PassedRecord_KicksAndStampsOverride()
    {
        var exam = CreateTestPassedExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>()).Returns(exam);
        _mockExamFlowService.DenyExamResultAsync(
                Arg.Any<UserIdentity>(), Arg.Any<ChatIdentity>(), Arg.Any<Actor>(),
                Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = true });

        var result = await _handler.DenyAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.True);
        await _mockReportsRepo.Received(1).TryOverrideAutoDecisionAsync(
            TestExamId, Arg.Any<string>(),
            Arg.Is<string>(a => a!.Contains("override")), Arg.Any<string?>(), Arg.Any<CancellationToken>());
        await _mockReportsRepo.DidNotReceiveWithAnyArgs().TryUpdateStatusAsync(
            default, default, default!, default!, default, default);
        await _mockAuditService.Received(1).LogEventAsync(
            AuditEventType.ReportReviewed, TestExecutor, Arg.Any<Actor?>(),
            Arg.Is<string>(v => v!.Contains("Overrode")), Arg.Any<CancellationToken>());
    }

    [Test]
    public async Task DenyAsync_PassedRecord_RaceLost_ReturnsAlreadyHandledAndNoAudit()
    {
        var exam = CreateTestPassedExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>()).Returns(exam);
        _mockExamFlowService.DenyExamResultAsync(
                Arg.Any<UserIdentity>(), Arg.Any<ChatIdentity>(), Arg.Any<Actor>(),
                Arg.Any<long?>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = true });
        _mockReportsRepo.TryOverrideAutoDecisionAsync(
                Arg.Any<long>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(false);

        var result = await _handler.DenyAsync(TestExamId, TestExecutor, CancellationToken.None);

        Assert.That(result.Success, Is.False);
        await _mockAuditService.DidNotReceiveWithAnyArgs()
            .LogEventAsync(default, default!, default, default, default);
    }

    [Test]
    public async Task ApproveAsync_FailedRecord_LogsAuditEvent()
    {
        var exam = CreateTestExam();
        _mockReportsRepo.GetExamResultAsync(TestExamId, Arg.Any<CancellationToken>()).Returns(exam);
        _mockExamFlowService.ApproveExamResultAsync(
                Arg.Any<UserIdentity>(), Arg.Any<ChatIdentity>(), TestExamId,
                Arg.Any<Actor>(), Arg.Any<CancellationToken>())
            .Returns(new ModerationResult { Success = true });

        await _handler.ApproveAsync(TestExamId, TestExecutor, CancellationToken.None);

        await _mockAuditService.Received(1).LogEventAsync(
            AuditEventType.ReportReviewed, TestExecutor, Arg.Any<Actor?>(),
            Arg.Is<string>(v => v!.Contains($"exam #{TestExamId}")), Arg.Any<CancellationToken>());
    }

    #endregion

    #region Helper Methods

    private static ExamResultRecord CreateTestExam(bool reviewed = false)
    {
        return new ExamResultRecord
        {
            Id = TestExamId,
            User = new UserIdentity(TestUserId, "Test", null, "testuser"),
            Chat = new ChatIdentity(TestChatId, "Test Chat"),
            Score = 40,
            PassingThreshold = 70,
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            ReviewedAt = reviewed ? DateTimeOffset.UtcNow.AddMinutes(-5) : null,
            ReviewedBy = reviewed ? "other@test.com" : null,
            ActionTaken = reviewed ? "approve" : null
        };
    }

    private static ExamResultRecord CreateTestPassedExam()
    {
        return new ExamResultRecord
        {
            Id = TestExamId,
            User = new UserIdentity(TestUserId, "Test", null, "testuser"),
            Chat = new ChatIdentity(TestChatId, "Test Chat"),
            Score = 90,
            PassingThreshold = 70,
            CompletedAt = DateTimeOffset.UtcNow.AddMinutes(-10),
            Outcome = ExamOutcome.Passed,
            ActionTaken = ExamResultRecord.AutoApprovedActionTaken,
            ReviewedAt = DateTimeOffset.UtcNow,
            ReviewedBy = "Exam Flow"
        };
    }

    #endregion
}
