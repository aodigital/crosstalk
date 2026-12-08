using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Crosstalk.Credentials;
using Crosstalk.Relay;

namespace Crosstalk.Platforms.Twitch;

/// <summary>
/// Reads the channel's chat through EventSub over WebSocket (channel.chat.message).
/// Handles welcome/keepalive/reconnect frames, re-subscribes after a dropped connection, and
/// de-duplicates redelivered notifications. Twitch imposes no quota on this.
/// </summary>
public sealed class TwitchChatSource : ChatSourceBase
{
    const string WsUrl = "wss://eventsub.wss.twitch.tv/ws";
    static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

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
        var backoff = TimeSpan.FromSeconds(1);
        string? reconnectUrl = null;

        while (!ct.IsCancellationRequested)
        {
            var set = _store.Get();
            var broadcaster = set.Twitch;
            var reader = set.UsesTwitchBot ? TwitchIdentity.Bot : TwitchIdentity.Broadcaster;
            if (!broadcaster.IsAuthorized || string.IsNullOrEmpty(broadcaster.AccountId))
            {
                SetStatus("Not authorized", "Finish Twitch setup first");
                if (!await DelayAsync(TimeSpan.FromSeconds(15), ct)) break;
                continue;
            }

            try
            {
                SetStatus(reconnectUrl is null ? "Connecting" : "Reconnecting", null);
                var next = await SessionAsync(reconnectUrl ?? WsUrl, isReconnect: reconnectUrl is not null, reader, broadcaster.AccountId, onMessage, ct);
                reconnectUrl = next;
                backoff = TimeSpan.FromSeconds(1);
                if (next is null)
                {
                    // Server closed the socket without offering a reconnect URL: brief pause, fresh session.
                    SetStatus("Reconnecting", "Twitch closed the connection");
                    if (!await DelayAsync(TimeSpan.FromSeconds(2), ct)) break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (TwitchAuthException ex)
            {
                reconnectUrl = null;
                SetStatus("Not authorized", ex.Message);
                _log.LogWarning("Twitch chat reader: {Message}", ex.Message);
                if (!await DelayAsync(TimeSpan.FromSeconds(30), ct)) break;
            }
            catch (Exception ex)
            {
                reconnectUrl = null;
                SetStatus("Reconnecting", ex.Message);
                _log.LogWarning("Twitch chat reader dropped ({Message}); retrying in {Delay}s", ex.Message, backoff.TotalSeconds);
                if (!await DelayAsync(backoff, ct)) break;
                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
            }
        }
        SetStatus("Stopped");
    }

    /// <summary>One WebSocket session. Returns a reconnect URL when Twitch asks us to move, or null when the socket closed.</summary>
    async Task<string?> SessionAsync(string url, bool isReconnect, TwitchIdentity reader, string broadcasterId, Func<ChatMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await ws.ConnectAsync(new Uri(url), ct);

        // Welcome must arrive promptly and carries the session id we subscribe with.
        using var welcomeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        welcomeTimeout.CancelAfter(TimeSpan.FromSeconds(10));
        var welcome = await ReceiveAsync(ws, welcomeTimeout.Token) ?? throw new WebSocketException("Twitch closed the socket before sending a welcome.");
        using var welcomeDoc = JsonDocument.Parse(welcome);
        var welcomeRoot = welcomeDoc.RootElement;
        if (welcomeRoot.GetProperty("metadata").GetProperty("message_type").GetString() != "session_welcome")
            throw new WebSocketException("Twitch sent an unexpected first frame.");
        var session = welcomeRoot.GetProperty("payload").GetProperty("session");
        var sessionId = session.GetProperty("id").GetString()!;
        var keepalive = session.TryGetProperty("keepalive_timeout_seconds", out var k) && k.ValueKind == JsonValueKind.Number ? k.GetInt32() : 10;

        // Subscriptions survive a Twitch-initiated reconnect; only a fresh session needs one.
        if (!isReconnect)
            await _api.SubscribeChatMessagesAsync(reader, broadcasterId, sessionId, ct);

        _log.LogInformation("Twitch chat connected as {Reader} (session {Session}, keepalive {Keepalive}s)", reader, sessionId[..Math.Min(8, sessionId.Length)], keepalive);
        SetStatus("Connected", null);
        var readTimeout = TimeSpan.FromSeconds(keepalive + 10);

        while (!ct.IsCancellationRequested)
        {
            using var frameTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            frameTimeout.CancelAfter(readTimeout);
            string? frame;
            try
            {
                frame = await ReceiveAsync(ws, frameTimeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new WebSocketException($"No keepalive from Twitch for {readTimeout.TotalSeconds}s.");
            }
            if (frame is null) return null;

            using var doc = JsonDocument.Parse(frame);
            var root = doc.RootElement;
            var type = root.GetProperty("metadata").GetProperty("message_type").GetString();
            switch (type)
            {
                case "session_keepalive":
                    break;
                case "notification":
                    await HandleNotificationAsync(root.GetProperty("payload"), onMessage, ct);
                    break;
                case "session_reconnect":
                    var reconnectUrl = root.GetProperty("payload").GetProperty("session").GetProperty("reconnect_url").GetString();
                    _log.LogInformation("Twitch asked us to reconnect to a new EventSub endpoint.");
                    try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "reconnect", CancellationToken.None); } catch { }
                    return reconnectUrl;
                case "revocation":
                    var reason = root.GetProperty("payload").GetProperty("subscription").TryGetProperty("status", out var st) ? st.GetString() : "revoked";
                    throw new TwitchAuthException($"Twitch revoked the chat subscription ({reason}). Authorize again if this persists.");
                default:
                    _log.LogDebug("Ignoring EventSub frame {Type}", type);
                    break;
            }
        }
        return null;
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

    /// <summary>Reads one complete text frame. Returns null when the server closes the socket.</summary>
    static async Task<string?> ReceiveAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) break;
        }
        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }
}
