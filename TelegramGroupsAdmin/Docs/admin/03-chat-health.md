# Chat Health Monitoring

TGA automatically monitors whether your bot is working correctly in each of your Telegram groups. You can see the health status at a glance on the **Chat Management** page.

## What the Colors Mean

Each group shows a color-coded health indicator:

| Color | Status | What It Means |
|-------|--------|---------------|
| Green | Healthy | Everything is working — your bot has all the permissions it needs |
| Yellow | Warning | Something needs attention — the bot is missing a permission or can't perform an action |
| Red | Error | The bot cannot reach this group — it may have been removed or kicked |
| Gray | Unknown | The group hasn't been checked yet (happens briefly after TGA starts up) |

Click **View Details** on any group to see the complete health report, including which specific checks passed or failed and when the last successful check occurred.

## What Gets Checked

TGA runs these checks on each group every 30 minutes:

| Check | Why It Matters |
|-------|---------------|
| **Bot is reachable** | Can the bot connect to the group at all? If the bot was removed or the group was deleted, this fails. |
| **Bot is an admin** | The bot needs admin status to moderate messages and manage users. |
| **Can delete messages** | Required for removing spam and cleaning up after bans. |
| **Can ban users** | Required for auto-ban and manual moderation actions. |
| **Can promote members** | Required for managing user permissions during welcome exam and profile scan gates. |
| **Invite link is valid** | TGA checks that the group's invite link is accessible for user verification features. |

## Active and Inactive Groups

A group is **active** when the bot is an admin there, and **inactive** when it is not. Each health check writes down what Telegram said:

| What Telegram says | Result |
|---|---|
| The bot is an admin | The group is active |
| The bot is a plain member, was removed, or the group no longer exists | The group is inactive |
| No answer (timeout, network problem, Telegram outage, rate limit) | Nothing changes |

A network problem or a Telegram outage never marks a group inactive. Only a definite answer from Telegram changes the flag.

**What inactive means:**
- TGA stops running spam detection on new messages in that group
- The group appears dimmed on the Chat Management page
- Health checks keep running on the normal schedule
- Owners are notified with the line "Spam detection is off for this chat"

**How to reactivate:**
1. Fix the underlying issue (re-add the bot to the group, restore admin permissions)
2. Wait for the next health check, or trigger a manual one from **Chat Management**
3. As soon as a check finds the bot is an admin, TGA marks the group active and notifies owners that detection is back on

## Health-Gated Moderation

TGA will not moderate a group it cannot confirm is healthy. This is a safety feature:

- If health status is Unknown (e.g., right after TGA restarts), moderation pauses for that group until the first health check completes
- This prevents TGA from attempting actions it might not have permission to perform
- Moderation resumes automatically once the health check confirms the bot has the right permissions

## Running a Manual Health Check

You don't need to wait for the automatic 30-minute cycle. To check a group immediately:

1. Navigate to **Chat Management** in the sidebar
2. Find the group you want to check
3. Click the **refresh** button in the actions column
4. The health status updates within a few seconds

This is useful after making permission changes in Telegram to verify TGA has picked them up.

## Related

- **[Chat Management](02-chat-management.md)** — Managing your groups, adding new chats, per-chat configuration
- **[Settings → System → Background Jobs](04-settings-reference.md)** — Adjust the health check schedule
