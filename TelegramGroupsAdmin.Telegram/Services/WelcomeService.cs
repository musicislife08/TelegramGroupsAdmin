using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using TelegramGroupsAdmin.Configuration;
using TelegramGroupsAdmin.Configuration.Models.Welcome;
using TelegramGroupsAdmin.Core.Services;
using TelegramGroupsAdmin.Core.JobPayloads;
using TelegramGroupsAdmin.Core.BackgroundJobs;
using static TelegramGroupsAdmin.Core.BackgroundJobs.DeduplicationKeys;
using TelegramGroupsAdmin.Core.Extensions;
using TelegramGroupsAdmin.Core.Models;
using TelegramGroupsAdmin.Core.Utilities;
using TelegramGroupsAdmin.Telegram.Extensions;
using TelegramGroupsAdmin.Telegram.Metrics;
using TelegramGroupsAdmin.Telegram.Models;
using TelegramGroupsAdmin.Telegram.Repositories;
using TelegramGroupsAdmin.Telegram.Services.Bot;
using TelegramGroupsAdmin.Telegram.Services.Identity;
using TelegramGroupsAdmin.Telegram.Services.Moderation;
using TelegramGroupsAdmin.Telegram.Services.Moderation.Handlers;
using TelegramGroupsAdmin.Telegram.Services.UserApi;
using TelegramGroupsAdmin.Telegram.Services.Welcome;
using TelegramGroupsAdmin.Configuration.Services;

namespace TelegramGroupsAdmin.Telegram.Services;

/// <summary>
/// Handles the welcome flow for new users joining chats.
/// Scoped service with direct dependency injection.
/// </summary>
public class WelcomeService(
    IConfigService configService,
    IWelcomeResponsesRepository welcomeResponsesRepository,
    ITelegramUserRepository telegramUserRepository,
    IUserIdentityService identityService,
    IExamFlowService examFlowService,
    IImpersonationDetectionService impersonationDetectionService,
    IBotProtectionService botProtectionService,
    IBotDmService dmDeliveryService,
    IBotMessageService messageService,
    IBotUserService userService,
    IBotChatService chatService,
    IBotModerationService moderationService,
    IJobScheduler jobScheduler,
    ICasCheckService casCheckService,
    IUsernameBlacklistService usernameBlacklistService,
    TelegramPhotoService photoService,
    IProfileScanGate profileScanGate,
    IWelcomeAdmissionHandler admissionHandler,
    IWelcomeBypassResolver bypassResolver,
    IAuditHandler auditHandler,
    WelcomeMetrics welcomeMetrics,
    ChatMetrics chatMetrics,
    ILogger<WelcomeService> logger) : IWelcomeService
{
    // Deletion source constants for audit tracking
    private const string DeletionSourceWelcomeCleanup = "welcome_cleanup";
    private const string DeletionSourceWelcomeError = "welcome_error_cleanup";

    // Reason constants for moderation audit
    private const string ReasonDeniedRules = "Denied rules during welcome flow";
    private const string ReasonPendingVerification = "Pending welcome verification";
    private const string ReasonSecurityPassed = "Security checks passed (welcome disabled)";
    private const string ReasonCompletedWelcome = "Completed welcome/rules flow";
    private const string ReasonCompletedWelcomeDm = "Completed welcome flow via DM";

    // User-facing message constants
    private const string ErrorNoWelcomeRecord = "❌ Could not find your welcome record. Please try accepting in the group chat instead.";
    private const string ErrorPermissionsFailed = "❌ Failed to restore your permissions. Please contact an admin.";


    public async Task HandleChatMemberUpdateAsync(
        ChatMemberUpdated chatMemberUpdate,
        CancellationToken cancellationToken)
    {
        var startTimestamp = Stopwatch.GetTimestamp();

        // Detect new user joins (status changed to Member)
        var oldStatus = chatMemberUpdate.OldChatMember.Status;
        var newStatus = chatMemberUpdate.NewChatMember.Status;
        var user = chatMemberUpdate.NewChatMember.User;
        var seenAt = chatMemberUpdate.Date.ToUtcOffset();

        // Handle user leaving (Member/Restricted → Left)
        if (oldStatus is ChatMemberStatus.Member or ChatMemberStatus.Restricted &&
            newStatus is ChatMemberStatus.Left or ChatMemberStatus.Kicked)
        {
            await HandleUserLeftAsync(chatMemberUpdate.Chat, user, cancellationToken);
            return;
        }

        // Only handle new joins (Left/Kicked → Member)
        if (newStatus != ChatMemberStatus.Member ||
            (oldStatus != ChatMemberStatus.Left && oldStatus != ChatMemberStatus.Kicked))
        {
            return;
        }

        // Phase 6.1: Bot Protection - check if bot should be allowed
        if (user.IsBot)
        {
            var shouldAllow = await botProtectionService.ShouldAllowBotAsync(
                chatMemberUpdate.Chat,
                user,
                chatMemberUpdate);

            if (!shouldAllow)
            {
                // Ban the bot
                await botProtectionService.BanBotAsync(
                    chatMemberUpdate.Chat,
                    user,
                    seenAt,
                    "Not whitelisted and not invited by admin",
                    cancellationToken);
                welcomeMetrics.RecordBotJoin("banned");
                return;
            }

            // Bot is allowed (whitelisted or admin-invited) - skip welcome message
            logger.LogDebug("Skipping welcome for allowed bot {User}", user.ToLogDebug());
            welcomeMetrics.RecordBotJoin("allowed");
            return;
        }

        // Human user join — record once before any security check
        chatMetrics.RecordUserJoin();

        logger.LogInformation(
            "New user joined: {User} in {Chat}",
            user.ToLogInfo(),
            chatMemberUpdate.Chat.ToLogInfo());

        // Load welcome config from database (chat-specific or global fallback)
        var config = await configService.GetEffectiveWelcomeAsync(chatMemberUpdate.Chat.Id, cancellationToken)
                     ?? WelcomeConfig.Default;
        var masking = await configService.GetNameMaskingAsync(chatMemberUpdate.Chat.Id, cancellationToken);

        // Track message ID for cleanup on ban/security failure
        int? verifyingMessageId = null;

        try
        {
            // Step 2: Record the joiner's names (also creates the row the audit FKs need). Source
            // ChatMember records a rename only, never rescans: muting comes first. Step 9's scan, if
            // the gate allows it, sees the rename in username_history and scores the new name.
            var userIdentity = await identityService.ObserveAsync(
                new ObservedUser(user.Id, user.FirstName, user.LastName, user.Username, user.IsBot,
                    ObservationSource.ChatMember, seenAt),
                new ProfileChangeContext(ChatIdentity.From(chatMemberUpdate.Chat)),
                cancellationToken);
            var existingUser = await telegramUserRepository.GetByTelegramIdAsync(user.Id, cancellationToken);

            // Early-out: If user is already globally banned, apply single-chat ban and skip welcome.
            // Pre-banned status wins over any bypass — this MUST run before Step 2.5.
            // IsBannedAsync, not the IsBanned flag: the flag can outlive a temp ban that has ended
            if (await telegramUserRepository.IsBannedAsync(user.Id, cancellationToken))
            {
                logger.LogInformation(
                    "Pre-banned user {User} joined {Chat} - applying ban and skipping welcome",
                    user.ToLogInfo(), chatMemberUpdate.Chat.ToLogInfo());

                await moderationService.SyncBanToChatAsync(
                    new SyncBanIntent
                    {
                        User = userIdentity,
                        Chat = ChatIdentity.From(chatMemberUpdate.Chat),
                        Executor = Actor.AutoDetection,
                        Reason = "Lazy ban sync: User was globally banned before joining this chat",
                    },
                    cancellationToken);
                welcomeMetrics.RecordWelcomeOutcome("pre_banned", Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
                return;
            }

            // Step 2.5: Unified privileged/trusted bypass (chat admin, web admin, or trusted user).
            // Short-circuits BEFORE mute (Step 3) — bypassed users are never muted.
            var bypassResolution = await bypassResolver.ResolveAsync(
                userIdentity,
                ChatIdentity.From(chatMemberUpdate.Chat),
                cancellationToken);
            var bypassDecision = bypassResolution.Decision;
            if (bypassDecision != BypassDecision.None)
            {
                await telegramUserRepository.ActivateAsync(user.Id, cancellationToken);
                await auditHandler.LogWelcomeBypassAsync(
                    userIdentity,
                    ChatIdentity.From(chatMemberUpdate.Chat),
                    bypassResolution.Decision,
                    bypassResolution.ReasonDetail ?? string.Empty,
                    cancellationToken);
                await PostBypassAnnouncementIfConfiguredAsync(
                    chatMemberUpdate.Chat, userIdentity, config, bypassDecision, masking, cancellationToken);

                welcomeMetrics.RecordBypassOutcome(
                    bypassDecision,
                    Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
                return;
            }

            // Step 3: Restrict user permissions (mute immediately - no spam window)
            await RestrictUserPermissionsAsync(chatMemberUpdate.Chat, userIdentity, cancellationToken);

            // Step 4: Send verifying message
            var verifyingMessage = await messageService.SendAndSaveMessageAsync(
                chatId: chatMemberUpdate.Chat.Id,
                message: TelegramMessageBuilder.For(masking)
                    .Mention(userIdentity)
                    .Text(" ⏳ Verifying...")
                    .Build(),
                cancellationToken: cancellationToken);
            verifyingMessageId = verifyingMessage.MessageId;

            // ═══════════════════════════════════════════════════════════════════
            // SECURITY CHECKS (always run regardless of config.Enabled)
            // Order: Username blacklist (instant) → CAS (fail fast) → Photo fetch → Impersonation → Profile scan
            // Trusted users skip CAS + profile scan (trust is global)
            // ═══════════════════════════════════════════════════════════════════

            // Step 5: Username blacklist check - auto-ban blacklisted display names FIRST (instant, local DB)
            // Skip trusted users — trust is global, applied across all groups
            if (config.JoinSecurity.UsernameBlacklist.Enabled && existingUser?.IsTrusted != true)
            {
                var blacklistMatch = await usernameBlacklistService.CheckDisplayNameAsync(
                    userIdentity.DisplayName, cancellationToken);

                if (blacklistMatch != null)
                {
                    logger.LogWarning(
                        "Username blacklist match: {User} in {Chat} (pattern: {Pattern})",
                        user.ToLogInfo(),
                        chatMemberUpdate.Chat.ToLogInfo(),
                        blacklistMatch.Pattern);

                    // Delete verifying message before ban
                    await TryDeleteMessageAsync(chatMemberUpdate.Chat.Id, verifyingMessageId.Value, cancellationToken);

                    await moderationService.BanUserAsync(
                        new BanIntent
                        {
                            User = userIdentity,
                            Executor = Actor.UsernameBlacklist,
                            Reason = $"Username blacklisted: {blacklistMatch.Pattern}",
                            Chat = ChatIdentity.From(chatMemberUpdate.Chat)
                        },
                        cancellationToken);

                    logger.LogInformation(
                        "{User} auto-banned (username blacklist), skipping welcome flow",
                        user.ToLogInfo());
                    welcomeMetrics.RecordSecurityCheck("username_blacklist", "fail");
                    welcomeMetrics.RecordWelcomeOutcome("banned", Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
                    return;
                }

                welcomeMetrics.RecordSecurityCheck("username_blacklist", "pass");
            }
            else
            {
                logger.LogDebug("Username blacklist check skipped for {User}", user.ToLogDebug());
                welcomeMetrics.RecordSecurityCheck("username_blacklist", "skipped");
            }

            // Step 6: CAS (Combot Anti-Spam) check - auto-ban known spammers FIRST (fail fast)
            // Skip trusted users — trust is global, applied across all groups
            if (config.JoinSecurity.Cas.Enabled && existingUser?.IsTrusted != true)
            {
                var casResult = await casCheckService.CheckUserAsync(userIdentity, config.JoinSecurity.Cas, cancellationToken);
                if (casResult.IsBanned)
                {
                    logger.LogWarning(
                        "CAS banned user detected: {User} in {Chat} (reason: {Reason})",
                        user.ToLogInfo(),
                        chatMemberUpdate.Chat.ToLogInfo(),
                        casResult.Reason ?? "No reason provided");

                    // Delete verifying message before ban
                    await TryDeleteMessageAsync(chatMemberUpdate.Chat.Id, verifyingMessageId.Value, cancellationToken);

                    // Ban user using moderationService (triggers ban celebrations)
                    var reason = $"CAS banned: {casResult.Reason ?? "Listed in CAS database"}";
                    await moderationService.BanUserAsync(
                        new BanIntent
                        {
                            User = userIdentity,
                            Executor = Actor.Cas,
                            Reason = reason,
                            Chat = ChatIdentity.From(chatMemberUpdate.Chat)
                        },
                        cancellationToken);

                    logger.LogInformation(
                        "{User} auto-banned (CAS), skipping welcome flow",
                        user.ToLogInfo());
                    welcomeMetrics.RecordSecurityCheck("cas", "fail");
                    welcomeMetrics.RecordWelcomeOutcome("banned", Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
                    return;
                }

                welcomeMetrics.RecordSecurityCheck("cas", "pass");
            }
            else
            {
                logger.LogDebug("CAS check disabled, skipping for {User}", user.ToLogDebug());
                welcomeMetrics.RecordSecurityCheck("cas", "skipped");
            }

            // Step 7: Photo fetch (sync, ~1.8s) - enables full impersonation detection
            string? userPhotoPath = existingUser?.UserPhotoPath;
            var photoResult = await photoService.GetUserPhotoWithMetadataAsync(
                user.Id,
                knownPhotoId: existingUser?.PhotoFileUniqueId,
                existingUser,
                cancellationToken);

            if (photoResult != null)
            {
                userPhotoPath = photoResult.RelativePath;

                // Update user record with photo path and FileUniqueId for smart caching
                await telegramUserRepository.UpdatePhotoFileUniqueIdAsync(
                    user.Id,
                    photoResult.FileUniqueId,
                    photoResult.RelativePath,
                    cancellationToken);

                logger.LogDebug(
                    "Fetched profile photo for {User}: {Path}",
                    user.ToLogDebug(),
                    photoResult.RelativePath);
            }

            // Step 8: Impersonation detection (now has photo for full capability)
            if (config.JoinSecurity.Impersonation.Enabled)
            {
                var shouldCheck = await impersonationDetectionService.ShouldCheckUserAsync(user.Id, chatMemberUpdate.Chat.Id);

                if (shouldCheck)
                {
                    logger.LogDebug(
                        "Checking {User} for impersonation in {Chat}",
                        user.ToLogDebug(),
                        chatMemberUpdate.Chat.ToLogDebug());

                    var impersonationResult = await impersonationDetectionService.CheckUserAsync(
                        user,
                        chatMemberUpdate.Chat,
                        userPhotoPath);

                    if (impersonationResult != null)
                    {
                        logger.LogWarning(
                            "Impersonation detected for {User} in {Chat} (score: {Score}, risk: {Risk})",
                            user.ToLogDebug(),
                            chatMemberUpdate.Chat.ToLogDebug(),
                            impersonationResult.TotalScore,
                            impersonationResult.RiskLevel);

                        // Execute action (create alert, auto-ban if score >= 100)
                        await impersonationDetectionService.ExecuteActionAsync(impersonationResult, cancellationToken);

                        // If auto-banned (score 100), clean up and exit
                        if (impersonationResult.ShouldAutoBan)
                        {
                            // Delete verifying message
                            await TryDeleteMessageAsync(chatMemberUpdate.Chat.Id, verifyingMessageId.Value, cancellationToken);

                            logger.LogInformation(
                                "{User} auto-banned for impersonation, skipping welcome flow",
                                user.ToLogInfo());
                            welcomeMetrics.RecordSecurityCheck("impersonation", "fail");
                            welcomeMetrics.RecordSecurityCheck("photo_match", "fail");
                            welcomeMetrics.RecordWelcomeOutcome("banned", Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
                            return;
                        }

                        // Score 50-99: Continue with welcome flow (alert created for manual review)
                        logger.LogInformation(
                            "{User} flagged for impersonation review (score: {Score}), continuing with welcome flow",
                            user.ToLogInfo(),
                            impersonationResult.TotalScore);
                        welcomeMetrics.RecordSecurityCheck("impersonation", "pass");
                        welcomeMetrics.RecordSecurityCheck("photo_match", "pass");
                    }
                    else
                    {
                        welcomeMetrics.RecordSecurityCheck("impersonation", "pass");
                        welcomeMetrics.RecordSecurityCheck("photo_match", "pass");
                    }
                }
                else
                {
                    welcomeMetrics.RecordSecurityCheck("impersonation", "skipped");
                    welcomeMetrics.RecordSecurityCheck("photo_match", "skipped");
                }
            }
            else
            {
                logger.LogDebug("Impersonation detection disabled, skipping for {User}", user.ToLogDebug());
                welcomeMetrics.RecordSecurityCheck("impersonation", "skipped");
                welcomeMetrics.RecordSecurityCheck("photo_match", "skipped");
            }

            // Step 9: Profile scan via User API (eligibility owned by ProfileScanGate)
            var scanResult = await profileScanGate.ScanIfEligibleAsync(
                userIdentity,
                ChatIdentity.From(chatMemberUpdate.Chat),
                ProfileScanTrigger.Join,
                ct: cancellationToken);

            if (scanResult is not null)
            {
                // Re-resolve: the identity observed in Step 2 predates the scan. This matters when the
                // scan banned the user, since a flagged name is masked only while the user is banned.
                // Everything later in this join flow uses the new identity.
                userIdentity = await identityService.ResolveAsync(user.Id, cancellationToken);

                if (scanResult.Outcome == ProfileScanOutcome.Banned)
                {
                    await TryDeleteMessageAsync(chatMemberUpdate.Chat.Id, verifyingMessageId.Value, cancellationToken);

                    logger.LogInformation(
                        "{User} auto-banned by profile scan (score {Score}), skipping welcome flow",
                        user.ToLogInfo(), scanResult.Score);
                    welcomeMetrics.RecordSecurityCheck("profile_scan", "fail");
                    welcomeMetrics.RecordWelcomeOutcome("banned", Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
                    return; // User already banned by ProfileScanService
                }

                if (scanResult.Outcome == ProfileScanOutcome.HeldForReview)
                {
                    // Update verifying message — user waits for admin + welcome gate
                    var holdMessage = TelegramMessageBuilder.For(masking)
                        .Mention(userIdentity)
                        .Text(" ⏳ Your profile is under admin review. Please wait...")
                        .Build();
                    await TryEditMessageAsync(
                        chatMemberUpdate.Chat.Id, verifyingMessageId.Value, holdMessage, cancellationToken);

                    logger.LogInformation(
                        "{User} held for profile scan review (score {Score}), continuing welcome flow",
                        user.ToLogInfo(), scanResult.Score);
                    // Fall through — exam will run below if configured (dual-gate: both must pass)
                }

                welcomeMetrics.RecordSecurityCheck("profile_scan", "pass");
            }
            else
            {
                welcomeMetrics.RecordSecurityCheck("profile_scan", "skipped");
            }

            // ═══════════════════════════════════════════════════════════════════
            // SECURITY CHECKS PASSED - Branch based on welcome config
            // ═══════════════════════════════════════════════════════════════════

            if (!config.Enabled)
            {
                // Welcome DISABLED: Attempt admission (profile gate may still block)
                logger.LogDebug(
                    "Welcome system disabled for {Chat}, attempting admission for {User}",
                    chatMemberUpdate.Chat.ToLogDebug(),
                    user.ToLogDebug());

                var admissionResult = await admissionHandler.TryAdmitUserAsync(
                    userIdentity,
                    ChatIdentity.From(chatMemberUpdate.Chat),
                    Actor.WelcomeFlow,
                    ReasonSecurityPassed,
                    cancellationToken);

                if (admissionResult == AdmissionResult.Admitted)
                {
                    // Delete verifying message
                    await TryDeleteMessageAsync(chatMemberUpdate.Chat.Id, verifyingMessageId.Value, cancellationToken);

                    logger.LogInformation(
                        "{User} passed security checks in {Chat} (welcome disabled)",
                        user.ToLogInfo(),
                        chatMemberUpdate.Chat.ToLogInfo());
                }
                else
                {
                    // Profile gate still pending — user stays muted until admin acts
                    // Verifying message already updated to profile hold text (if held)
                    logger.LogInformation(
                        "{User} held for admin review in {Chat} (welcome disabled, profile gate pending)",
                        user.ToLogInfo(),
                        chatMemberUpdate.Chat.ToLogInfo());
                }
                welcomeMetrics.RecordWelcomeOutcome("admitted", Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds);
                return;
            }

            // Welcome ENABLED: Update verifying message to full welcome content
            var chatInfo = await chatService.GetChatAsync(chatMemberUpdate.Chat.Id, cancellationToken);
            var chatName = chatInfo.Title ?? "this chat";
            var welcomeMessage = WelcomeMessageBuilder.FormatWelcomeMessage(config, userIdentity, chatName, masking);

            // Build keyboard based on welcome mode
            InlineKeyboardMarkup keyboard;
            if (config.Mode == WelcomeMode.DmWelcome)
            {
                var botInfo = await userService.GetMeAsync(cancellationToken);
                keyboard = WelcomeKeyboardBuilder.BuildDmModeKeyboard(config, chatMemberUpdate.Chat.Id, user.Id, botInfo.Username!);
            }
            else if (config.Mode == WelcomeMode.EntranceExam)
            {
                var botInfo = await userService.GetMeAsync(cancellationToken);
                keyboard = WelcomeKeyboardBuilder.BuildExamModeKeyboard(config, chatMemberUpdate.Chat.Id, user.Id, botInfo.Username!);
            }
            else
            {
                keyboard = WelcomeKeyboardBuilder.BuildChatModeKeyboard(config, user.Id);
            }

            // Update the verifying message to become the welcome message
            await messageService.EditAndUpdateMessageAsync(
                chatId: chatMemberUpdate.Chat.Id,
                messageId: verifyingMessageId.Value,
                message: welcomeMessage,
                replyMarkup: keyboard,
                cancellationToken: cancellationToken);

            var welcomeMessageId = verifyingMessageId.Value;

            logger.LogDebug(
                "Updated verifying message to welcome for {User} in {Chat} (mode: {Mode})",
                user.ToLogDebug(),
                chatMemberUpdate.Chat.ToLogDebug(),
                config.Mode);

            // Step 10: Create welcome response record (pending state)
            var welcomeResponse = new WelcomeResponse(
                Id: 0, // Will be set by database
                ChatId: chatMemberUpdate.Chat.Id,
                UserId: user.Id,
                Username: user.Username,
                WelcomeMessageId: welcomeMessageId,
                Response: WelcomeResponseType.Pending,
                RespondedAt: DateTimeOffset.UtcNow,
                DmSent: false,
                DmFallback: false,
                CreatedAt: DateTimeOffset.UtcNow,
                TimeoutJobId: null // Will be set after scheduling job
            );

            var responseId = await welcomeResponsesRepository.InsertAsync(welcomeResponse, cancellationToken);

            // Step 11: Schedule timeout via Quartz.NET
            var payload = new WelcomeTimeoutPayload(
                userIdentity,
                ChatIdentity.From(chatMemberUpdate.Chat),
                welcomeMessageId
            );

            var jobId = await jobScheduler.ScheduleJobAsync(
                BackgroundJobNames.WelcomeTimeout,
                payload,
                delaySeconds: config.TimeoutSeconds,
                deduplicationKey: None,
                cancellationToken);

            // Store the job ID in the welcome response record
            await welcomeResponsesRepository.SetTimeoutJobIdAsync(responseId, jobId, cancellationToken);

            logger.LogDebug(
                "Successfully scheduled welcome timeout for {User} in {Chat} (mode: {Mode}, timeout: {Timeout}s, JobId: {JobId})",
                user.ToLogDebug(),
                chatMemberUpdate.Chat.ToLogDebug(),
                config.Mode,
                config.TimeoutSeconds,
                jobId);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to process welcome for {User} in {Chat}",
                user.ToLogDebug(),
                chatMemberUpdate.Chat.ToLogDebug());

            // Try to clean up verifying message on error
            if (verifyingMessageId.HasValue)
            {
                try
                {
                    await messageService.DeleteAndMarkMessageAsync(chatMemberUpdate.Chat.Id, verifyingMessageId.Value, DeletionSourceWelcomeError, cancellationToken);
                }
                catch (Exception cleanupEx)
                {
                    logger.LogDebug(cleanupEx, "Failed to clean up verifying message {MessageId} in {Chat}",
                        verifyingMessageId.Value, chatMemberUpdate.Chat.ToLogDebug());
                }
            }
        }
    }

    /// <summary>
    /// Helper to delete a message without throwing on failure.
    /// Used for cleanup during security check failures.
    /// </summary>
    private async Task TryDeleteMessageAsync(long chatId, int messageId, CancellationToken cancellationToken)
    {
        try
        {
            await messageService.DeleteAndMarkMessageAsync(chatId, messageId, DeletionSourceWelcomeCleanup, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to delete message {MessageId} (non-fatal)", messageId);
        }
    }

    private async Task TryEditMessageAsync(long chatId, int messageId, TelegramMessage message, CancellationToken cancellationToken)
    {
        try
        {
            await messageService.EditAndUpdateMessageAsync(chatId, messageId, message, cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to edit message {MessageId} (non-fatal)", messageId);
        }
    }

    /// <summary>
    /// Post the per-decision trusted-bypass announcement message in chat and schedule its
    /// auto-deletion. No-op when the TrustedBypass toggle is disabled or the per-decision
    /// template is blank — those are the configured "disable announcement" signals.
    ///
    /// Security: <c>{username}</c> and <c>{chat_name}</c> substitutions are rendered as
    /// Telegram <c>text_mention</c> entities / plain text segments via
    /// <see cref="TelegramMessageBuilder"/>. No HTML parser is involved, eliminating the
    /// CWE-79 (stored HTML injection) surface that the former ParseMode.Html path carried.
    /// </summary>
    private async Task PostBypassAnnouncementIfConfiguredAsync(
        Chat chat,
        UserIdentity user,
        WelcomeConfig config,
        BypassDecision decision,
        NameMasking masking,
        CancellationToken cancellationToken)
    {
        // Toggle gates the entire feature — admin can kill all announcements without
        // blanking templates. Re-checked here (resolver already read it once) as a
        // best-effort guard: if an admin flipped the toggle between resolve and announce,
        // the bypass decision is already committed (audit row written, user admitted) —
        // skipping the announcement is graceful degradation, not a correctness bug.
        if (!config.TrustedBypass.Enabled)
        {
            return;
        }

        // Per-decision template lookup. Empty template → this decision opts out
        // (admin-only silent, or trusted-only silent, or both).
        var template = decision switch
        {
            BypassDecision.Admin => config.TrustedBypass.AnnouncementMessageAdmin,
            BypassDecision.Trusted => config.TrustedBypass.AnnouncementMessageTrusted,
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(template))
        {
            return;
        }

        // Consumer-side clamp: config write-path validators should already reject
        // over-limit templates, but we also truncate here to keep us under Telegram's
        // wire limit in the face of bad config writes or migration gaps.
        if (template.Length > TrustedBypassConfig.MaxAnnouncementTemplateLength)
        {
            logger.LogWarning(
                "TrustedBypass {Decision} template exceeds {Max} chars (was {Actual}); truncating. Chat: {Chat}",
                decision,
                TrustedBypassConfig.MaxAnnouncementTemplateLength,
                template.Length,
                chat.ToLogInfo());
            template = template[..TrustedBypassConfig.MaxAnnouncementTemplateLength];
        }

        // Floor TTL at the configured minimum (0). TTL=0 means "schedule delete
        // immediately"; we still post + schedule, we do not short-circuit.
        var ttl = Math.Max(
            TrustedBypassConfig.MinAnnouncementTtlSeconds,
            config.TrustedBypass.AnnouncementTtlSeconds);

        var announcementMessage = BuildBypassAnnouncementMessage(template, user, chat, masking);

        var announcement = await messageService.SendAndSaveMessageAsync(
            chatId: chat.Id,
            message: announcementMessage,
            cancellationToken: cancellationToken);

        var deletePayload = new DeleteMessagePayload(
            chat.Id,
            announcement.MessageId,
            "welcome_bypass_announcement");

        await jobScheduler.ScheduleJobAsync(
            BackgroundJobNames.DeleteMessage,
            deletePayload,
            delaySeconds: ttl,
            deduplicationKey: None,
            cancellationToken);
    }

    /// <summary>
    /// Builds the trusted-bypass announcement (<c>{username}</c> → clickable
    /// <c>text_mention</c>, <c>{chat_name}</c> → text) via the shared
    /// <see cref="WelcomeMessageBuilder"/> so the production send and the admin live-preview
    /// render identically. No HTML parser is involved — no CWE-79 surface.
    /// </summary>
    private static TelegramMessage BuildBypassAnnouncementMessage(
        string template,
        UserIdentity user,
        Chat chat,
        NameMasking masking)
        => WelcomeMessageBuilder.BuildBypassTemplate(
            template,
            user,
            chat.Title ?? string.Empty,
            masking);

    public async Task HandleCallbackQueryAsync(
        CallbackQuery callbackQuery,
        CancellationToken cancellationToken)
    {
        var data = callbackQuery.Data;
        var user = callbackQuery.From;
        var message = callbackQuery.Message;

        if (message == null || string.IsNullOrEmpty(data))
        {
            logger.LogWarning("Callback query missing message or data");
            return;
        }

        var chatId = message.Chat.Id;

        // Check if this is an exam callback (handled separately)
        var isExamCallback = examFlowService.IsExamCallback(data);

        if (isExamCallback)
        {
            await HandleExamCallbackAsync(callbackQuery, data, user, message, cancellationToken);
            return;
        }

        logger.LogDebug(
            "Callback query received: {Data} from {User} in {Chat}",
            data,
            user.ToLogDebug(),
            message.Chat.ToLogDebug());

        // Use extracted parser for callback data
        var parsedCallback = WelcomeCallbackParser.ParseCallbackData(data);
        if (parsedCallback == null)
        {
            logger.LogWarning("Invalid or unrecognized callback data format: {Data}", data);
            return;
        }

        // Validate that the clicking user is the target user
        if (!WelcomeCallbackParser.ValidateCallerIsTarget(user.Id, parsedCallback.UserId))
        {
            logger.LogWarning(
                "Wrong user clicked button: {Clicker} clicked button for target user {TargetUserId}",
                user.ToLogDebug(),
                parsedCallback.UserId);

            // For DM accept, just show alert (no message in DM chat)
            if (parsedCallback.Type == WelcomeCallbackType.DmAccept)
            {
                await messageService.AnswerCallbackAsync(
                    callbackQueryId: callbackQuery.Id,
                    text: "⚠️ This button is not for you.",
                    cancellationToken: cancellationToken);
                return;
            }

            // For chat buttons, send temporary warning message
            // The clicker is by definition not the joiner, so they may never have been observed;
            // resolve by id (an unknown clicker gets an id-only identity) rather than recording
            // the callback's names, which would use up a rename without a rescan.
            var clicker = await identityService.ResolveAsync(user.Id, cancellationToken);
            await SendWrongUserWarningAsync(chatId, clicker, message.MessageId, cancellationToken);
            return;
        }

        // Route to appropriate handler based on callback type
        try
        {
            // The clicker is the joiner (validated above), observed at join; resolve by id.
            var joiner = await identityService.ResolveAsync(user.Id, cancellationToken);

            switch (parsedCallback.Type)
            {
                case WelcomeCallbackType.DmAccept:
                    await HandleDmAcceptAsync(
                        parsedCallback.ChatId!.Value,
                        joiner,
                        message.Chat.Id,
                        message.MessageId,
                        cancellationToken);
                    break;

                case WelcomeCallbackType.Accept:
                case WelcomeCallbackType.Deny:
                    // Load welcome config for chat-based callbacks
                    var config = await configService.GetEffectiveWelcomeAsync(chatId, cancellationToken)
                                 ?? WelcomeConfig.Default;

                    if (parsedCallback.Type == WelcomeCallbackType.Accept)
                    {
                        await HandleAcceptAsync(message.Chat, joiner, message.MessageId, config, cancellationToken);
                    }
                    else
                    {
                        await HandleDenyAsync(message.Chat, joiner, message.MessageId, cancellationToken);
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to handle callback {Data} for {User} in {Chat}",
                data,
                user.ToLogDebug(),
                message.Chat.ToLogDebug());
        }
    }

    private async Task SendWrongUserWarningAsync(
        long chatId,
        UserIdentity user,
        int replyToMessageId,
        CancellationToken cancellationToken)
    {
        try
        {
            var masking = await configService.GetNameMaskingAsync(chatId, cancellationToken);
            var warningMsg = await messageService.SendAndSaveMessageAsync(
                chatId: chatId,
                message: TelegramMessageBuilder.For(masking)
                    .Mention(user)
                    .Text(", ⚠️ this button is not for you. Only the mentioned user can respond.")
                    .Build(),
                replyParameters: new ReplyParameters { MessageId = replyToMessageId },
                cancellationToken: cancellationToken);

            // Delete warning after 10 seconds via Quartz.NET
            var deletePayload = new DeleteMessagePayload(
                chatId,
                warningMsg.MessageId,
                "wrong_user_warning"
            );

            await jobScheduler.ScheduleJobAsync(
                BackgroundJobNames.DeleteMessage,
                deletePayload,
                delaySeconds: 10,
                deduplicationKey: None,
                cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send warning message");
        }
    }

    private async Task HandleExamCallbackAsync(
        CallbackQuery callbackQuery,
        string data,
        User from,
        Message message,
        CancellationToken cancellationToken)
    {
        logger.LogDebug(
            "Exam callback received: {Data} from {User}",
            data,
            from.ToLogDebug());

        try
        {
            // The answerer is resolved by id: callbacks are not observed.
            var user = await identityService.ResolveAsync(from.Id, cancellationToken);

            // Parse callback and handle via ExamFlowService
            var parsed = examFlowService.ParseExamCallback(data);
            if (parsed == null)
            {
                logger.LogWarning("Failed to parse exam callback: {Data}", data);
                return;
            }

            var (sessionId, questionIndex, answerIndex) = parsed.Value;

            var result = await examFlowService.HandleMcAnswerAsync(
                sessionId,
                questionIndex,
                answerIndex,
                user,
                message,
                cancellationToken);

            if (result.ExamComplete && result.GroupChatId.HasValue)
            {
                logger.LogInformation(
                    "Exam completed for {User}: Passed={Passed}, SentToReview={SentToReview}",
                    user.ToLogInfo(),
                    result.Passed,
                    result.SentToReview);

                // Cancel welcome timeout job if exam completed
                // Use GroupChatId from result (not message.Chat.Id which is the DM chat)
                var welcomeResponse = await welcomeResponsesRepository.GetByUserAndChatAsync(
                    user.Id, result.GroupChatId.Value, cancellationToken);

                if (welcomeResponse?.TimeoutJobId != null)
                {
                    await jobScheduler.CancelJobAsync(welcomeResponse.TimeoutJobId, cancellationToken);
                    await welcomeResponsesRepository.SetTimeoutJobIdAsync(
                        welcomeResponse.Id, null, cancellationToken);
                }

                // Update welcome response based on exam result
                if (result.Passed == true)
                {
                    await welcomeResponsesRepository.UpdateResponseAsync(
                        welcomeResponse!.Id, WelcomeResponseType.Accepted, dmSent: false, dmFallback: false, cancellationToken);
                }
                else if (result.SentToReview)
                {
                    // Keep as pending - admin will decide
                    logger.LogInformation(
                        "{User} failed exam and sent to review queue",
                        user.ToLogInfo());
                }
            }

            // Answer callback to clear loading state
            await messageService.AnswerCallbackAsync(callbackQuery.Id, cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to handle exam callback {Data}", data);

            // Still clear the button's loading state.
            try
            {
                await messageService.AnswerCallbackAsync(callbackQuery.Id, cancellationToken: cancellationToken);
            }
            catch (Exception answerEx)
            {
                logger.LogDebug(answerEx, "Failed to answer exam callback {CallbackId}", callbackQuery.Id);
            }
        }
    }

    private async Task RestrictUserPermissionsAsync(
        Chat chat,
        UserIdentity user,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Use a long duration (365 days) - the welcome timeout job controls the actual timeout
            var result = await moderationService.RestrictUserAsync(
                new RestrictIntent
                {
                    User = user,
                    Executor = Actor.WelcomeFlow,
                    Reason = ReasonPendingVerification,
                    Duration = TimeSpan.FromDays(365),
                    Chat = ChatIdentity.From(chat)
                },
                cancellationToken);

            if (!result.Success)
            {
                logger.LogWarning(
                    "Failed to restrict {User} in {Chat}: {Error}",
                    user.ToLogDebug(),
                    chat.ToLogDebug(),
                    result.ErrorMessage);
            }
            else
            {
                logger.LogDebug(
                    "Restricted permissions for {User} in {Chat}",
                    user.ToLogDebug(),
                    chat.ToLogDebug());
            }
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to restrict {User} in {Chat}",
                user.ToLogDebug(),
                chat.ToLogDebug());
            throw;
        }
    }

    /// <summary>
    /// Kicks a user via the moderation orchestrator. Returns whether the kick succeeded
    /// so callers can decide whether they still own welcome-message cleanup: a successful
    /// kick means the orchestrator already deleted the message; a failed one means it didn't.
    /// </summary>
    private async Task<bool> KickUserAsync(
        Chat chat,
        UserIdentity user,
        string reason,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await moderationService.KickUserFromChatAsync(
                new KickIntent
                {
                    User = user,
                    Chat = ChatIdentity.From(chat),
                    Executor = Actor.WelcomeFlow,
                    Reason = reason
                },
                cancellationToken);

            if (!result.Success)
            {
                logger.LogWarning(
                    "Failed to kick {User} from {Chat}: {Error}",
                    user.ToLogDebug(),
                    chat.ToLogDebug(),
                    result.ErrorMessage);
            }
            else
            {
                logger.LogDebug(
                    "Kicked {User} from {Chat}",
                    user.ToLogDebug(),
                    chat.ToLogDebug());
            }

            return result.Success;
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to kick {User} from {Chat}",
                user.ToLogDebug(),
                chat.ToLogDebug());
            throw;
        }
    }

    private async Task HandleAcceptAsync(
        Chat chat,
        UserIdentity user,
        int welcomeMessageId,
        WelcomeConfig config,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation(
            "{User} accepted rules in {Chat}",
            user.ToLogInfo(),
            chat.ToLogInfo());

        // Step 1: Check if user already responded (from pending record created on join)
        var existingResponse = await welcomeResponsesRepository.GetByUserAndChatAsync(user.Id, chat.Id, cancellationToken);

        // Step 2: Cancel timeout job if it exists
        if (existingResponse?.TimeoutJobId != null)
        {
            if (await jobScheduler.CancelJobAsync(existingResponse.TimeoutJobId, cancellationToken))
            {
                // Clear the job ID since it's been cancelled
                await welcomeResponsesRepository.SetTimeoutJobIdAsync(existingResponse.Id, null, cancellationToken);
            }
        }

        // Step 3: Try to send rules via DM.
        // Always attempt this - previous DM sent via /start may have been deleted by user.
        var dmResult = await SendRulesAsync(chat, user, config, cancellationToken);

        logger.LogDebug(
            "Rules delivery for {User}: DM sent: {DmSent}, Fallback: {DmFallback}",
            user.ToLogDebug(),
            dmResult.DmSent,
            dmResult.FallbackUsed);

        // Step 4: Update or create response record (MUST happen before admission check —
        // TryAdmitUserAsync checks the welcome gate, which reads this record)
        if (existingResponse != null)
        {
            await welcomeResponsesRepository.UpdateResponseAsync(existingResponse.Id, WelcomeResponseType.Accepted, dmResult.DmSent, dmResult.FallbackUsed, cancellationToken);
        }
        else
        {
            // Create new record (shouldn't happen normally, but handle it)
            var newResponse = new WelcomeResponse(
                Id: 0,
                ChatId: chat.Id,
                UserId: user.Id,
                Username: user.Username,
                WelcomeMessageId: welcomeMessageId,
                Response: WelcomeResponseType.Accepted,
                RespondedAt: DateTimeOffset.UtcNow,
                DmSent: dmResult.DmSent,
                DmFallback: dmResult.FallbackUsed,
                CreatedAt: DateTimeOffset.UtcNow,
                TimeoutJobId: null
            );
            await welcomeResponsesRepository.InsertAsync(newResponse, cancellationToken);
        }

        // Step 5: Attempt admission via centralized gate (checks profile + welcome gates)
        var admissionResult = await admissionHandler.TryAdmitUserAsync(
            user,
            ChatIdentity.From(chat),
            Actor.WelcomeFlow,
            ReasonCompletedWelcome,
            cancellationToken);

        var durationMs = existingResponse != null
            ? (DateTimeOffset.UtcNow - existingResponse.CreatedAt).TotalMilliseconds
            : 0;

        if (admissionResult == AdmissionResult.Admitted)
        {
            await TryDeleteMessageAsync(chat.Id, welcomeMessageId, cancellationToken);
            welcomeMetrics.RecordWelcomeOutcome("admitted", durationMs);
        }
        else
        {
            // Profile gate still pending — update welcome message to show hold status
            var masking = await configService.GetNameMaskingAsync(chat.Id, cancellationToken);
            var holdMessage = TelegramMessageBuilder.For(masking)
                .Mention(user)
                .Text(" ⏳ Your profile is under admin review. Please wait...")
                .Build();
            await TryEditMessageAsync(chat.Id, welcomeMessageId, holdMessage, cancellationToken);

            logger.LogInformation(
                "{User} completed welcome in {Chat} but held for profile review",
                user.ToLogInfo(), chat.ToLogInfo());
        }
    }

    private async Task HandleDenyAsync(
        Chat chat,
        UserIdentity user,
        int welcomeMessageId,
        CancellationToken cancellationToken = default)
    {
        logger.LogInformation(
            "{User} denied rules in {Chat}",
            user.ToLogInfo(),
            chat.ToLogInfo());

        // Step 1: Cancel timeout job if it exists
        var existingResponse = await welcomeResponsesRepository.GetByUserAndChatAsync(user.Id, chat.Id, cancellationToken);
        if (existingResponse?.TimeoutJobId != null)
        {
            if (await jobScheduler.CancelJobAsync(existingResponse.TimeoutJobId, cancellationToken))
            {
                await welcomeResponsesRepository.SetTimeoutJobIdAsync(existingResponse.Id, null, cancellationToken);
            }
        }

        // Step 2: Kick user (the moderation orchestrator deletes the welcome message on a
        // successful kick). KickUserAsync logs and rethrows on failure — catch it here so a
        // throwing kick still falls through to the failure-path delete and the Step 3 response
        // update below, the same as a non-throwing failure result.
        bool kicked;
        try
        {
            kicked = await KickUserAsync(chat, user, ReasonDeniedRules, cancellationToken);
        }
        catch (Exception)
        {
            // KickUserAsync already logged the failure before rethrowing.
            kicked = false;
        }

        // Step 2b: On a failed kick — thrown or a non-throwing Failed result — the
        // orchestrator's cleanup never ran, so delete the message here. Otherwise it survives
        // with live Accept/Deny buttons while the response below is recorded as Denied,
        // letting the user self-admit by clicking Accept.
        if (!kicked)
        {
            await TryDeleteMessageAsync(chat.Id, welcomeMessageId, cancellationToken);
        }

        // Step 3: Update or create response record
        if (existingResponse != null)
        {
            await welcomeResponsesRepository.UpdateResponseAsync(existingResponse.Id, WelcomeResponseType.Denied, dmSent: false, dmFallback: false, cancellationToken);
        }
        else
        {
            var newResponse = new WelcomeResponse(
                Id: 0,
                ChatId: chat.Id,
                UserId: user.Id,
                Username: user.Username,
                WelcomeMessageId: welcomeMessageId,
                Response: WelcomeResponseType.Denied,
                RespondedAt: DateTimeOffset.UtcNow,
                DmSent: false,
                DmFallback: false,
                CreatedAt: DateTimeOffset.UtcNow,
                TimeoutJobId: null
            );
            await welcomeResponsesRepository.InsertAsync(newResponse, cancellationToken);
        }

        var durationMs = existingResponse != null
            ? (DateTimeOffset.UtcNow - existingResponse.CreatedAt).TotalMilliseconds
            : 0;
        welcomeMetrics.RecordWelcomeOutcome("denied_rules", durationMs);
    }

    private async Task HandleDmAcceptAsync(
        long groupChatId,
        UserIdentity user,
        long dmChatId,
        int buttonMessageId,
        CancellationToken cancellationToken = default)
    {
        // Fetch group chat info early for logging throughout the method
        var groupChat = await chatService.GetChatAsync(groupChatId, cancellationToken);

        logger.LogInformation(
            "{User} accepted rules via DM for {Chat}",
            user.ToLogInfo(),
            groupChat.ToLogInfo());

        // Step 1: Delete the Accept button message in DM (separate message from rules)
        try
        {
            await dmDeliveryService.DeleteDmMessageAsync(dmChatId, buttonMessageId, cancellationToken);

            logger.LogDebug(
                "Deleted DM Accept button message {MessageId} for {User}",
                buttonMessageId,
                user.ToLogDebug());
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                ex,
                "Failed to delete DM Accept button message {MessageId}",
                buttonMessageId);
            // Non-fatal - continue with acceptance flow
        }

        // Step 2: Find the welcome response record
        var welcomeResponse = await welcomeResponsesRepository.GetByUserAndChatAsync(user.Id, groupChatId, cancellationToken);

        if (welcomeResponse == null)
        {
            logger.LogWarning(
                "No welcome response found for {User} in {Chat}",
                user.ToLogDebug(),
                groupChat.ToLogDebug());

            // Send error to user in DM
            await dmDeliveryService.SendDmAsync(user, ErrorNoWelcomeRecord, cancellationToken: cancellationToken);
            return;
        }

        // Step 3: Cancel timeout job if it exists
        if (welcomeResponse.TimeoutJobId != null)
        {
            if (await jobScheduler.CancelJobAsync(welcomeResponse.TimeoutJobId, cancellationToken))
            {
                await welcomeResponsesRepository.SetTimeoutJobIdAsync(welcomeResponse.Id, null, cancellationToken);
            }
        }

        // Step 4: Update welcome response record FIRST (admission gate checks this)
        await welcomeResponsesRepository.UpdateResponseAsync(welcomeResponse.Id, WelcomeResponseType.Accepted, dmSent: true, dmFallback: false, cancellationToken);

        // Step 5: Attempt admission via centralized gate (checks profile + welcome gates)
        var admissionResult = await admissionHandler.TryAdmitUserAsync(
            user,
            ChatIdentity.From(groupChat),
            Actor.WelcomeFlow,
            ReasonCompletedWelcomeDm,
            cancellationToken);

        var durationMs = (DateTimeOffset.UtcNow - welcomeResponse.CreatedAt).TotalMilliseconds;

        if (admissionResult == AdmissionResult.Admitted)
        {
            await TryDeleteMessageAsync(groupChatId, welcomeResponse.WelcomeMessageId, cancellationToken);
            welcomeMetrics.RecordWelcomeOutcome("admitted", durationMs);
        }
        else
        {
            // Profile gate still pending — update group message and notify user in DM
            var masking = await configService.GetNameMaskingAsync(groupChatId, cancellationToken);
            var holdMessage = TelegramMessageBuilder.For(masking)
                .Mention(user)
                .Text(" ⏳ Your profile is under admin review. Please wait...")
                .Build();
            await TryEditMessageAsync(groupChatId, welcomeResponse.WelcomeMessageId, holdMessage, cancellationToken);
            await dmDeliveryService.SendDmAsync(user,
                "⏳ Your profile is under admin review. You'll be able to participate once approved.",
                cancellationToken: cancellationToken);

            logger.LogInformation(
                "{User} completed welcome DM in {Chat} but held for profile review",
                user.ToLogInfo(), groupChat.ToLogInfo());
            return; // Skip confirmation DM — sent hold notice instead
        }

        // Step 6: Send confirmation to user in DM with button to return to chat
        try
        {
            var chatName = groupChat.Title ?? "the chat";

            // Build deep link to navigate to chat using extracted builder
            var chatDeepLink = WelcomeDeepLinkBuilder.BuildPublicChatLink(groupChat.Username);

            // For private chats (no username), try to get invite link
            if (chatDeepLink == null)
            {
                chatDeepLink = await chatService.GetInviteLinkAsync(ChatIdentity.From(groupChat), cancellationToken);

                if (chatDeepLink != null)
                {
                    logger.LogDebug("Using invite link for private {Chat}: {Link}", groupChat.ToLogDebug(), chatDeepLink);
                }
                else
                {
                    logger.LogWarning("Could not get invite link for private {Chat}", groupChat.ToLogDebug());
                }
            }
            else
            {
                logger.LogDebug("Using public chat link for {Chat}: {Link}", groupChat.ToLogDebug(), chatDeepLink);
            }

            // Build keyboard and confirmation message using extracted builders
            InlineKeyboardMarkup? keyboard = null;
            if (chatDeepLink != null)
            {
                keyboard = WelcomeKeyboardBuilder.BuildReturnToChatKeyboard(chatName, chatDeepLink);

                logger.LogDebug(
                    "Sent confirmation with chat deep link to {User}: {DeepLink}",
                    user.ToLogDebug(),
                    chatDeepLink);
            }

            var confirmationText = WelcomeMessageBuilder.FormatDmAcceptanceConfirmation(chatName);
            await dmDeliveryService.SendDmAsync(user, confirmationText, cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to send confirmation to {User}", user.ToLogDebug());
        }

        // Note: Timeout job will automatically skip when it sees response != "pending"
        // No need to explicitly cancel - Quartz.NET job checks database state first
    }

    private async Task<DmDeliveryResult> SendRulesAsync(
        Chat chat,
        UserIdentity user,
        WelcomeConfig config,
        CancellationToken cancellationToken = default)
    {
        var chatName = chat.Title ?? "this chat";

        // Use extracted builder for rules confirmation message (includes footer).
        var dmMessage = WelcomeMessageBuilder.FormatRulesConfirmation(
            config, user, chatName, NameMasking.Off); // DM: never masked

        // No chat fallback: a blocked DM must not spill the rules into the group as a
        // message addressed to a user who may already be banned or held for review.
        var result = await dmDeliveryService.SendDmAsync(
            user: user,
            message: dmMessage,
            cancellationToken: cancellationToken);

        if (result.Failed)
        {
            logger.LogWarning(
                "Could not deliver welcome rules to {User} for {Chat}: {Error}",
                user.ToLogDebug(),
                chat.ToLogDebug(),
                result.ErrorMessage);
        }

        logger.LogDebug(
            "Rules sent to {User}: DmSent={DmSent}, FallbackUsed={FallbackUsed}",
            user.ToLogDebug(),
            result.DmSent,
            result.FallbackUsed);

        return result;
    }

    private async Task HandleUserLeftAsync(Chat chat, User user, CancellationToken cancellationToken = default)
    {
        welcomeMetrics.RecordUserLeft();
        chatMetrics.RecordUserLeave();

        logger.LogDebug(
            "{User} left {Chat}, recording welcome response if pending",
            user.ToLogDebug(),
            chat.ToLogDebug());

        try
        {
            // Cancel any active exam session. The leaver is resolved by id: a leave is not an
            // observation of the user's names.
            var leaver = await identityService.ResolveAsync(user.Id, cancellationToken);
            if (await examFlowService.HasActiveSessionAsync(ChatIdentity.From(chat), leaver, cancellationToken))
            {
                await examFlowService.CancelSessionAsync(ChatIdentity.From(chat), leaver, cancellationToken);
                logger.LogDebug(
                    "Cancelled exam session for {User} who left {Chat}",
                    user.ToLogDebug(),
                    chat.ToLogDebug());
            }

            // Find any pending welcome response for this user
            var response = await welcomeResponsesRepository.GetByUserAndChatAsync(user.Id, chat.Id, cancellationToken);

            if (response == null || response.Response != WelcomeResponseType.Pending)
            {
                logger.LogDebug(
                    "No pending welcome response found for {User} in {Chat}",
                    user.ToLogDebug(),
                    chat.ToLogDebug());
                return;
            }

            // Cancel timeout job if it exists
            if (response.TimeoutJobId != null)
            {
                if (await jobScheduler.CancelJobAsync(response.TimeoutJobId, cancellationToken))
                {
                    await welcomeResponsesRepository.SetTimeoutJobIdAsync(response.Id, null, cancellationToken);
                }
            }

            // Mark as left
            await welcomeResponsesRepository.UpdateResponseAsync(response.Id, WelcomeResponseType.Left, dmSent: false, dmFallback: false, cancellationToken);

            logger.LogDebug(
                "Recorded welcome response 'left' for {User} in {Chat}",
                user.ToLogDebug(),
                chat.ToLogDebug());
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex,
                "Failed to handle user left for {User} in {Chat}",
                user.ToLogDebug(),
                chat.ToLogDebug());
        }
    }
}
