using Crosstalk.Alerts;
using Crosstalk.Automation;
using Crosstalk.Desktop;
using Crosstalk.Moderation;
using Crosstalk.Updates;
using System.Net;
using System.Text.Json;
using Crosstalk.Config;
using Crosstalk.Credentials;
using Crosstalk.Platforms.Twitch;
using Crosstalk.Platforms.YouTube;
using Crosstalk.Relay;

namespace Crosstalk.Api;

public static class ApiEndpoints
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public sealed record TwitchAppRequest(string ClientId);
    public sealed record YouTubeAppRequest(string ClientId, string ClientSecret);
    public sealed record UrlRequest(string Url);
    public sealed record InjectRequest(Platform Platform, string Author, string Text, bool IsModerator = false, bool IsBroadcaster = false, MessageKind? Kind = null, string? Detail = null);
    public sealed record SayRequest(string Text, Platform[]? Platforms);
    public sealed record DiscordRequest(string? WebhookUrl);
    public sealed record FilterTestRequest(string? Text, bool Subscriber);

    static string DefaultDetail(MessageKind kind) => kind switch
    {
        MessageKind.Cheer => "500 bits",
        MessageKind.Sub => "Tier 1",
        MessageKind.Resub => "12 months, Tier 1",
        MessageKind.GiftSub => "5 Tier 1 subs",
        MessageKind.Raid => "120 viewers",
        MessageKind.SuperChat => "$5.00",
        MessageKind.SuperSticker => "$2.00",
        MessageKind.Membership => "Supporter",
        MessageKind.MembershipMilestone => "6 months",
        MessageKind.MembershipGift => "5 memberships",
        _ => "",
    };
    public sealed record BlockRequest(string Name);
    public sealed record StartupRequest(bool Enabled);

    public static void MapApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/status", (CredentialStore store, SettingsStore settings, QuotaMeter quota, RelayEngine relay, AppOptions opt, UpdateChecker updates, StreamWatcher watcher, SelfUpdater updater) => Results.Ok(new
        {
            updater = updater.State,
            autoStart = watcher.Status,
            lastSession = relay.LastSession,
            session = relay.GetState().Running ? relay.CurrentSession : null,
            version = AppVersion.Current,
            update = updates.Current,
            startup = new { supported = StartupRegistration.IsSupported, enabled = StartupRegistration.IsEnabled() },
            baseUrl = opt.BaseUrl,
            overlayUrl = opt.BaseUrl + "/overlay.html",
            credentials = store.Status(),
            settings = settings.Get(),
            quota = quota.Current(),
            relay = relay.GetState(),
        }));

        // ---------------- Twitch ----------------
        api.MapPost("/twitch/app", (TwitchAppRequest req, CredentialStore store) =>
        {
            var id = req.ClientId?.Trim() ?? "";
            if (id.Length < 10) return Error("That does not look like a Twitch Client ID.");
            store.Update(c =>
            {
                if (c.Twitch.ClientId != id) { c.Twitch.ClearTokens(); c.TwitchBot = new PlatformCredentials(); }
                c.Twitch.ClientId = id;
                c.Twitch.ClientSecret = null;
            });
            return Results.Ok(store.Status().Twitch);
        });

        api.MapPost("/twitch/auth/start", (string? identity, TwitchAuth auth, CancellationToken ct) => Try(async () => Results.Ok(await auth.StartDeviceFlowAsync(Identity(identity), ct))));
        api.MapPost("/twitch/auth/poll", (string? identity, TwitchAuth auth, CancellationToken ct) => Try(async () => Results.Ok(await auth.PollDeviceFlowAsync(Identity(identity), ct))));

        api.MapPost("/twitch/test", (string? identity, TwitchAuth auth, TwitchApi twitch, CancellationToken ct) => Try(async () =>
        {
            var id = Identity(identity);
            var v = await auth.ValidateAsync(id, ct);
            if (v is null) return Error("Twitch no longer accepts this token. Authorize again.");
            var missing = TwitchAuth.ScopesFor(id).Except(v.Scopes).ToArray();
            var user = await twitch.GetCurrentUserAsync(id, ct);
            return Results.Ok(new { ok = missing.Length == 0, identity = id, login = v.Login, displayName = user?.DisplayName ?? v.Login, userId = v.UserId, scopes = v.Scopes, missingScopes = missing });
        }));

        api.MapDelete("/twitch/bot", (CredentialStore store) =>
        {
            store.Update(c => c.TwitchBot = new PlatformCredentials());
            return Results.Ok(store.Status());
        });

        api.MapDelete("/twitch", (CredentialStore store) =>
        {
            store.Update(c => { c.Twitch = new PlatformCredentials(); c.TwitchBot = new PlatformCredentials(); });
            return Results.Ok(store.Status().Twitch);
        });

        // ---------------- YouTube ----------------
        api.MapPost("/youtube/app", (YouTubeAppRequest req, CredentialStore store) =>
        {
            var id = req.ClientId?.Trim() ?? "";
            var secret = req.ClientSecret?.Trim() ?? "";
            if (!id.EndsWith(".apps.googleusercontent.com", StringComparison.OrdinalIgnoreCase)) return Error("A Google Client ID ends in .apps.googleusercontent.com. Check you copied the whole thing.");
            if (secret.Length < 10) return Error("The Client secret looks too short.");
            store.Update(c =>
            {
                if (c.YouTube.ClientId != id) c.YouTube.ClearTokens();
                c.YouTube.ClientId = id;
                c.YouTube.ClientSecret = secret;
            });
            return Results.Ok(store.Status().YouTube);
        });

        api.MapPost("/youtube/auth/start", (YouTubeAuth auth, AppOptions opt) => Try(() => Task.FromResult(Results.Ok(new { url = auth.StartAuthorization(opt.YouTubeRedirectUri) }))));

        app.MapGet("/auth/youtube/callback", async (string? code, string? state, string? error, YouTubeAuth auth, YouTubeApi youtube, CredentialStore store, CancellationToken ct) =>
        {
            try
            {
                await auth.CompleteAuthorizationAsync(code, state, error, ct);
                var channel = await youtube.GetMyChannelAsync(ct);
                if (channel is not null)
                    store.Update(c => { c.YouTube.AccountId = channel.Id; c.YouTube.AccountName = channel.Title; });
                return Results.Content(CallbackPage(true, channel is null ? "YouTube is authorized." : $"YouTube is authorized as {WebUtility.HtmlEncode(channel.Title)}."), "text/html");
            }
            catch (Exception ex) when (ex is YouTubeAuthException or YouTubeApiException or HttpRequestException)
            {
                return Results.Content(CallbackPage(false, WebUtility.HtmlEncode(ex.Message)), "text/html");
            }
        });

        api.MapPost("/youtube/test", (YouTubeApi youtube, CredentialStore store, CancellationToken ct) => Try(async () =>
        {
            var channel = await youtube.GetMyChannelAsync(ct);
            if (channel is null) return Error("Google signed in, but that account has no YouTube channel.");
            store.Update(c => { c.YouTube.AccountId = channel.Id; c.YouTube.AccountName = channel.Title; });
            return Results.Ok(new { ok = true, channelId = channel.Id, channelTitle = channel.Title, unitsSpent = YouTubeApi.CostChannelsList });
        }));

        api.MapPost("/youtube/livechat/detect", (YouTubeApi youtube, SettingsStore settings, CancellationToken ct) => Try(async () =>
        {
            var info = await youtube.FindActiveBroadcastAsync(ct);
            if (info is null) return Error("No active broadcast was found on this channel. Start the stream first, or paste the video URL instead.");
            settings.Update(s => { s.YouTubeLiveChatId = info.LiveChatId; s.YouTubeVideoId = info.VideoId; s.YouTubeVideoTitle = info.Title; });
            return Results.Ok(new { info.LiveChatId, info.VideoId, info.Title, unitsSpent = YouTubeApi.CostLiveBroadcastsList });
        }));

        api.MapPost("/youtube/livechat/from-url", (UrlRequest req, YouTubeApi youtube, SettingsStore settings, CancellationToken ct) => Try(async () =>
        {
            var videoId = YouTubeApi.ExtractVideoId(req.Url ?? "");
            if (videoId is null) return Error("That does not look like a YouTube video URL or id.");
            var info = await youtube.GetLiveChatFromVideoAsync(videoId, ct);
            if (info is null) return Error("That video has no active live chat. Is the stream live?");
            settings.Update(s => { s.YouTubeLiveChatId = info.LiveChatId; s.YouTubeVideoId = info.VideoId; s.YouTubeVideoTitle = info.Title; });
            return Results.Ok(new { info.LiveChatId, info.VideoId, info.Title, unitsSpent = YouTubeApi.CostVideosList });
        }));

        api.MapDelete("/youtube/livechat", (SettingsStore settings) =>
        {
            settings.Update(s => { s.YouTubeLiveChatId = null; s.YouTubeVideoId = null; s.YouTubeVideoTitle = null; });
            return Results.Ok();
        });

        api.MapDelete("/youtube", (CredentialStore store) =>
        {
            store.Update(c => c.YouTube = new PlatformCredentials());
            return Results.Ok(store.Status().YouTube);
        });

        // ---------------- Settings / relay ----------------
        api.MapGet("/settings", (SettingsStore settings) => Results.Ok(settings.Get()));
        api.MapPut("/settings", (RelaySettings incoming, SettingsStore settings) =>
        {
            var saved = settings.Update(s =>
            {
                s.ShadowMode = incoming.ShadowMode;
                s.RelayTwitchToYouTube = incoming.RelayTwitchToYouTube;
                s.RelayYouTubeToTwitch = incoming.RelayYouTubeToTwitch;
                s.Format = incoming.Format;
                s.DropCommands = incoming.DropCommands;
                s.DropEmoteOnly = incoming.DropEmoteOnly;
                s.DropDuplicates = incoming.DropDuplicates;
                s.DuplicateWindowSeconds = incoming.DuplicateWindowSeconds;
                s.IgnoredAuthors = incoming.IgnoredAuthors ?? [];
                s.MaxMessageLength = incoming.MaxMessageLength;
                s.QuotaLimit = incoming.QuotaLimit;
                s.QuotaReserve = incoming.QuotaReserve;
                s.ConserveBelow = incoming.ConserveBelow;
                s.MaxPostsPerHour = incoming.MaxPostsPerHour;
                s.BatchWindowSeconds = incoming.BatchWindowSeconds;
                s.CheckForUpdates = incoming.CheckForUpdates;
                s.AnnounceEvents = incoming.AnnounceEvents;
                s.EventFormat = incoming.EventFormat;
                if (incoming.Overlay is not null) s.Overlay = incoming.Overlay with { };
                s.AutoStart = incoming.AutoStart;
                s.AutoStop = incoming.AutoStop;
                s.AutoStopDelayMinutes = incoming.AutoStopDelayMinutes;
                s.AutoDetectYouTube = incoming.AutoDetectYouTube;
                if (incoming.Alerts is not null) s.Alerts = incoming.Alerts with { };
                if (incoming.Filters is not null) s.Filters = incoming.Filters with { };
                s.MirrorBans = incoming.MirrorBans;
                s.AllowLinkCommand = incoming.AllowLinkCommand;
            });
            return Results.Ok(saved);
        });

        api.MapPost("/relay/start", (RelayEngine relay) => { relay.StartRelay(); return Results.Ok(relay.GetState()); });
        api.MapPost("/relay/stop", async (RelayEngine relay) => { await relay.StopRelayAsync(); return Results.Ok(relay.GetState()); });

        api.MapPost("/relay/inject", (InjectRequest req, RelayEngine relay, CancellationToken ct) => Try(async () =>
        {
            var author = string.IsNullOrWhiteSpace(req.Author) ? "tester" : req.Author.Trim();
            var kind = req.Kind ?? MessageKind.Chat;
            var detail = string.IsNullOrWhiteSpace(req.Detail) ? DefaultDetail(kind) : req.Detail.Trim();
            var msg = new ChatMessage(req.Platform, "test-" + Guid.NewGuid().ToString("N"), "test:" + author.ToLowerInvariant(), author, req.Text ?? "", DateTimeOffset.UtcNow,
                AuthorIsModerator: req.IsModerator, AuthorIsBroadcaster: req.IsBroadcaster,
                Kind: kind, EventText: kind == MessageKind.Chat ? null : EventDescriptions.Describe(kind, detail), EventDetail: kind == MessageKind.Chat ? null : detail,
                Color: req.Platform == Platform.Twitch ? "#9146ff" : null,
                Badges: req.IsBroadcaster ? ["broadcaster"] : req.IsModerator ? ["moderator"] : null,
                Fragments: string.IsNullOrEmpty(req.Text) ? null : [new Fragment(req.Text)]);
            var outcome = await relay.HandleAsync(msg, ct);
            return Results.Ok(new { outcome });
        }));

        api.MapPost("/relay/say", (SayRequest req, RelayEngine relay, CredentialStore store, CancellationToken ct) => Try(async () =>
        {
            var targets = req.Platforms is { Length: > 0 } ? req.Platforms : [Platform.Twitch, Platform.YouTube];
            var creds = store.Get();
            var author = creds.Twitch.AccountName ?? creds.YouTube.AccountName ?? "streamer";
            return Results.Ok(new { outcome = await relay.SayAsync(req.Text ?? "", targets, author, ct) });
        }));

        api.MapPost("/moderate", async (ModerationActions.Request req, ModerationActions actions, CancellationToken ct) =>
        {
            try { return Results.Ok(new { outcome = await actions.ApplyAsync(req, ct) }); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return Error(ex.Message); }
        });

        api.MapGet("/overlay", (SettingsStore settings) => Results.Ok(settings.Get().Overlay));

        // ---------------- Stream summaries ----------------
        api.MapGet("/sessions", (SessionStore sessions) => Results.Ok(sessions.List()));
        api.MapGet("/sessions/{id}", (string id, SessionStore sessions) => sessions.Get(id) is { } s ? Results.Ok(s) : Error("No such stream summary.", 404));
        api.MapGet("/sessions/{id}/csv", (string id, SessionStore sessions) => sessions.Get(id) is { } s
            ? Results.File(System.Text.Encoding.UTF8.GetBytes(SessionStats.Csv(s)), "text/csv", $"crosstalk-stream-{s.Id}.csv")
            : Error("No such stream summary.", 404));

        // ---------------- Discord alerts ----------------
        api.MapPut("/discord", (DiscordRequest req, CredentialStore store) =>
        {
            var url = req.WebhookUrl?.Trim();
            if (!DiscordAlerts.LooksLikeWebhook(url)) return Error("That does not look like a Discord webhook URL. It starts with https://discord.com/api/webhooks/ and comes from the channel's Integrations settings.");
            store.Update(c => c.DiscordWebhookUrl = url);
            return Results.Ok(store.Status().Discord);
        });
        api.MapDelete("/discord", (CredentialStore store) => { store.Update(c => c.DiscordWebhookUrl = null); return Results.Ok(store.Status().Discord); });
        api.MapPost("/discord/test", (DiscordAlerts alerts, CancellationToken ct) => Try(async () => { await alerts.SendTestAsync(ct); return Results.Ok(new { ok = true }); }));

        // ---------------- Desktop / updates ----------------
        api.MapPut("/startup", (StartupRequest req) =>
        {
            if (!StartupRegistration.IsSupported) return Error("Start with Windows is only available from the published Crosstalk.exe.");
            try { StartupRegistration.Set(req.Enabled); }
            catch (Exception ex) { return Error(ex.Message); }
            return Results.Ok(new { supported = true, enabled = StartupRegistration.IsEnabled() });
        });
        api.MapPost("/update/check", async (UpdateChecker updates, CancellationToken ct) => Results.Ok(await updates.CheckAsync(ct)));
        api.MapGet("/update/state", (SelfUpdater updater) => Results.Ok(updater.State));
        api.MapPost("/update/download", (UpdateChecker updates, SelfUpdater updater) => Results.Ok(updater.BeginDownload(updates.Current)));
        api.MapPost("/update/cancel", (SelfUpdater updater) => Results.Ok(updater.Cancel()));
        api.MapPost("/update/apply", (SelfUpdater updater) => updater.Apply() is { } err ? Error(err) : Results.Ok(updater.State));
        api.MapPost("/update/rollback", (SelfUpdater updater) => updater.RollBack() is { } err ? Error(err) : Results.Ok(updater.State));

        // ---------------- Blocklist ----------------
        api.MapGet("/blocklist", (ModerationStore mod) => Results.Ok(mod.All()));
        api.MapPost("/blocklist", (BlockRequest req, ModerationStore mod) =>
        {
            var name = req.Name?.Trim().TrimStart('@') ?? "";
            if (name.Length < 2) return Error("Enter the name to block.");
            return Results.Ok(mod.BlockName(name, "settings page"));
        });
        api.MapDelete("/blocklist/{idOrName}", (string idOrName, ModerationStore mod) => Results.Ok(new { removed = mod.Unblock(idOrName) }));

        api.MapGet("/identities", (IdentityStore ids) => Results.Ok(ids.All()));
        api.MapDelete("/identities/{id}", (string id, IdentityStore ids) => Results.Ok(new { removed = ids.Unlink(id) }));
        api.MapPost("/filters/test", (FilterTestRequest req, SettingsStore settings) =>
        {
            var msg = new ChatMessage(Platform.Twitch, "test", "test:x", "tester", req.Text ?? "", DateTimeOffset.UtcNow, Badges: req.Subscriber ? ["subscriber"] : null);
            return Results.Ok(new { hit = ChatFilter.Check(msg, settings.Get().Filters) });
        });

        api.MapGet("/diagnostics", (DiagnosticsReport diag) => Results.Text(diag.Build(), "text/plain; charset=utf-8"));
        api.MapPost("/diagnostics/open-folder", (DiagnosticsReport diag) => { diag.OpenLogFolder(); return Results.Ok(); });

        api.MapPost("/quota/reset", (QuotaMeter quota) => { quota.ResetManually(); return Results.Ok(quota.Current()); });

        api.MapGet("/log", (long after, RelayLog log) => Results.Ok(log.After(after)));

        api.MapGet("/events", async (HttpContext ctx, RelayLog log, CancellationToken ct) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            var (reader, subscription) = log.Subscribe();
            using var _ = subscription;
            await ctx.Response.WriteAsync(": connected\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);
            while (!ct.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    if (await reader.WaitToReadAsync(heartbeat.Token))
                    {
                        while (reader.TryRead(out var entry))
                            await ctx.Response.WriteAsync($"data: {JsonSerializer.Serialize(entry, Json)}\n\n", ct);
                    }
                    else break;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    await ctx.Response.WriteAsync(": ping\n\n", ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                await ctx.Response.Body.FlushAsync(CancellationToken.None);
            }
        });
    }

    static TwitchIdentity Identity(string? s) => string.Equals(s, "bot", StringComparison.OrdinalIgnoreCase) ? TwitchIdentity.Bot : TwitchIdentity.Broadcaster;

    static IResult Error(string message, int status = 400) => Results.Json(new { error = message }, Json, statusCode: status);

    static async Task<IResult> Try(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception ex) when (ex is TwitchAuthException or YouTubeAuthException or YouTubeApiException or InvalidOperationException)
        {
            return Error(ex.Message);
        }
        catch (HttpRequestException ex)
        {
            return Error($"Network problem talking to the platform: {ex.Message}", 502);
        }
    }

    static string CallbackPage(bool ok, string message) => $$"""
        <!doctype html><html lang="en"><head><meta charset="utf-8"><title>Crosstalk</title>
        <style>body{font-family:system-ui,sans-serif;background:#111318;color:#e6e8ee;display:grid;place-items:center;height:100vh;margin:0}
        .card{background:#1a1d25;border:1px solid #2a2e3a;border-radius:12px;padding:32px 40px;max-width:480px;text-align:center}
        h1{font-size:20px;margin:0 0 12px}.ok{color:#5ad17a}.bad{color:#ff6b6b}p{line-height:1.5;color:#b7bcc9}</style></head>
        <body><div class="card"><h1 class="{{(ok ? "ok" : "bad")}}">{{(ok ? "Done" : "Something went wrong")}}</h1>
        <p>{{message}}</p><p>You can close this tab and go back to Crosstalk.</p></div></body></html>
        """;
}
