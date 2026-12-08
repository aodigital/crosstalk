# Crosstalk

Crosstalk relays live chat between Twitch and YouTube in both directions and gives OBS a single
merged chat overlay. A YouTube viewer's message shows up in Twitch chat, a Twitch viewer's message
shows up in YouTube chat, and the streamer sees everything in one place.

It runs on the streamer's own machine and uses **the streamer's own API credentials for every
platform**. There is no hosted service, no shared API key, no telemetry, and nothing that costs
the author money or breaks for everyone at once. Each streamer registers their own Twitch
application and their own Google Cloud project; Crosstalk's setup wizard walks them through
both, step by step, inside the app.

## Status

Early scaffold. Working today:

- Setup wizard with in-app instructions for registering a Twitch application and creating a
  Google Cloud project / YouTube Data API client, with "check" buttons for each credential.
- Twitch authorization (device code flow, Public client, no secret) and Google authorization
  (desktop OAuth with PKCE on a loopback redirect), with automatic token refresh.
- Encrypted-at-rest credential store (Windows DPAPI).
- Optional bot account: a dedicated Twitch account can read and post instead of the streamer (the
  streamer's own authorization grants it channel access); on YouTube, whichever account signs in
  is the one that posts, so a bot channel just signs in instead of the streamer.
- Live chat readers: Twitch via EventSub over WebSocket (keepalive, reconnect, re-subscribe) and
  YouTube via the `liveChatMessages.streamList` streaming endpoint (5 units per connection, resumes
  with the last page token, follows the live chat selected on the dashboard).
- Relay pipeline: echo suppression, noise filtering, direction toggles, YouTube quota budget with
  conserve/exhausted modes, shadow mode (log only), formatted sends to both platforms.
- Dashboard with live activity log, quota meter, live chat selection, and a test injector that
  pushes fake messages through the real pipeline.
- OBS overlay page (transparent browser source).

Not yet implemented:

- Verified against live Twitch and YouTube streams (the readers are written to the documented
  protocols but have not yet been run against a real broadcast).
- Wizard screenshots (see `src/Crosstalk/wwwroot/guides/img/README.md`).
- Installer / single-file publish pipeline.

## Running it

Requires the .NET 10 SDK.

```powershell
dotnet run --project src/Crosstalk
```

The app opens `http://127.0.0.1:4777/` in your browser. Use `--port 5000` to change the port and
`--no-browser` to suppress the auto-open. The OBS overlay is at `/overlay.html`
(query options: `?max=12&ttl=60`).

To produce a single self-contained Windows executable:

```powershell
dotnet publish src/Crosstalk -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

## Where data lives

Everything is under `%LOCALAPPDATA%\Crosstalk\`:

| File | Contents |
|---|---|
| `credentials.dat` | Client IDs, secrets and tokens, encrypted with DPAPI for the current Windows user |
| `settings.json` | Relay behaviour, filters, quota budget, selected YouTube live chat |
| `quota.json` | YouTube units spent today (Pacific calendar day, matching Google's reset) |

Delete the folder to reset the app completely.

## How the YouTube quota is handled

Google gives every Cloud project 10,000 YouTube Data API units per day, free, resetting at
midnight Pacific. Posting one chat message costs 20 units, so the default allowance is roughly
480 relayed Twitch messages a day. Reading chat through `streamList` costs 5 units per connection,
which is negligible. Crosstalk:

- records every unit it spends and shows the balance on the dashboard;
- never spends below a configurable **reserve** (default 500) so reads keep working;
- switches to **conserve** mode below a threshold (default 2,000) and relays only messages that
  mention the streamer;
- filters commands, emote-only lines, known bots and duplicates before they cost anything.

Streamers who need more can request a quota increase from Google on their own project.

## Architecture

```
src/Crosstalk/
  Program.cs                 local web server, DI wiring, opens the browser
  Config/                    paths, port, plain settings store
  Credentials/               encrypted credential store, status view without secrets
  Platforms/Twitch/          device-code auth, Helix client (users, send chat)
  Platforms/YouTube/         PKCE loopback auth, Data API client (channel, broadcasts, send)
  Relay/                     ChatMessage, settings, filter, echo suppressor, quota meter, log, engine
  Api/                       /api/* endpoints and the Google callback
  wwwroot/                   wizard + dashboard (index.html, app.js, guides.js), overlay.html
```

The browser UI talks only to `127.0.0.1`. The server talks only to `id.twitch.tv`,
`api.twitch.tv`, `accounts.google.com`, `oauth2.googleapis.com` and `www.googleapis.com`.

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
