# Quartz 4 Migration and Configurable Job Retries Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Move TGA to Quartz 4.11, stop losing queued temp ban expiries, and give jobs working retries that are configurable for scheduled jobs.

**Architecture:** The lost-job and temp ban fixes come first, on Quartz 3, so they can ship alone. The Quartz tables then move from AppAny to `Quartz.EntityFrameworkCore` in two EF migrations. Retries use Quartz's own policies: an attribute on on-demand jobs, and a policy on the trigger of scheduled jobs.

**Tech Stack:** .NET 11, Quartz 4.11.0, HumanCron 0.10.0, EF Core 11, PostgreSQL 18, MudBlazor 9, NUnit 4.6.1, NSubstitute 6, Testcontainers.

**Spec:** `docs/superpowers/specs/2026-12-31-quartz-4-migration-design.md`

## Global Constraints

- PR 1 is Tasks 1-8 on `feat/quartz-4`. PR 2 is Tasks 9-10 on `feat/job-retry-settings`, branched from `develop` after PR 1 merges. Both target `develop`.
- `Quartz` 4.11.0, `Quartz.EntityFrameworkCore` 4.11.0, `HumanCron` and `HumanCron.Quartz` 0.10.0. NUnit stays at 4.6.1 and Slopwatch at 0.4.2.
- Default retries: 3, after 10, 20 and 40 seconds. Temp ban expiry: 5, after 1, 2, 4, 8 and 16 minutes.
- New jobs get no retries. Never set a scheduler-wide default policy.
- Never lift a permanent ban, or a temp ban that has not ended.
- Quartz tables stay in schema `quartz` with prefix `qrtz_`.
- Integration and E2E tests follow `.claude/rules/integration-test-data.md`. No canonical row is added or edited.
- User identities come from `IUserIdentityService` (`.claude/rules/user-identity.md`).
- Warnings are errors. Keep the NuGet audit on. No `[Obsolete]`, no compatibility shims.
- NSubstitute matcher lambdas use `x!.Prop`, never `x?.Prop`.

## Review Focus

1. **No healthy chats when an expiry runs** (right after an outage): `UnbanAsync` loops over nothing and reports success. Expected: the ban stays and the job retries. Test in Task 2.
2. **The expiry job fires just before `ban_expires_at`**, because the delay is cut to whole seconds. Expected: the ban is lifted, not skipped. Test in Task 2.
3. **A temp-banned user is then banned permanently.** Expected: the old expiry job does nothing. Test in Task 2.
4. **A user is temp-banned again with a new end date.** Expected: one queued expiry, for the new date. Test in Task 3.
5. **An existing install's triggers, already stored with an unchanged schedule.** Expected: they still get their retry policy, and keep their next run time. Test in Task 7.

## File Map

| File | Responsibility |
|---|---|
| `BackgroundJobs/Services/QuartzScheduleSynchronizer.cs` | Cleanup keeps queued jobs; sets retry policies |
| `Telegram/Services/Moderation/TempbanRecoveryService.cs` + interface (new) | At bot startup, queue missing and overdue expiries |
| `Data/AppDbContext.cs`, two new migrations | Quartz tables from the official package |
| `Core/Models/BackgroundJobSettings/JobRetrySettings.cs` (new) | The retry setting |
| `BackgroundJobs/Constants/JobRetryDefaults.cs` (new) | Defaults for scheduled jobs |
| `BackgroundJobs/Helpers/RetryPolicyFactory.cs` (new) | Setting to Quartz policy |
| `BackgroundJobs/Listeners/RetriesExhaustedListener.cs` (new) | Logs when a job gives up |
| `BackgroundJobs/Listeners/RetryJobListener.cs`, `Constants/RetryConstants.cs` | Deleted |

Paths are shortened: `BackgroundJobs/` means `TelegramGroupsAdmin.BackgroundJobs/`, and so on.

---

## PR 1: Quartz 4

### Task 1: Cleanup keeps queued on-demand jobs

**Files:**
- Modify: `BackgroundJobs/Services/QuartzScheduleSynchronizer.cs` (`RemoveOrphanedJobsAsync`), `BackgroundJobs/Services/QuartzJobScheduler.cs`
- Create: `Core/BackgroundJobs/JobGroups.cs`
- Test: `IntegrationTests/Services/BackgroundJobs/QuartzScheduleSynchronizerOrphanCleanupTests.cs`, `UnitTests/BackgroundJobs/Services/QuartzScheduleSynchronizerTests.cs` (new)

**Interfaces:**
- Produces: `public static class JobGroups { public const string AdHoc = "AdHoc"; }`

- [ ] **Step 1: Write the failing test** in the integration fixture. Add a `QueueAdHocAsync(string name)` helper that schedules a `NoOpJob` in group `AdHoc`, one hour out, not durable.

```csharp
[TestCase("TempbanExpiry_0123456789abcdef0123456789abcdef")]
[TestCase("WelcomeTimeout_-1001_42")]
public async Task SyncAsync_KeepsQueuedAdHocJobs(string jobName)
{
    await QueueAdHocAsync(jobName);

    await _synchronizer.SyncAsync(_scheduler, CancellationToken.None);

    Assert.That(await _scheduler.CheckExists(new JobKey(jobName, "AdHoc")), Is.True);
}
```

- [ ] **Step 2: Run it.** `dotnet test TelegramGroupsAdmin.IntegrationTests --filter "FullyQualifiedName~OrphanCleanup"`. Expected: both cases FAIL. This reproduces the bug. If they pass, stop and report: the spec's premise is wrong.
- [ ] **Step 3: Write the failing unit test** `SyncAsync_RemovesQueuedJob_WhoseClassIsGone`, with a substituted `IScheduler`. `GetJobKeys` returns `new JobKey("Gone_1", "AdHoc")`, and `GetJobDetail` for it throws `new JobPersistenceException("x", new TypeLoadException())`. Assert `DeleteJob` is received for that key. Add `SyncAsync_KeepsQueuedJob_WhenLoadingFailsForAnotherReason`: the inner exception is `TimeoutException`, and `DeleteJob` is not received.
- [ ] **Step 4: Implement.** For keys in `JobGroups.AdHoc`, delete only when `GetJobDetail` fails with a `TypeLoadException` or `FileNotFoundException` in its inner exception chain. Other groups keep the current name check. Use `JobGroups.AdHoc` in `QuartzJobScheduler` too.
- [ ] **Step 5: Run both fixtures.** Expected: PASS, including the existing ghost job test.
- [ ] **Step 6: Commit.** `fix(jobs): stop the orphan cleanup deleting queued on-demand jobs`

### Task 2: Temp ban expiry only lifts due temp bans, and fails when it did not finish

**Files:**
- Modify: `Telegram/Services/Moderation/UnbanIntent` (its file), `Telegram/Services/Bot/Handlers/IBotBanHandler.cs`, `BotBanHandler.cs`, `Telegram/Services/Bot/BotModerationService.cs`, `BackgroundJobs/Jobs/TempbanExpiryJob.cs`, `Telegram/Repositories/ITelegramUserRepository.cs`, `TelegramUserRepository.cs`
- Test: `UnitTests/BackgroundJobs/Jobs/TempbanExpiryJobTests.cs`, `UnitTests/Telegram/Services/Moderation/Actions/BanHandlerTests.cs`, `IntegrationTests/Repositories/TelegramUserRepositoryTests.cs`

**Interfaces:**
- Produces:
  - `UnbanIntent.RequireAllChats` (`bool`, init, default `false`)
  - `Task<UnbanResult> UnbanAsync(UserIdentity user, Actor executor, string? reason, bool requireAllChats = false, CancellationToken cancellationToken = default)`
  - `Task<DateTimeOffset?> ITelegramUserRepository.GetTempBanExpiryAsync(long telegramUserId, CancellationToken cancellationToken = default)`: the end date, or `null` when the user is unknown, not banned, or banned permanently
  - `TempbanExpiryJob` takes an `ITelegramUserRepository` and a `TimeProvider`

- [ ] **Step 1: Write the failing repository tests** on a golden clone:
  - `GetTempBanExpiryAsync_ExpiredTempBan_ReturnsTheEndDate`, using `GoldenDatasetConstants.UsersPage.ExpiredBanUserId` (9995544961449, @curveabdominal). First guard that `is_banned` is true and `ban_expires_at` is in the past.
  - `GetTempBanExpiryAsync_UserNotBanned_ReturnsNull`, using `UsersPage.UntrustedActiveMemberId` (9704788798695).
- [ ] **Step 2: Write the failing ban handler tests.** Each asserts on `SetBanStatusAsync(userId, false, ...)` as well as the result.

| Test | Setup | Expected |
|---|---|---|
| `UnbanAsync_RequireAllChats_OneChatFails_KeepsTheBan` | 2 chats, one throws `HttpRequestException` | `Success` false, ban status not changed |
| `UnbanAsync_RequireAllChats_NoHealthyChats_KeepsTheBan` | 0 chats | `Success` false, ban status not changed |
| `UnbanAsync_RequireAllChats_DeletedAccount_ClearsTheBan` | `ApiRequestException("PARTICIPANT_ID_INVALID")` | `Success` true, ban cleared |

  The existing `UnbanAsync_PartialSuccess_StillReturnsSuccess` must keep passing. It covers manual unbans.

- [ ] **Step 3: Write the failing job tests** with a fixed clock: a private `TimeProvider` subclass in the fixture that returns a set `GetUtcNow()`.

| Test | `GetTempBanExpiryAsync` returns | Expected |
|---|---|---|
| `Execute_PermanentlyBanned_DoesNotUnban` | `null` | `UnbanUserAsync` not received |
| `Execute_BanNotDueYet_DoesNotUnban` | now + 1 hour | `UnbanUserAsync` not received |
| `Execute_FiresJustBeforeTheEndDate_Unbans` | now + 900 ms | received with `RequireAllChats` true |
| `Execute_UnbanFails_Throws` | now - 1 minute, result `Success = false` | `InvalidOperationException` |

- [ ] **Step 4: Run them.** Expected: FAIL.
- [ ] **Step 5: Implement.** Count deleted accounts separately from other failures. With `requireAllChats`, any other failure or an empty chat list returns `UnbanResult.Failed(...)` before `SetBanStatusAsync`. The job treats a ban as due when it ends within `DueTolerance`, a `private static readonly TimeSpan` of 5 seconds. Skips are logged at information level. `TimeProvider.System` is already registered in the Telegram project.
- [ ] **Step 6: Run the three fixtures.** Expected: PASS.
- [ ] **Step 7: Commit.** `fix(moderation): lift only due temp bans, and fail when a chat was missed`

### Task 3: Recover temp bans at bot startup

**Files:**
- Create: `Telegram/Services/Moderation/ITempbanRecoveryService.cs`, `TempbanRecoveryService.cs`, `Telegram/Models/TempBan.cs`
- Modify: `Telegram/Services/Bot/Handlers/BotBanHandler.cs` (`TempBanAsync`), `Telegram/Repositories/ITelegramUserRepository.cs`, `TelegramUserRepository.cs`, `Telegram/Services/BackgroundServices/TelegramBotPollingHost.cs`, `Telegram/Extensions/ServiceCollectionExtensions.cs`
- Test: `UnitTests/Telegram/Services/Moderation/TempbanRecoveryServiceTests.cs`, `BanHandlerTests.cs`, `IntegrationTests/Telegram/TempbanRecoveryTests.cs`

**Interfaces:**
- Consumes: `DeduplicationKeys.TempbanExpiry(long userId)` (already exists), `IJobScheduler`, Task 2's job behaviour
- Produces:
  - `public sealed record TempBan(long TelegramUserId, DateTimeOffset ExpiresAt);`
  - `Task<IReadOnlyList<TempBan>> ITelegramUserRepository.GetTempBansAsync(CancellationToken cancellationToken = default)`: every user with `is_banned` and a non-null `ban_expires_at`, past or future
  - `Task ITempbanRecoveryService.RecoverAsync(CancellationToken cancellationToken = default)`

- [ ] **Step 1: Write the failing unit tests.**
  - `RecoverAsync_OverdueBan_QueuesExpiryNow`: ended an hour ago, so `delaySeconds` is 0 and the key is `TempbanExpiry_{userId}`.
  - `RecoverAsync_RunningBan_QueuesExpiryAtItsEnd`: ends in 90.5 seconds, so `delaySeconds` is 91.
  - `RecoverAsync_OneUserFails_StillQueuesTheOthers`.
  - In `BanHandlerTests`, `TempBanAsync_AgainWithANewEndDate_ReplacesTheQueuedExpiry`: `CancelJobAsync("TempbanExpiry_{userId}")` is received before `ScheduleJobAsync` with the same key. Update the existing tests that expect no key.
- [ ] **Step 2: Write the failing integration test** `OverdueTempBan_IsLifted` on a golden clone with `ExpiredBanUserId`. Use the real repository, ban handler and `TempbanExpiryJob`, a mocked Telegram API client with one healthy chat, and a substituted `IJobScheduler` whose captured payload is passed to the job. Assert that `UnbanChatMemberAsync` was received and the row now has `is_banned = false` and no end date. Add `OverdueTempBan_ChatFails_KeepsTheBan`: the client throws, the job throws, and the row is unchanged.
- [ ] **Step 3: Run them.** Expected: FAIL.
- [ ] **Step 4: Implement.** Round delays up (`Math.Ceiling`), in `TempBanAsync` too. Resolve identities with `IUserIdentityService.ResolveManyAsync`. Reason text: `"Temporary ban"`. The scheduler already skips a key that is queued, so existing expiries are left alone. Log the number of overdue and running bans.
- [ ] **Step 5: Call it** in `RunBotCoreAsync`, in a new scope, straight after `RefreshAllHealthAsync`, because healthy chats are only known then. Catch and log failures so that recovery cannot stop the bot from starting.
- [ ] **Step 6: Run the tests.** Expected: PASS.
- [ ] **Step 7: Commit.** `fix(moderation): recover lost temp ban expiries when the bot starts`

### Task 4: Run Now uses the settings it sends

**Files:**
- Modify: `BackgroundJobs/Jobs/BlocklistSyncJob.cs`, `ChatHealthCheckJob.cs`, `DatabaseMaintenanceJob.cs`, `RefreshUserPhotosJob.cs`
- Test: one fixture per job in `UnitTests/BackgroundJobs/Jobs/`, except `IntegrationTests/Jobs/DatabaseMaintenanceJobTests.cs`, which needs a database connection

- [ ] **Step 1: Write the failing tests.** Each puts the payload only in `MergedJobDataMap`, as a manual trigger does, and leaves `JobDetail.JobDataMap` empty.

| Job | Payload | Expected |
|---|---|---|
| BlocklistSync | `ForceRebuild: true`, `ChatId: 0` | `RebuildCacheAsync(0, ...)` received, `SyncAllAsync` not received |
| ChatHealthCheck | a single chat id | `RefreshSingleChatAsync` received for it |
| RefreshUserPhotos | `DaysBack = 3` | `GetActiveUsersAsync(3, ...)` received |
| DatabaseMaintenance | `RunVacuum = false`, `RunAnalyze = true` | on an empty-template database, the log has `Running ANALYZE to update query planner statistics` and no entry containing `VACUUM` |

  Chat Health's Run Now button sends `{}`, which must still check all chats. Add `Execute_EmptyPayload_ChecksAllChats`.

- [ ] **Step 2: Run them.** Expected: the payload tests FAIL.
- [ ] **Step 3: Implement.** Read `context.MergedJobDataMap`, as `ScheduledBackupJob` does.
- [ ] **Step 4: Run them.** Expected: PASS.
- [ ] **Step 5: Commit.** `fix(jobs): make Run Now use the settings it sends`

### Task 5: Bring the tables to AppAny 0.6.3

Quartz 3 is still in use here. This task also records what Quartz 3 stores, which cannot be produced after Task 6.

**Files:**
- Create: `Data/Migrations/<timestamp>_UpdateQuartzTablesToAppAny063.cs` and Designer, `IntegrationTests/Migrations/Fixtures/quartz3-stored-jobs.sql`
- Modify: `Directory.Packages.props`, `Data/Migrations/AppDbContextModelSnapshot.cs`
- Test: `IntegrationTests/Migrations/QuartzUpgradeMigrationTests.cs`

**Interfaces:**
- Produces: migration class `UpdateQuartzTablesToAppAny063`; the SQL fixture, loaded after migrating to `AddMessagesUserForeignKey`

- [ ] **Step 1: Record the fixture, before changing any package.** With a temporary test, migrate an empty database to `AddMessagesUserForeignKey`. Point a Quartz 3.20.1 scheduler at it with the app's store settings, including instance name `QuartzScheduler`. Store these, without starting the scheduler, then export them with `pg_dump --data-only --inserts --schema=quartz`:
  - the durable `BlocklistSyncJob`, with a cron trigger `BlocklistSyncJob_Trigger` in `ScheduledJobs`, `0 0 3 ? * SUN`, and `NaturalLanguageSchedule` = `every week on sunday at 3am`
  - `TempbanExpiry_7` in `AdHoc`, with a `TempbanExpiryJobPayload` for `UserIdentity.ForTest(7, "Fixture")`, due in 2030

  Delete the temporary test.
- [ ] **Step 2: Update AppAny** to 0.6.3 in `Directory.Packages.props`, then run `dotnet ef migrations add UpdateQuartzTablesToAppAny063 --project TelegramGroupsAdmin.Data --startup-project TelegramGroupsAdmin`. EF needs `ConnectionStrings__DefaultConnection` set but does not connect.
- [ ] **Step 3: Check the migration.** It touches only the `quartz` schema. It adds columns, creates `qrtz_execution_history`, `qrtz_job_status`, `qrtz_misfire_history` and `qrtz_paused_job_grps`, and changes indexes. It drops no table or column. Otherwise stop and report.
- [ ] **Step 4: Write the test** `Update_KeepsStoredJobsAndTriggers`: migrate to the previous version, load the fixture, apply the migration, and assert 2 rows in `quartz.qrtz_job_details`, 2 in `quartz.qrtz_triggers`, and the cron expression unchanged.
- [ ] **Step 5: Run it** and `dotnet ef migrations has-pending-model-changes`. Expected: PASS, and no pending changes.
- [ ] **Step 6: Commit.** `feat(data): update the Quartz tables to the AppAny 0.6.3 layout`

### Task 6: Move to Quartz 4

One task, because nothing compiles until all of it is done. There are no retries between this task and the next.

**Files:**
- Modify: `Directory.Packages.props`, the `.csproj` files that reference Quartz, HumanCron or AppAny, `Data/AppDbContext.cs`, `BackgroundJobs/Extensions/ServiceCollectionExtensions.cs`, all 15 jobs, `BackgroundJobs/Helpers/JobPayloadHelper.cs`, `QuartzJobScheduler.cs`, `JobTriggerService.cs`, `QuartzScheduleSynchronizer.cs`, `QuartzSchedulingSyncService.cs`, `Core/BackgroundJobs/JobDataKeys.cs`, and the tests that mock Quartz
- Create: `Data/Migrations/<timestamp>_MoveQuartzTablesToOfficialPackage.cs` and Designer
- Delete: `BackgroundJobs/Listeners/RetryJobListener.cs`, `BackgroundJobs/Constants/RetryConstants.cs`
- Test: `IntegrationTests/Migrations/QuartzUpgradeMigrationTests.cs`

**Interfaces:**
- Consumes: the fixture and migration from Task 5
- Produces: jobs with `ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)`

- [ ] **Step 1: Write the failing test** `Upgrade_StoredJobsLoadAndRunOnQuartz4`. Migrate to the previous version, load the fixture, apply both migrations, and start a Quartz 4 scheduler built with the app's store settings and a container holding substituted job dependencies. Assert that:
  - `BlocklistSyncJob_Trigger` loads as `ICronTrigger` with expression `0 0 3 ? * SUN` and a next run time
  - `TempbanExpiry_7` loads, and its `JobType.Type` is `typeof(TempbanExpiryJob)`
  - after rescheduling its trigger to now, `UnbanUserAsync` is received for user 7 within 10 seconds. Wait on a `TaskCompletionSource`, not a delay.
- [ ] **Step 2: Change the packages.** Add and update as in Global Constraints. Remove AppAny, `Quartz.Extensions.DependencyInjection`, `Quartz.Extensions.Hosting`, `Quartz.Serialization.SystemTextJson` and `Quartz.AspNetCore`. `Quartz.EntityFrameworkCore` goes in the Data project.
- [ ] **Step 3: Change the model** in `AppDbContext`:

```csharp
modelBuilder.AddQuartzTables(Database.ProviderName, tables =>
{
    tables.Schema = "quartz";
    tables.TablePrefix = "qrtz_";
});
```

- [ ] **Step 4: Fix the compile errors.** The names that change here:

| Quartz 3 | Quartz 4 |
|---|---|
| `Task Execute(IJobExecutionContext)` | as in Interfaces; use the `cancellationToken` parameter instead of `context.CancellationToken` |
| `using Quartz.Impl.Matchers` | delete; `GroupMatcher<T>` is in `Quartz` |
| `CheckExists(key)` | `Exists(key)` |
| `GetNextFireTimeUtc()` | `NextFireTimeUtc` |
| `scheduler.IsShutdown` | `scheduler.Status == SchedulerStatus.Shutdown` |
| `JobBuilder.Create(type)` | `JobBuilder.Create().OfType(type)` |
| `MisfireInstruction.CronTrigger.DoNothing`, `.SmartPolicy` | `CronTriggerMisfireInstruction.DoNothing`, `.SmartPolicy` |
| `ParseResult<TriggerBuilder>` | `ParseResult<TriggerBuilder<IJob>>` |
| `postgres.TablePrefix = ...` | `store.ConfigureStore(o => o.TablePrefix = "quartz.qrtz_")` |
| `store.UseSystemTextJsonSerializer()` | delete; it is the default |
| `IServiceCollectionQuartzConfigurator` | `IQuartzBuilder` |
| `AddJob(job, replace: true)` | `AddJob(job, AddJobOptions.Replacing)` |
| `StdSchedulerFactory` with a RAM store | `QuartzSchedulerBuilder.Create(q => q.UseInMemoryStore())` |

  Set the scheduler's instance name to `QuartzScheduler` explicitly. Delete the retry listener, its constants and registration, and `JobDataKeys.RetryCount` and `LastException`. In Task 1's cleanup, a missing class now shows up as `GetJobDetail` succeeding and `JobType.Type` throwing, so handle both and update its unit test.

- [ ] **Step 5: Generate the migration** `MoveQuartzTablesToOfficialPackage`. Replace the body of `Up` with the call below, followed by only the generated `AddColumn` calls for `requested_by`, `items`, `item_count` and `failed_item_count` on `qrtz_execution_history`. Leave `Down` empty, with a comment that the move is one way.

```csharp
migrationBuilder.MoveQuartzTablesFromAppAny(tables =>
{
    tables.Schema = "quartz";
    tables.TablePrefix = "qrtz_";
});
```

- [ ] **Step 6: Build and run.** The solution builds with 0 warnings and the audit on. `has-pending-model-changes` is clean. The `QuartzUpgradeMigration`, `OrphanCleanup`, `QuartzSchedulingSync` and `UnitTests.BackgroundJobs` tests PASS.
- [ ] **Step 7: Check that AppAny is gone.** `git grep -n AppAny -- '*.csproj' '*.props' '*.cs' ':!*Migrations*'` prints nothing.
- [ ] **Step 8: Commit.** `feat(jobs)!: move to Quartz 4 and its own EF Core package`

### Task 7: Built-in retries

**Files:**
- Create: `Core/Models/BackgroundJobSettings/JobRetrySettings.cs`, `BackgroundJobs/Constants/JobRetryDefaults.cs`, `BackgroundJobs/Helpers/RetryPolicyFactory.cs`, `BackgroundJobs/Listeners/RetriesExhaustedListener.cs`
- Modify: the 5 on-demand jobs below, `ClassifierRetrainingJob.cs`, `QuartzScheduleSynchronizer.cs`, `JobTriggerService.cs`, `ServiceCollectionExtensions.cs`
- Test: `UnitTests/BackgroundJobs/JobRetryDefaultsTests.cs`, `UnitTests/BackgroundJobs/Services/JobRetryTests.cs`, `QuartzScheduleSynchronizerTests.cs`, `UnitTests/BackgroundJobs/Jobs/ClassifierRetrainingJobTests.cs`

**Interfaces:**
- Produces:
  - `public class JobRetrySettings { public bool Enabled { get; set; } public int MaxRetries { get; set; } = 3; public int FirstDelaySeconds { get; set; } = 10; }`
  - `public static JobRetrySettings JobRetryDefaults.For(string jobName)`: a new instance each call, disabled for unknown names
  - `public static RetryPolicy RetryPolicyFactory.Create(JobRetrySettings settings)`: `RetryPolicy.None` when disabled, otherwise `RetryPolicy.Exponential(MaxRetries, TimeSpan.FromSeconds(FirstDelaySeconds), 2, null)`

- [ ] **Step 1: Write the failing defaults test.** One expected table covers all of `BackgroundJobNames.AllRegisteredNames`, and the test fails if a name is missing from it. Read on-demand jobs from their `RetryPolicyAttribute` and scheduled jobs from `JobRetryDefaults.For`.

| Retries | Jobs |
|---|---|
| `[RetryPolicy(3, "00:00:10", 2)]` | DeleteMessage, DeleteUserMessages, FileScan, FetchUserPhoto |
| `[RetryPolicy(5, "00:01:00", 2)]` | TempbanExpiry |
| No attribute | WelcomeTimeout, RotateBackupPassphrase |
| `For(...)` enabled, 3 and 10 | BlocklistSync, UserPhotoRefresh |
| `For(...)` disabled | ScheduledBackup, DatabaseMaintenance, DataCleanup, ChatHealthCheck, ProfileRescan, ClassifierRetraining |

  Add `For_UnknownJob_HasRetriesOff`.

- [ ] **Step 2: Write the failing behaviour tests** with an in-memory scheduler and a job that always throws:
  - `FailingJob_WithRetries_RunsFourTimesThenStops`: a policy of 3 retries after 50 ms. Wait for `RetriesExhaustedListener` to log, then assert 4 runs and one error entry naming the job.
  - `FailingJob_WithoutAPolicy_RunsOnce`.
- [ ] **Step 3: Write the failing synchronizer tests.**
  - `SyncAsync_NewTrigger_GetsTheJobsPolicy`, for BlocklistSync (3 attempts) and DataCleanup (`IsNone`).
  - `SyncAsync_StoredTriggerWithSameSchedule_GetsThePolicyAndKeepsItsNextRun`: store a trigger with no policy, sync, then assert the policy is set and `NextFireTimeUtc` is unchanged.
  - For `JobTriggerService`, `TriggerNowAsync_UsesTheJobsPolicy`.
- [ ] **Step 4: Write the failing classifier tests.** `Execute_OneTrainingFails_TrainsBothThenThrows` and `Execute_BothSucceed_DoesNotThrow`.
- [ ] **Step 5: Run them.** Expected: FAIL.
- [ ] **Step 6: Implement.** When the schedule is unchanged, the synchronizer calls `UpdateTriggerDetails(triggerKey, new TriggerDetailsUpdate().WithRetryPolicy(policy), ct)` instead of skipping. Do this on every sync, without comparing policies. Register the listener with `q.AddTriggerListener<RetriesExhaustedListener>()`. Do not call `UseDefaultRetryPolicy`.
- [ ] **Step 7: Run them.** Expected: PASS.
- [ ] **Step 8: Commit.** `feat(jobs): replace the retry listener with Quartz retry policies`

### Task 8: Rollback check, docs, full suite and PR 1

**Files:**
- Modify: `CLAUDE.md`, `TelegramGroupsAdmin.Data/CLAUDE.md`, `THIRD-PARTY-LICENSES.md`

- [ ] **Step 1: Check rollback by hand, outside the repo.** In the scratchpad, write a console app on Quartz 3.20.1. Point it at a throwaway PostgreSQL 18 container with the final schema and the Task 5 fixture. Start it, schedule a job for now, and confirm that it fires and the stored triggers load. Record the result for the PR. If it fails, stop and report: the spec's rollback plan depends on it.
- [ ] **Step 2: Update the docs.** In both `CLAUDE.md` files: "Update `Quartz` and `Quartz.EntityFrameworkCore` together, then run `dotnet ef migrations add`. The app will not start if a needed migration is missing." Add `Quartz.EntityFrameworkCore` (Apache License 2.0) to the licenses, and remove AppAny if it is listed.
- [ ] **Step 3: Run the full suite.** Run unit and component tests, then the integration tests in three parallel parts, then E2E in two, with filters that together cover every test. Expected: 0 failures. Then run `dotnet slopwatch analyze`. Expected: only the three known `Task.Delay` warnings (SW004), in `BackupFileLockTests`, `BackupRotationServiceTests` and `RotateBackupPassphraseJobTests`.
- [ ] **Step 4: Commit.** `docs: record how Quartz updates work now`
- [ ] **Step 5: Ask Kass before pushing,** then open the PR into `develop` with `Closes #460` at the top. State that the first start lifts overdue temp bans, and include the rollback result and the pre-deploy checks: back up, rehearse on a copy of production, check the scheduler name and stored cron expressions, and list overdue temp bans.
- [ ] **Step 6: After the merge,** close #460 by hand with a comment naming the PR and merge commit, because closing keywords do not act on merges into `develop`.

---

## PR 2: Retry settings

### Task 9: Store the retry setting

**Files:**
- Modify: `Core/Models/BackgroundJobConfig.cs`, `BackgroundJobs/Services/BackgroundJobConfigService.cs`, `QuartzScheduleSynchronizer.cs`, `JobTriggerService.cs`
- Test: `IntegrationTests/Services/BackgroundJobRetrySettingsTests.cs` (new), `QuartzScheduleSynchronizerTests.cs`

**Interfaces:**
- Consumes: `JobRetrySettings`, `JobRetryDefaults.For`, `RetryPolicyFactory.Create`
- Produces: `public JobRetrySettings? BackgroundJobConfig.Retry { get; set; }`

- [ ] **Step 1: Write the failing tests** on a golden clone, using the global `configs` row (`chat_id = 0`). Each first asserts that the stored JSON has no `Retry` value.
  - `EnsureDefaults_JobsWithoutRetry_GetTheirDefaults`: BlocklistSync is enabled with 3 and 10, DataCleanup is disabled, and both keep the `Schedule` and `Enabled` values read at the start.
  - `EnsureDefaults_KeepsASavedRetrySetting`: save BlocklistSync with retries off, run it again, and it is still off.
  - `SavingARetrySetting_UpdatesTheStoredTrigger`: with an in-memory scheduler, save `MaxRetries = 5`, sync, and assert the trigger's `MaxAttempts` is 5 and its schedule is unchanged.
  - `UpdateJobConfig_RetryChanged_RequestsResync`, and `UpdateJobConfig_OnlyNextRunChanged_DoesNotRequestResync`.
- [ ] **Step 2: Run them.** Expected: FAIL.
- [ ] **Step 3: Implement.** `EnsureDefaultConfigsAsync` fills a null `Retry` from `JobRetryDefaults.For`, as it does for other repairs. The synchronizer and `JobTriggerService` use `config.Retry ?? JobRetryDefaults.For(jobName)`.
- [ ] **Step 4: Run them.** Expected: PASS.
- [ ] **Step 5: Commit.** `feat(jobs): store a retry setting for each scheduled job`

### Task 10: Settings page, full suite and PR 2

**Files:**
- Modify: `TelegramGroupsAdmin/Components/Shared/Settings/BackgroundJobs.razor`, `E2ETests/PageObjects/SettingsPage.cs`
- Test: `ComponentTests/Components/BackgroundJobsTests.cs`, `E2ETests/Tests/Settings/BackgroundJobsGoldenTests.cs`

**Interfaces:**
- Consumes: `BackgroundJobConfig.Retry`

- [ ] **Step 1: Check the current MudBlazor 9 docs** for `MudSwitch` and `MudNumericField`, as `CLAUDE.md` requires.
- [ ] **Step 2: Write the failing component tests.**
  - `Retry_Off_HidesTheFields`.
  - `Retry_On_ShowsStoredValuesAndWaits`: 3 and 10 show `Waits 10s, 20s, 40s`.
  - `Retry_IsSavedBack`: 4 and 30 reach `UpdateJobConfigAsync`.
  - `Retry_OutOfRange_IsNotSaved`: 11 retries, or a first wait of 0, shows an error and does not save.
- [ ] **Step 3: Write the failing E2E test** `TurnRetriesOnForDataCleanup_PersistsAcrossReload` on a golden clone, job `Data Cleanup`. First guard that retries are off. Use web-first `Expect` assertions.
- [ ] **Step 4: Implement** below the schedule field, for every job in the dialog. Labels: switch `Retry on failure`, `Retries` (1-10), `First wait (seconds)` (1-3600). Help text: `Each wait is twice as long as the one before. A retry that would start after the job's next scheduled run is skipped.`
- [ ] **Step 5: Run the component tests and the new E2E test.** Expected: PASS.
- [ ] **Step 6: Run the full suite** as in Task 8, Step 3. Expected: 0 failures.
- [ ] **Step 7: Commit.** `feat(ui): make job retries configurable in Settings`
- [ ] **Step 8: Ask Kass before pushing,** then open the PR into `develop`.
