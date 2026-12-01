# CAS API Key, and Chat Activity That Survives an Outage

**Date:** 2026-11-30
**Issue:** none (fixed in this session; no deferred work)
**Scope:** Two production bugs, one branch, one PR. (1) The CAS API now rejects every call without
an API key, so the CAS check on join has been failing open. (2) A Telegram Bot API outage marked
every chat inactive, nothing ever marked them active again, and content detection stayed off for six
days.
**Branch:** `fix/cas-api-key-and-chat-reactivation`. **PR target:** `develop`.

---

## Context

### 1. CAS rejects keyless calls

`CasCheckService.CallCasApiAsync` (`TelegramGroupsAdmin.Telegram/Services/CasCheckService.cs:63`)
sends `GET {ApiUrl}/check?user_id={id}` with no credentials. The API now answers:

```
HTTP 401
{"ok":false,"error_code":401,"description":"API key required"}
```

Reproduced on 2026-11-30. The tg-spam project reports this began on 2026-10-25
(umputun/tg-spam#478), so the check has likely been off for about five weeks. The service treats any
failure as "not banned" and logs a warning, so nothing visible broke.

The key is the operator's Combot API key. tg-spam sends it as `Authorization: Bearer <key>`
(umputun/tg-spam#479) and deliberately keeps it out of the query string, because the request URL is
logged.

Verified against the live API on 2026-11-30 with a valid key:

| Request | Response |
|---|---|
| No `Authorization` header | 401 `{"ok":false,"error_code":401,"description":"API key required"}` |
| `Authorization: Bearer <valid key>`, unlisted user | 200 `{"ok":false,"description":"Record not found."}` |
| `Authorization: Bearer <wrong key>` | 401 `{"ok":false,"error_code":401,"description":"Invalid API key"}` |

The success body has the shape the service already parses (`ok = false` means not listed).

`CasConfig` is stored as plain JSON inside the welcome config and can be overridden per chat. Secrets
in this app live in `ApiKeysConfig`, encrypted in `configs.api_keys` at `chat_id = 0`, which the
backup system already decrypts on export and re-encrypts on restore.

### 2. An outage turned detection off and nothing turned it back on

On 2026-11-24, Bot API calls timed out from about 13:25 to 14:50 UTC.

- `BotChatService.CheckHealthAsync` (`BotChatService.cs:92`) catches every exception and returns
  `false`. A timeout and "the bot was kicked" look identical to the caller.
- `ChatHealthRefreshOrchestrator.RefreshHealthForChatAsync` (`ChatHealthRefreshOrchestrator.cs:43`)
  counts each `false` as a strike and calls `ManagedChatsRepository.MarkInactiveAsync` on the third.
  All 19 live chats went inactive.
- The only code that ever sets `IsActive` to true is `BotChatService.HandleBotMembershipUpdateAsync`,
  which runs when Telegram sends a membership update. No such update arrives after an outage. The
  health job keeps checking inactive chats and learns the bot is still admin, but only resets the
  strike counter.
- `MessageProcessingService.cs:761` skips content detection when `IsActive` is false, logging at
  Debug. 36 messages went unscanned through 2026-11-30.

Production was repaired by SQL on 2026-11-30. Only the code fix remains.

`IsActive` already has one meaning in the code: "the bot has admin rights in this chat"
(`BotChatService.cs:135`). The health check already asks Telegram exactly that question.

## Goals

1. CAS checks work again once the operator enters a Combot API key.
2. A network or Bot API outage can never change a chat's active flag.
3. A chat that is wrongly inactive repairs itself on the next health check.

## Non-goals

- Changing how the membership-update handler sets the flag.
- Changing which code paths read `IsActive`.
- A louder log or a notification for each message whose detection is skipped. Chats where the bot is
  deliberately not admin would produce one per message.
- Obtaining the Combot key and entering it in production. That is an operator step after deploy.

## Anti-goals

- The CAS key must never appear in a URL, a log line, the plain welcome config JSON, or a per-chat
  override.
- No strike counter, grace period, or retry budget for chat activity. The flag follows what Telegram
  definitely said, and nothing else.

## Approaches

**A. Keep the three-strike counter, count only real access loss.** The reachability check reports
the kind of failure, only a definite Telegram refusal counts as a strike, and a separate step turns
a chat back on. Two mechanisms that must agree.

**B. Drop the counter; the flag mirrors what Telegram definitely says. (Chosen by Kass.)** Each
health check writes the answer it got. Anything that is not a definite answer leaves the flag alone.
One rule, heals in both directions, removes code. Cost: one wrong 403 from Telegram turns a chat off
until the next health check turns it back on.

For CAS there is one sensible shape once the key lives in `ApiKeysConfig` (agreed by Kass).

## Design

### A. CAS API key

**Storage.** Add `string? Cas` to `ApiKeysConfig`, and include it in `HasAnyKey()`. No migration:
`api_keys` is an encrypted JSON document and the new property is simply absent until set.

**Sending.** `CasCheckService` reads the key through `ISystemConfigRepository.GetApiKeysAsync` and
sets `Authorization: Bearer <key>` on the request. The URL is unchanged.
`CasCheckService` is a singleton and the repository is scoped, so it resolves the repository from a
scope per call.

**No key configured.** When CAS is enabled and the key is missing or blank, the service makes no
HTTP call, returns "not banned", and logs a warning that says the key is missing. The result is not
cached, so the check starts working as soon as a key is saved.

**Key rejected.** A 401 with a key present takes the existing fail-open path (warning, not cached).
No new behaviour.

**Settings UI.** A small self-contained component, `CasApiKeySettings`, in
`Components/Shared/Settings/`, embedded in the CAS panel of `WelcomeSystemConfig.razor` the same way
`UsernameBlacklistSettings` is embedded in its panel. It follows
`VirusTotalInfrastructureSettings.razor`: a password field with a show/hide toggle, its own Save
button, load and save of the whole `ApiKeysConfig`, and an audit log entry recording only whether a
key is configured.

- Shown only in the global view (`Chat == null`). The per-chat view shows one line saying the key is
  set in global settings.
- When CAS is enabled and no key is saved, the component shows a warning that CAS checks are not
  running.
- Helper text points to `https://cas.chat/api` for getting a key.

### B. Chat activity mirrors Telegram

**One answer per health check.** A health check ends in one of three outcomes:

| Outcome | When | Effect on the flag |
|---|---|---|
| Bot is admin | `getChatMember` returns Administrator | active |
| Bot has no access | `getChatMember` returns any other status; the hidden-members refusal; `ApiRequestException` with code 403; `ApiRequestException` with code 400 and "chat not found" | inactive |
| No answer | timeout or cancellation; `HttpRequestException`; a `RequestException` that is not an `ApiRequestException`; any other `ApiRequestException` (429, 5xx, other 400s); any other exception | unchanged |

Private chats stay "not applicable" and are never written.

Classification is by exception type and error code. The message-matching helper
`IsTransientNetworkError` is removed. An answer already obtained is kept if a later call in the same
check fails (for example, the admin list fetch times out after `getChatMember` said Administrator).

**One Telegram call for reachability.** Today the orchestrator calls `getChat` through
`CheckHealthAsync` as a gate and then again inside `PerformHealthCheckAsync`. The gate goes away;
`PerformHealthCheckAsync` is the single source of the outcome. `IBotChatService.CheckHealthAsync` has
no other caller and is deleted. The `get_chat` API metrics it recorded move with the call.

**Writing the flag.** `IManagedChatsRepository.MarkInactiveAsync` is replaced by one method that
sets the bot's admin state for a chat and reports whether anything changed. It writes `IsActive` and
`IsAdmin` together, because they record the same fact and several queries require both
(`GetAdminChatsAsync`, `IsActiveAndAdminAsync`). It does not touch `BotStatus` or `IsDeleted`.

**When the flag changes.**

- Active to inactive: the existing owner notification for that check gains the line
  "Spam detection is off for this chat". `ChatMetrics.RecordChatMarkedInactive` is still recorded.
- Inactive to active: a new owner notification says detection is back on for the chat, sent under
  the existing `ChatHealthWarning` event type so current preferences apply. A matching reactivation
  metric is recorded.
- No change: nothing extra is sent or recorded.

**Removed.** `IChatHealthCache.IncrementFailureCount`, `ResetFailureCount`, the backing dictionary in
`ChatHealthCache`, `MarkInactiveAsync`, `CheckHealthAsync`, `IsTransientNetworkError`, and the
three-strike tests.

**Unchanged.** The membership-update handler, the detection skip in `MessageProcessingService` and
its Debug log, and the callers of the health refresh (the health job, bot startup, and the refresh
after a membership update). Bot startup already runs a full refresh, so a restart also heals.

### C. Canonical dataset

Every non-deleted chat in canonical is active and admin. The reactivation test needs a chat that is
inactive, not deleted, and still admin: the exact shape the outage left behind.

- Flag-edit `Offroad Crew` (`-100083453792205`) in `03_managed_chats.sql`: `is_active = false`,
  everything else unchanged (`bot_status = 1`, `is_admin = true`, `is_deleted = false`). No test or
  doc references this chat today. The row's story: left inactive by the 2026-11-24 outage.
- Pin it and the unedited active anchor `Travelers Group` (`-100064232965393`, also unreferenced) in
  `GoldenDatasetConstants.cs` under a nested class for chat activity, with XML docs, and add the
  recipe to `TelegramGroupsAdmin.IntegrationTests/CLAUDE.md` marked "(canonical edit 2026-11-30)".
- Before editing, check for tests that assert on the set of active chats (chat pickers, counts,
  `GetActiveChatsAsync`) and confirm none pins a count that this edit changes.

## Testing (test-first)

### CAS (`CasCheckServiceTests`, WireMock; no database)

1. With a key configured, the request carries `Authorization: Bearer <key>`.
2. The key never appears in the request URL.
3. With no key, no HTTP request is made and the result is "not banned".
4. A no-key result is not cached: after a key is configured, the next check calls the API.
5. A 401 response still fails open and is not cached.

The key store is a substitute for `ISystemConfigRepository`; these tests touch no database.

### Chat activity, unit (`ChatHealthRefreshOrchestratorTests`, NSubstitute)

1. Bot is Administrator: admin state written as true.
2. Bot is a plain member: written as false.
3. Hidden-members refusal: written as false.
4. `ApiRequestException` 403: written as false.
5. `ApiRequestException` 400 "chat not found": written as false.
6. Each of these writes nothing at all: `TaskCanceledException`, `HttpRequestException`, a
   non-API `RequestException`, `ApiRequestException` 429, `ApiRequestException` 502.
7. Five consecutive timeouts write nothing. This is the regression test for the incident.
8. Private chat: nothing written.
9. `getChatMember` says Administrator, then the admin list fetch times out: written as true.
10. Inactive to active sends the "detection is back on" notification once; an unchanged active chat
    sends none.
11. Active to inactive adds the "Spam detection is off" line to the notification.

### Chat activity, integration (repository against the canonical clone)

Each write below is the assertion subject. No setup writes.

1. **Reactivate.** Anchor: `Offroad Crew` (`-100083453792205`), flag-edited as in section C. Read
   the row back first and assert `is_active = false`, `is_admin = true`, `is_deleted = false`. Set
   admin state true; assert the method reports a change and the row is active.
2. **Deactivate.** Anchor: `Travelers Group` (`-100064232965393`), unedited. Read back and assert it
   is active and admin. Set admin state false; assert a change is reported and both `is_active` and
   `is_admin` are false.
3. **No change.** Anchor: `Travelers Group`. Set admin state true; assert no change is reported and
   the row is as it was.

### UI

The new key field is checked by running the app locally: save a key, reload, confirm it persists
masked; confirm the warning appears with CAS enabled and no key; confirm the per-chat view shows
the pointer line and no field.

## Rollout

Production data is already repaired, so there is nothing to migrate. After deploy, the operator gets
a Combot key and saves it in the CAS panel. Until then CAS stays off, now with an explicit
"key missing" warning in the log and in the UI.

## Calls made while writing this (Kass to confirm)

- The CAS key field is its own small component with its own Save button, shown only in the global
  view.
- With no key, the service skips the HTTP call instead of sending a request that will be refused.
- The health check writes `IsAdmin` together with `IsActive`.
- "Chat not found" (400) counts as no access. A group that was upgraded to a supergroup (a different
  400) counts as no answer, and its old row is left alone.
- An unknown exception no longer sends the "bot may have been removed" notification; only a definite
  refusal does.
- Deactivation reuses the existing health warning with one added line; only reactivation gets a new
  notification.
- The redundant `getChat` gate and `CheckHealthAsync` are deleted.

## Left to the builder

- Names: the repository method, the outcome type (its own file), the reactivation metric and
  notification method.
- How the outcome travels from `PerformHealthCheckAsync` to the write.
- Exact wording of log lines, the UI warning, and the notification text.
- Where the `get_chat` API metrics are recorded once the gate is gone.
