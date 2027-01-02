# Playwright E2E Testing Guide

This document covers the architecture and patterns used for end-to-end testing with Playwright in this project.

## Overview

E2E tests use **Playwright** for browser automation and **Testcontainers** for database isolation. Each test gets its own PostgreSQL database, cloned from a template on a shared container, and its own app instance.

## .NET 10 WebApplicationFactory + Kestrel

### The Problem

Playwright needs a **real HTTP server** - it launches an actual browser that makes real network requests. The default `WebApplicationFactory` creates an in-memory `TestServer` that doesn't bind to a network port.

### Pre-.NET 10 Workarounds (Don't Use)

Before .NET 10, developers used a "dual-host hack" that created TWO hosts:
- TestServer (for WebApplicationFactory compatibility)
- Kestrel (for real HTTP)

This caused issues like:
- Double resource usage
- Migration race conditions (both hosts trying to run migrations)
- Duplicate log output

### .NET 10 Solution: `UseKestrel()`

.NET 10 introduced native Kestrel support in `WebApplicationFactory`:

```csharp
public class TestWebApplicationFactory : WebApplicationFactory<Program>
{
    public TestWebApplicationFactory()
    {
        // Call UseKestrel() BEFORE StartServer() or accessing Services
        UseKestrel(0);  // Port 0 = dynamic port assignment
    }

    // Get the server address after initialization
    public string ServerAddress => ClientOptions.BaseAddress.ToString().TrimEnd('/');
}
```

**Key Points:**
- `UseKestrel()` must be called before the factory is initialized
- Use port `0` for dynamic port assignment
- Access `ClientOptions.BaseAddress` to get the bound address
- Only ONE host is created (no dual-host issues)

### API Reference

```csharp
// Overloads available:
void UseKestrel();                                    // Default settings
void UseKestrel(int port);                           // Specific port (0 = dynamic)
void UseKestrel(Action<KestrelServerOptions> config); // Full configuration

// Start the server explicitly (optional - accessing Services also starts it)
void StartServer();
```

**Documentation:** https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.mvc.testing.webapplicationfactory-1.usekestrel

## Project Structure

```
TelegramGroupsAdmin.E2ETests/
├── TelegramGroupsAdmin.E2ETests.csproj
├── Fixtures/
│   ├── E2EFixture.cs              # Assembly-level: PostgreSQL container + Playwright
│   └── E2ETestBase.cs             # Base class for all E2E tests
├── Infrastructure/
│   ├── TestWebApplicationFactory.cs  # Custom factory with Kestrel + test DB
│   ├── TestEmailService.cs           # Stub email service for tests
│   ├── TestCredentials.cs            # Credential generation utilities
│   └── TestUserBuilder.cs            # Fluent builder for test users
├── PageObjects/
│   ├── LoginPage.cs                  # Login page object (static SSR)
│   ├── LoginVerifyPage.cs            # TOTP verification page object
│   └── RegisterPage.cs               # Registration page object (interactive Blazor)
└── Tests/
    ├── NavigationTests.cs            # Navigation and redirect tests
    └── Authentication/
        ├── AuthSecurityTests.cs      # Security edge case tests
        ├── LoginTests.cs             # Login flow tests
        ├── RegistrationTests.cs      # Registration flow tests
        └── TwoFactorTests.cs         # 2FA/TOTP tests
```

## Key Components

### E2EFixture (Assembly-Level Setup)

Starts once per test run:
- PostgreSQL container via Testcontainers
- The `empty_template` and `golden_template` databases that tests are cloned from
- Playwright browser installation

```csharp
[SetUpFixture]
public class E2EFixture
{
    public static string BaseConnectionString { get; private set; }
    public static IPlaywright Playwright { get; private set; }

    [OneTimeSetUp]
    public async Task GlobalSetup()
    {
        // Start PostgreSQL container
        _container = new PostgreSqlBuilder()
            .WithImage("postgres:18")
            .WithCleanUp(true)
            .Build();
        await _container.StartAsync();

        // Initialize Playwright
        _playwright = await Playwright.CreateAsync();
    }
}
```

### TestWebApplicationFactory

Per-test factory that:
- Runs the app on the database the test base class cloned
- Configures Kestrel via `UseKestrel(0)`
- Replaces external services with stubs (email, Telegram bot)
- Stops within 2 seconds, so a half-open Blazor circuit can't hold up teardown

### E2ETestBase

Base class providing:
- A database cloned from the empty template (`GoldenE2ETestBase` uses the golden one)
- Browser context setup/teardown
- Screenshot capture on test failure
- Navigation helpers
- URL assertion helpers

## Database Isolation

The fixture builds two template databases once per run, the same way the integration tests do.
`E2ETestBase` then clones one for each test before its app starts, and drops the clone after the
app has stopped:

| Base class | Template | Contents |
|---|---|---|
| `E2ETestBase`, `AuthenticatedTestBase` | `empty_template` | migrated schema, no rows |
| `GoldenE2ETestBase` | `golden_template` | migrated schema plus the canonical dataset |

The app still adds its own startup rows (default job settings, ban celebration captions, web push
keys) to an empty clone. Tests never share an app or a database, so nothing is reset between them.

## Running Tests

### Prerequisites (One-Time Setup)

1. **Install PowerShell** (required by Playwright on macOS):
   ```bash
   brew install powershell/tap/powershell
   ```

2. **Install Playwright browsers** (after building the test project):
   ```bash
   pwsh TelegramGroupsAdmin.E2ETests/bin/Debug/net11.0/playwright.ps1 install
   ```

### Running Tests

```bash
# Run all E2E tests
dotnet test TelegramGroupsAdmin.E2ETests

# Run with detailed output
dotnet test TelegramGroupsAdmin.E2ETests --logger "console;verbosity=detailed"

# Run specific test
dotnet test TelegramGroupsAdmin.E2ETests --filter "NavigationTests"
```

### `ERR_NETWORK_CHANGED` failures

Starting or stopping any Docker container on the same machine changes its network interfaces. Chromium
reacts by dropping the requests in flight, even to 127.0.0.1. A test caught mid page load then fails
because Blazor never started, usually as a timeout on `[data-interactive='true']`. The trace's console
shows `net::ERR_NETWORK_CHANGED`. Avoid starting containers, including the integration tests, while the
E2E suite runs.

### Debugging

Set `Headless = false` in `E2ETestBase.cs` to see the browser:

```csharp
Browser = await E2EFixture.Playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
{
    Headless = false  // Set to false for debugging
});
```

## Stubbed Services

### Email Service

`TestEmailService` captures sent emails without actually sending them:

```csharp
// In test
EmailService.Clear();  // Clear before test
// ... trigger email send ...
var emails = EmailService.GetEmailsTo("user@example.com");
Assert.That(emails, Has.Count.EqualTo(1));
```

### Background Services Philosophy

Background services (Telegram bot, Quartz scheduler, etc.) are **not removed** during E2E tests. The test philosophy is:

> Override ONLY what's necessary for testing. Let the real app run as-is.

This means:
- **Bot service**: Runs but stays inactive (no bot token configured in test DB)
- **Quartz jobs**: Run normally but are harmless against isolated test database
- **Other services**: Function as in production

This approach catches integration issues that might be hidden by heavy mocking.

## Writing Tests

### Basic Test Pattern

```csharp
[TestFixture]
public class MyTests : E2ETestBase
{
    [Test]
    public async Task MyTest()
    {
        // Arrange - database is fresh and empty

        // Act
        await NavigateToAsync("/some-page");

        // Assert
        await WaitForUrlAsync("**/expected-url**");
        await AssertUrlAsync("/expected-url");
    }
}
```

### Creating Test Users

Use `TestUserBuilder` to create users with specific states:

```csharp
// Generate secure test credentials
var email = TestCredentials.GenerateEmail("mytest");
var password = TestCredentials.GeneratePassword();

// Create a verified user with TOTP enabled
var user = await new TestUserBuilder(Factory.Services)
    .WithEmail(email)
    .WithPassword(password)
    .WithEmailVerified()
    .WithTotpEnabled()  // Returns user with TotpSecret for test code generation
    .BuildAsync();

// Generate valid TOTP code for login
var totpCode = TotpService.GenerateCode(user.TotpSecret!);
```

Available builder methods:
- `.WithEmail(email)` - Set email address
- `.WithPassword(password)` - Set password (hashed automatically)
- `.WithEmailVerified()` - Mark email as verified
- `.WithTotpEnabled()` - Enable 2FA (secret returned in `TestUser.TotpSecret`)
- `.WithPermissionLevel(level)` - Set permission level (Admin, GlobalAdmin, Owner)
- `.WithStatus(status)` - Set user status (Active, Disabled, etc.)

## References

- [.NET 10 UseKestrel() API](https://learn.microsoft.com/en-us/dotnet/api/microsoft.aspnetcore.mvc.testing.webapplicationfactory-1.usekestrel?view=aspnetcore-10.0)
- [Integration tests in ASP.NET Core](https://learn.microsoft.com/en-us/aspnet/core/test/integration-tests?view=aspnetcore-10.0)
- [Playwright .NET Documentation](https://playwright.dev/dotnet/)
- [Testcontainers for .NET](https://dotnet.testcontainers.org/)

## Related GitHub Issues

- [Decouple WebApplicationFactory and TestServer #33846](https://github.com/dotnet/aspnetcore/issues/33846) - Closed in .NET 10
- [Add UseKestrel() API #60758](https://github.com/dotnet/aspnetcore/issues/60758)
