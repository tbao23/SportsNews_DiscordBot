# Sports News Discord Bot

## Architecture

One long-running process (Worker Service) — required because slash commands and reaction
roles both need a live gateway connection, which Task Scheduler running a script once a
day can't provide.

```
Program.cs
├─ SportsNewsWorker (BackgroundService)
│    ├─ owns the Discord gateway connection (Discord.Net)
│    ├─ on Ready: runs GuildSetupService (creates channels/roles/role-message if missing)
│    ├─ registers the /sportsnews slash command
│    ├─ runs an internal daily timer
│    └─ resolves ReactionRoleHandler (so it subscribes to reaction events)
│
├─ GuildSetupService  <-- idempotent: finds-or-creates everything, safe to rerun on restart
│    ├─ per sport: role + text channel (grouped under a category)
│    └─ one pinned message with all 6 emoji reactions
│
├─ ReactionRoleHandler  <-- listens for reactions on that one message, adds/removes roles
│
├─ SportsNewsPipeline  <-- single source of truth, called by BOTH the timer and the slash command
│    ├─ RssNewsService          (fetch: per-sport RSS feeds, deterministic, no LLM)
│    └─ GeminiSummarizationService  (summarize: one Gemini API call per article)
│
└─ SportsNewsModule (slash command: /sportsnews [sport])
```

No agent framework (MAF) here — this is a fixed sequence (fetch → summarize → format →
post) with no branching decisions for a model to make. Gemini only ever does one thing:
"summarize this text." Summarization calls out to the Gemini API rather than a local
model, which is what makes this portable to a plain Linux VM (no local model runtime or
GPU/CPU inference dependency required).

## What gets created automatically

On first connect, for each of the 6 configured sports:
- A role (e.g. "NFL Fan")
- A text channel (e.g. #nfl), grouped under a "Sports News" category
- One shared #sports-roles channel with a single pinned message — react with a sport's
  emoji to get that role (and unreact to remove it)

Re-running the bot won't duplicate any of this — it matches existing channels/roles by
name and the pinned message by a marker in its embed footer.

## Required bot permissions

When generating the OAuth2 invite URL, the bot needs:
- **Manage Roles** — to create the 6 sport roles
- **Manage Channels** — to create the 6 sport channels + category + roles channel
- **Send Messages**, **Embed Links** — to post news and the role-select message
- **Add Reactions** — to seed the initial reactions on the role-select message

**Important gotcha:** after inviting the bot, go to Server Settings → Roles and drag the
bot's own role **above** all 6 sport roles it creates. If the bot's role sits below a role
it's trying to assign, Discord silently rejects the assignment — no error shown to the
user, just nothing happens. Check this after first run.

Gateway intents needed: `Guilds` and `GuildMessageReactions` — both non-privileged, no
toggling required in the Discord Developer Portal.

## Setup

1. **NuGet packages** — versions in the `.csproj` are verified against the live NuGet
   registry and, for Discord.Net/Gemini, exercised against the real services. `dotnet
   restore` should just work.

2. **Discord bot & token**
   - Create an application at https://discord.com/developers/applications
   - Bot tab → reset token, copy it
   - OAuth2 → URL Generator → scope `bot` + `applications.commands`; permissions as
     listed above → use the generated URL to invite it to your server
   - **Don't put the token in `appsettings.json`.** Use user secrets (dev) or an
     environment variable (production — see below):
     ```
     dotnet user-secrets set "Discord:BotToken" "your-token-here"
     dotnet user-secrets set "Discord:GuildId" "your-server-id"
     ```

3. **Gemini API key** — `GeminiSummarizationService` calls the Gemini API's
   `generateContent` endpoint directly over HTTP (verified live, no SDK). Get a key at
   https://aistudio.google.com/apikey, then:
     ```
     dotnet user-secrets set "Gemini:ApiKey" "your-key-here"
     ```
   `Gemini:Model` in `appsettings.json` defaults to `gemini-3.1-flash-lite` — chosen for
   its daily/per-minute rate limits (500 RPD / 15 RPM on the free tier at time of
   writing) being generous enough for this workload (up to ~30 summarization calls per
   run across 6 sports) versus e.g. `gemini-2.5-flash`'s 20 RPD. Check your own quota at
   https://aistudio.google.com/usage if you change models.

4. **RSS feed URLs** — verified live against the actual feeds (including running them
   through `RssNewsService`'s real parsing code, not just checking they return XML).
   `WWE.com`'s feed is dead (404). **ESPN's feeds are also unusable** — as of Aug 2026
   ESPN put every RSS endpoint (`espn.com/espn/rss/...`) behind AWS WAF bot-detection
   that returns an empty `202` with `x-amzn-waf-action: challenge` to any non-browser
   HTTP client, regardless of `User-Agent` — confirmed dead from both a home IP and the
   Oracle Cloud VM (ruling out an IP-reputation/cloud-specific block). NFL.com and
   NBA.com no longer expose any public RSS feed at all (404/redirect to a homepage HTML
   page); NHL.com's `/rss/news` redirects to its homepage too. MLB.com's official feed
   still works. Current sourcing: Yahoo Sports for all 6 sports (primary), MLB.com as a
   second source for MLB, and Wrestling Inc + Cageside Seats for WWE (no Yahoo feed
   exists for wrestling).

5. **Run it**
   - Dev: `dotnet run` — registers commands to `GuildId` instantly
   - Production: this app is portable (no local model runtime or OS-specific
     dependency beyond `Microsoft.Extensions.Hosting.WindowsServices`, which is a no-op
     off Windows). Two supported paths:
     - **Windows Service** (on a Windows box):
       ```
       dotnet publish -c Release -r win-x64 --self-contained -o ./publish
       sc create SportsNewsBot binPath="C:\path\to\publish\SportsNewsBot.exe"
       sc start SportsNewsBot
       ```
     - **Linux via systemd** (e.g. Oracle Cloud free-tier VM):
       ```
       dotnet publish -c Release -r linux-x64 --self-contained -o ./publish
       ```
       Set secrets via an `EnvironmentFile` referenced from the systemd unit (never via
       `dotnet user-secrets`, which is dev-only and local to one machine/user profile) —
       double-underscore for nesting, e.g. `Discord__BotToken=...`, `Gemini__ApiKey=...`,
       in a `chmod 600` file outside the repo.

## Operations (live deployment)

Currently deployed on an Oracle Cloud "Always Free" VM (Ubuntu, VM.Standard.E2.1.Micro,
region: Ashburn / AD-1). Running as a systemd service named `sportsnewsbot`.

### Connecting

```
ssh -i "C:\Users\Bao\Downloads\ssh-key-2026-08-01.key" ubuntu@<public-ip>
```

Get the current public IP from the OCI Console → Compute → Instances → your instance →
Instance access. It's an **ephemeral** public IP, so it can change if the instance is
ever stopped/restarted (not on a simple reboot) — check the console if SSH stops
connecting. The private key lives at `C:\Users\Bao\Downloads\ssh-key-2026-08-01.key` on
this PC; don't lose it, there's no other way in.

### Checking on the bot

```
sudo systemctl status sportsnewsbot      # is it running?
journalctl -u sportsnewsbot -n 50 --no-pager   # last 50 log lines
journalctl -u sportsnewsbot -f           # live-tail the logs (Ctrl+C to stop watching)
```

### Restarting / stopping

```
sudo systemctl restart sportsnewsbot
sudo systemctl stop sportsnewsbot
sudo systemctl start sportsnewsbot
```

`enable`d at install time, so it also auto-starts on VM reboot and auto-restarts on
crash (`Restart=on-failure` in the unit file) — you shouldn't need these day-to-day.

### Deploying a code change

Loop: edit locally → build/test on your PC → push to GitHub → pull + republish on the VM:

```
# on the VM
cd ~/SportsBallBot
git pull
dotnet publish -c Release -r linux-x64 --self-contained false -o /home/ubuntu/sportsnewsbot-publish
sudo systemctl restart sportsnewsbot
```

### Key file locations on the VM

| Path | What |
|---|---|
| `~/SportsBallBot` | git clone of this repo (source) |
| `~/sportsnewsbot-publish` | published build that actually runs |
| `~/sportsnewsbot.env` | secrets (`chmod 600`), read by systemd via `EnvironmentFile` |
| `/etc/systemd/system/sportsnewsbot.service` | the systemd unit itself |
| `~/sportsnewsbot-publish/posted-articles.json` | dedup log (git-ignored, VM-local) |

### The systemd unit file, for reference

```ini
[Unit]
Description=SportsNewsBot Discord Bot
After=network.target

[Service]
Type=simple
User=ubuntu
WorkingDirectory=/home/ubuntu/sportsnewsbot-publish
Environment=DOTNET_ROOT=/home/ubuntu/dotnet
ExecStart=/home/ubuntu/sportsnewsbot-publish/SportsNewsBot
EnvironmentFile=/home/ubuntu/sportsnewsbot.env
Restart=on-failure
RestartSec=5

[Install]
WantedBy=multi-user.target
```

`DOTNET_ROOT` is required here specifically because the .NET runtime/SDK were installed
to `/home/ubuntu/dotnet` (not the system default `/usr/share/dotnet`), and systemd
services don't read `~/.bashrc` — without this line the service fails to launch
(`status=131`) even though the same binary runs fine from an interactive SSH shell.

### Known non-bugs (don't re-debug these)

- **"Added missing reaction" logged every startup**, even for sports that already have
  the reaction: harmless Discord.Net cache quirk on the pinned message; re-adding an
  existing reaction is a no-op on Discord's side.
- **`/sportsnews` output only covers the last 24h and skips anything already posted**:
  working as intended (`PostedArticleStore`, 14-day retention) — not a bug if a
  re-run looks "light."

## Extension points

- Add a sport: one new block under `SportChannels:Sports` in `appsettings.json`, restart.
  It'll get its own role/channel/reaction on next connect automatically.
- `RoleSelection:CategoryName` — set to `""` to skip grouping channels under a category.
- `Schedule:DailyPostTimeLocal` / `Schedule:TimeZoneId` — when the automatic post fires,
  as a local wall-clock time in a named IANA time zone (e.g. `America/New_York`) rather
  than a fixed UTC offset — DST transitions are handled automatically.
- `SportsNewsPipeline.BuildEmbed` — tweak embed formatting (thumbnails, colors, fields).
- Second reaction-role message, or per-sport sub-roles (e.g. per-team) — `GuildSetupService`
  is the place to extend; it already tracks one message ID, generalizing to several is a
  small change, not a redesign.
