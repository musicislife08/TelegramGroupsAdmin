using Microsoft.EntityFrameworkCore;
using TelegramGroupsAdmin.Telegram.Repositories.Mappings;
using TelegramGroupsAdmin.ContentDetection.Repositories.Mappings;
using Microsoft.Extensions.Logging;
using TelegramGroupsAdmin.Core;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Repositories.Mappings;
using TelegramGroupsAdmin.Data;
using TelegramGroupsAdmin.Core.Extensions;
using TelegramGroupsAdmin.Core.Utilities;
using TelegramGroupsAdmin.Telegram.Helpers;
using TelegramGroupsAdmin.Telegram.Constants;
using TelegramGroupsAdmin.Telegram.Extensions;
using DataModels = TelegramGroupsAdmin.Data.Models;
using UiModels = TelegramGroupsAdmin.Telegram.Models;

namespace TelegramGroupsAdmin.Telegram.Repositories;

/// <summary>
/// Repository for managing Telegram user records (profile photos, trust status, warnings).
/// Centralized user tracking across all managed chats.
/// </summary>
public class TelegramUserRepository : ITelegramUserRepository
{
    private readonly IDbContextFactory<AppDbContext> _contextFactory;
    private readonly ILogger<TelegramUserRepository> _logger;

    public TelegramUserRepository(IDbContextFactory<AppDbContext> contextFactory, ILogger<TelegramUserRepository> logger)
    {
        _contextFactory = contextFactory;
        _logger = logger;
    }

    /// <summary>
    /// Returns one identity per id found, read from the user_identities view
    /// (names plus the verdict from the latest profile scan). Ids with no row are absent.
    /// The verdict reflects ban state at read time (a flagged name is masked only while the user is
    /// banned), so text posted after a ban or unban must read the identity again.
    /// </summary>
    public async Task<IReadOnlyList<UserIdentity>> GetIdentitiesAsync(
        IReadOnlyCollection<long> userIds, CancellationToken cancellationToken = default)
    {
        if (userIds.Count == 0) return [];
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await context.UserIdentities
            .AsNoTracking()
            .Where(v => userIds.Contains(v.TelegramUserId))
            .ToListAsync(cancellationToken);
        return rows.Select(r => r.ToIdentity()).ToList();
    }

    /// <summary>
    /// Get Telegram user by ID
    /// </summary>
    public async Task<UiModels.TelegramUser?> GetByTelegramIdAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.TelegramUsers
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.TelegramUserId == telegramUserId, cancellationToken);

        return entity?.ToModel();
    }

    /// <inheritdoc/>
    public async Task<UiModels.ObservedNamesResult> GetOrUpdateAsync(
        UiModels.ObservedUser observed, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        // Production enables retry-on-failure, which rejects a user transaction opened outside the
        // strategy. The strategy re-runs this whole unit on a transient failure, so everything an
        // attempt writes or decides lives inside it.
        var strategy = context.Database.CreateExecutionStrategy();
        var renamed = await strategy.ExecuteAsync(async ct =>
        {
            // An ambiguous commit (committed, but the ack was lost) is retried: the retry sees equal
            // names and returns Renamed = null, so an inline rescan can be skipped. The scan's
            // history check (a username_history row newer than the last scan) still catches it.
            // A failed attempt may leave the history entity tracked.
            context.ChangeTracker.Clear();
            await using var transaction = await context.Database.BeginTransactionAsync(ct);
            var now = DateTimeOffset.UtcNow;
            var observedAt = ToWatermark(observed.ObservedAt);
            var isTrusted = TelegramConstants.IsSystemUser(observed.Id);

            await context.Database.ExecuteSqlAsync($"""
                INSERT INTO telegram_users (
                    telegram_user_id, username, first_name, last_name, names_observed_at,
                    is_bot, is_trusted, is_banned, bot_dm_enabled,
                    first_seen_at, last_seen_at, created_at, updated_at, is_active
                ) VALUES (
                    {observed.Id}, {observed.Username}, {observed.FirstName}, {observed.LastName}, {observedAt},
                    {observed.IsBot}, {isTrusted}, {false}, {false},
                    {now}, {now}, {now}, {now}, {false}
                )
                ON CONFLICT (telegram_user_id) DO NOTHING
                """, ct);

            // The FOR UPDATE row lock serializes concurrent writers. A writer that waited re-reads the
            // committed row, so the WHERE fails for it and only the statement that changed the names
            // returns a row. RETURNING prev.* yields the names as they were before this update.
            var previous = await context.Database.SqlQuery<PreviousNamesRow>($"""
                UPDATE telegram_users t
                SET first_name = {observed.FirstName},
                    last_name = {observed.LastName},
                    username = {observed.Username},
                    names_observed_at = {observedAt},
                    updated_at = {now}
                FROM (SELECT telegram_user_id, first_name, last_name, username
                      FROM telegram_users WHERE telegram_user_id = {observed.Id} FOR UPDATE) prev
                WHERE t.telegram_user_id = prev.telegram_user_id
                  AND (t.names_observed_at IS NULL OR {observedAt} >= t.names_observed_at)
                  AND (t.first_name IS DISTINCT FROM {observed.FirstName}
                       OR t.last_name IS DISTINCT FROM {observed.LastName}
                       OR t.username IS DISTINCT FROM {observed.Username})
                RETURNING prev.first_name AS "FirstName", prev.last_name AS "LastName", prev.username AS "Username"
                """).ToListAsync(ct);

            UiModels.PreviousNames? oldNames = null;
            if (previous.Count == 1)
            {
                var old = previous[0];
                oldNames = new UiModels.PreviousNames(old.FirstName, old.LastName, old.Username);

                context.UsernameHistory.Add(new DataModels.UsernameHistoryDto
                {
                    UserId = observed.Id,
                    Username = old.Username,
                    FirstName = old.FirstName,
                    LastName = old.LastName,
                    RecordedAt = now
                });

                await context.SaveChangesAsync(ct);
            }

            // Advance the watermark when the names were already equal, so a later stale observation
            // cannot overwrite them.
            await context.Database.ExecuteSqlAsync($"""
                UPDATE telegram_users SET names_observed_at = {observedAt}
                WHERE telegram_user_id = {observed.Id}
                  AND (names_observed_at IS NULL OR names_observed_at < {observedAt})
                """, ct);

            await transaction.CommitAsync(ct);
            return oldNames;
        }, cancellationToken);

        var entity = await context.TelegramUsers.AsNoTracking()
            .FirstAsync(u => u.TelegramUserId == observed.Id, cancellationToken);

        if (renamed is not null)
            _logger.LogDebug("Recorded rename of Telegram user {User}", entity.ToLogDebug());

        return new UiModels.ObservedNamesResult(entity.ToModel(), renamed);
    }

    /// <summary>
    /// The <c>names_observed_at</c> value for an observation: UTC (Npgsql writes timestamptz only
    /// from offset-zero values) and truncated to whole seconds. Telegram dates messages and edits in
    /// whole seconds while scans and the bot's own record use the server clock, so without the
    /// truncation a rename sent in the same second as a scan would lose to the scan's watermark.
    /// Normalised here, where the watermark is compared, so every source gets it.
    /// </summary>
    private static DateTimeOffset ToWatermark(DateTimeOffset observedAt)
    {
        var utc = observedAt.ToUniversalTime();
        return utc.AddTicks(-(utc.Ticks % TimeSpan.TicksPerSecond));
    }

    /// <summary>Columns returned by the rename UPDATE; names match the SQL aliases.</summary>
    private sealed record PreviousNamesRow(string? FirstName, string? LastName, string? Username);

    /// <inheritdoc/>
    public async Task MarkActiveAsync(long telegramUserId, DateTimeOffset seenAt, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var seenAtUtc = seenAt.ToUniversalTime();
        await context.Database.ExecuteSqlAsync($"""
            UPDATE telegram_users
            SET is_active = true,
                last_seen_at = GREATEST(last_seen_at, {seenAtUtc}),
                updated_at = {DateTimeOffset.UtcNow}
            WHERE telegram_user_id = {telegramUserId}
            """, cancellationToken);
    }

    /// <summary>
    /// Get user photo path by Telegram user ID (fast lookup for UI rendering)
    /// </summary>
    public async Task<string?> GetUserPhotoPathAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.TelegramUsers
            .AsNoTracking()
            .Where(u => u.TelegramUserId == telegramUserId)
            .Select(u => u.UserPhotoPath)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Update only the user photo path (used by FetchUserPhotoJob)
    /// </summary>
    public async Task UpdateUserPhotoPathAsync(long telegramUserId, string? photoPath, string? photoHash = null, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.TelegramUsers
            .FirstOrDefaultAsync(u => u.TelegramUserId == telegramUserId, cancellationToken);

        if (entity != null)
        {
            entity.UserPhotoPath = photoPath;
            if (photoHash != null)
                entity.PhotoHash = photoHash;
            entity.UpdatedAt = DateTimeOffset.UtcNow;

            await context.SaveChangesAsync(cancellationToken);

            _logger.LogDebug(
                "Updated photo path for Telegram user {TelegramUserId}: {PhotoPath}",
                telegramUserId,
                photoPath);
        }
    }

    public Task<UiModels.TelegramUser?> GetByIdAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        return GetByTelegramIdAsync(telegramUserId, cancellationToken);
    }

    public async Task UpdatePhotoFileUniqueIdAsync(long telegramUserId, string? fileUniqueId, string? photoPath, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.TelegramUsers
            .FirstOrDefaultAsync(u => u.TelegramUserId == telegramUserId, cancellationToken);

        if (entity != null)
        {
            entity.PhotoFileUniqueId = fileUniqueId;
            if (photoPath != null)
                entity.UserPhotoPath = photoPath;
            entity.UpdatedAt = DateTimeOffset.UtcNow;

            await context.SaveChangesAsync(cancellationToken);
        }
    }

    public async Task<List<UiModels.TelegramUser>> GetActiveUsersAsync(int days, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var cutoffDate = DateTimeOffset.UtcNow.AddDays(-days);

        var entities = await context.TelegramUsers
            .Where(u => u.LastSeenAt >= cutoffDate && !u.IsBanned && u.IsActive)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        return entities.Select(e => e.ToModel()).ToList();
    }

    /// <summary>
    /// Mark user as trusted
    /// </summary>
    public async Task TrustUserAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.TelegramUsers
            .FirstOrDefaultAsync(u => u.TelegramUserId == telegramUserId, cancellationToken);

        if (entity != null)
        {
            entity.IsTrusted = true;
            entity.UpdatedAt = DateTimeOffset.UtcNow;

            await context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Trusted user {User}",
                entity.ToLogInfo());
        }
    }

    /// <summary>
    /// Remove trust from user
    /// </summary>
    public async Task UntrustUserAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        // Protect Telegram system accounts - cannot remove trust
        if (TelegramConstants.IsSystemUser(telegramUserId))
        {
            _logger.LogWarning(
                "Blocked attempt to remove trust from Telegram system account (user {TelegramUserId}). " +
                "System accounts must always remain trusted.",
                telegramUserId);
            return;
        }

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.TelegramUsers
            .FirstOrDefaultAsync(u => u.TelegramUserId == telegramUserId, cancellationToken);

        if (entity != null)
        {
            entity.IsTrusted = false;
            entity.UpdatedAt = DateTimeOffset.UtcNow;

            await context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Untrusted user {User}",
                entity.ToLogInfo());
        }
    }

    /// <summary>
    /// Enable bot DMs for user (called when user sends /start in private chat)
    /// </summary>
    public async Task EnableBotDmAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.TelegramUsers
            .FirstOrDefaultAsync(u => u.TelegramUserId == telegramUserId, cancellationToken);

        if (entity != null)
        {
            entity.BotDmEnabled = true;
            entity.UpdatedAt = DateTimeOffset.UtcNow;

            await context.SaveChangesAsync(cancellationToken);

            _logger.LogDebug(
                "Enabled bot DMs for {User}",
                entity.ToLogDebug());
        }
    }

    /// <summary>
    /// Disable bot DMs for user (called when bot receives Forbidden error / user blocked bot)
    /// </summary>
    public async Task DisableBotDmAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.TelegramUsers
            .FirstOrDefaultAsync(u => u.TelegramUserId == telegramUserId, cancellationToken);

        if (entity != null)
        {
            entity.BotDmEnabled = false;
            entity.UpdatedAt = DateTimeOffset.UtcNow;

            await context.SaveChangesAsync(cancellationToken);

            _logger.LogInformation(
                "Disabled bot DMs for {User}",
                entity.ToLogInfo());
        }
    }

    /// <summary>
    /// Get all trusted users (for whitelist checking)
    /// </summary>
    public async Task<List<long>> GetTrustedUserIdsAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.TelegramUsers
            .AsNoTracking()
            .Where(u => u.IsTrusted)
            .Select(u => u.TelegramUserId)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Get all users with computed stats for list view
    /// </summary>
    public async Task<List<UiModels.TelegramUserListItem>> GetAllWithStatsAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        // PERF-DATA-1: Pre-compute all stats in separate queries (7000+ queries → 8 queries)
        // Query 1: Chat counts per user (exclude bots via JOIN to telegram_users)
        var chatCounts = await (
            from m in context.Messages
            join u in context.TelegramUsers on m.UserId equals u.TelegramUserId
            where !u.IsBot
            group m by m.UserId into g
            select new { UserId = g.Key, Count = g.Select(m => m.ChatId).Distinct().Count() }
        ).ToDictionaryAsync(x => x.UserId, x => x.Count, cancellationToken);

        // Query 2: Note counts per user
        var now = DateTimeOffset.UtcNow;
        var noteCounts = await context.AdminNotes
            .GroupBy(n => n.TelegramUserId)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.UserId, x => x.Count, cancellationToken);

        // Query 3: Users with JSONB warnings (for active warning counts)
        // REFACTOR-5: Warnings are now JSONB on telegram_users, not a separate table
        var usersWithWarnings = await context.TelegramUsers
            .AsNoTracking()
            .Where(u => u.Warnings!.Any())
            .Select(u => new { u.TelegramUserId, u.Warnings })
            .ToListAsync(cancellationToken);

        // Compute active warning counts in-memory (JSONB filtering not supported in EF Core)
        var warningCounts = usersWithWarnings
            .Where(u => u.Warnings!.Any())
            .ToDictionary(
                u => u.TelegramUserId,
                u => u.Warnings!.Count(w => w.ExpiresAt == null || w.ExpiresAt > now));

        // Query 4: Banned user IDs (source of truth: is_banned column)
        var bannedUserIds = await context.TelegramUsers
            .AsNoTracking()
            .Where(u => u.IsBanned && (u.BanExpiresAt == null || u.BanExpiresAt > now))
            .Select(u => u.TelegramUserId)
            .ToHashSetAsync(cancellationToken);

        // Users with active warnings (computed from warning counts)
        var userIdsWithActiveWarnings = warningCounts
            .Where(kv => kv.Value > 0)
            .Select(kv => kv.Key)
            .ToHashSet();

        // Users with notes (derived from noteCounts — any key means at least 1 note)
        var usersWithNotes = noteCounts.Keys.ToHashSet();

        // Query 7: Users with tags
        var usersWithTags = await context.UserTags
            .Where(t => t.RemovedAt == null)
            .Select(t => t.TelegramUserId)
            .Distinct()
            .ToHashSetAsync(cancellationToken);

        // Query 8: Users who are admins in at least one chat
        var usersWhoAreAdmins = await context.ChatAdmins
            .Where(ca => ca.IsActive)
            .Select(ca => ca.TelegramId)
            .Distinct()
            .ToHashSetAsync(cancellationToken);

        // Query 9: Get active users and populate with pre-computed stats (O(1) lookups)
        // Filters to IsActive=true by default (kicked users shown via GetPagedUsersAsync with Kicked filter)
        var users = await context.TelegramUsers
            .AsNoTracking()
            .Where(u => u.IsActive)
            .Select(u => new UiModels.TelegramUserListItem
            {
                TelegramUserId = u.TelegramUserId,
                Username = u.Username,
                FirstName = u.FirstName,
                LastName = u.LastName,
                UserPhotoPath = u.UserPhotoPath,
                IsTrusted = u.IsTrusted,
                LastSeenAt = u.LastSeenAt,

                // Populated after query using dictionary lookups
                ChatCount = 0,
                WarningCount = 0,
                NoteCount = 0,
                IsBanned = false,
                HasWarnings = false,
                IsTagged = false,
                IsAdmin = false,
                ProfileScanScore = u.ProfileScanScore,
                IsScam = u.IsScam,
                IsFake = u.IsFake
            })
            .OrderBy(u => u.Username ?? u.FirstName ?? u.LastName ?? u.TelegramUserId.ToString())
            .ToListAsync(cancellationToken);

        // Populate stats using pre-computed dictionaries (in-memory, fast)
        foreach (var user in users)
        {
            user.ChatCount = chatCounts.GetValueOrDefault(user.TelegramUserId, 0);
            user.WarningCount = warningCounts.GetValueOrDefault(user.TelegramUserId, 0);
            user.NoteCount = noteCounts.GetValueOrDefault(user.TelegramUserId, 0);
            user.IsBanned = bannedUserIds.Contains(user.TelegramUserId);
            user.HasWarnings = userIdsWithActiveWarnings.Contains(user.TelegramUserId);
            user.IsTagged = usersWithNotes.Contains(user.TelegramUserId) || usersWithTags.Contains(user.TelegramUserId);
            user.IsAdmin = usersWhoAreAdmins.Contains(user.TelegramUserId);
        }

        return users;
    }

    // ============================================================================
    // Paginated Methods (server-side pagination for Users page)
    // ============================================================================

    /// <inheritdoc />
    public async Task<(List<UiModels.TelegramUserListItem> Items, int TotalCount)> GetPagedUsersAsync(
        UiModels.UserListFilter filter, int skip, int take,
        string? searchText, List<long>? chatIds,
        string? sortLabel, bool sortDescending,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;

        // Build base queryable with filter predicate
        var query = context.TelegramUsers.AsNoTracking().Where(u => u.TelegramUserId != 0);

        // Apply tab filter
        switch (filter)
        {
            case UiModels.UserListFilter.All:
                // No status predicate — the guaranteed-visible view. Base filter (system user),
                // chat scope, and search still apply below.
                break;
            case UiModels.UserListFilter.Active:
                query = query.Where(u => u.IsActive && !u.IsBanned);
                break;
            case UiModels.UserListFilter.Tagged:
                // A note, a live tag, or a warning still in force — the same active-warning rule
                // WarningCount / HasWarnings apply, so a Tagged row never shows zero warnings by that path.
                query = query.Where(u => u.IsActive &&
                    (context.AdminNotes.Any(n => n.TelegramUserId == u.TelegramUserId) ||
                     context.UserTags.Any(t => t.TelegramUserId == u.TelegramUserId && t.RemovedAt == null) ||
                     u.Warnings!.Any(w => w.ExpiresAt == null || w.ExpiresAt > now)));
                break;
            case UiModels.UserListFilter.Trusted:
                query = query.Where(u => u.IsTrusted);
                break;
            case UiModels.UserListFilter.Kicked:
                query = query.Where(u => !u.IsActive && !u.IsBanned);
                break;
        }

        // Apply chatIds filter (Admin users have scoped access via messages table).
        // Contains GlobalChatId (0) ⇒ global / no filter. Empty (or null) ⇒ nothing.
        var scopeIds = chatIds ?? [];
        if (!scopeIds.Contains(ModerationConstants.GlobalChatId))
        {
            query = query.Where(u => context.Messages.Any(m => m.UserId == u.TelegramUserId && scopeIds.Contains(m.ChatId)));
        }

        // Apply search text filter
        if (!string.IsNullOrWhiteSpace(searchText))
        {
            var search = searchText.Trim().ToLower();
            query = ApplySearchFilter(query, context, search);
        }

        // Get total count before pagination
        var totalCount = await query.CountAsync(cancellationToken);

        if (totalCount == 0)
            return ([], 0);

        // Apply sort
        IOrderedQueryable<DataModels.TelegramUserDto> orderedQuery = sortLabel switch
        {
            "User" => sortDescending
                ? query.OrderByDescending(u => u.Username ?? u.FirstName ?? u.LastName)
                : query.OrderBy(u => u.Username ?? u.FirstName ?? u.LastName),
            "Status" => sortDescending
                ? query.OrderByDescending(u => u.IsTrusted).ThenByDescending(u => u.IsBanned)
                : query.OrderBy(u => u.IsTrusted).ThenBy(u => u.IsBanned),
            "LastSeen" => sortDescending
                ? query.OrderByDescending(u => u.LastSeenAt)
                : query.OrderBy(u => u.LastSeenAt),
            _ => query.OrderBy(u => u.Username ?? u.FirstName ?? u.LastName)
        };

        // Project to list items with Skip/Take
        var users = await orderedQuery
            .Skip(skip)
            .Take(take)
            .Select(u => new UiModels.TelegramUserListItem
            {
                TelegramUserId = u.TelegramUserId,
                Username = u.Username,
                FirstName = u.FirstName,
                LastName = u.LastName,
                UserPhotoPath = u.UserPhotoPath,
                IsTrusted = u.IsTrusted,
                IsActive = u.IsActive,
                IsBanned = u.IsBanned,
                LastSeenAt = u.LastSeenAt,
                ProfileScanScore = u.ProfileScanScore,
                IsScam = u.IsScam,
                IsFake = u.IsFake,
                // Computed from joins — enriched below for this page only
                ChatCount = 0,
                WarningCount = 0,
                NoteCount = 0,
                HasWarnings = false,
                IsTagged = false,
                IsAdmin = false
            })
            .ToListAsync(cancellationToken);

        // Enrich stats for this page only (bounded by page size)
        await EnrichUserStatsAsync(context, users, filter, cancellationToken);

        return (users, totalCount);
    }

    /// <inheritdoc />
    public async Task<(List<UiModels.BannedUserListItem> Items, int TotalCount)> GetPagedBannedUsersWithDetailsAsync(
        int skip, int take, string? searchText,
        string? sortLabel, bool sortDescending,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;

        // Base query: banned users (source of truth: is_banned column)
        var query = context.TelegramUsers
            .AsNoTracking()
            .Where(u => u.IsBanned && (u.BanExpiresAt == null || u.BanExpiresAt > now) && u.TelegramUserId != 0);

        // Apply search text
        if (!string.IsNullOrWhiteSpace(searchText))
        {
            var search = searchText.Trim().ToLower();
            query = ApplySearchFilter(query, context, search);
        }

        var totalCount = await query.CountAsync(cancellationToken);

        if (totalCount == 0)
            return ([], 0);

        // Sort dispatch using entity columns (no user_actions dependency)
        IOrderedQueryable<DataModels.TelegramUserDto> orderedQuery = sortLabel switch
        {
            "User" => sortDescending
                ? query.OrderByDescending(u => u.Username ?? u.FirstName ?? u.LastName)
                : query.OrderBy(u => u.Username ?? u.FirstName ?? u.LastName),
            "BannedAt" => sortDescending
                ? query.OrderByDescending(u => u.BannedAt ?? DateTimeOffset.MinValue)
                : query.OrderBy(u => u.BannedAt ?? DateTimeOffset.MinValue),
            _ => query.OrderByDescending(u => u.BannedAt ?? DateTimeOffset.MinValue)
        };

        // Get the page of banned users with warnings
        var bannedUsersWithWarnings = await orderedQuery
            .Skip(skip)
            .Take(take)
            .Select(u => new
            {
                u.TelegramUserId,
                u.Username,
                u.FirstName,
                u.LastName,
                u.UserPhotoPath,
                u.LastSeenAt,
                u.IsTrusted,
                u.BannedAt,
                u.BanExpiresAt,
                u.Warnings
            })
            .ToListAsync(cancellationToken);

        if (bannedUsersWithWarnings.Count == 0)
            return ([], totalCount);

        var bannedUserIds = bannedUsersWithWarnings.Select(u => u.TelegramUserId).ToHashSet();

        // Get admin and tag info for this page
        var adminUserIds = await context.ChatAdmins
            .Where(ca => ca.IsActive && bannedUserIds.Contains(ca.TelegramId))
            .Select(ca => ca.TelegramId)
            .ToHashSetAsync(cancellationToken);

        var taggedUserIds = await context.UserTags
            .Where(t => bannedUserIds.Contains(t.TelegramUserId) && t.RemovedAt == null)
            .Select(t => t.TelegramUserId)
            .Union(context.AdminNotes
                .Where(n => bannedUserIds.Contains(n.TelegramUserId))
                .Select(n => n.TelegramUserId))
            .ToHashSetAsync(cancellationToken);

        var result = bannedUsersWithWarnings.Select(u =>
        {
            var activeWarningCount = u.Warnings?.Count(w => w.ExpiresAt == null || w.ExpiresAt > now) ?? 0;

            return new UiModels.BannedUserListItem
            {
                TelegramUserId = u.TelegramUserId,
                Username = u.Username,
                FirstName = u.FirstName,
                LastName = u.LastName,
                UserPhotoPath = u.UserPhotoPath,
                LastSeenAt = u.LastSeenAt,
                WarningCount = activeWarningCount,
                IsTrusted = u.IsTrusted,
                IsAdmin = adminUserIds.Contains(u.TelegramUserId),
                IsTagged = taggedUserIds.Contains(u.TelegramUserId),
                BannedAt = u.BannedAt,
                BanExpires = u.BanExpiresAt
            };
        })
        .ToList();

        return (result, totalCount);
    }

    /// <inheritdoc />
    public async Task<UiModels.UserTabCounts> GetUserTabCountsAsync(
        List<long>? chatIds, string? searchText,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;

        // Build base queryable (exclude system user)
        var baseQuery = context.TelegramUsers.AsNoTracking().Where(u => u.TelegramUserId != 0);

        // Apply chatIds filter.
        // Contains GlobalChatId (0) ⇒ global / no filter. Empty or null ⇒ nothing (0 rows).
        var scopeIds = chatIds ?? [];
        if (!scopeIds.Contains(ModerationConstants.GlobalChatId))
        {
            baseQuery = baseQuery.Where(u => context.Messages.Any(m => m.UserId == u.TelegramUserId && scopeIds.Contains(m.ChatId)));
        }

        // Apply search text filter
        if (!string.IsNullOrWhiteSpace(searchText))
        {
            var search = searchText.Trim().ToLower();
            baseQuery = ApplySearchFilter(baseQuery, context, search);
        }

        // Run 6 count queries sequentially (DbContext is not thread-safe)
        var allCount = await baseQuery.CountAsync(cancellationToken);
        var activeCount = await baseQuery.Where(u => u.IsActive && !u.IsBanned).CountAsync(cancellationToken);
        var taggedCount = await baseQuery.Where(u => u.IsActive &&
            (context.AdminNotes.Any(n => n.TelegramUserId == u.TelegramUserId) ||
             context.UserTags.Any(t => t.TelegramUserId == u.TelegramUserId && t.RemovedAt == null) ||
             u.Warnings!.Any(w => w.ExpiresAt == null || w.ExpiresAt > now))).CountAsync(cancellationToken);
        var trustedCount = await baseQuery.Where(u => u.IsTrusted).CountAsync(cancellationToken);
        var bannedCount = await baseQuery.Where(u => u.IsBanned && (u.BanExpiresAt == null || u.BanExpiresAt > now)).CountAsync(cancellationToken);
        var kickedCount = await baseQuery.Where(u => !u.IsActive && !u.IsBanned).CountAsync(cancellationToken);

        return new UiModels.UserTabCounts
        {
            AllCount = allCount,
            ActiveCount = activeCount,
            TaggedCount = taggedCount,
            TrustedCount = trustedCount,
            BannedCount = bannedCount,
            KickedCount = kickedCount
        };
    }

    /// <summary>
    /// Enrich a page of TelegramUserListItem with computed stats (ChatCount, WarningCount, etc.).
    /// Queries are scoped to the provided userIds so cost is bounded by page size.
    /// </summary>
    private static async Task EnrichUserStatsAsync(
        AppDbContext context, List<UiModels.TelegramUserListItem> users,
        UiModels.UserListFilter filter, CancellationToken cancellationToken)
    {
        if (users.Count == 0) return;

        var userIds = users.Select(u => u.TelegramUserId).ToHashSet();
        var now = DateTimeOffset.UtcNow;

        // Chat counts per user (exclude bots via JOIN)
        var chatCounts = await (
            from m in context.Messages
            join u in context.TelegramUsers on m.UserId equals u.TelegramUserId
            where userIds.Contains(m.UserId) && !u.IsBot
            group m by m.UserId into g
            select new { UserId = g.Key, Count = g.Select(m => m.ChatId).Distinct().Count() }
        ).ToDictionaryAsync(x => x.UserId, x => x.Count, cancellationToken);

        // Note counts
        var noteCounts = await context.AdminNotes
            .Where(n => userIds.Contains(n.TelegramUserId))
            .GroupBy(n => n.TelegramUserId)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.UserId, x => x.Count, cancellationToken);

        // JSONB warnings (must compute in-memory)
        var usersWithWarnings = await context.TelegramUsers
            .AsNoTracking()
            .Where(u => userIds.Contains(u.TelegramUserId) && u.Warnings!.Any())
            .Select(u => new { u.TelegramUserId, u.Warnings })
            .ToListAsync(cancellationToken);

        var warningCounts = usersWithWarnings
            .ToDictionary(
                u => u.TelegramUserId,
                u => u.Warnings!.Count(w => w.ExpiresAt == null || w.ExpiresAt > now));

        // Banned user IDs — skip query for Active/Kicked (filter predicate guarantees !IsBanned)
        HashSet<long> bannedUserIds;
        if (filter is UiModels.UserListFilter.Active or UiModels.UserListFilter.Kicked)
        {
            bannedUserIds = [];
        }
        else
        {
            bannedUserIds = await context.TelegramUsers
                .AsNoTracking()
                .Where(u => userIds.Contains(u.TelegramUserId) && u.IsBanned && (u.BanExpiresAt == null || u.BanExpiresAt > now))
                .Select(u => u.TelegramUserId)
                .ToHashSetAsync(cancellationToken);
        }

        // Users with notes (derived from noteCounts — any key means at least 1 note)
        var usersWithNotes = noteCounts.Keys.ToHashSet();

        // Users with tags
        var usersWithTags = await context.UserTags
            .Where(t => userIds.Contains(t.TelegramUserId) && t.RemovedAt == null)
            .Select(t => t.TelegramUserId)
            .Distinct()
            .ToHashSetAsync(cancellationToken);

        // Users who are admins
        var usersWhoAreAdmins = await context.ChatAdmins
            .Where(ca => ca.IsActive && userIds.Contains(ca.TelegramId))
            .Select(ca => ca.TelegramId)
            .Distinct()
            .ToHashSetAsync(cancellationToken);

        // Populate stats
        foreach (var user in users)
        {
            user.ChatCount = chatCounts.GetValueOrDefault(user.TelegramUserId, 0);
            user.WarningCount = warningCounts.GetValueOrDefault(user.TelegramUserId, 0);
            user.NoteCount = noteCounts.GetValueOrDefault(user.TelegramUserId, 0);
            user.IsBanned = bannedUserIds.Contains(user.TelegramUserId);
            user.HasWarnings = user.WarningCount > 0;
            user.IsTagged = usersWithNotes.Contains(user.TelegramUserId) || usersWithTags.Contains(user.TelegramUserId);
            user.IsAdmin = usersWhoAreAdmins.Contains(user.TelegramUserId);
        }
    }

    /// <summary>
    /// Get moderation queue statistics
    /// REFACTOR-5: Uses is_banned column and JSONB warnings as source of truth
    /// </summary>
    public async Task<UiModels.ModerationQueueStats> GetModerationQueueStatsAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;

        // Banned users count (source of truth: is_banned column)
        var bannedCount = await context.TelegramUsers
            .AsNoTracking()
            .Where(u => u.IsBanned && (u.BanExpiresAt == null || u.BanExpiresAt > now))
            .CountAsync(cancellationToken);

        // Warned users count (from JSONB - fetch users with warnings and filter in-memory)
        var usersWithWarnings = await context.TelegramUsers
            .AsNoTracking()
            .Where(u => u.Warnings!.Any())
            .Select(u => u.Warnings)
            .ToListAsync(cancellationToken);

        var warnedCount = usersWithWarnings
            .Count(warnings => warnings != null && warnings.Any(w => w.ExpiresAt == null || w.ExpiresAt > now));

        var stats = new UiModels.ModerationQueueStats
        {
            BannedCount = bannedCount,
            WarnedCount = warnedCount,

            // Tagged count (users with notes or tags for tracking)
            TaggedCount = await context.TelegramUsers
                .Where(u => context.AdminNotes.Any(n => n.TelegramUserId == u.TelegramUserId)
                    || context.UserTags.Any(t => t.TelegramUserId == u.TelegramUserId && t.RemovedAt == null))
                .CountAsync(cancellationToken),

            // Notes count (Phase 4.12)
            NotesCount = await context.AdminNotes.CountAsync(cancellationToken)
        };

        return stats;
    }

    /// <summary>
    /// Get detailed user info with all related data
    /// </summary>
    public async Task<UiModels.TelegramUserDetail?> GetUserDetailAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Get base user
        var user = await context.TelegramUsers
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.TelegramUserId == telegramUserId, cancellationToken);

        if (user == null)
            return null;

        // Get chat memberships (exclude deleted service messages from count)
        // REFACTOR-5: Use is_banned column as source of truth (not user_actions)
        var now = DateTimeOffset.UtcNow;
        var isCurrentlyBanned = user.IsBanned && (user.BanExpiresAt == null || user.BanExpiresAt > now);

        var chatMemberships = (await (
            from m in context.Messages
            where m.UserId == telegramUserId && m.DeletedAt == null
            join c in context.ManagedChats on m.ChatId equals c.ChatId into chatGroup
            from chat in chatGroup.DefaultIfEmpty()
            group new { m, chat } by new { m.ChatId, ChatName = chat != null ? chat.ChatName : null } into g
            select new
            {
                g.Key.ChatId,
                g.Key.ChatName,
                MessageCount = g.Count(),
                LastActivityAt = g.Max(x => x.m.Timestamp),
                FirstSeenAt = g.Min(x => x.m.Timestamp)
            }
        )
        .AsNoTracking()
        .ToListAsync(cancellationToken))
        .Select(g => new UiModels.UserChatMembership
        {
            Identity = new ChatIdentity(g.ChatId, g.ChatName),
            MessageCount = g.MessageCount,
            LastActivityAt = g.LastActivityAt,
            FirstSeenAt = g.FirstSeenAt,
            IsBanned = isCurrentlyBanned
        })
        .ToList();

        // Get user actions with actor display name enrichment (LEFT JOINs for IssuedBy)
        var actions = await context.UserActions
            .AsNoTracking()
            .Where(ua => ua.UserId == telegramUserId)
            .LeftJoin(context.TelegramUsers, ua => ua.TelegramUserId, tu => tu.TelegramUserId, (ua, ta) => new { ua, ta })
            .LeftJoin(context.Users, x => x.ua.WebUserId, wu => wu.Id, (x, wa) => new { x.ua, x.ta, wa })
            .LeftJoin(context.TelegramUsers, x => x.ua.UserId, t => t.TelegramUserId, (x, t) => new
            {
                Action = x.ua,
                TelegramActorUsername = x.ta != null ? x.ta.Username : null,
                TelegramActorFirstName = x.ta != null ? x.ta.FirstName : null,
                TelegramActorLastName = x.ta != null ? x.ta.LastName : null,
                WebActorEmail = x.wa != null ? x.wa.Email : null,
                TargetUsername = t != null ? t.Username : null,
                TargetFirstName = t != null ? t.FirstName : null,
                TargetLastName = t != null ? t.LastName : null
            })
            .OrderByDescending(x => x.Action.IssuedAt)
            .ToListAsync(cancellationToken);

        // Get detection history (join through messages to filter by user)
        var detectionHistory = await (
            from dr in context.DetectionResults
            join m in context.Messages on new { dr.MessageId, dr.ChatId } equals new { m.MessageId, m.ChatId }
            where m.UserId == telegramUserId
            select dr
        )
        .AsNoTracking()
        .OrderByDescending(dr => dr.DetectedAt)
        .ToListAsync(cancellationToken);

        // Get admin notes (Phase 4.12)
        var notes = await context.AdminNotes
            .AsNoTracking()
            .Where(n => n.TelegramUserId == telegramUserId)
            .OrderByDescending(n => n.IsPinned)
            .ThenByDescending(n => n.CreatedAt)
            .ToListAsync(cancellationToken);

        // Get user tags (Phase 4.12)
        var tags = await context.UserTags
            .AsNoTracking()
            .Where(t => t.TelegramUserId == telegramUserId && t.RemovedAt == null)
            .OrderBy(t => t.TagName)
            .ToListAsync(cancellationToken);

        // Warnings come from JSONB on user entity (REFACTOR-5: embedded collection)
        // Filter to active (non-expired) warnings (reuse 'now' from line 754)
        var activeWarnings = (user.Warnings ?? [])
            .Where(w => w.ExpiresAt == null || w.ExpiresAt > now)
            .OrderByDescending(w => w.IssuedAt)
            .ToList();

        // Get latest profile scan result for AI reason/signals display
        var latestScanResult = await context.ProfileScanResults
            .AsNoTracking()
            .Where(r => r.UserId == telegramUserId)
            .OrderByDescending(r => r.ScannedAt)
            .FirstOrDefaultAsync(cancellationToken);

        // Identity (names + verdict) from the user_identities view, the single source of the verdict rule
        var identity = await context.UserIdentities
            .AsNoTracking()
            .FirstOrDefaultAsync(v => v.TelegramUserId == telegramUserId, cancellationToken);

        return new UiModels.TelegramUserDetail
        {
            User = identity.ToIdentityOrIdOnly(telegramUserId),
            UserPhotoPath = user.UserPhotoPath,
            PhotoHash = user.PhotoHash,
            IsTrusted = user.IsTrusted,
            IsBanned = user.IsBanned,
            BanExpiresAt = user.BanExpiresAt,
            KickCount = user.KickCount,
            BotDmEnabled = user.BotDmEnabled,
            FirstSeenAt = user.FirstSeenAt,
            LastSeenAt = user.LastSeenAt,
            Bio = user.Bio,
            PersonalChannelId = user.PersonalChannelId,
            PersonalChannelTitle = user.PersonalChannelTitle,
            PersonalChannelAbout = user.PersonalChannelAbout,
            HasPinnedStories = user.HasPinnedStories,
            PinnedStoryCaptions = user.PinnedStoryCaptions,
            IsScam = user.IsScam,
            IsFake = user.IsFake,
            IsVerified = user.IsVerified,
            ProfileScanExcluded = user.ProfileScanExcluded,
            ProfileScannedAt = user.ProfileScannedAt,
            ProfileScanScore = user.ProfileScanScore,
            LatestAiReason = latestScanResult?.AiReason,
            LatestAiSignals = latestScanResult?.AiSignals,
            ChatMemberships = chatMemberships,
            Actions = actions.Select(a => a.Action.ToModel(
                webUserEmail: a.WebActorEmail,
                telegramUsername: a.TelegramActorUsername,
                telegramFirstName: a.TelegramActorFirstName,
                telegramLastName: a.TelegramActorLastName,
                targetUsername: a.TargetUsername,
                targetFirstName: a.TargetFirstName,
                targetLastName: a.TargetLastName)).ToList(),
            Warnings = activeWarnings,
            DetectionHistory = detectionHistory.Select(d => d.ToModel()).ToList(),
            Notes = notes.Select(n => n.ToModel()).ToList(),
            Tags = tags.Select(t => t.ToModel()).ToList()
        };
    }

    // ============================================================================
    // Moderation State Methods (REFACTOR-5: Source of truth on telegram_users)
    // ============================================================================

    /// <inheritdoc />
    public async Task SetBanStatusAsync(
        long telegramUserId,
        bool isBanned,
        DateTimeOffset? expiresAt = null,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var user = await context.TelegramUsers
            .FirstOrDefaultAsync(u => u.TelegramUserId == telegramUserId, cancellationToken);

        if (user == null)
        {
            _logger.LogWarning("Cannot set ban status for unknown user {User}", user.ToLogDebug(telegramUserId));
            return;
        }

        user.IsBanned = isBanned;
        user.BanExpiresAt = isBanned ? expiresAt : null; // Clear expiry on unban
        user.BannedAt = isBanned ? DateTimeOffset.UtcNow : null; // Clear on unban
        user.UpdatedAt = DateTimeOffset.UtcNow;

        await context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation(
            "Set ban status for {User}: IsBanned={IsBanned}, ExpiresAt={ExpiresAt}",
            user.ToLogInfo(), isBanned, expiresAt);
    }

    /// <inheritdoc />
    public async Task<bool> ClearTempBanAsync(
        long telegramUserId,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Compared in the database: Npgsql cuts the parameter to microseconds, as it did the stored value
        var rowsAffected = await context.TelegramUsers
            .Where(u => u.TelegramUserId == telegramUserId && u.IsBanned && u.BanExpiresAt == expiresAt)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.IsBanned, false)
                .SetProperty(u => u.BanExpiresAt, (DateTimeOffset?)null)
                .SetProperty(u => u.BannedAt, (DateTimeOffset?)null)
                .SetProperty(u => u.UpdatedAt, DateTimeOffset.UtcNow),
                cancellationToken);

        return rowsAffected > 0;
    }

    /// <inheritdoc />
    public async Task<int> AddWarningAsync(
        long telegramUserId,
        DataModels.WarningEntry warning,
        CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var user = await context.TelegramUsers
            .FirstOrDefaultAsync(u => u.TelegramUserId == telegramUserId, cancellationToken);

        if (user == null)
        {
            throw new InvalidOperationException($"Cannot add warning for unknown user {telegramUserId}");
        }

        // Initialize warnings list if null
        user.Warnings ??= [];

        // Add the new warning
        user.Warnings.Add(warning);
        user.UpdatedAt = DateTimeOffset.UtcNow;

        await context.SaveChangesAsync(cancellationToken);

        // Return count of active (non-expired) warnings
        var now = DateTimeOffset.UtcNow;
        return user.Warnings.Count(w => w.ExpiresAt == null || w.ExpiresAt > now);
    }

    /// <inheritdoc />
    public async Task<int> GetActiveWarningCountAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var user = await context.TelegramUsers
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.TelegramUserId == telegramUserId, cancellationToken);

        if (user?.Warnings is not { Count: > 0 }) return 0;

        var now = DateTimeOffset.UtcNow;
        return user.Warnings.Count(w => w.ExpiresAt == null || w.ExpiresAt > now);
    }

    /// <inheritdoc />
    public async Task<bool> IsBannedAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var user = await context.TelegramUsers
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.TelegramUserId == telegramUserId, cancellationToken);

        if (user == null) return false;

        // Check if banned and not expired
        if (!user.IsBanned) return false;
        if (user.BanExpiresAt == null) return true; // Permanent ban
        return user.BanExpiresAt > DateTimeOffset.UtcNow; // Temp ban not yet expired
    }

    /// <inheritdoc />
    public async Task<DateTimeOffset?> GetTempBanExpiryAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await context.TelegramUsers
            .AsNoTracking()
            .Where(u => u.TelegramUserId == telegramUserId && u.IsBanned)
            .Select(u => u.BanExpiresAt)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UiModels.TempBan>> GetTempBansAsync(CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await context.TelegramUsers
            .AsNoTracking()
            .Where(u => u.IsBanned && u.BanExpiresAt != null)
            .Select(u => new UiModels.TempBan(u.TelegramUserId, u.BanExpiresAt!.Value))
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<bool> IsTrustedAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        // REFACTOR-5: Source of truth is telegram_users.is_trusted column
        return await context.TelegramUsers
            .AsNoTracking()
            .Where(u => u.TelegramUserId == telegramUserId)
            .Select(u => u.IsTrusted)
            .FirstOrDefaultAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<int> IncrementKickCountAsync(UserIdentity user, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var rowsAffected = await context.TelegramUsers
            .Where(u => u.TelegramUserId == user.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.KickCount, u => u.KickCount + 1)
                .SetProperty(u => u.UpdatedAt, DateTimeOffset.UtcNow),
                cancellationToken);

        if (rowsAffected == 0)
        {
            _logger.LogWarning("Cannot increment kick count for unknown user {User}", user.ToLogDebug());
            return 0;
        }

        _logger.LogInformation("Incremented kick count for {User}", user.ToLogInfo());

        return rowsAffected;
    }

    /// <inheritdoc />
    public async Task<int> GetKickCountAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        return await context.TelegramUsers
            .AsNoTracking()
            .Where(u => u.TelegramUserId == telegramUserId)
            .Select(u => u.KickCount)
            .FirstOrDefaultAsync(cancellationToken);
    }

    // ============================================================================
    // IsActive Methods (Phase: /ban @username support)
    // ============================================================================

    /// <inheritdoc />
    public async Task<UiModels.TelegramUser?> GetByUsernameAsync(string username, CancellationToken cancellationToken = default)
    {
        var normalizedUsername = username.TrimStart('@').ToLowerInvariant();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var entity = await context.TelegramUsers
            .AsNoTracking()
            .Where(u => u.Username != null
                && u.Username.ToLower() == normalizedUsername
                && u.IsActive) // Only return active users
            .FirstOrDefaultAsync(cancellationToken);

        return entity?.ToModel();
    }

    /// <inheritdoc />
    public async Task ActivateAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        var user = await context.TelegramUsers
            .FirstOrDefaultAsync(u => u.TelegramUserId == telegramUserId, cancellationToken);

        if (user == null)
        {
            _logger.LogWarning("Cannot activate unknown user {User}", user.ToLogDebug(telegramUserId));
            return;
        }

        user.IsActive = true;
        user.UpdatedAt = DateTimeOffset.UtcNow;

        await context.SaveChangesAsync(cancellationToken);

        _logger.LogInformation("Activated {User}", user.ToLogInfo());
    }

    /// <inheritdoc />
    public async Task<List<UiModels.TelegramUser>> SearchByNameAsync(string searchText, int limit = 10, CancellationToken cancellationToken = default)
    {
        var searchLower = searchText.ToLowerInvariant().Trim();

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);

        // Fuzzy search: match against combined "first last" name OR username OR past names
        // Searches ALL users (active and inactive) for ban command
        var matches = await context.TelegramUsers
            .AsNoTracking()
            .Where(u =>
                // Match against combined full name (first + space + last)
                (u.FirstName + " " + u.LastName).ToLower().Contains(searchLower) ||
                // Or match against username
                (u.Username != null && u.Username.ToLower().Contains(searchLower)) ||
                // Or match against past names from username_history
                context.UsernameHistory.Any(h =>
                    h.UserId == u.TelegramUserId &&
                    ((h.FirstName + " " + h.LastName).ToLower().Contains(searchLower) ||
                     (h.Username != null && h.Username.ToLower().Contains(searchLower)))))
            .OrderBy(u => u.FirstName) // Alphabetical for consistent ordering
            .Take(limit)
            .ToListAsync(cancellationToken);

        return matches.Select(u => u.ToModel()).ToList();
    }

    // ============================================================================
    // Profile Scan Methods
    // ============================================================================

    /// <inheritdoc />
    public async Task<List<ChatIdentity>> GetChatsForUserAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        // Active managed chats only: the scan posts its ban celebration and alerts to the chat, so
        // never to one the bot has left or no longer manages.
        // Soft-deleted messages count: deletion only marks them (the cleanup job is off to keep
        // analytics), and they still show the user posted in the chat.
        var rows = await (
            from m in context.Messages
            where m.UserId == telegramUserId
            join c in context.ManagedChats on m.ChatId equals c.ChatId
            where c.IsActive && !c.IsDeleted
            group new { m, c } by new { m.ChatId, c.ChatName } into g
            orderby g.Max(x => x.m.Timestamp) descending
            select new { g.Key.ChatId, g.Key.ChatName }
        )
        .AsNoTracking()
        .ToListAsync(cancellationToken);

        return rows.Select(r => new ChatIdentity(r.ChatId, r.ChatName)).ToList();
    }

    /// <inheritdoc />
    public async Task<bool> HasMessageHistoryAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.Messages.AnyAsync(m => m.UserId == telegramUserId, cancellationToken);
    }

    /// <inheritdoc />
    public async Task ExcludeFromProfileScanAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await context.TelegramUsers
            .Where(u => u.TelegramUserId == telegramUserId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.ProfileScanExcluded, true)
                .SetProperty(u => u.UpdatedAt, DateTimeOffset.UtcNow), cancellationToken);
    }

    /// <inheritdoc />
    public async Task IncludeInProfileScanAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await context.TelegramUsers
            .Where(u => u.TelegramUserId == telegramUserId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.ProfileScanExcluded, false)
                .SetProperty(u => u.UpdatedAt, DateTimeOffset.UtcNow), cancellationToken);
    }

    /// <inheritdoc />
    public async Task<List<long>> GetUsersWithIncompleteScansAsync(
        int batchSize, DateTimeOffset retryCutoff, int nameOnlyRetryLimit, CancellationToken cancellationToken = default)
    {
        const short nameOnly = (short)ProfileScanSource.NameOnly;
        const short fullScan = (short)ProfileScanSource.FullScan;

        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.TelegramUsers
            .Where(u => !u.IsBanned && !u.IsBot && !u.IsTrusted && !u.ProfileScanExcluded)
            // Never scanned: not tried yet, or the last attempt wrote nothing and is older than the cutoff
            .Where(u => (u.ProfileScannedAt == null
                    && (u.ProfileScanAttemptedAt == null || u.ProfileScanAttemptedAt < retryCutoff))
                || (u.ProfileScannedAt < retryCutoff
                    // latest scan row only read the name
                    && context.ProfileScanResults
                        .Where(r => r.UserId == u.TelegramUserId)
                        .OrderByDescending(r => r.ScannedAt).ThenByDescending(r => r.Id)
                        .Select(r => (short?)r.Source)
                        .FirstOrDefault() == nameOnly
                    // NameOnly rows with no FullScan row after them = NameOnly rows since the last full scan.
                    // "After" uses the latest-row order above (scanned_at, then id) so equal timestamps are decided.
                    && context.ProfileScanResults.Count(r => r.UserId == u.TelegramUserId
                        && r.Source == nameOnly
                        && !context.ProfileScanResults.Any(f => f.UserId == u.TelegramUserId
                            && f.Source == fullScan
                            && (f.ScannedAt > r.ScannedAt || (f.ScannedAt == r.ScannedAt && f.Id > r.Id)))) < nameOnlyRetryLimit))
            // Never tried first (PostgreSQL sorts NULLs last in ascending order), then by the last scan
            // or attempt, oldest first; the id decides ties so the order is stable.
            .OrderBy(u => (u.ProfileScannedAt ?? u.ProfileScanAttemptedAt) != null)
            .ThenBy(u => u.ProfileScannedAt ?? u.ProfileScanAttemptedAt)
            .ThenBy(u => u.TelegramUserId)
            .Take(batchSize)
            .Select(u => u.TelegramUserId)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public Task RecordFullScanAsync(
        string? bio,
        long? personalChannelId,
        string? personalChannelTitle,
        string? personalChannelAbout,
        bool hasPinnedStories,
        string? pinnedStoryCaptions,
        bool isScam,
        bool isFake,
        bool isVerified,
        long? profilePhotoId,
        long? personalChannelPhotoId,
        string? pinnedStoryIds,
        UiModels.ProfileScanResultRecord scanResult,
        CancellationToken cancellationToken = default) =>
        RecordScanAsync(scanResult, (users, ct) => users.ExecuteUpdateAsync(s => s
            .SetProperty(u => u.Bio, bio)
            .SetProperty(u => u.PersonalChannelId, personalChannelId)
            .SetProperty(u => u.PersonalChannelTitle, personalChannelTitle)
            .SetProperty(u => u.PersonalChannelAbout, personalChannelAbout)
            .SetProperty(u => u.HasPinnedStories, hasPinnedStories)
            .SetProperty(u => u.PinnedStoryCaptions, pinnedStoryCaptions)
            .SetProperty(u => u.IsScam, isScam)
            .SetProperty(u => u.IsFake, isFake)
            .SetProperty(u => u.IsVerified, isVerified)
            .SetProperty(u => u.ProfileScanScore, scanResult.Score)
            .SetProperty(u => u.ProfilePhotoId, profilePhotoId)
            .SetProperty(u => u.PersonalChannelPhotoId, personalChannelPhotoId)
            .SetProperty(u => u.PinnedStoryIds, pinnedStoryIds)
            .SetProperty(u => u.ProfileScannedAt, scanResult.ScannedAt)
            .SetProperty(u => u.ProfileScanAttemptedAt, (DateTimeOffset?)null)
            .SetProperty(u => u.UpdatedAt, scanResult.ScannedAt), ct),
            cancellationToken);

    /// <inheritdoc />
    public async Task UpdateProfileScannedAtAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await context.TelegramUsers
            .Where(u => u.TelegramUserId == telegramUserId)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.ProfileScannedAt, DateTimeOffset.UtcNow)
                .SetProperty(u => u.ProfileScanAttemptedAt, (DateTimeOffset?)null)
                .SetProperty(u => u.UpdatedAt, DateTimeOffset.UtcNow), cancellationToken);
    }

    /// <inheritdoc />
    public async Task RecordScanAttemptAsync(long telegramUserId, CancellationToken cancellationToken = default)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        await context.TelegramUsers
            .Where(u => u.TelegramUserId == telegramUserId && u.ProfileScannedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(u => u.ProfileScanAttemptedAt, DateTimeOffset.UtcNow), cancellationToken);
    }

    /// <inheritdoc />
    public Task RecordNameOnlyScanAsync(UiModels.ProfileScanResultRecord scanResult, CancellationToken cancellationToken = default) =>
        RecordScanAsync(scanResult, (users, ct) => users.ExecuteUpdateAsync(s => s
            .SetProperty(u => u.ProfileScanScore, scanResult.Score)
            .SetProperty(u => u.ProfileScannedAt, scanResult.ScannedAt)
            .SetProperty(u => u.ProfileScanAttemptedAt, (DateTimeOffset?)null)
            .SetProperty(u => u.UpdatedAt, scanResult.ScannedAt), ct),
            cancellationToken);

    /// <summary>
    /// Updates the scanned user and inserts the scan history row in one transaction, so a user is
    /// never marked scanned without its row (the rescan job decides retries from the rows).
    /// </summary>
    private async Task RecordScanAsync(
        UiModels.ProfileScanResultRecord scanResult,
        Func<IQueryable<DataModels.TelegramUserDto>, CancellationToken, Task<int>> updateUser,
        CancellationToken cancellationToken)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(cancellationToken);
        // Production enables retry-on-failure, which rejects a user transaction opened outside the
        // strategy; the strategy re-runs the whole unit on a transient failure.
        var strategy = context.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async ct =>
        {
            context.ChangeTracker.Clear();
            await using var transaction = await context.Database.BeginTransactionAsync(ct);
            await updateUser(context.TelegramUsers.Where(u => u.TelegramUserId == scanResult.UserId), ct);
            context.ProfileScanResults.Add(scanResult.ToDto());
            await context.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }, cancellationToken);
    }

    // ============================================================================
    // Search Helpers
    // ============================================================================

    /// <summary>
    /// Builds a predicate that matches users by current OR past names from username_history.
    /// </summary>
    private static IQueryable<DataModels.TelegramUserDto> ApplySearchFilter(
        IQueryable<DataModels.TelegramUserDto> query, AppDbContext context, string search)
    {
        return query.Where(u =>
            (u.Username != null && EF.Functions.ILike(u.Username, $"%{search}%")) ||
            (u.FirstName != null && EF.Functions.ILike(u.FirstName, $"%{search}%")) ||
            (u.LastName != null && EF.Functions.ILike(u.LastName, $"%{search}%")) ||
            EF.Functions.ILike(u.TelegramUserId.ToString(), $"%{search}%") ||
            context.UsernameHistory.Any(h =>
                h.UserId == u.TelegramUserId &&
                ((h.Username != null && EF.Functions.ILike(h.Username, $"%{search}%")) ||
                 (h.FirstName != null && EF.Functions.ILike(h.FirstName, $"%{search}%")) ||
                 (h.LastName != null && EF.Functions.ILike(h.LastName, $"%{search}%")))));
    }
}
