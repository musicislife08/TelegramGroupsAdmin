using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Quartz;
using TelegramGroupsAdmin.BackgroundJobs.Jobs;
using TelegramGroupsAdmin.BackgroundJobs.Metrics;
using TelegramGroupsAdmin.ContentDetection.ML;

namespace TelegramGroupsAdmin.UnitTests.BackgroundJobs.Jobs;

[TestFixture]
public class ClassifierRetrainingJobTests
{
    private IMLTextClassifierService _sdca = null!;
    private IBayesClassifierService _bayes = null!;
    private ClassifierRetrainingJob _job = null!;

    [SetUp]
    public void SetUp()
    {
        _sdca = Substitute.For<IMLTextClassifierService>();
        _bayes = Substitute.For<IBayesClassifierService>();
        _job = new ClassifierRetrainingJob(
            _sdca, _bayes, NullLogger<ClassifierRetrainingJob>.Instance, new JobMetrics());
    }

    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task Execute_OneTrainingFails_TrainsBothThenThrows(bool sdcaFails, bool bayesFails)
    {
        if (sdcaFails)
            _sdca.TrainModelAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException());
        if (bayesFails)
            _bayes.TrainAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new TimeoutException());

        Assert.That(
            async () => await _job.Execute(Substitute.For<IJobExecutionContext>()),
            Throws.InvalidOperationException);

        await _sdca.Received(1).TrainModelAsync(Arg.Any<CancellationToken>());
        await _bayes.Received(1).TrainAsync(Arg.Any<CancellationToken>());
    }

    [Test]
    public void Execute_BothSucceed_DoesNotThrow() =>
        Assert.That(
            async () => await _job.Execute(Substitute.For<IJobExecutionContext>()),
            Throws.Nothing);
}
