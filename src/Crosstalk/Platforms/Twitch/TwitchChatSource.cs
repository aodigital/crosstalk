using System.Text.Json;
using Crosstalk.Credentials;
using Crosstalk.Relay;

namespace Crosstalk.Platforms.Twitch;

/// <summary>
/// Reads the channel's chat through EventSub over WebSocket (channel.chat.message), as the bot when
/// one is configured, otherwise as the streamer. De-duplicates redelivered notifications.
/// </summary>
public sealed class TwitchChatSource : ChatSourceBase
{
    readonly TwitchApi _api;
    readonly CredentialStore _store;
    readonly ILogger<TwitchChatSource> _log;

    public TwitchChatSource(TwitchApi api, CredentialStore store, ILogger<TwitchChatSource> log)
    {
        _api = api;
        _store = store;
        _log = log;
    }

    public override Platform Platform => Platform.Twitch;

    public override async Task RunAsync(Func<ChatMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var set = _store.Get();
            var broadcaster = set.Twitch;
            if (!broadcaster.IsAuthorized || string.IsNullOrEmpty(broadcaster.AccountId))
            {
                SetStatus("Not authorized", "Finish Twitch setup first");
                if (!await DelayAsync(TimeSpan.FromSeconds(15), ct)) break;
                continue;
            }
            var reader = set.UsesTwitchBot ? TwitchIdentity.Bot : TwitchIdentity.Broadcaster;
            var broadcasterId = broadcaster.AccountId;

            // Runs until cancelled or until credentials change underneath it (handled by the hooks throwing).
            using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watcher = WatchIdentityChangeAsync(reader, session);
            var client = new TwitchEventSubClient($"Twitch chat ({reader})", _log);
            try
            {
                await client.RunAsync(new TwitchEventSubClient.Hooks(
                    Subscribe: (sessionId, token) => _api.SubscribeChatMessagesAsync(reader, broadcasterId, sessionId, token),
                    OnNotification: (payload, token) => HandleNotificationAsync(payload, onMessage, token),
                    OnStatus: SetStatus), session.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            finally
            {
                session.Cancel();
                try { await watcher; } catch { }
            }
        }
        SetStatus("Stopped");
    }

    /// <summary>If the streamer adds or removes a bot mid-run, restart the session as the new identity.</summary>
    async Task WatchIdentityChangeAsync(TwitchIdentity current, CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cts.Token);
                var now = _store.Get().UsesTwitchBot ? TwitchIdentity.Bot : TwitchIdentity.Broadcaster;
                if (now != current) { _log.LogInformation("Twitch reader identity changed to {Identity}; reconnecting", now); cts.Cancel(); return; }
            }
        }
        catch (OperationCanceledException) { }
    }

    async Task HandleNotificationAsync(JsonElement payload, Func<ChatMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        if (payload.GetProperty("subscription").GetProperty("type").GetString() != "channel.chat.message") return;
        var ev = payload.GetProperty("event");
        var id = ev.GetProperty("message_id").GetString() ?? Guid.NewGuid().ToString("N");
        if (!MarkSeen(id)) return;

        var message = ev.GetProperty("message");
        var text = message.GetProperty("text").GetString() ?? "";
        var emoteOnly = true;
        if (message.TryGetProperty("fragments", out var fragments) && fragments.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in fragments.EnumerateArray())
            {
                var ft = f.TryGetProperty("type", out var t) ? t.GetString() : "text";
                var fText = f.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
                if (ft == "text" && !string.IsNullOrWhiteSpace(fText)) { emoteOnly = false; break; }
            }
        }
        else emoteOnly = false;

        bool isMod = false, isBroadcaster = false;
        if (ev.TryGetProperty("badges", out var badges) && badges.ValueKind == JsonValueKind.Array)
        {
            foreach (var b in badges.EnumerateArray())
            {
                var set = b.TryGetProperty("set_id", out var s) ? s.GetString() : null;
                if (set == "moderator") isMod = true;
                if (set == "broadcaster") isBroadcaster = true;
            }
        }

        var msg = new ChatMessage(
            Platform.Twitch,
            id,
            ev.GetProperty("chatter_user_id").GetString() ?? "",
            ev.TryGetProperty("chatter_user_name", out var dn) ? dn.GetString() ?? "" : ev.GetProperty("chatter_user_login").GetString() ?? "",
            text,
            DateTimeOffset.UtcNow,
            EmoteOnly: emoteOnly,
            AuthorIsModerator: isMod,
            AuthorIsBroadcaster: isBroadcaster);

        CountMessage();
        await onMessage(msg, ct);
    }
}
