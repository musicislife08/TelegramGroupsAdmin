# Quartz.NET 4 migration and configurable job retries

Date: 2026-12-31
Status: approved 2026-12-31

Items marked **(builder's call)** were chosen while writing this up, not decided by Kass.

## Intent

Move TGA from Quartz 3.20.1 to 4.x as one deliberate change, and replace the broken retry
listener with Quartz's own retries, configurable per scheduled job. Fix the job cleanup that
deletes queued on-demand jobs, which leaves temp-banned users banned.

Quartz, HumanCron and AppAny are the packages held back from the December 2026 package update.
They can only move together: HumanCron.Quartz 0.9+ needs Quartz 4, and Quartz 4 needs a schema
that AppAny 0.6.0 does not create.

## Goals

- Quartz 4.11, HumanCron and HumanCron.Quartz 0.10.0, and no AppAny dependency.
- Existing installs upgrade by themselves at startup and keep their schedules and queued jobs.
- Every temp ban is lifted when it ends, including those whose expiry job was already lost.
- A failing job retries a limited number of times, then stops.
- Retries are configurable for scheduled jobs. Jobs added later have retries off unless someone
  turns them on.

## Non-goals

- Settings for on-demand jobs. They are internal and their retry behaviour is hardcoded.
- Quartz's dashboard, HTTP API, execution history or clustering.
- Retrying work that a job handles itself without throwing, such as one failed delete inside
  "delete a user's messages". Temp ban expiry is the exception, below. File scans keep letting a
  file through when a scanner fails, and photo fetches keep treating most errors as "no photo".
- Renaming jobs (#461), or moving `WelcomeTimeoutJob` queries into a repository (#483).
- NUnit 5 and Slopwatch 0.5.0.

## Must not happen

- An install that starts with an empty schedule, or loses queued temp ban expiries.
- A job that retries forever.
- Lifting a ban that is permanent, or a temp ban that has not ended.
- A retry default that kicks a user who has rejoined, or adds load during a Telegram outage.

## Current state

- 15 jobs: 8 scheduled (stored in `configs.background_jobs_config` and shown in Settings) and 7
  on-demand only. `QuartzJobScheduler` also queues `ChatHealthCheck` for a single chat; that run gets
  no retries.
- `RemoveOrphanedJobsAsync` deletes queued on-demand jobs. It checks every group for names in
  `BackgroundJobNames`, but queued jobs are named `<name>_<guid>` or by a deduplication key, in group
  `AdHoc`. It runs at startup and after a schedule or enabled change. Temp bans are permanent in
  Telegram and only their queued job lifts them. #459 changed which names count, not this. Found by
  reading the code; the fix starts with a failing test.
- `TempbanExpiryJob` does not check that the ban is still a temp ban that is due, so a user who is
  banned permanently in the meantime would be unbanned. It also reports success when unbanning failed
  in every chat, and `UnbanAsync` clears `is_banned` regardless.
- `RetryJobListener` writes the retry count to the retry trigger's data but reads it from
  `JobDetail.JobDataMap`, so the count always reads 0. By reading the code, a job that keeps
  throwing is rescheduled about every 10 seconds without end. This has not been reproduced.
- `JobTriggerService` (Run Now) puts its payload on the trigger. `BlocklistSyncJob`,
  `ChatHealthCheckJob`, `DatabaseMaintenanceJob` and `RefreshUserPhotosJob` look only in the job's
  data, so they ignore it and use their default payload.
- The Quartz tables live in the `quartz` schema with prefix `qrtz_`, created by EF migrations
  through AppAny. `Program.cs` applies migrations before the host starts.
- `UsePersistentStore` already uses System.Text.Json, so no stored data needs converting. The dev
  database's scheduler name is already `QuartzScheduler`, the Quartz 4 default.

## Approaches considered

### Retries

| Approach | Trade-off |
|---|---|
| **Quartz's built-in retry policies (chosen)** | Survive restarts and need no code of ours. A queued on-demand job keeps the policy of its class |
| Fix `RetryJobListener` and have it read the setting | Setting changes apply at once, but we keep maintaining something Quartz provides |

Kass was shown both, with the first recommended, and answered by narrowing what is configurable
without objecting to it. Approved with this document.

### Schema

| Approach | Trade-off |
|---|---|
| **`Quartz.EntityFrameworkCore` (recommended)** | Official, versioned with Quartz, and has a migration for moving off AppAny |
| In-house schema, as #460 decided | 600-700 lines that we would update for each Quartz release. #460 predates the official package |
| Fork AppAny | Same upkeep in someone else's structure |

This replaces #460's in-house schema. Its goal, no dependency on AppAny's release pace, is met.

## Design

### Packages

- `Quartz` 4.11.0, `Quartz.EntityFrameworkCore` 4.11.0, `HumanCron` and `HumanCron.Quartz` 0.10.0.
- Remove AppAny, `Quartz.Extensions.DependencyInjection`, `Quartz.Extensions.Hosting` and
  `Quartz.Serialization.SystemTextJson`. The last three are now part of `Quartz`.
- Remove `Quartz.AspNetCore`, provided nothing uses it. In Quartz 4 it is only needed for the HTTP
  API and the dashboard.

### Database

Follow the documented AppAny move, as two EF migrations in one release:

1. AppAny 0.6.3's own migration: new columns, four new tables and reworked indexes.
2. Replace `AddQuartz(...)` with `AddQuartzTables(...)` using `Schema = "quartz"` and prefix
   `qrtz_`, then a migration that calls `MoveQuartzTablesFromAppAny`. Keep the generated
   `AddColumn` calls for columns newer than 4.9 (`REQUESTED_BY`, `ITEMS`, `ITEM_COUNT`,
   `FAILED_ITEM_COUNT`) after the move. `Down` stays empty.

AppAny 0.6.3 is used only while developing, to generate migration 1. It is already published, the
move supports that version only, and it is removed before the PR, so its release pace no longer
matters to TGA. `Quartz.EntityFrameworkCore` is built in the Quartz repository and has been published
with every Quartz 4 release since 4.9.0.

Migration 1 must still compile once AppAny is removed. Its Designer file refers to AppAny entities
only by name, as strings.

Quartz 3 can run on the 4.0 schema, so redeploying the previous image is the expected rollback.
The plan must test that against the final schema, because the documentation only promises it for
the 4.x upgrade scripts, not for the AppAny move.

### Code

- Jobs: `ValueTask Execute(IJobExecutionContext, CancellationToken)`. Pass the token on.
- `QuartzJobScheduler`, `JobTriggerService`, `QuartzScheduleSynchronizer` and
  `QuartzSchedulingSyncService`: the renamed calls and typed builders in the upgrade guide.
- Delete `RetryJobListener`, `RetryConstants` and the unused retry keys in `JobDataKeys`.
- Add a trigger listener that logs an error when a job runs out of retries **(builder's call)**.
- The four jobs that ignore the Run Now payload read `MergedJobDataMap` instead, as
  `ScheduledBackupJob` already does.

### Temp bans and queued jobs

- The cleanup leaves the `AdHoc` group alone, except for jobs whose class no longer exists. That
  keeps its original purpose, removing renamed or deleted job types.
- When it runs, `TempbanExpiryJob` reads the user's current ban. It does nothing unless the user is
  banned with an end date that has passed.
- If unbanning fails in any chat, the job keeps `is_banned` and `ban_expires_at` and throws, so it is
  retried. A deleted Telegram account (`PARTICIPANT_ID_INVALID`) does not count as a failure, and
  neither does a basic group, which keeps no ban to lift. Manual unbans behave as they do today.
- An active chat whose health is not known, because it was not checked yet or the last check got no
  answer, also counts as a failure. The other chats are still unbanned. A chat where Telegram
  definitely said the bot cannot act does not count.
- The job clears the ban only if it is still the one it read, in one conditional database update. A
  ban issued while the job calls Telegram is kept, and the job ends without an error.
- At bot start, and after each full chat health check (every 30 minutes by default), TGA looks at
  every user who is banned with an end date. Overdue bans are lifted through the same job. Bans
  still running get their expiry queued again if it is missing. A failed recovery does not fail the
  health check. Nothing runs when the bot is disabled.
- **The first deploy therefore unbans everyone whose temp ban has ended.** They are found from
  `is_banned` with a past `ban_expires_at`. Each unban is audited like any other expiry.

### Retry behaviour

Default waits when retries are on: 3 retries after 10, 20 and 40 seconds, as the old listener
intended. Temp ban expiry instead gets 5 retries after 1, 2, 4, 8 and 16 minutes **(builder's
call)**, because a network outage of a few minutes would outlast the short waits. If all five
fail, the recovery at bot start or after the next full chat health check queues it again.

On-demand jobs, hardcoded with `[RetryPolicy]` on the job class:

| Job | Retries | Reason |
|---|---|---|
| DeleteMessage, DeleteUserMessages | On | Repeating a delete is harmless |
| TempbanExpiry | On, longer waits | Otherwise an outage leaves someone banned |
| FileScan | On | Helps when the download fails. Scanner errors are not retried |
| FetchUserPhoto | On | Only fetches. Rarely applies, since most errors are handled |
| WelcomeTimeout | Off | If saving fails after the kick, a retry could kick someone who rejoined |
| RotateBackupPassphrase | Off | Most failures need a person to fix a file first |

Scheduled jobs, configurable, with these defaults:

| Job | Retries | Reason |
|---|---|---|
| BlocklistSync | On | Runs weekly and only fetches |
| UserPhotoRefresh | On | Only queues fetches, and the queue drops duplicates |
| ScheduledBackup, DatabaseMaintenance | Off | Heavy; the next run covers it |
| DataCleanup | Off | Deletes data; the next run covers it |
| ChatHealthCheck | Off | Runs every 30 minutes; quick retries during an outage only add failures |
| ProfileRescan | Off | Uses Telegram rate limits and AI calls |
| ClassifierRetraining | Off | Retrains every 8 hours |

A job with no attribute and no setting gets no retries. No scheduler-wide default policy is set,
which is what makes "off for new jobs" hold.

### Retry setting

- `BackgroundJobConfig` gains a nullable `Retry` object: `Enabled` (default false), `MaxRetries`
  (default 3, 1-10) and `FirstDelaySeconds` (default 10, 1-3600). Each wait doubles. The ranges are
  the **builder's call**. It is stored in the existing JSON, so it needs no migration.
- `EnsureDefaultConfigsAsync` fills a missing `Retry` from the table above, so existing installs get
  the new defaults without losing a saved value.
- The policy is set on the job's trigger, with `RetryPolicy.None` when retries are off. Saving a
  changed setting requests a re-sync, and the synchronizer updates the stored trigger's policy even
  when its schedule has not changed. Today it skips such triggers.
- Run Now uses the same setting as the schedule.

### Settings page

The Configure dialog for each scheduled job gets a retry section:

```
Schedule            [every week on sunday at 3am]
Retry on failure    [on]
Retries [3]   First wait (seconds) [10]      waits 10s, 20s, 40s
```

- The two fields and the preview show only when the switch is on.
- Quartz drops a retry that would land on or after the job's next scheduled run. The section says so.
- `ClassifierRetrainingJob` catches its own training errors, so the setting would do nothing. It
  still trains both classifiers, then throws if either failed **(builder's call)**.

## Testing

Test data follows `.claude/rules/integration-test-data.md`. No canonical row is added or edited.

Canonical anchor: the global `configs` row (`chat_id = 0`; settings, so there is no username). Its
`background_jobs_config` holds saved schedules and no `Retry` value, which is the shape of an
existing install after the upgrade. Tests read its values at runtime and first assert that `Retry`
is missing, so a later canonical edit fails loudly.

| Test | Data |
|---|---|
| Missing `Retry` gets the defaults; schedules and other saved values are unchanged | Golden clone, global `configs` row, `DataCleanup` and `BlocklistSyncJob` entries |
| A saved retry setting survives a restart's `EnsureDefaultConfigsAsync` | Golden clone, same row, `BlocklistSyncJob`. The save is part of what is tested |
| Changing a retry setting updates the stored trigger, with the schedule unchanged | Golden clone, same row, `BlocklistSyncJob`, with a real scheduler. The change is what is tested |
| Settings page: turn retries on, save, reload (E2E) | Golden clone, same row, `Data Cleanup`, as `BackgroundJobsGoldenTests` does |
| Upgrade from the last released schema keeps cron triggers and a queued on-demand job, which then load and run | Schema fixture: empty database migrated to the previous version, with Quartz 3 format rows. Canonical holds no Quartz rows |
| A job that always throws runs 4 times, then stops; one with retries off runs once | In-memory scheduler, no database |
| Every job's retry default is listed, so adding a job forces a decision | Unit test |
| Queued on-demand jobs survive the cleanup; one whose class is gone is removed | In-memory scheduler, extending `QuartzScheduleSynchronizerOrphanCleanupTests` |
| Recovery lifts an overdue temp ban | Golden clone, user 9995544961449 @curveabdominal (`ExpiredBanUserId`), Telegram client mocked |
| A failed unban keeps the ban and its end date, and the job throws | Same user, with the mocked client failing in one chat |
| A ban issued while the expiry calls Telegram is kept | Same user. The new ban is what is tested, issued from the mocked client |
| Recovery runs after a full chat health check, but not after a single-chat one or when the bot is disabled, and its failure does not fail the check | Unit test |
| Expiry does nothing for a permanent ban, or a temp ban not yet due | Unit test. A running temp ban cannot be a fixed canonical row, because its end date would pass |
| Run Now: each of the four fixed jobs uses the payload it was sent | Unit test |
| Configure dialog shows, validates and saves the retry fields | Component test |

Also check that `has-pending-model-changes` is clean, and once by hand that a Quartz 3.20.1 scheduler
starts and fires on the migrated schema. Run the full solution suite, including E2E, before each PR.

## Delivery

1. **PR 1: Quartz 4.** Packages, schema, code, the temp ban and queued job fix, the Run Now fix, and
   built-in retries using the defaults above. Closes #460. The queued job fix is its own first
   commit, so it can be released alone if the upgrade is delayed.
2. **PR 2: retry settings.** The stored setting, the synchronizer update and the settings page.

Both target `develop`, after the December package update (#589) has merged. Until PR 2, scheduled jobs use
the defaults above through a hardcoded policy on the trigger. Splitting it this way is the
**builder's call**.

Before deploying PR 1, take a backup and rehearse the upgrade on a copy of the production database.
Kass runs both. Also check the scheduler name and the stored cron expressions there, since only the
dev database has been checked. List the users whose overdue temp bans the first start will lift.

## Documentation

- Update the Quartz notes in `CLAUDE.md` and `TelegramGroupsAdmin.Data/CLAUDE.md`, including the
  rule that a Quartz bump needs a matching `Quartz.EntityFrameworkCore` bump and an EF migration.
  #460 asked for a separate skill for this; a note is enough with the official package
  **(builder's call)**.
- Update `THIRD-PARTY-LICENSES.md` for AppAny and `Quartz.EntityFrameworkCore`.

## Left to the builder

File layout, names of new types, how the default table is shared between code and tests, and the
exact wording on the settings page.

## References

- https://www.quartz-scheduler.net/docs/4.x/upgrade/
- https://www.quartz-scheduler.net/docs/4.x/stores/ef-core/#move-from-appany
- https://www.quartz-scheduler.net/docs/4.x/jobs/retries/
