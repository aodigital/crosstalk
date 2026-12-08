using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Crosstalk.Platforms.Twitch;

/// <summary>
/// One EventSub WebSocket session loop for one Twitch identity: connect, read the welcome, let the
/// caller create its subscriptions, then dispatch notifications until the socket drops or Twitch asks
/// us to move. Reconnects with backoff. Shared by the chat reader and the moderation reader.
/// </summary>
public sealed class TwitchEventSubClient
{
    const string WsUrl = "wss://eventsub.wss.twitch.tv/ws";
    static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);

    readonly ILogger _log;
    readonly string _name;

    public TwitchEventSubClient(string name, ILogger log)
    {
        _name = name;
        _log = log;
    }

    public sealed record Hooks(
        /// <summary>Called with the session id on a fresh session; create subscriptions here.</summary>
        Func<string, CancellationToken, Task> Subscribe,
        /// <summary>Called for every notification payload.</summary>
        Func<JsonElement, CancellationToken, Task> OnNotification,
        /// <summary>Status updates: Connecting, Connected, Reconnecting, Not authorized (with detail).</summary>
        Action<string, string?> OnStatus);

    /// <summary>Runs until cancelled. Auth failures surface as TwitchAuthException from the hooks and back off longer.</summary>
    public async Task RunAsync(Hooks hooks, CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        string? reconnectUrl = null;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                hooks.OnStatus(reconnectUrl is null ? "Connecting" : "Reconnecting", null);
                var next = await SessionAsync(reconnectUrl ?? WsUrl, isReconnect: reconnectUrl is not null, hooks, ct);
                reconnectUrl = next;
                backoff = TimeSpan.FromSeconds(1);
                if (next is null)
                {
                    hooks.OnStatus("Reconnecting", "Twitch closed the connection");
                    if (!await Delay(TimeSpan.FromSeconds(2), ct)) break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (TwitchAuthException ex)
            {
                reconnectUrl = null;
                hooks.OnStatus("Not authorized", ex.Message);
                _log.LogWarning("{Name}: {Message}", _name, ex.Message);
                if (!await Delay(TimeSpan.FromSeconds(30), ct)) break;
            }
            catch (Exception ex)
            {
                reconnectUrl = null;
                hooks.OnStatus("Reconnecting", ex.Message);
                _log.LogWarning("{Name} dropped ({Message}); retrying in {Delay}s", _name, ex.Message, backoff.TotalSeconds);
                if (!await Delay(backoff, ct)) break;
                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
            }
        }
    }

    async Task<string?> SessionAsync(string url, bool isReconnect, Hooks hooks, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);
        await ws.ConnectAsync(new Uri(url), ct);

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

        // Subscriptions survive a Twitch-initiated reconnect; only a fresh session needs them.
        if (!isReconnect) await hooks.Subscribe(sessionId, ct);

        _log.LogInformation("{Name} connected (session {Session}, keepalive {Keepalive}s)", _name, sessionId[..Math.Min(8, sessionId.Length)], keepalive);
        hooks.OnStatus("Connected", null);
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
                    await hooks.OnNotification(root.GetProperty("payload"), ct);
                    break;
                case "session_reconnect":
                    var reconnectUrl = root.GetProperty("payload").GetProperty("session").GetProperty("reconnect_url").GetString();
                    _log.LogInformation("{Name}: Twitch asked us to move to a new EventSub endpoint.", _name);
                    try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "reconnect", CancellationToken.None); } catch { }
                    return reconnectUrl;
                case "revocation":
                    var sub = root.GetProperty("payload").GetProperty("subscription");
                    var reason = sub.TryGetProperty("status", out var st) ? st.GetString() : "revoked";
                    var subType = sub.TryGetProperty("type", out var t) ? t.GetString() : "?";
                    throw new TwitchAuthException($"Twitch revoked the {subType} subscription ({reason}). Authorize again if this persists.");
                default:
                    _log.LogDebug("{Name}: ignoring EventSub frame {Type}", _name, type);
                    break;
            }
        }
        return null;
    }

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

    static async Task<bool> Delay(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); return true; }
        catch (OperationCanceledException) { return false; }
    }
}
