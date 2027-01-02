# TelegramGroupsAdmin

## Stack

.NET 11.0, Blazor Server, MudBlazor 9, PostgreSQL 18, EF Core 11, Quartz.NET, OpenAI, VirusTotal, SendGrid, Seq, OpenTelemetry

## Repository

https://github.com/musicislife08/TelegramGroupsAdmin

## Git Workflow (CRITICAL)

- NEVER commit directly to `master` or `develop` — both are protected, require PRs
- NEVER create PRs from feature branches to `master` — always PR to `develop`
- ALWAYS use feature branches with conventional commits (`feat:`, `fix:`, `refactor:`, `docs:`, `test:`, `ci:`, `chore:`)
- ALWAYS include closing keywords (`Closes #123`) at top of PR body
- ALWAYS prefer new commits over amending
- At session start, check `git branch` — if on master/develop, switch to a feature branch
- Use heredoc for multi-line commits: `git commit -F- <<'EOF'`
- Release workflow (develop → master), hotfix process, and Docker tag scheme are in Hindsight memory (`Personal` bank; recall "TelegramGroupsAdmin release workflow")

## Design Philosophy

Homelab single-instance deployment. Telegram Bot API enforces one connection per token — singleton by design. Do not recommend distributed systems patterns (Redis, RabbitMQ, S3, Kubernetes, microservices).

## Code Navigation

Use CSharperMcp tools (`find_symbol`, `find_references`, `get_diagnostics`) instead of grep/find. Always check `find_references` before renaming interfaces or base classes.

## Critical Rules

- **Integration/E2E tests use canonical (golden) data only** — never seed preconditions with SUT writes or raw inserts; when a shape is missing, flag-edit an unreferenced canonical row, never add one. Only when canonical cannot carry the shape correctly or well, set it up in the test with raw SQL or `AppDbContext`, never app logic, and say why in a `TEST-DATA RULE EXCEPTION:` comment. Full rule: `.claude/rules/integration-test-data.md` (also injected by a PreToolUse hook when editing test files or superpowers plans/specs). This applies to the Testing section of every spec and plan.
- **User identities come from `IUserIdentityService` or the `user_identities` view** — full rule: `.claude/rules/user-identity.md`.
- Apply DB migrations with `dotnet run --migrate` or `dotnet run --migrate-only` (either flag works; both run migrations and exit cleanly).
- Running the app normally locally is fine. The Telegram bot is disabled by default (`TelegramBotConfig.BotEnabled = false`, stored in the `configs` table at `chat_id=0` as JSONB) and only flipped on in prod, so there's no singleton conflict with the production instance. The one-connection-per-token constraint only applies in shared/prod environments.
- EF Core: Modify models + AppDbContext FIRST → then `dotnet ef migrations add`
- Prefer Fluent API in AppDbContext over custom SQL for schema configuration
- Central Package Management: NuGet versions in `Directory.Packages.props`
- Update `Quartz` and `Quartz.EntityFrameworkCore` together, then run `dotnet ef migrations add`. The app will not start if a needed migration is missing.
- No time estimates in docs or issues
- MudBlazor v9 has breaking API changes — recall Hindsight (`Personal` bank) and check the current MudBlazor docs before writing MudBlazor code
- GitHub labels are custom — recall the label set from Hindsight (`Personal` bank) before labeling issues/PRs
- NSubstitute 6 matcher lambdas are nullable-annotated: `Arg.Is<T>(x => x.Prop == y)` needs a null-forgiving `!` on the first dereference (`x!.Prop`). Never use `?.` instead — it makes a null argument silently compare `false` in `Returns()` configuration instead of throwing.
