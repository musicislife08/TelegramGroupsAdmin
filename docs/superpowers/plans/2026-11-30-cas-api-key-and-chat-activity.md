# CAS API Key and Outage-Proof Chat Activity Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make the CAS join check work with the now-required API key, and make a chat's active flag follow only what Telegram definitely says so an outage can never turn detection off.

**Architecture:** The CAS key is stored in the encrypted `ApiKeysConfig`, read and written through two new `IConfigService` methods, sent by `CasCheckService` as a Bearer header, and edited in a small settings component. The chat health check produces one access outcome per run; the orchestrator writes that outcome to `managed_chats` through one repository method and the three-strike counter is deleted.

**Tech Stack:** .NET 11, Blazor Server, MudBlazor 9, EF Core 11, PostgreSQL 18, Telegram.Bot 22.10, NUnit 4, NSubstitute 6, WireMock.Net, bUnit.

**Spec:** `docs/superpowers/specs/2026-11-30-cas-api-key-and-chat-activity-design.md`

## Global Constraints

- Branch `fix/cas-api-key-and-chat-reactivation`; PR to `develop`. Conventional commits, new commits only, never amend. Do not push or open the PR without Kass's say-so.
- The CAS key must never appear in a URL, a log line, an audit value, the welcome config JSON, or a per-chat override.
- No strike counter, grace period, or retry budget for chat activity.
- One type per file. No tuples across a method boundary. No `[Obsolete]`, no backwards-compatibility shims. Delete code that loses its last caller.
- No `appsettings*.json`.
- Blazor components call services, never repositories. (Existing settings components that inject `ISystemConfigRepository` are debt, not a pattern.)
- Every new component has a matching `*Tests.cs` in `TelegramGroupsAdmin.ComponentTests/Components/`.
- NSubstitute matcher lambdas: `Arg.Is<T>(x => x!.Prop == y)`, never `x?.Prop`.
- Integration tests use canonical data only: no setup writes, anchors pinned in `GoldenDatasetConstants.cs`, edited rows read back and asserted first.
- MudBlazor 9 has breaking API changes. Copy markup from existing components in this repo; for anything not already used here, check the current MudBlazor docs before writing it.
- CSharperMcp is not connected in this environment; use grep and the compiler to find references.
- Exact copy fixed by this plan:
  - Missing-key UI warning: `CAS checks are not running: no API key is saved.`
  - Per-chat pointer line: `The CAS API key is set in the global settings.`
  - Key field helper text: `Combot API key. Get one at https://cas.chat/api`
  - Deactivation warning line: `Spam detection is off for this chat`
  - Reactivation notification: title `Chat Detection Restored`, text `Spam detection is back on for this chat.`

## Deviations from the spec (need Kass's approval before Task 1)

1. **The key is read and written through `IConfigService`, not by the component through the repository.** The spec said the component would follow `VirusTotalInfrastructureSettings.razor`, which injects the repository. That breaks the UI → service → repository rule. The service also does a read-modify-write of only the CAS key, so it cannot overwrite the other keys with a stale copy.
2. **A component test file is added** for the new component, and two cases are added to `WelcomeSystemConfigTests`. The spec listed only a manual UI check; the manual check stays as well.
3. **Saving refuses to proceed when the stored keys cannot be decrypted**, instead of overwriting them. The spec did not cover this case.

## Review Focus

1. **Stored API keys exist but cannot be decrypted, and someone saves a CAS key.** Expected: the save fails with a clear error and the stored keys are untouched. Pinned in Task 1.
2. **A key pasted with surrounding whitespace or a trailing newline.** Expected: it is trimmed before storing, so the header is valid. Pinned in Task 1.
3. **The health check runs for a chat whose `managed_chats` row does not exist.** Expected: nothing is written, nothing is notified, no exception. Pinned in Task 4 and Task 5.
4. **Telegram returns 403 after it already said the bot is Administrator in the same check** (for example on the admin-list call). Expected: the chat stays active; the first answer wins. Pinned in Task 5.
5. **A burst of joins while no key is saved.** Expected: one warning per join, no HTTP calls, and no cached "not banned" results that outlive the key being added. Pinned in Task 2.

---

### Task 1: CAS key in the encrypted key store, behind `IConfigService`

**Files:**
- Modify: `TelegramGroupsAdmin.Configuration/Models/ApiKeysConfig.cs`
- Modify: `TelegramGroupsAdmin.Configuration/Services/IConfigService.cs`
- Modify: `TelegramGroupsAdmin.Configuration/Services/ConfigService.cs`
- Test: `TelegramGroupsAdmin.UnitTests/Configuration/ConfigServiceTests.cs`
- Test: `TelegramGroupsAdmin.IntegrationTests/Configuration/ConfigServiceIntegrationTests.cs`

**Interfaces:**
- Produces:
  - `ApiKeysConfig.Cas` (`string?`), counted by `HasAnyKey()`.
  - `Task<string?> IConfigService.GetCasApiKeyAsync(CancellationToken ct = default)`: the stored key, or null when none is stored or it is blank. Not cached.
  - `Task IConfigService.SaveCasApiKeyAsync(string? apiKey, Actor initiator, CancellationToken ct = default)`: stores the trimmed key; null or blank clears it.

- [ ] **Step 1: Write the failing unit tests** in `ConfigServiceTests.cs`. The fixture gains `_systemRepo = Substitute.For<ISystemConfigRepository>()` passed as a new constructor argument.

```csharp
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
public async Task SaveCasApiKeyAsync_TrimsAndPreservesOtherKeys()
{
    _systemRepo.ReadApiKeysAsync(Arg.Any<CancellationToken>())
        .Returns(ApiKeysReadResult.Decrypted(new ApiKeysConfig { VirusTotal = "vt" }));
    await _sut.SaveCasApiKeyAsync("  cas-key\n", actor);
    await _systemRepo.Received(1).SaveApiKeysAsync(
        Arg.Is<ApiKeysConfig>(k => k!.Cas == "cas-key" && k.VirusTotal == "vt"),
        Arg.Any<CancellationToken>());
}

[Test]
public async Task SaveCasApiKeyAsync_NothingStoredYet_CreatesKeys()
// ReadApiKeysAsync returns ApiKeysReadResult.NotStored(); SaveApiKeysAsync received with Cas == "cas-key".

[Test]
public async Task SaveCasApiKeyAsync_Blank_ClearsKey()
// stored Cas = "old"; save "  "; SaveApiKeysAsync received with Cas == null.

[Test]
public void SaveCasApiKeyAsync_StoredKeysUndecryptable_ThrowsAndDoesNotSave()
// ReadApiKeysAsync returns ApiKeysReadResult.Undecryptable();
// Assert.ThrowsAsync<InvalidOperationException>; SaveApiKeysAsync DidNotReceive; audit DidNotReceive.

[Test]
public async Task SaveCasApiKeyAsync_AuditValueDoesNotContainPlaintext()
// audit LogEventAsync received with AuditEventType.ConfigurationChanged and
// value == "cas_api_key:configured=True"; the value does not contain "cas-key".
```

`actor` is built the same way the existing `SaveBotTokenAsync_AuditValueDoesNotContainPlaintext` test builds it.

- [ ] **Step 2: Run them and confirm they fail to compile**

Run: `dotnet test TelegramGroupsAdmin.UnitTests --filter "FullyQualifiedName~ConfigServiceTests"`
Expected: build errors for `GetCasApiKeyAsync`, `SaveCasApiKeyAsync`, `Cas`.

- [ ] **Step 3: Add `Cas` to `ApiKeysConfig`** with an XML doc naming `https://cas.chat/api`, and include it in `HasAnyKey()`.

- [ ] **Step 4: Add the two methods to `IConfigService` and `ConfigService`.** `ConfigService` takes `ISystemConfigRepository` as a new primary-constructor parameter. `SaveCasApiKeyAsync` uses `ReadApiKeysAsync` (strict), throws `InvalidOperationException("Stored API keys cannot be read; refusing to overwrite them.")` on `Undecryptable`, sets only `Cas`, saves, then writes the audit entry with value `cas_api_key:configured=<True|False>` and `target: null`. Log line names the actor and never the key. Fix every `new ConfigService(` and DI registration the compiler reports (test fixtures that register `IConfigService` also need `ISystemConfigRepository`).

- [ ] **Step 5: Run the unit tests**

Run: `dotnet test TelegramGroupsAdmin.UnitTests --filter "FullyQualifiedName~ConfigServiceTests"`
Expected: all pass.

- [ ] **Step 6: Write the integration test** in `ConfigServiceIntegrationTests.cs` (golden clone, real encryption). Anchor: the global config row, `GoldenDatasetConstants.SystemConfig.GlobalChatId` (`0`), whose `api_keys` already holds the canonical AI connection key. The save is the assertion subject.

```csharp
[Test]
public async Task SaveCasApiKeyAsync_RoundTripsEncrypted_AndKeepsCanonicalKeys()
{
    var before = await systemRepo.GetApiKeysAsync();           // guard: canonical keys readable
    Assert.That(before, Is.Not.Null);
    Assert.That(before!.Cas, Is.Null);
    var aiKeysBefore = before.AIConnectionKeys.ToDictionary();

    await sut.SaveCasApiKeyAsync("cas-key", actor);

    Assert.That(await sut.GetCasApiKeyAsync(), Is.EqualTo("cas-key"));
    var after = await systemRepo.GetApiKeysAsync();
    Assert.That(after!.AIConnectionKeys, Is.EquivalentTo(aiKeysBefore));
}
```

- [ ] **Step 7: Run it**

Run: `dotnet test TelegramGroupsAdmin.IntegrationTests --filter "FullyQualifiedName~ConfigServiceIntegrationTests"`
Expected: all pass.

- [ ] **Step 8: Commit**

```bash
git add -A
git commit -m "feat(config): store the CAS API key in the encrypted key store"
```

---

### Task 2: `CasCheckService` sends the key

**Files:**
- Modify: `TelegramGroupsAdmin.Telegram/Services/CasCheckService.cs`
- Test: `TelegramGroupsAdmin.IntegrationTests/Telegram/CasCheckServiceTests.cs`

**Interfaces:**
- Consumes: `IConfigService.GetCasApiKeyAsync` (Task 1).
- Produces: `CasCheckService(ILogger<CasCheckService>, IHttpClientFactory, HybridCache, IServiceScopeFactory)`. `ICasCheckService` is unchanged.

- [ ] **Step 1: Update the fixture and write the failing tests.** `SetUp` builds a `ServiceCollection` with a substitute `IConfigService` registered scoped, and passes its `IServiceScopeFactory` to the service. Default: `_configService.GetCasApiKeyAsync(Arg.Any<CancellationToken>()).Returns("test-cas-key")`, so the eleven existing tests keep exercising the HTTP path.

```csharp
[Test]
public async Task CheckUserAsync_KeyConfigured_SendsBearerHeader()
// stub /check -> {"ok":false}; call; the single WireMock log entry has
// header "Authorization" == "Bearer test-cas-key".

[Test]
public async Task CheckUserAsync_KeyConfigured_KeyIsNotInTheUrl()
// same call; entry.RequestMessage.AbsoluteUrl does not contain "test-cas-key".

[Test]
public async Task CheckUserAsync_NoKey_MakesNoRequestAndReturnsNotBanned()
// GetCasApiKeyAsync returns null; result.IsBanned == false; _mockServer.LogEntries is empty.

[Test]
public async Task CheckUserAsync_NoKeyThenKeyAdded_NextCheckCallsApi()
// same user id: first call with null key -> not banned, 0 requests.
// then key "test-cas-key" and stub {"ok":true,"result":{"offenses":2}} -> second call IsBanned == true, 1 request.

[Test]
public async Task CheckUserAsync_NoKey_ThreeJoins_ThreeWarningsNoRequests()
// three different user ids with null key; LogEntries empty;
// logger received exactly three Warning-level calls.

[Test]
public async Task CheckUserAsync_ApiReturns401_FailsOpenAndIsNotCached()
// stub 401 {"ok":false,"error_code":401,"description":"Invalid API key"}; two calls, same user;
// both not banned; 2 requests reached the server.
```

- [ ] **Step 2: Run and confirm failure**

Run: `dotnet test TelegramGroupsAdmin.IntegrationTests --filter "FullyQualifiedName~CasCheckServiceTests"`
Expected: build error on the constructor.

- [ ] **Step 3: Implement.** In `CheckUserAsync`, resolve `IConfigService` from a new scope and read the key **before** `_cache.GetOrCreateAsync`. With no key: log one Warning ("CAS is enabled but no API key is saved; skipping check for {User}") and return `new CasCheckResult(false, null)` without touching the cache. With a key: pass it into `CallCasApiAsync`, which sets `request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key)`. The URL and the Debug log of the URL are unchanged.

- [ ] **Step 4: Run**

Run: `dotnet test TelegramGroupsAdmin.IntegrationTests --filter "FullyQualifiedName~CasCheckServiceTests"`
Expected: all pass (11 existing + 6 new).

- [ ] **Step 5: Commit**

```bash
git add -A
git commit -m "fix(cas): send the Combot API key as a Bearer header"
```

---

### Task 3: CAS key settings component

**Files:**
- Create: `TelegramGroupsAdmin/Components/Shared/Settings/CasApiKeySettings.razor`
- Modify: `TelegramGroupsAdmin/Components/Shared/WelcomeSystemConfig.razor` (CAS panel `ChildContent`, after the caption at line ~93)
- Create: `TelegramGroupsAdmin.ComponentTests/Components/CasApiKeySettingsTests.cs`
- Modify: `TelegramGroupsAdmin.ComponentTests/Components/WelcomeSystemConfigTests.cs`

**Interfaces:**
- Consumes: `IConfigService.GetCasApiKeyAsync`, `SaveCasApiKeyAsync` (Task 1).
- Produces: `<CasApiKeySettings CasEnabled="bool" />`.

- [ ] **Step 1: Write the failing component tests** in `CasApiKeySettingsTests.cs`, with a bUnit context modelled on `BotGeneralSettingsTestContext` (substitute `IConfigService`, MudBlazor services, loose JS interop) and the cascading `WebUserIdentity` supplied the way `WelcomeSystemConfigTests` supplies it.

```csharp
[Test] public void EnabledWithNoKey_ShowsNotRunningWarning()
// GetCasApiKeyAsync -> null; CasEnabled = true;
// markup contains "CAS checks are not running: no API key is saved."

[Test] public void EnabledWithKey_ShowsNoWarning()
// GetCasApiKeyAsync -> "k"; markup does not contain "CAS checks are not running".

[Test] public void DisabledWithNoKey_ShowsNoWarning()

[Test] public void KeyField_IsMaskedByDefault()
// the input has type="password".

[Test] public void KeyField_ShowsHelperText()
// markup contains "Combot API key. Get one at https://cas.chat/api".

[Test] public async Task Save_CallsServiceWithTypedKeyAndActor()
// type "new-key", click Save;
// ConfigService.Received(1).SaveCasApiKeyAsync("new-key", Arg.Any<Actor>(), Arg.Any<CancellationToken>()).

[Test] public async Task Save_ServiceThrows_ShowsErrorAndKeepsWarning()
// SaveCasApiKeyAsync throws InvalidOperationException; no exception escapes the component.
```

Add to `WelcomeSystemConfigTests.cs`:

```csharp
[Test] public void GlobalView_ShowsCasKeyField()
// Chat == null: FindComponents<CasApiKeySettings>() has one entry.

[Test] public void PerChatView_ShowsPointerLineAndNoKeyField()
// Chat set: no CasApiKeySettings; markup contains "The CAS API key is set in the global settings."
```

- [ ] **Step 2: Run and confirm failure**

Run: `dotnet test TelegramGroupsAdmin.ComponentTests --filter "FullyQualifiedName~CasApiKeySettingsTests|FullyQualifiedName~WelcomeSystemConfigTests"`
Expected: build error, `CasApiKeySettings` not found.

- [ ] **Step 3: Build the component.** Injects `IConfigService` and `ISnackbar`; cascading `WebUserIdentity? WebUser`; parameter `bool CasEnabled`. Loads the key in `OnInitializedAsync` (return early when `WebUser` is null, as `VirusTotalInfrastructureSettings.razor` does). Copy the password field with show/hide adornment and the Save button with its busy state from `VirusTotalInfrastructureSettings.razor:39-66`. Save calls `SaveCasApiKeyAsync(_apiKey, WebUser!.ToActor())`, then reloads the saved state; success and failure go to the snackbar. The warning `MudAlert` (Severity.Warning, Dense) shows when `CasEnabled` and the **saved** key is blank. No repository injection and no audit call in the component.

- [ ] **Step 4: Embed it** in the CAS panel of `WelcomeSystemConfig.razor`: `CasApiKeySettings` with `CasEnabled="@_config.JoinSecurity.Cas.Enabled"` when `Chat == null`, otherwise a caption `MudText` with the pointer line.

- [ ] **Step 5: Run**

Run: `dotnet test TelegramGroupsAdmin.ComponentTests --filter "FullyQualifiedName~CasApiKeySettingsTests|FullyQualifiedName~WelcomeSystemConfigTests"`
Expected: all pass.

- [ ] **Step 6: Commit**

```bash
git add -A
git commit -m "feat(ui): CAS API key field in the join security settings"
```

---

### Task 4: Repository write for the bot's admin state, with canonical anchors

**Files:**
- Modify: `TelegramGroupsAdmin.Telegram/Repositories/IManagedChatsRepository.cs`
- Modify: `TelegramGroupsAdmin.Telegram/Repositories/ManagedChatsRepository.cs`
- Modify: `TelegramGroupsAdmin.Testing.Golden/SQL/canonical/03_managed_chats.sql` (the `Offroad Crew` row)
- Modify: `TelegramGroupsAdmin.Testing.Golden/GoldenDatasetConstants.cs`
- Modify: `TelegramGroupsAdmin.IntegrationTests/CLAUDE.md` (Part 2, "Managed chats")
- Create: `TelegramGroupsAdmin.IntegrationTests/Telegram/Repositories/ManagedChatsRepositoryBotAdminStateTests.cs`

**Interfaces:**
- Produces: `Task<bool> IManagedChatsRepository.SetBotAdminStateAsync(ChatIdentity chat, bool isAdmin, CancellationToken cancellationToken = default)`. Sets `IsActive` and `IsAdmin` to `isAdmin`. Returns true only when a row existed and at least one of the two values changed. Does not touch `BotStatus`, `IsDeleted`, or anything else.
- `MarkInactiveAsync` stays in this task (it still has a caller) and is deleted in Task 5.

- [ ] **Step 1: Check what reads the set of active chats** before editing canonical.

Run: `grep -rn "100083453792205\|100064232965393" TelegramGroupsAdmin.*Tests TelegramGroupsAdmin.Testing.Golden/*.cs docs --include=*.cs --include=*.md`
Expected: no hits outside this plan and its spec.

Run: `grep -rnE "GetActiveChatsAsync|GetAdminChatsAsync|IsActive" TelegramGroupsAdmin.IntegrationTests TelegramGroupsAdmin.E2ETests TelegramGroupsAdmin.ComponentTests --include=*.cs | grep -iE "count|EqualTo\("`
Expected: no assertion that pins the number of active chats. `E2ETests/Tests/Chats/ChatsGoldenTests.cs` picks its active chat as the lowest `chat_id` among active chats (Crypto Group, `-100094881429433`), which this edit does not change. If any exact-count assertion on active chats turns up, STOP and report.

- [ ] **Step 2: Flag-edit canonical.** In `03_managed_chats.sql`, on the `Offroad Crew` row (`chat_id = -100083453792205`), change `is_active` from `true` to `false`. Nothing else on the row changes (`bot_status = 1`, `is_admin = true`, `is_deleted = false`).

- [ ] **Step 3: Pin the anchors** in `GoldenDatasetConstants.cs` as a new nested class, each with an XML doc:

```csharp
public static class ChatActivity
{
    /// Offroad Crew: bot is still admin but the chat was left inactive by the
    /// 2026-11-24 Bot API outage (canonical edit 2026-11-30). is_active=false,
    /// is_admin=true, bot_status=1, is_deleted=false.
    public const long InactiveAdminChatId = -100083453792205L;

    /// Travelers Group: unedited active admin chat no other test references.
    public const long ActiveAdminChatId = -100064232965393L;
}
```

Add two recipes under "Managed chats" in `TelegramGroupsAdmin.IntegrationTests/CLAUDE.md`: "Offroad Crew: admin chat left inactive by an outage (canonical edit 2026-11-30)" and "Travelers Group: unreferenced active admin chat (no canonical edit)", each with the `chat_id`, the flags, and "Use when".

- [ ] **Step 4: Write the failing integration tests** in the new file, with the fixture set up like `LinkedChannelsRepositoryTests` (golden template clone, `AddDbContextFactory`, scoped `IManagedChatsRepository`). Each write is the assertion subject; there are no setup writes.

```csharp
[Test]
public async Task SetBotAdminStateAsync_InactiveAdminChat_ReactivatesAndReportsChange()
{
    var before = await _repository.GetByChatIdAsync(ChatActivity.InactiveAdminChatId);
    Assert.That(before, Is.Not.Null);
    Assert.Multiple(() =>                       // guard the edited row
    {
        Assert.That(before!.IsActive, Is.False);
        Assert.That(before.IsAdmin, Is.True);
        Assert.That(before.IsDeleted, Is.False);
    });

    var changed = await _repository.SetBotAdminStateAsync(before!.Identity, isAdmin: true);

    var after = await _repository.GetByChatIdAsync(ChatActivity.InactiveAdminChatId);
    Assert.Multiple(() =>
    {
        Assert.That(changed, Is.True);
        Assert.That(after!.IsActive, Is.True);
        Assert.That(after.IsAdmin, Is.True);
        Assert.That(after.BotStatus, Is.EqualTo(before.BotStatus));
        Assert.That(after.IsDeleted, Is.False);
    });
}

[Test]
public async Task SetBotAdminStateAsync_ActiveChat_DeactivatesBothFlags()
// anchor ActiveAdminChatId; guard IsActive && IsAdmin; set false;
// changed == true; IsActive == false; IsAdmin == false; BotStatus and IsDeleted unchanged.

[Test]
public async Task SetBotAdminStateAsync_AlreadyInThatState_ReportsNoChange()
// anchor ActiveAdminChatId; set true; changed == false; row equals the row read before.

[Test]
public async Task SetBotAdminStateAsync_UnknownChat_ReportsNoChangeAndCreatesNothing()
// ChatIdentity.FromId(-1009999999999); count rows before (read at runtime);
// changed == false; count unchanged.
```

- [ ] **Step 5: Run and confirm failure**

Run: `dotnet test TelegramGroupsAdmin.IntegrationTests --filter "FullyQualifiedName~ManagedChatsRepositoryBotAdminStateTests"`
Expected: build error, `SetBotAdminStateAsync` not found.

- [ ] **Step 6: Implement `SetBotAdminStateAsync`** on the interface (XML doc stating it mirrors Telegram's answer and reports whether anything changed) and the repository. Log at Information only when something changed.

- [ ] **Step 7: Run the new tests and the suites that read chats**

Run: `dotnet test TelegramGroupsAdmin.IntegrationTests --filter "FullyQualifiedName~ManagedChatsRepositoryBotAdminStateTests|FullyQualifiedName~LoadCanonicalAsyncTests|FullyQualifiedName~BotChatServiceTests"`
Expected: all pass.

- [ ] **Step 8: Commit**

```bash
git add -A
git commit -m "feat(chats): repository write for the bot's admin state"
```

---

### Task 5: Health check mirrors Telegram; strike counter removed

**Files:**
- Create: `TelegramGroupsAdmin.Telegram/Models/ChatAccessOutcome.cs`
- Modify: `TelegramGroupsAdmin.Telegram/Models/ChatHealthStatus.cs`
- Modify: `TelegramGroupsAdmin.Telegram/Services/ChatHealthRefreshOrchestrator.cs`
- Modify: `TelegramGroupsAdmin.Telegram/Services/Bot/IBotChatService.cs`, `BotChatService.cs` (delete `CheckHealthAsync`)
- Modify: `TelegramGroupsAdmin.Telegram/Services/Bot/IChatHealthCache.cs`, `ChatHealthCache.cs` (delete the failure counter)
- Modify: `TelegramGroupsAdmin.Telegram/Repositories/IManagedChatsRepository.cs`, `ManagedChatsRepository.cs` (delete `MarkInactiveAsync`)
- Modify: `TelegramGroupsAdmin.Telegram/Metrics/ChatMetrics.cs`
- Modify: `TelegramGroupsAdmin.Core/Services/IAdminNotificationService.cs`, `TelegramGroupsAdmin/Services/AdminNotificationService.cs`
- Modify: `TelegramGroupsAdmin.IntegrationTests/Services/Backup/BackupServiceTests.cs` (the fake `IAdminNotificationService`)
- Test: `TelegramGroupsAdmin.UnitTests/Telegram/Services/ChatHealthRefreshOrchestratorTests.cs` (rewritten)

**Interfaces:**
- Consumes: `IManagedChatsRepository.SetBotAdminStateAsync` (Task 4).
- Produces:
  - `enum ChatAccessOutcome { NoAnswer = 0, BotIsAdmin = 1, NoAccess = 2, NotApplicable = 3 }` with an XML doc on each member.
  - `ChatHealthStatus.AccessOutcome` (`ChatAccessOutcome`, default `NoAnswer`).
  - `ChatMetrics.RecordChatReactivated()`, counter `tga.chats.reactivated_total`. The description of `tga.chats.marked_inactive_total` becomes "Chats marked inactive because Telegram reported the bot has no access".
  - `Task<Dictionary<string, bool>> IAdminNotificationService.SendChatDetectionRestoredAsync(string chatName, CancellationToken cancellationToken = default)`: owners only, `NotificationEventType.ChatHealthWarning`, title `Chat Detection Restored`, field `Chat`, text `Spam detection is back on for this chat.`
  - `ChatHealthRefreshOrchestrator` gains an `ApiMetrics apiMetrics` constructor parameter.

**Outcome rules** (the algorithm the tests pin):

```csharp
// Inside PerformHealthCheckAsync. Set the outcome the moment an answer is known;
// a catch block may only set it while it is still NoAnswer (first answer wins).
//
// private chat                                   -> NotApplicable
// getChatMember status == Administrator          -> BotIsAdmin
// getChatMember any other status                 -> NoAccess
// ApiRequestException, Message contains "hidden" -> NoAccess   (existing catch)
// ApiRequestException ErrorCode == 403           -> NoAccess
// ApiRequestException ErrorCode == 400 and
//   Message contains "chat not found" (OrdinalIgnoreCase) -> NoAccess
// everything else (OperationCanceledException, HttpRequestException,
//   RequestException that is not ApiRequestException, any other
//   ApiRequestException, any other Exception)    -> stays NoAnswer
```

**Flow in `RefreshHealthForChatAsync`** after `PerformHealthCheckAsync` returns `health`:

1. `BotIsAdmin` → `changed = SetBotAdminStateAsync(chat, true)`; if `changed`, `RecordChatReactivated()` and `SendChatDetectionRestoredAsync`.
2. `NoAccess` → `changed = SetBotAdminStateAsync(chat, false)`; if `changed`, `RecordChatMarkedInactive()` and append `Spam detection is off for this chat` to `health.Warnings`.
3. `NoAnswer`, `NotApplicable` → no repository write.
4. `SetHealth` in the cache, as today.
5. `SendChatHealthWarningAsync` is sent from here, once, when the outcome is `NoAccess`, or `BotIsAdmin` with a non-empty `Warnings` list. It is never sent for `NoAnswer` or `NotApplicable`. `PerformHealthCheckAsync` no longer sends notifications itself.
6. The existing health-result metric and chat-name update stay as they are.

`getChat` is called once per check, inside `PerformHealthCheckAsync`, and records `apiMetrics.RecordTelegramApiCall("get_chat", success)` plus `RecordTelegramApiError` on failure, exactly as the deleted `CheckHealthAsync` did.

- [ ] **Step 1: Rewrite the unit tests.** Delete every existing test in `ChatHealthRefreshOrchestratorTests.cs` (they all assert the gate or the counter) and update the class summary. Keep the fixture; add `new ApiMetrics()` to the constructor call. Bot id is `999L`; add a helper `MakeAdmin(bool canDelete = true, bool canRestrict = true)` returning a `ChatMemberAdministrator`. Each test arranges `GetChatAsync`, `GetBotIdAsync`, `GetChatMemberAsync` as the old tests did.

```csharp
[Test] public async Task BotIsAdministrator_WritesAdminStateTrue()
// Received(1).SetBotAdminStateAsync(ChatA, true, Arg.Any<CancellationToken>())

[Test] public async Task BotIsPlainMember_WritesAdminStateFalse()

[Test] public async Task HiddenMembersRefusal_WritesAdminStateFalse()
// GetChatMemberAsync throws new ApiRequestException("Bad Request: ... hidden ...", 400)

[Test] public async Task Forbidden403_WritesAdminStateFalse()
// GetChatAsync throws new ApiRequestException("Forbidden: bot was kicked from the supergroup chat", 403)

[Test] public async Task ChatNotFound400_WritesAdminStateFalse()
// GetChatAsync throws new ApiRequestException("Bad Request: chat not found", 400)

private static IEnumerable<Exception> NoAnswerFailures() =>
[
    new TaskCanceledException(),
    new HttpRequestException("connection reset"),
    new RequestException("Request timed out", new TaskCanceledException()),
    new ApiRequestException("Too Many Requests: retry after 5", 429),
    new ApiRequestException("Bad Gateway", 502),
    new ApiRequestException("Bad Request: group chat was upgraded to a supergroup chat", 400),
    new InvalidOperationException("unexpected")
];

[TestCaseSource(nameof(NoAnswerFailures))]
public async Task NoDefiniteAnswer_WritesNothingAndNotifiesNobody(Exception failure)
// GetChatAsync throws failure;
// DidNotReceiveWithAnyArgs().SetBotAdminStateAsync(default!, default);
// DidNotReceiveWithAnyArgs().SendChatHealthWarningAsync(default!, default!, default, default!);
// DidNotReceiveWithAnyArgs().SendChatDetectionRestoredAsync(default!);
// cache SetHealth received with IsReachable == false and Status == Error.

[Test] public async Task FiveConsecutiveTimeouts_NeverWriteTheFlag()
// the incident: GetChatAsync throws TaskCanceledException; refresh five times;
// DidNotReceiveWithAnyArgs().SetBotAdminStateAsync(...)

[Test] public async Task PrivateChat_WritesNothing()

[Test] public async Task AdminAnswerThenAdminListTimesOut_StillWritesTrue()
// GetChatMemberAsync returns MakeAdmin(); GetChatAdministratorsAsync throws TaskCanceledException

[Test] public async Task AdminAnswerThenForbiddenOnAdminList_StillWritesTrue()
// first answer wins: GetChatAdministratorsAsync throws ApiRequestException(..., 403)

[Test] public async Task Reactivated_SendsRestoredNotificationOnce()
// SetBotAdminStateAsync(ChatA, true, ...) returns true;
// Received(1).SendChatDetectionRestoredAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())

[Test] public async Task AdminAndUnchanged_SendsNoRestoredNotification()
// SetBotAdminStateAsync returns false; DidNotReceiveWithAnyArgs().SendChatDetectionRestoredAsync(default!)

[Test] public async Task Deactivated_HealthWarningCarriesDetectionOffLine()
// plain member; SetBotAdminStateAsync(ChatA, false, ...) returns true;
// Received(1).SendChatHealthWarningAsync(Arg.Any<string>(), Arg.Any<string>(), false,
//     Arg.Is<IReadOnlyList<string>>(w => w!.Contains("Spam detection is off for this chat")),
//     Arg.Any<CancellationToken>())

[Test] public async Task NoAccessAndAlreadyInactive_WarningOmitsDetectionOffLine()
// SetBotAdminStateAsync returns false (also the "row does not exist" case);
// warning sent once, without the detection-off line; no exception.

[Test] public async Task GetChat_IsCalledOncePerCheck()
// healthy admin path; _chatHandler.Received(1).GetChatAsync(ChatAId, Arg.Any<CancellationToken>())
```

- [ ] **Step 2: Run and confirm failure**

Run: `dotnet test TelegramGroupsAdmin.UnitTests --filter "FullyQualifiedName~ChatHealthRefreshOrchestratorTests"`
Expected: build errors for `ChatAccessOutcome`, `SendChatDetectionRestoredAsync`, the constructor.

- [ ] **Step 3: Add `ChatAccessOutcome` (own file) and `ChatHealthStatus.AccessOutcome`.**

- [ ] **Step 4: Add `RecordChatReactivated` to `ChatMetrics`** and update the inactive counter's description.

- [ ] **Step 5: Add `SendChatDetectionRestoredAsync`** to `IAdminNotificationService`, `AdminNotificationService` (next to `SendChatHealthWarningAsync`, using `SendToOwnersAsync`), and the fake in `BackupServiceTests.cs`.

- [ ] **Step 6: Rework the orchestrator** per the outcome rules and flow above. Remove the reachability gate and `IsTransientNetworkError`. Keep the existing log levels: Warning for failures that give no answer, Error for an unexpected exception type, Warning when a chat is deactivated, Information when it is reactivated. Update the XML docs on `RefreshHealthForChatAsync` and `PerformHealthCheckAsync` (the latter still says "Returns tuple", which is wrong).

- [ ] **Step 7: Delete what lost its last caller:** `IBotChatService.CheckHealthAsync` and its implementation; `IChatHealthCache.IncrementFailureCount`, `ResetFailureCount`, and `_failureCounts`; `IManagedChatsRepository.MarkInactiveAsync` and its implementation. Remove usings that become unused.

- [ ] **Step 8: Confirm nothing still refers to the removed pieces**

Run: `grep -rnE "CheckHealthAsync|MarkInactiveAsync|IncrementFailureCount|ResetFailureCount|IsTransientNetworkError|3-strike|consecutive failures" --include=*.cs --include=*.razor --include=*.md . | grep -v "docs/superpowers/"`
Expected: no output.

- [ ] **Step 9: Build the solution and run the unit tests**

Run: `dotnet build TelegramGroupsAdmin.sln`
Expected: 0 errors, 0 new warnings.

Run: `dotnet test TelegramGroupsAdmin.UnitTests`
Expected: all pass.

- [ ] **Step 10: Commit**

```bash
git add -A
git commit -m "fix(chats): active flag mirrors Telegram's answer, never an outage"
```

---

### Task 6: Whole-change verification

**Files:** none changed unless a check fails.

- [ ] **Step 1: Run the affected test projects**

Run: `dotnet test TelegramGroupsAdmin.UnitTests && dotnet test TelegramGroupsAdmin.ComponentTests`
Expected: all pass.

Run: `dotnet test TelegramGroupsAdmin.IntegrationTests --filter "FullyQualifiedName~CasCheckServiceTests|FullyQualifiedName~ConfigService|FullyQualifiedName~ManagedChatsRepository|FullyQualifiedName~BotChatServiceTests|FullyQualifiedName~BackupServiceTests|FullyQualifiedName~LoadCanonicalAsyncTests"`
Expected: all pass. (CI runs the full integration and E2E suites.)

- [ ] **Step 2: Check the UI in the running app** (bot is disabled locally by default). Start the app, open the global welcome settings, expand CAS:
  - with CAS enabled and no key saved, the warning `CAS checks are not running: no API key is saved.` shows;
  - save a key, reload the page: the field is masked and the warning is gone;
  - open a chat's own welcome settings: the pointer line shows and there is no key field.

  The key to use is `CAS_KEY` in `~/.env`. Do not print it, log it, or commit it.

- [ ] **Step 3: Report** the test totals and the three UI results to Kass. Stop there; pushing and opening the PR wait for his go-ahead.

---

## Review follow-ups (approved by Kass on PR #588, 2026-11-30)

Added after the PR's automated review, each test-first as its own commit. These change behaviour the
spec described, so they are recorded here; the spec stays as written.

1. **Refuse a key that cannot form an HTTP header.** `SaveCasApiKeyAsync` throws `ArgumentException` for a
   key containing anything outside printable ASCII `!`..`~` after trimming (spaces, line breaks, control
   characters, non-ASCII). The message does not echo the key. Test:
   `ConfigServiceTests.SaveCasApiKeyAsync_KeyThatCannotFormAHeader_ThrowsAndDoesNotSave`.
2. **A rejected key is an error, not a warning.** On 401 or 403 `CasCheckService` logs one Error
   ("CAS rejected the saved API key…") instead of the generic fail-open Warning. Still fails open, still
   not cached. This replaces the spec's "Key rejected: no new behaviour". Tests:
   `CasCheckServiceTests.CheckUserAsync_ApiRejectsKey_LogsOneErrorAndFailsOpen`,
   `CheckUserAsync_ApiReturns500_LogsWarningNotError`.
3. **Soft-deleted chats are left alone.** `SetBotAdminStateAsync` ignores rows with `is_deleted = true`.
   Anchor: `Test Group` (`-100086877127767`, untouched canonical soft-deleted row), pinned as
   `GoldenDatasetConstants.ChatActivity.SoftDeletedChatId`. Test:
   `ManagedChatsRepositoryBotAdminStateTests.SetBotAdminStateAsync_SoftDeletedChat_ReportsNoChangeAndLeavesRowAlone`.
