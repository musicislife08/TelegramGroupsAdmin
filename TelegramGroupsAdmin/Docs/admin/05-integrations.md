# External Integrations

TGA connects to several external services to provide its detection and moderation capabilities. This page explains what each service does for you, whether you need to set it up, and what happens if it's unavailable.

## AI Provider (OpenAI, Azure OpenAI, Anthropic, OpenRouter, or OpenAI-compatible)

**What it does for you:** Powers the AI Veto system (reduces false positives by 80-90%), image spam detection, video spam detection, message translation, profile scanning, and the AI Prompt Builder for custom detection rules.

**Supported providers:**

| Provider | Notes |
|----------|-------|
| **OpenAI** | api.openai.com; API key from platform.openai.com |
| **Azure OpenAI Service** | Your Azure endpoint plus a deployment name per feature |
| **Anthropic (Claude)** | api.anthropic.com; API key from console.anthropic.com |
| **OpenRouter** | Aggregator for many models behind one key (openrouter.ai) |
| **OpenAI-compatible** | Any server that speaks the OpenAI API — Ollama, LM Studio, vLLM, etc. Enter the local endpoint URL; an API key is optional |

**Do you need to configure it?** Optional but recommended. Setup is two steps:

1. **Settings** -> **System** -> **AI Providers** — add a **connection**: pick the provider type, give it a connection ID, and enter the API key or endpoint. You can add several connections (for example, a cloud provider and a local one).
2. **Settings** -> **Content Detection** -> **AI Integration** — for each AI feature (Spam Detection, Translation, Image Analysis, Video Analysis, Profile Scan, Prompt Builder), choose which connection to use and the model. Features with no connection assigned stay off.

**What happens if it's unavailable:** AI-powered checks are skipped — TGA falls back to its rule-based and ML detection checks. No messages are missed, but you lose the AI layer's accuracy boost.

**Cost:** Approximately $0.002 per message reviewed. The AI only runs on borderline cases, not every message.

## VirusTotal

**What it does for you:** Scans files shared in your groups against 70+ antivirus engines in the cloud. Catches malware, ransomware, and other threats that local scanning might miss.

**Do you need to configure it?** Optional. Get a free API key from [virustotal.com](https://www.virustotal.com) and enter it in **Settings** -> **System** -> **VirusTotal**.

**Free tier limits:** 500 lookups per day, 4 per minute. TGA optimizes usage by checking file hashes first (cached for 24 hours) — if someone shares the same file twice, it only counts as one lookup.

**What happens if it's unavailable:** File scanning falls back to ClamAV only (local scanning). If neither is configured, file scanning is disabled entirely.

## ClamAV

**What it does for you:** Scans files locally on your server for malware. This is the first line of defense — fast and free, with no API limits.

**Do you need to configure it?** Only if you run ClamAV alongside TGA (e.g., in a Docker sidecar). Configure the connection in **Settings** -> **System** -> **ClamAV**.

**How it works with VirusTotal:** ClamAV runs first (Tier 1, local). If ClamAV doesn't flag the file, VirusTotal checks it in the cloud (Tier 2). If either flags it, the file is treated as malicious.

**What happens if it's unavailable:** File scanning relies on VirusTotal only, or is disabled if neither is configured.

## CAS (Combot Anti-Spam)

**What it does for you:** Checks every new user who joins your groups against the [CAS global spam database](https://cas.chat). This catches known spammers the moment they join, before they can send a single message.

**Do you need to configure it?** Yes — CAS requires a Combot API key. Get one at [cas.chat/api](https://cas.chat/api), then save it in **Settings** -> **Welcome** -> **Security on Join** -> **CAS**. The key is stored encrypted and applies to every group. While CAS is enabled with no key saved, the check is skipped and the CAS panel shows a warning.

**What happens if it's unavailable:** The CAS check is skipped for that join event. TGA still evaluates the user through its other detection checks. CAS uses a fail-open design — a temporary outage won't block legitimate users from joining.

## Block List Project

**What it does for you:** Provides a database of 540,000+ known malicious domains across categories: Phishing, Scam, Malware, Ransomware, Fraud, Abuse, Piracy, Ads, Tracking, and Redirect. When someone posts a URL from one of these domains, TGA flags it.

**Do you need to configure it?** Choose which categories to enable in **Settings** -> **Content Detection** -> **URL Filtering**. Recommended categories:
- **Essential** (low false-positive risk): Phishing, Scam, Malware, Ransomware
- **Moderate** (some false positives): Fraud, Abuse
- **Aggressive** (higher false positives): Piracy, Ads, Tracking, Redirect

**Updates:** TGA automatically syncs the latest blocklist data weekly (Sunday at 3 AM by default). You can trigger a manual sync from **Settings** -> **System** -> **Background Jobs**.

**What happens if it's unavailable:** The last downloaded blocklist data continues to work. URL filtering only loses coverage if the blocklist hasn't been updated in a very long time.

## WTelegram User API

**What it does for you:** Connects to Telegram as a real user account (yours), unlocking features that the Bot API cannot provide:
- **[Profile Scanning](../features/08-profile-scanning.md)** — Inspect full user profiles (bio, photos, linked channels) when someone joins
- **[Send As Admin](../features/10-send-as-admin.md)** — Send messages as your personal Telegram account instead of the bot
- **[Per-User Messages](../features/11-per-user-messages.md)** — Resolve full user details for cross-chat history

**Do you need to configure it?** Optional but unlocks significant capabilities. An Owner enters the API credentials in **Settings** -> **Telegram** -> **User API**. Each admin then connects their own account from their **Profile** page (**Telegram User API** section) with their Telegram phone number and the verification code Telegram sends.

**Session management:** Your Telegram session is stored securely in the database and persists across TGA restarts. You only need to authenticate once unless you log out or your session expires. Treat this session like a password — it grants full access to the linked Telegram account.

**What happens if it's unavailable:** Features that require the User API (profile scanning, send-as-admin) are disabled. The bot continues to work normally for all other detection and moderation tasks.
