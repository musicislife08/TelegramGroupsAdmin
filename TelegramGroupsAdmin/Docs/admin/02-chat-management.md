# Chat Management - Managing Telegram Groups

Chat Management allows you to monitor, configure, and troubleshoot the Telegram groups your bot is managing. View health status, configure per-chat settings, and manage the welcome system.

**Access**: Chat Management (GlobalAdmin/Owner only)

## Page Overview

The Chat Management page displays all monitored Telegram chats in a table format:

**Table columns**:
- **Chat Name** - Telegram group name
- **Health Status** - Bot health indicator (✓⚠️✗)
- **Member Count** - Number of group members
- **Last Activity** - When last message was received
- **Bot Status** - Connected, Disconnected, Error
- **Actions** - Configure, View Details

[Screenshot: Chat Management table with multiple chats]

---

## Chat Health Status

Each chat displays a health indicator showing bot status:

### ✓ Healthy (Green)

**All checks passed**:
- ✓ Bot is connected and polling
- ✓ Bot has admin permissions
- ✓ Bot can send messages
- ✓ Bot can delete messages
- ✓ Bot can ban users
- ✓ Invite link is valid

**Action**: None needed, bot functioning normally

---

### ⚠️ Warning (Yellow)

**Some issues detected**:
- Bot connected but missing some permissions
- Invite link expired or invalid
- Polling delays
- Intermittent connection issues

**Action**: Review warnings and resolve issues

**Common warnings**:
- "Bot cannot delete messages" → Grant Delete Messages permission
- "Invite link expired" → Generate new link in Telegram
- "Polling delay detected" → Check network/server load

---

### ✗ Unhealthy (Red)

**Critical issues**:
- Bot not connected to chat
- Bot not an admin in group
- Bot token invalid
- Chat ID mismatch

**Action**: Immediate attention required, bot not functioning

**Common errors**:
- "Bot not found in chat" → Add bot back to group
- "Bot not admin" → Promote bot to admin with required permissions
- "Authentication failed" → Verify bot token in Settings → Telegram → Bot Configuration → General

[Screenshot: Health status indicators with details]

---

## Bot Permissions Required

For the bot to function properly, it needs these Telegram admin permissions:

### Essential Permissions

**Delete Messages** ✓
- Required to remove spam
- Without this, messages stay even after ban

**Ban Users** ✓
- Required to ban spammers
- Without this, users can return after being removed

**Invite Users via Link** ✓
- Required for welcome system
- Needed to generate invite links

### Recommended Permissions

**Pin Messages** (optional)
- Useful for pinning announcements
- Not required for spam detection

**Manage Topics** (optional)
- For groups with topics/forums
- Not required for basic groups

**Add Administrators** ❌
- Not recommended for security
- Bot doesn't need this

[Screenshot: Telegram bot permissions screen]

---

## Per-Chat vs. Global Configuration

TelegramGroupsAdmin supports **per-chat configuration overrides**:

### Global Configuration (Default)

**Applied to**: All chats

**Settings**:
- Detection algorithm enables/disables
- Thresholds (auto-ban, review queue)
- URL filtering rules
- Stop words library

**Use when**: You want consistent rules across all groups

---

### Per-Chat Configuration (Override)

**Applied to**: Specific chat only

**Can override**:
- Detection algorithms (enable/disable per chat)
- Thresholds (stricter/lenient per chat)
- Welcome system settings (per chat)
- Join security checks (CAS, impersonation detection, profile scanning per chat)
- Service message deletion (per chat)
- Ban celebration (per chat)
- Kick escalation (per chat)

**Cannot override** (global only):
- Stop words library
- URL blocklists
- File scanning rules
- API keys (OpenAI, VirusTotal, etc.)

**Use when**: Different groups have different needs

**Example**:
```
Chat A (Crypto): Allows "moon" and "lambo", moderate thresholds
Chat B (Professional): Strict thresholds, blocks all crypto terms
```

[Screenshot: Per-chat configuration dialog]

---

## Configuring a Chat

### How to Configure

1. Navigate to **Chat Management** page
2. Find the chat in the table
3. Click **Configure** button
4. Configure settings tabs appear

### Configuration Tabs

#### Health & Status Tab

**Bot health and permissions overview**:
- Overall health status (Healthy / Warning / Error)
- Bot permissions checklist (admin, delete messages, ban users, invite users)
- Warnings list for issues requiring attention
- Cached invite link management (view, clear to force refresh)

#### Spam Detection Tab

**Per-chat content detection configuration**:
- **Configuration Mode** - Choose between Global Configuration or Custom Configuration for this chat
- When "Use Custom Configuration" is selected, the full detection overview appears with all 14 detection algorithms
- **Auto-Ban Threshold** - Override global threshold (default: 4.0 points)
- **Review Queue Threshold** - Override global threshold (default: 2.5 points)
- Enable/disable individual algorithms per chat
- Configure per-algorithm settings (thresholds, sensitivity)

Scoring uses additive points: each algorithm returns 0.0-5.0 points, scores are summed across all enabled algorithms.

**Example**:
```
Global: 4.0 auto-ban, 2.5 review
Chat A Override: 4.5 auto-ban, 3.0 review (more lenient)
Chat B: Use Global (no override)
```

[Screenshot: Spam Detection tab with custom configuration enabled]

#### Welcome System Tab

**Per-chat welcome configuration** (explained in detail below)

#### Service Messages Tab

**Per-chat service message deletion**:
- Configure which Telegram service messages (join/leave notifications, pinned messages, etc.) are automatically deleted
- Choose Global or Custom Configuration per chat

#### Ban Celebration Tab

**Per-chat ban celebration configuration**:
- Enable/disable celebratory GIF + caption posting when spammers are banned
- Configure triggers: auto-ban (spam detection) and/or manual ban (admin `/ban` command)
- Option to send celebration to banned user via DM
- GIFs and captions are selected randomly from the global library managed in **Settings → Moderation → Ban Celebration**

See **[Ban Celebration](../features/09-ban-celebration.md)** for full details.

[Screenshot: Ban Celebration tab with triggers configured]

#### Admins Tab

**Chat admin information**:
- List of all cached Telegram admins for this chat
- Username, Telegram ID, role (Creator/Admin), and active status
- Web app user linkage status (shows linked email if account is connected)

---

## Welcome System (Per-Chat)

The Welcome System greets new members, verifies they are human, and runs security checks on join.

### Welcome System Settings

Navigate to Chat Management → Configure → Welcome System tab:

**Enable Welcome** ✓/✗
- Toggle welcome messages on/off for this chat

**Welcome Mode** (three options):
- **DM Welcome** - Rules sent privately via bot DM. Clean group chat, forces users to interact with bot privately. Shows a "Read Rules" button in chat.
- **Chat Accept/Deny** - Rules shown in group with Accept/Deny buttons. Faster onboarding, rules visible to all.
- **Entrance Exam** - User must pass a quiz to join. Strongest protection against spam. Multiple choice questions and/or AI-evaluated open-ended response.

**Welcome Message**
- Custom message sent to new members
- Plain text — Markdown and HTML markup are not interpreted; what you type is what members see
- Variables: `{username}`, `{chat_name}`, `{timeout}` (`{username}` renders as a clickable mention of the new member; an unrecognized placeholder is left as-is so typos are visible)
- Live preview shows how the message will appear

**DM Chat Teaser** (DM Welcome and Entrance Exam modes only)
- Short message shown in group chat when user joins
- Prompts user to click button to open DM

**Timeout (seconds)**
- How long to wait for response before auto-kicking (10-300 seconds)
- Default: 60 seconds

**Max Kicks Before Auto-Ban**
- After this many kicks (all-time, across all chats), the next kick escalates to a permanent ban
- Set to 0 to disable kick escalation
- See **[Kick Escalation](../features/07-kick-escalation.md)** for full details

**Button Customization**
- Accept button text, Deny button text, DM button text

**Auto-admit Trusted Users** (expandable panel)
- When enabled, users already marked as **trusted** (via `/trust` or auto-trust) skip the welcome flow and all Security on Join checks for this chat
- Linked web administrators (Owner, GlobalAdmin) and Telegram admins of any managed chat **always** bypass the welcome flow, whether or not this toggle is on
- Every bypass posts an auto-deleting announcement in the chat so other admins can see who was auto-admitted, and writes a Welcome Bypass entry to the [Audit Log](../features/17-audit-log.md)
- **Template (admin)** and **Template (trusted)** - Separate announcement text for the two bypass reasons. Variables: `{username}`, `{chat_name}`. Leave a template blank to silence announcements for that reason. A live preview appears under each template.
- **Auto-delete after (seconds)** - How long the announcement stays in the chat before it is removed (10-300 seconds, default 30)
- Default: off

[Screenshot: Welcome System configuration with mode selection]

---

### Join Security (Per-Chat)

Security checks run for **all new members regardless of whether the welcome system is enabled**. Users are muted during verification. Configure under Chat Management → Configure → Welcome System tab → Security on Join section. Checks run in this order: Username Blacklist → CAS → Impersonation Detection → Profile Scanning. Trusted users skip all of them.

#### Username Blacklist

- Auto-bans users whose **display name** exactly matches a blacklisted entry on join (case-insensitive). Useful for persistent bot accounts that rejoin under the same name.
- Enable/disable per chat; the list of names itself is shared across all chats
- Manage entries in the **Blacklisted Display Names** table inside the panel: click **Add** and enter the exact display name plus optional notes (the reason for blacklisting). Entries can be disabled without deleting them.
- Every add, remove, enable/disable, and notes change is recorded in the [Audit Log](../features/17-audit-log.md); bans triggered by a match show **Username Blacklist** as the actor
- Trusted users are never checked against the blacklist

#### CAS (Combot Anti-Spam)

- Automatically bans users listed in the Combot Anti-Spam database (known spammers)
- Requires a Combot API key, set once in the global welcome settings (not per chat)
- Configurable API URL, timeout, and user agent
- Enable/disable per chat

#### Impersonation Detection

- Detects users trying to impersonate chat admins by comparing names and profile photos
- Auto-bans high-confidence matches (score >= 100), flags medium-confidence matches for review (score 50-99), on a 0-100 scale
- Enable/disable per chat

#### Profile Scanning (User API)

AI-powered profile scanning that analyzes user profiles via the Telegram User API on join.

**How to configure**:
1. Navigate to Chat Management → Configure → Welcome System tab
2. Expand **Security on Join → Profile Scan**
3. Toggle **Enabled** on/off
4. Set thresholds:
   - **Auto-Ban Threshold** - Score at which users are auto-banned (default: 4.0, range 1.0-5.0)
   - **Admin Notify Threshold** - Score at which admins are notified for review (default: 2.0, range 0.5-5.0)
   - **Name-Only Ban Threshold** - A scan that could only read the name auto-bans at this score; below it, scores at or above the notify threshold go to review (default: 4.5, range 1.0–5.0, must be at least the notify threshold)
5. Toggle scan triggers:
   - **Scan on join** - Scan when a user joins the chat. Runs only for new, never-scanned or renamed users
   - **Scan on profile change** - Re-scan when user's name or username changes
   - **Scan on first message** - Scan a never-scanned or renamed user when they post their first message. Covers members who joined before the bot was added to the chat, and accounts that arrive without a join event (for example, people commenting on channel posts in a linked discussion group). Default: off.
6. Choose whether flagged names are masked:
   - **Mask flagged names** - When a profile scan flags a banned user's display name or @username, what the bot posts in this chat, and this chat's ban celebration DMs, show `[name removed: explicit]` or `[name removed: spam]` instead of the name, only while the user is banned. A name held for review is shown until an admin decides; an unban shows it again. Admin DMs and alerts, and a user's own welcome, exam and `/start` DMs, always show the real name, as do the web UI, email and push notifications. This chat's value overrides the global value, which you can change in **Settings → Telegram → Bot Configuration → Welcome System**; the built-in default is on. While the user is banned it applies even when this chat does not scan profiles, because a flag belongs to the account. The labels are fixed.

**What it detects**:
- Spam signals in bios and about sections
- Suspicious personal channels
- Pinned stories with spam content
- Explicit display names or usernames
- Full profile scans need an active User API session; without one, name-only scans still run on new joiners, first messages and renames

See **[Profile Scanning](../features/08-profile-scanning.md)** for full details.

[Screenshot: Profile Scan configuration with thresholds]

---

### Example Welcome Configurations

**Example 1: Chat Accept/Deny (Simple)**
```
Mode: Chat Accept/Deny
Welcome Message: "Welcome {username} to {chat_name}! Please read and accept our rules within {timeout}."
Timeout: 60 seconds
Max Kicks Before Ban: 3
```

**Example 2: DM Welcome (Private Rules)**
```
Mode: DM Welcome
DM Teaser: "Welcome {username}! Click the button below to read the {chat_name} guidelines."
Main Message: "Welcome to our community! Here are our rules..."
Timeout: 120 seconds
```

**Example 3: Entrance Exam (High Security)**
```
Mode: Entrance Exam
DM Teaser: "Welcome! Click below to take the entrance exam."
Rules: "Read these guidelines carefully before answering..."
Exam: Multiple choice + open-ended AI-evaluated question
Timeout: 300 seconds
Max Kicks Before Ban: 2
```

---

## Monitoring Chat Health

### Health Checks

TelegramGroupsAdmin runs health checks every **30 minutes**:

**Checks performed**:
1. **Bot connection** - Is bot polling for messages?
2. **Admin status** - Is bot still an admin in the chat?
3. **Permissions** - Does bot have required permissions?
4. **Message sending** - Can bot send messages?
5. **Message deletion** - Can bot delete messages?
6. **Invite link** - Is the invite link valid?

**Results**:
- All pass → ✓ Healthy
- Some fail → ⚠️ Warning
- Critical fail → ✗ Unhealthy

### Health Details

Click **View Details** on any chat to see:
- Complete health check results
- Last successful check timestamp
- Error messages (if any)
- Bot permissions list
- Invite link status

[Screenshot: Chat health details panel]

For a complete guide to health statuses, checks, active and inactive groups, and troubleshooting, see **[Chat Health Monitoring](03-chat-health.md)**.

---

## Managing Chat Admins

TelegramGroupsAdmin automatically syncs chat admins from Telegram:

### Admin Synchronization

**Automatic sync**:
- Runs as part of the health check job, every 30 minutes (there's no separate admin-sync schedule)
- Fetches current admin list from Telegram
- Updates chat_admins table
- Affects which web users can see this chat

**How it works**:
1. Bot calls Telegram API: `getChatAdministrators`
2. Gets list of user IDs with admin status
3. Compares to database
4. Adds new admins, removes demoted admins

### Viewing Chat Admins

In Chat Management → View Details:
- **Admins List** - All current Telegram admins
- **Username** - Telegram username
- **Status** - Admin or Owner
- **Permissions** - What they can do

**Web admin access**:
- Web users with Admin permission level
- Can ONLY see chats they're Telegram admin in
- Chat admins table controls this

---

## Troubleshooting

### Bot not receiving messages

**Symptoms**:
- Last Activity shows old timestamp
- No new messages in Messages page
- Health status shows error

**Solutions**:
1. **Check bot is still in chat**:
   - Open Telegram
   - Verify bot appears in members list
2. **Check Privacy Mode**:
   - Message @BotFather
   - Send `/mybots`
   - Select your bot
   - Bot Settings → Group Privacy → **OFF**
3. **Check bot token**:
   - Navigate to **Settings → Telegram → Bot Configuration → General**
   - Verify the bot token is correct
4. **Restart bot**:
   - Restart application
   - Bot will reconnect and start polling

---

### Bot can't delete spam

**Symptoms**:
- Spam detected but message stays
- Health shows "Cannot delete messages" warning

**Solutions**:
1. **Grant Delete Messages permission**:
   - Open Telegram
   - Chat Info → Administrators
   - Click bot → Edit permissions
   - Enable **Delete Messages**
2. **Verify bot is admin**:
   - Bot must be administrator, not just member
3. **Check message age**:
   - Telegram API limits: Can only delete messages <48 hours old

---

### Welcome system not working

**Symptoms**:
- New members join but no welcome message
- Challenge not appearing

**Solutions**:
1. **Check Welcome System enabled**:
   - Chat Management → Configure → Welcome System
   - Toggle should be ON
2. **Check bot can send messages**:
   - Health check shows "Can send messages" ✓
   - Grant permission if missing
3. **Check invite link valid**:
   - Health check shows invite link status
   - Regenerate in Telegram if expired
4. **Check Quartz.NET jobs running**:
   - Settings → Background Jobs
   - WelcomeTimeoutJob should be active

---

### Health checks failing intermittently

**Symptoms**:
- Health flips between ✓ and ⚠️
- No consistent error

**Solutions**:
1. **Check network connection**:
   - Server may have intermittent connectivity
   - Check firewall rules
2. **Check Telegram API status**:
   - Visit https://telegram.org/status
   - API may be experiencing issues
3. **Check server load**:
   - High CPU/memory may delay health checks
   - Optimize or upgrade server
4. **Check health check schedule**:
   - Settings → Background Jobs
   - Health check interval is configurable via the background jobs dashboard

---

## Chat Name Updates

TelegramGroupsAdmin automatically updates chat names:

**When updated**:
- Bot receives `ChatTitleChanged` event from Telegram
- Name updated immediately in database
- Reflected in Chat Management table and Messages sidebar

**Manual update** (if needed):
- Not currently exposed in UI
- Restarting application will refresh all chat names

---

## Removing a Chat

To stop monitoring a chat:

**Option 1: Remove bot from Telegram**:
1. Open Telegram
2. Go to chat
3. Remove bot from members
4. Bot will detect removal and stop polling
5. Chat remains in database but shows "Disconnected"

**Option 2: Database cleanup**:
- Chat data is preserved in the database after bot removal
- Chat shows as "Disconnected" in the Chat Management table
- Data retention is managed by the automatic cleanup background job (configurable in Settings → Background Jobs)

---

## Analytics Per Chat

View analytics for specific chats:

1. Navigate to **Analytics** page
2. Use **Chat Filter** dropdown
3. Select specific chat or "All Chats"

**Metrics shown**:
- Spam detection rate for this chat
- Message volume over time
- False positive rate (if marking as ham)
- Most active users
- Most common spam patterns

[Screenshot: Analytics filtered to single chat]

---

## Related Documentation

- **[First Configuration](../getting-started/02-first-configuration.md)** - Initial bot setup
- **[Messages Tab](../features/01-messages.md)** - Browsing chat messages
- **[Spam Detection](../features/03-spam-detection.md)** - Content detection algorithms
- **[Profile Scanning](../features/08-profile-scanning.md)** - AI-powered join security
- **[Kick Escalation](../features/07-kick-escalation.md)** - Exponential backoff on kicks
- **[Ban Celebration](../features/09-ban-celebration.md)** - GIF + caption on ban

---

**Final step: Secure your account** → Continue to **[Profile & Security](../user/01-profile-security.md)**!
