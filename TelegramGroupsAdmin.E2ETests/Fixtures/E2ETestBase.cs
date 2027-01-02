using System.Text.RegularExpressions;
using Microsoft.Playwright;
using TelegramGroupsAdmin.E2ETests.Infrastructure;
using TelegramGroupsAdmin.Testing.Golden;
using static Microsoft.Playwright.Assertions;

namespace TelegramGroupsAdmin.E2ETests;

/// <summary>
/// Base class for all E2E tests. Provides browser context, page, and test server setup.
/// Each test gets its own database, cloned from a session template, its own app instance
/// and a fresh browser context. Nothing is shared between tests, so nothing needs resetting.
/// </summary>
public abstract class E2ETestBase
{
    protected TestWebApplicationFactory Factory { get; private set; } = null!;
    protected HttpClient Client { get; private set; } = null!;
    protected IBrowserContext Context { get; private set; } = null!;
    protected IPage Page { get; private set; } = null!;
    protected string BaseUrl { get; private set; } = null!;

    /// <summary>
    /// Gets the test email service for verifying sent emails.
    /// </summary>
    protected TestEmailService EmailService => Factory.EmailService;

    /// <summary>Template this test's database is cloned from.</summary>
    protected virtual GoldenTemplate Template => GoldenTemplate.Empty;

    /// <summary>The per-test clone's database name.</summary>
    protected string DatabaseName { get; private set; } = string.Empty;

    /// <summary>Shape the clone before the app starts. The default leaves it as cloned.</summary>
    protected virtual Task PrepareDatabaseAsync() => Task.CompletedTask;

    /// <summary>
    /// Data-protection key ring the app instance starts with; null for a new one.
    /// </summary>
    protected virtual string? KeyRingDirectory => null;

    [SetUp]
    public async Task BaseSetUp()
    {
        DatabaseName = E2EFixture.GetUniqueDatabaseName();
        await GoldenTemplates.CloneAsync(E2EFixture.BaseConnectionString, Template, DatabaseName);
        await PrepareDatabaseAsync();

        Factory = new TestWebApplicationFactory(DatabaseName, KeyRingDirectory);

        // Start the server explicitly (or access Services to trigger startup)
        Factory.StartServer();

        // Get the dynamically assigned server address
        BaseUrl = Factory.ServerAddress;

        // Create an HttpClient for any HTTP-based assertions
        Client = new HttpClient { BaseAddress = new Uri(BaseUrl) };

        // Use shared browser, create isolated context per test
        // BrowserContext provides full isolation (cookies, localStorage, cache)
        Context = await E2EFixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = BaseUrl,
            IgnoreHTTPSErrors = true
        });

        // Start tracing for failure diagnostics (per article recommendation)
        // Traces are only saved on failure - provides DOM snapshots, network, console logs
        await Context.Tracing.StartAsync(new TracingStartOptions
        {
            Screenshots = true,
            Snapshots = true,
            Sources = false // Don't include source files in trace
        });

        Page = await Context.NewPageAsync();

        // Clear any previous emails
        EmailService.Clear();
    }

    [TearDown]
    public async Task BaseTearDown()
    {
        var testName = TestContext.CurrentContext.Test.Name;
        var testStatus = TestContext.CurrentContext.Result.Outcome.Status;
        var isFailed = testStatus == NUnit.Framework.Interfaces.TestStatus.Failed;

        // Only capture artifacts (screenshots, traces) when tests fail
        var shouldCaptureArtifacts = isFailed;

        if (Page != null && shouldCaptureArtifacts)
        {
            try
            {
                var artifactsDir = Path.Combine(TestContext.CurrentContext.WorkDirectory, "test-artifacts");
                Directory.CreateDirectory(artifactsDir);

                var timestamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss");

                // Save screenshot
                var screenshotPath = Path.Combine(artifactsDir, $"{testName}_{testStatus}_{timestamp}.png");
                await Page.ScreenshotAsync(new PageScreenshotOptions { Path = screenshotPath, FullPage = true });
                TestContext.Out.WriteLine($"Screenshot saved: {screenshotPath}");

                // Save trace on failure (per article: "Capture traces, screenshots, and videos on first retry")
                // Traces are invaluable for debugging - show timeline, DOM snapshots, network calls
                if (isFailed)
                {
                    var tracePath = Path.Combine(artifactsDir, $"{testName}_{timestamp}.zip");
                    await Context.Tracing.StopAsync(new TracingStopOptions { Path = tracePath });
                    TestContext.Out.WriteLine($"Trace saved: {tracePath}");
                    TestContext.Out.WriteLine("View trace at: https://trace.playwright.dev/");
                }
                else
                {
                    // Discard trace for passing tests (don't save to disk)
                    await Context.Tracing.StopAsync();
                }
            }
            catch (Exception ex)
            {
                TestContext.Out.WriteLine($"Failed to capture artifacts: {ex.Message}");
            }
        }
        else if (Context != null)
        {
            // Still need to stop tracing even if not saving
            try
            {
                await Context.Tracing.StopAsync();
            }
            catch (Exception ex)
            {
                TestContext.Out.WriteLine($"Warning: Failed to stop tracing: {ex.Message}");
            }
        }

        // Safely close context resources (may be null if setup failed)
        // Note: Browser is shared via E2EFixture - don't close it here
        // Each step is isolated: a throwing close must never skip disposing the app or dropping the
        // database clone. The first failure is rethrown once everything has run.
        List<Exception>? failures = null;
        async Task RunStepAsync(string step, Func<Task> action)
        {
            try
            {
                await action();
            }
            catch (Exception ex)
            {
                TestContext.Out.WriteLine($"Teardown step '{step}' failed: {ex.Message}");
                (failures ??= []).Add(ex);
            }
        }

        if (Page != null) await RunStepAsync("close page", () => Page.CloseAsync());
        if (Context != null) await RunStepAsync("close context", () => Context.CloseAsync());
        if (Client != null)
        {
            try
            {
                Client.Dispose();
            }
            catch (Exception ex)
            {
                TestContext.Out.WriteLine($"Teardown step 'dispose client' failed: {ex.Message}");
                (failures ??= []).Add(ex);
            }
        }
        if (Factory != null)
        {
            try
            {
                await Factory.DisposeAsync();
            }
            catch (Exception ex)
            {
                TestContext.Out.WriteLine($"Teardown step 'dispose factory' failed: {ex.Message}");
                (failures ??= []).Add(ex);
            }
        }

        // Deliberately outside the null guard: runs even when setup threw before the factory existed.
        // After the factory, so the app has stopped using the database.
        await RunStepAsync("drop database", () => GoldenTemplates.DropAsync(E2EFixture.BaseConnectionString, DatabaseName));

        if (failures is { Count: > 0 })
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }
    }

    /// <summary>
    /// Navigates to a path relative to the base URL.
    /// </summary>
    protected async Task NavigateToAsync(string path)
    {
        var url = path.StartsWith("/") ? path : $"/{path}";
        await Page.GotoAsync(url);
    }

    /// <summary>
    /// Waits for the page to navigate to a specific URL pattern.
    /// </summary>
    protected async Task WaitForUrlAsync(string urlPattern, int timeoutMs = 10000)
    {
        await Page.WaitForURLAsync(urlPattern, new PageWaitForURLOptions
        {
            Timeout = timeoutMs
        });
    }

    /// <summary>
    /// Asserts that the current URL matches the expected path using Playwright's auto-retry.
    /// </summary>
    protected async Task AssertUrlAsync(string expectedPath, int timeoutMs = 10000)
    {
        var path = expectedPath.StartsWith("/") ? expectedPath : $"/{expectedPath}";

        // Use Playwright's auto-retrying assertion
        // Pattern matches the path, allowing for query strings
        await Expect(Page).ToHaveURLAsync(
            new Regex($".*{Regex.Escape(path)}(\\?.*)?$"),
            new() { Timeout = timeoutMs });
    }
}
