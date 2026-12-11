# Crosstalk

Crosstalk relays live chat between Twitch and YouTube in both directions and gives OBS a single
merged chat overlay. A YouTube viewer's message shows up in Twitch chat, a Twitch viewer's message
shows up in YouTube chat, and the streamer sees everything in one place.

It runs on the streamer's own machine and uses **the streamer's own API credentials for every
platform**. There is no hosted service, no shared API key, no telemetry, and nothing that costs
the author money or breaks for everyone at once. Each streamer registers their own Twitch
application and their own Google Cloud project; Crosstalk's setup wizard walks them through
both, step by step, inside the app.

**Download:** grab `Crosstalk-vX.Y.Z-win-x64.zip` from the
[latest release](https://github.com/aodigital/crosstalk/releases/latest), unzip it anywhere and run
`Crosstalk.exe`. Windows 10/11, 64-bit, nothing else to install. The exe is not code-signed yet, so
SmartScreen shows "Windows protected your PC" the first time: click **More info**, then **Run anyway**.
This is an early build under live testing; please report anything odd as a GitHub issue with the
output of **Copy diagnostics** from the dashboard.

## Status

Feature-complete for a first round of real-stream testing. Working today:

- Setup wizard with in-app instructions for registering a Twitch application and creating a
  Google Cloud project / YouTube Data API client, with "check" buttons for each credential.
- Twitch authorization (device code flow, Public client, no secret) and Google authorization
  (desktop OAuth with PKCE on a loopback redirect), with automatic token refresh.
- Encrypted-at-rest credential store (Windows DPAPI).
- Optional bot account: a dedicated Twitch account can read and post instead of the streamer (the
  streamer's own authorization grants it channel access); on YouTube, whichever account signs in
  is the one that posts, so a bot channel just signs in instead of the streamer.
- Live chat readers: Twitch via EventSub over WebSocket (keepalive, reconnect, re-subscribe) and
  YouTube via the `liveChatMessages.streamList` streaming endpoint (YouTube ends each response after
  roughly ten seconds; Crosstalk resumes with the last page token, pausing a few seconds first when
  chat is quiet to save quota, and follows the live chat selected on the dashboard).
- Relay pipeline: echo suppression, noise filtering, direction toggles, YouTube quota budget with
  conserve/exhausted modes, an optional posting budget (group Twitch chat into one YouTube post,
  cap posts per hour), shadow mode (log only), formatted sends to both platforms.
- Dashboard with live activity log, quota meter, live chat selection, and a test injector that
  pushes fake messages through the real pipeline.
- OBS overlay page (transparent browser source) with avatars, badges, Twitch emotes, three themes,
  and an Overlay page in the app with a live preview, test buttons and the OBS instructions.
- OBS chat dock (`/dock.html`, for View > Docks > Custom Browser Docks): both chats in one panel
  with a send box (post to Twitch, YouTube or both) and per-message Block, 10-minute timeout,
  Delete and Ban buttons that act on the viewer's own platform.
- Events: Super Chats, Super Stickers, memberships, milestones and gifted memberships from YouTube;
  cheers, subs, resubs, gifted subs and raids from Twitch. They show on the overlay and dock and,
  when enabled, are announced in the other platform's chat with a configurable template.
- `!both text`: the streamer or a moderator says something in both chats at once.
- Auto start and stop: with "Start automatically" on, Crosstalk starts the relay when Twitch
  reports the channel live (free `stream.online` / `stream.offline` events), looks for the YouTube
  broadcast a few times so its chat gets selected, and stops a few minutes after the stream ends.
- Discord alerts: an optional webhook gets a message when a chat reader has been down for over a
  minute, a sign-in expired, the YouTube chat ended, quota runs low, and (optionally) when the relay
  starts or stops. The webhook URL is stored encrypted with the other credentials.
- Shared word and link filters: one rule set for both chats. A hit is never relayed and can also
  be deleted on its own platform, or the person timed out there. Mods and the broadcaster are exempt;
  subscribers, members and VIPs can be allowed to post links. Mods manage words with `!relayfilter`.
- Linked viewers: `!link` in one chat gives a code, `!link CODE` in the other pairs the accounts. A
  ban or timeout on one platform is then mirrored to the other for real, and a dock block covers both.
- Stream summaries: every relay run ends with a summary (messages per platform, relayed, dropped and
  why, events, top chatters, quota spent), shown on the dashboard, kept under Streams with CSV
  export, and posted to Discord if enabled.
- Moderation sync: a ban or timeout on either platform puts that person on a shared blocklist so
  they are no longer relayed to the other side (Twitch via `channel.ban`/`channel.unban` EventSub
  events, YouTube via `userBannedEvent` in the chat stream). Moderators can also manage the list
  from either chat with `!relayblock name`, `!relayunblock name` and `!relayblocked`, and the
  settings page shows and edits it.
- Runs quietly: no console window, a tray icon (open dashboard, start/stop relay, copy overlay URL,
  start with Windows, exit), one instance per port, optional start-with-Windows entry.
- Updates from inside the app: checks the newest GitHub release every few hours and shows a banner.
  Click Update and Crosstalk downloads the zip, checks it against the SHA-256 the release publishes,
  then asks before restarting into the new version. The previous exe is kept as `Crosstalk.exe.old`
  and Settings has a Roll back button. Nothing is downloaded without the click.
- Diagnostics: daily log files, a redacted diagnostics report, and an "open log folder" button.

Not yet done:

- Verified against live Twitch and YouTube streams (the readers are written to the documented
  protocols but have not yet been run against a real broadcast).
- Wizard screenshots (see `src/Crosstalk/wwwroot/guides/img/README.md`).

## Running it

Requires the .NET 10 SDK.

```powershell
dotnet run --project src/Crosstalk
```

The app opens `http://127.0.0.1:4777/` in your browser and sits in the notification area. Closing
the browser tab does not stop it; use the tray icon's **Exit**. The OBS overlay is at
`/overlay.html` (query options: `?max=12&ttl=60`).

Command-line flags:

| Flag | Effect |
|---|---|
| `--port 5000` | Listen on another port |
| `--no-browser` | Don't open the dashboard on start |
| `--no-tray` | No notification-area icon |
| `--console` | Show a console window with live logs (development and support) |
| `--autostart` | Set by the start-with-Windows entry; shows a tray balloon instead of a browser |

Launching a second copy just opens the dashboard of the one already running.

### Building a release

```powershell
.\scripts\publish.ps1
```

runs the tests, publishes a single self-contained `Crosstalk.exe` (web files embedded, no
install) and zips it into `dist\`. Pushing a tag such as `v0.2.0` makes the `Release` GitHub
Actions workflow do the same and attach the zip and its `.sha256` to a GitHub Release, which is
what the in-app updater reads. The checksum asset is required: without it the app refuses to
install the release and points at the release page instead. Settings,
credentials and the blocklist live in the Windows profile, not next to the exe, so they survive.

## Where data lives

Everything is under `%LOCALAPPDATA%\Crosstalk\`:

| File | Contents |
|---|---|
| `credentials.dat` | Client IDs, secrets and tokens, encrypted with DPAPI for the current Windows user |
| `settings.json` | Relay behaviour, filters, quota budget, selected YouTube live chat |
| `quota.json` | YouTube units spent today (Pacific calendar day, matching Google's reset) |
| `moderation.json` | The shared relay blocklist (bans mirrored from either platform, manual entries) |
| `sessions\` | One JSON summary per relay run, last 60 kept |
| `identities.json` | Viewer-linked Twitch and YouTube account pairs |
| `logs\` | One log file per day, kept for seven days |

Delete the folder to reset the app completely.

## How the YouTube quota is handled

Google gives every Cloud project 10,000 YouTube Data API units per day, free, resetting at
midnight Pacific. Posting one chat message costs 20 units. Reading chat through `streamList`
costs 5 units per connection, and YouTube ends each connection after about ten seconds, so a
busy chat costs on the order of 1,500 units an hour to read and a quiet one less, because
Crosstalk waits a few seconds before resuming when nothing came through. In practice the free
allowance covers a few hours of streaming plus a couple of hundred relayed messages a day; the
Settings page explains how to ask Google for more. Crosstalk:

- records every unit it spends and shows the balance on the dashboard;
- never spends below a configurable **reserve** (default 500) so reads keep working;
- switches to **conserve** mode below a threshold (default 2,000) and relays only messages that
  mention the streamer;
- filters commands, emote-only lines, known bots and duplicates before they cost anything;
- can **group** the Twitch chat of the last few seconds into one YouTube post and **cap** posts
  per hour (both off by default, in Settings under the quota budget). The streamer's own lines,
  mod messages and mentions go first in a shared post; events and dock posts are never held back.
  For a 10-hour stream on the free quota, a cap of about 40 posts an hour is the realistic setting.

Streamers who need more can request a quota increase from Google on their own project.

## Architecture

```
src/Crosstalk/
  Program.cs                 local web server, DI wiring, opens the browser
  Config/                    paths, port, plain settings store
  Credentials/               encrypted credential store, status view without secrets
  Platforms/Twitch/          device-code auth, Helix client, EventSub WebSocket client, chat + ban readers
  Platforms/YouTube/         PKCE loopback auth, Data API client (channel, broadcasts, send), streamList reader
  Relay/                     ChatMessage, settings, filter, echo suppressor, quota meter, blocklist, moderation actions, log, engine
  Desktop/                   tray icon, start-with-Windows, single instance, console toggle
  Automation/                stream watcher: auto start/stop from Twitch live events
  Alerts/                    Discord webhook alerts and the rules that decide them
  Moderation/                word/link filters, linked identities, ban mirroring
  Updates/                   GitHub Releases update check
  Api/                       /api/* endpoints and the Google callback
  wwwroot/                   wizard + dashboard (index.html, app.js, guides.js), overlay.html, dock.html; embedded in the exe
scripts/publish.ps1          local release build
.github/workflows/           CI on push, Release on v* tags
```

The browser UI talks only to `127.0.0.1`. The server talks only to `id.twitch.tv`,
`api.twitch.tv`, `eventsub.wss.twitch.tv`, `accounts.google.com`, `oauth2.googleapis.com`,
`www.googleapis.com`, for the update check (which can be turned off) `api.github.com`, and, only if a webhook is saved, `discord.com`.

## Testing with a real streamer

1. Developer test on an unlisted YouTube broadcast and your own Twitch channel.
2. **Shadow mode** on a real stream: everything is read and logged, nothing is posted. This gives
   actual volume numbers against the quota.
3. Enable YouTube → Twitch only (no quota cost).
4. Enable Twitch → YouTube with the quota meter and filters on.

## Secrets

Never commit tokens. `.gitignore` excludes the usual suspects and `.githooks/pre-commit` refuses
any staged file that looks like it contains a GitHub token. Run `git config core.hooksPath .githooks`
after cloning.

## Licence

Crosstalk is free to use, modify and share, for personal and commercial streaming alike, under the
MIT licence with the [Commons Clause](https://commonsclause.com/) condition (see `LICENSE`). The
one thing the clause removes is the right to sell it: you may not charge for copies, for a hosted
version, or for a product whose value comes substantially from Crosstalk. Because of that condition
it is source-available rather than open source in the OSI sense.
