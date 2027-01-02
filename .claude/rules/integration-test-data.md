---
paths:
  - "TelegramGroupsAdmin.IntegrationTests/**/*.cs"
  - "TelegramGroupsAdmin.IntegrationTests/**/*.sql"
  - "TelegramGroupsAdmin.Testing.Golden/**/*.cs"
  - "TelegramGroupsAdmin.Testing.Golden/**/*.sql"
  - "TelegramGroupsAdmin.E2ETests/**/*.cs"
  - "docs/superpowers/plans/**/*.md"
  - "docs/superpowers/specs/**/*.md"
---

# Integration-test data rules (MANDATORY)

The canonical dataset under `TelegramGroupsAdmin.Testing.Golden/SQL/canonical/` is
**scrubbed real prod data**, cloned per test as a fresh PostgreSQL template. A test's job is to
assert its logic against that real data. These rules apply to every integration and E2E test,
and to every spec or plan that specifies one.

## The hard rule

- **Never seed a precondition with app logic.** No SUT write method as setup (`ObserveAsync`,
  `SetBanStatusAsync`, `TrustUserAsync`, `InsertAsync`, `CreateAsync`, …). A SUT write appears in a
  test **only when that write is the assertion subject**. Do not launder an out-of-place write by
  asserting on it afterwards.
- **No `ctx.<Table>.Add(...)` and no raw SQL writes as setup either**, except as item 3 of the
  preference order below allows.
- **Never add rows to canonical to get a shape.** There are plenty of users: find an existing
  canonical row that no test or doc references (`grep -rn <id> TelegramGroupsAdmin.*Tests docs`
  → only the SQL itself) and **flag-edit it in place** so the dataset stays realistic. Keep the
  story plausible (e.g. a timed-out joiner later trusted; a 12h temp-ban whose flag was never cleared).
- **Pin every anchor in `TelegramGroupsAdmin.Testing.Golden/GoldenDatasetConstants.cs`** (nested test-domain class, XML doc on
  each constant) and add a Part 2 recipe to `TelegramGroupsAdmin.IntegrationTests/CLAUDE.md`, marked
  "(canonical edit <date>)" when a row was edited.
- **Guard edited preconditions.** A test that relies on an edited row reads it back first and asserts
  the flags, so a later canonical change fails loudly instead of passing vacuously.
- **Read expectations at runtime** (`ctx.Table.CountAsync(...)`, chat names from `ManagedChats`)
  instead of hard-coding counts, so tests survive canonical edits.
- **Before flipping flags, check what else asserts on that set**: `TestData/Tests/LoadCanonicalAsyncTests`
  pins exact counts for some tables; grep for exact-count assertions on the affected tab/list.

## Preference order for a precondition

1. A canonical row that already has the shape (default; mine the SQL first).
2. Flag-edit an unreferenced canonical row in place (see above).
3. Set it up in the test, only when putting the shape in canonical would not work correctly or well:
   - canonical must never carry it, such as JSON that fails to load or a shape from an older version
   - canonical's other rows would affect the result or hide the path under test, or the edit would
     affect other tests

   Change as little as possible, on the test's own clone or an empty template. Write the rows with raw
   SQL or `AppDbContext`, never with app logic such as a repository or service. Explain why in a
   comment that starts with `TEST-DATA RULE EXCEPTION:`.

Migration / infrastructure / schema fixtures use the empty template and may insert synthetic rows.

## When you are writing a plan or spec

The Testing section must name the canonical anchor (id + username) for every integration test and
say which rows, if any, get edited and how. Test code in a plan that calls a SUT write method as
setup is a plan defect, and so is an item 3 exception without its reason. Fix it before dispatching
an implementer.

## Escalate, don't work around

If canonical lacks a shape, no unreferenced row can carry it and item 3 does not apply, or a template build / FK / sequence
problem appears, STOP and report (DONE_WITH_CONCERNS / BLOCKED). Never change a test's assertion or
switch code paths to make it pass.

Dataset orientation, table counts, and anchor recipes: `TelegramGroupsAdmin.IntegrationTests/CLAUDE.md`.
