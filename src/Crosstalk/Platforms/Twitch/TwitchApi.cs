using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Crosstalk.Credentials;

namespace Crosstalk.Platforms.Twitch;

/// <summary>Thin Helix client. Twitch has no meaningful quota for a single channel, so nothing is metered here.</summary>
public sealed class TwitchApi
{
    const string Helix = "https://api.twitch.tv/helix";
    readonly IHttpClientFactory _http;
    readonly TwitchAuth _auth;
    readonly CredentialStore _store;

    public TwitchApi(IHttpClientFactory http, TwitchAuth auth, CredentialStore store)
    {
        _http = http;
        _auth = auth;
        _store = store;
    }

    public sealed record TwitchUser(string Id, string Login, string DisplayName);
    public sealed record SendResult(bool Sent, string? DropReason);

    public async Task<TwitchUser?> GetCurrentUserAsync(TwitchIdentity identity, CancellationToken ct)
    {
        using var req = await BuildAsync(identity, HttpMethod.Get, "/users", ct);
        using var res = await _http.CreateClient().SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        var data = doc.RootElement.GetProperty("data");
        if (data.GetArrayLength() == 0) return null;
        var u = data[0];
        return new TwitchUser(u.GetProperty("id").GetString()!, u.GetProperty("login").GetString()!, u.GetProperty("display_name").GetString()!);
    }

    /// <summary>
    /// Posts a chat message as <paramref name="sender"/> into the broadcaster's channel. A bot sender needs
    /// user:write:chat and user:bot on its own token plus channel:bot granted by the broadcaster (or moderator status).
    /// </summary>
    public async Task<SendResult> SendChatMessageAsync(TwitchIdentity sender, string broadcasterId, string text, CancellationToken ct)
    {
        var senderId = _auth.Get(sender).AccountId ?? throw new TwitchAuthException("The sending Twitch account has no user id yet. Run the Twitch check in setup.");
        using var req = await BuildAsync(sender, HttpMethod.Post, "/chat/messages", ct);
        req.Content = JsonContent.Create(new { broadcaster_id = broadcasterId, sender_id = senderId, message = text });
        using var res = await _http.CreateClient().SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) return new SendResult(false, FriendlySendError((int)res.StatusCode, body));

        using var doc = JsonDocument.Parse(body);
        var data = doc.RootElement.GetProperty("data");
        if (data.GetArrayLength() == 0) return new SendResult(false, "Empty response");
        var d = data[0];
        var sent = d.TryGetProperty("is_sent", out var s) && s.GetBoolean();
        string? reason = null;
        if (d.TryGetProperty("drop_reason", out var dr) && dr.ValueKind == JsonValueKind.Object)
            reason = dr.TryGetProperty("message", out var m) ? m.GetString() : dr.ToString();
        return new SendResult(sent, reason);
    }

    /// <summary>Subscribes a WebSocket EventSub session to channel.chat.message, reading as <paramref name="reader"/>.</summary>
    /// <summary>Profile pictures for up to 100 user ids per call. Missing users are simply absent from the result.</summary>
    public async Task<Dictionary<string, string>> GetProfileImagesAsync(TwitchIdentity identity, IEnumerable<string> userIds, CancellationToken ct)
    {
        var query = string.Join('&', userIds.Distinct().Take(100).Select(id => "id=" + Uri.EscapeDataString(id)));
        var result = new Dictionary<string, string>();
        if (query.Length == 0) return result;
        using var req = await BuildAsync(identity, HttpMethod.Get, "/users?" + query, ct);
        using var res = await _http.CreateClient().SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return result;
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        foreach (var u in doc.RootElement.GetProperty("data").EnumerateArray())
        {
            var id = u.GetProperty("id").GetString();
            var img = u.TryGetProperty("profile_image_url", out var p) ? p.GetString() : null;
            if (id is not null && !string.IsNullOrEmpty(img)) result[id] = img;
        }
        return result;
    }

    /// <summary>Ban (no duration) or time out (duration in seconds) a user, acting as the broadcaster.</summary>
    public async Task BanAsync(string broadcasterId, string userId, int? durationSeconds, string reason, CancellationToken ct)
    {
        using var req = await BuildAsync(TwitchIdentity.Broadcaster, HttpMethod.Post, $"/moderation/bans?broadcaster_id={broadcasterId}&moderator_id={broadcasterId}", ct);
        req.Content = JsonContent.Create(new { data = new { user_id = userId, duration = durationSeconds, reason } });
        using var res = await _http.CreateClient().SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) throw new TwitchApiException((int)res.StatusCode, await res.Content.ReadAsStringAsync(ct), "ban");
    }

    public async Task UnbanAsync(string broadcasterId, string userId, CancellationToken ct)
    {
        using var req = await BuildAsync(TwitchIdentity.Broadcaster, HttpMethod.Delete, $"/moderation/bans?broadcaster_id={broadcasterId}&moderator_id={broadcasterId}&user_id={userId}", ct);
        using var res = await _http.CreateClient().SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) throw new TwitchApiException((int)res.StatusCode, await res.Content.ReadAsStringAsync(ct), "unban");
    }

    public async Task DeleteMessageAsync(string broadcasterId, string messageId, CancellationToken ct)
    {
        using var req = await BuildAsync(TwitchIdentity.Broadcaster, HttpMethod.Delete, $"/moderation/chat?broadcaster_id={broadcasterId}&moderator_id={broadcasterId}&message_id={Uri.EscapeDataString(messageId)}", ct);
        using var res = await _http.CreateClient().SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) throw new TwitchApiException((int)res.StatusCode, await res.Content.ReadAsStringAsync(ct), "delete the message");
    }

    /// <summary>stream.online and stream.offline for the channel. No scope needed beyond a valid user token.</summary>
    public async Task SubscribeStreamStatusAsync(string broadcasterId, string sessionId, CancellationToken ct)
    {
        await SubscribeAsync(TwitchIdentity.Broadcaster, "stream.online", "1", new { broadcaster_user_id = broadcasterId }, sessionId, ct);
        await SubscribeAsync(TwitchIdentity.Broadcaster, "stream.offline", "1", new { broadcaster_user_id = broadcasterId }, sessionId, ct);
    }

    /// <summary>Is the channel live right now? One cheap Helix call.</summary>
    public async Task<bool> IsLiveAsync(string broadcasterId, CancellationToken ct)
    {
        using var req = await BuildAsync(TwitchIdentity.Broadcaster, HttpMethod.Get, "/streams?user_id=" + Uri.EscapeDataString(broadcasterId), ct);
        using var res = await _http.CreateClient().SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        return doc.RootElement.GetProperty("data").GetArrayLength() > 0;
    }

    /// <summary>Subs, resubs, gifts, raids and other chat notices, delivered to the same reader as chat.</summary>
    public Task SubscribeChatNotificationsAsync(TwitchIdentity reader, string broadcasterId, string sessionId, CancellationToken ct)
    {
        var userId = _auth.Get(reader).AccountId ?? throw new TwitchAuthException("The reading Twitch account has no user id yet. Run the Twitch check in setup.");
        return SubscribeAsync(reader, "channel.chat.notification", "1", new { broadcaster_user_id = broadcasterId, user_id = userId }, sessionId, ct);
    }

    public Task SubscribeChatMessagesAsync(TwitchIdentity reader, string broadcasterId, string sessionId, CancellationToken ct)
    {
        var readerId = _auth.Get(reader).AccountId ?? throw new TwitchAuthException("The reading Twitch account has no user id yet. Run the Twitch check in setup.");
        return SubscribeAsync(reader, "channel.chat.message", "1", new { broadcaster_user_id = broadcasterId, user_id = readerId }, sessionId, ct);
    }

    /// <summary>Creates any EventSub subscription on a WebSocket session, authenticated as <paramref name="identity"/>.</summary>
    public async Task SubscribeAsync(TwitchIdentity identity, string type, string version, object condition, string sessionId, CancellationToken ct)
    {
        using var req = await BuildAsync(identity, HttpMethod.Post, "/eventsub/subscriptions", ct);
        req.Content = JsonContent.Create(new
        {
            type,
            version,
            condition,
            transport = new { method = "websocket", session_id = sessionId },
        });
        using var res = await _http.CreateClient().SendAsync(req, ct);
        if (res.IsSuccessStatusCode) return;
        var body = await res.Content.ReadAsStringAsync(ct);
        var status = (int)res.StatusCode;
        throw status switch
        {
            401 => new TwitchAuthException($"Twitch rejected the token for the {type} subscription. Authorize again."),
            403 when type == "channel.chat.message" && identity == TwitchIdentity.Bot => new TwitchAuthException("Twitch refused to let the bot read this channel. The streamer must authorize Crosstalk (setup step 2) so the bot gets channel access, or make the bot a moderator."),
            403 when type.StartsWith("channel.ban") || type.StartsWith("channel.unban") => new TwitchAuthException("Twitch refused ban sync: the streamer's account needs the channel:moderate permission. Authorize the streamer again."),
            403 => new TwitchAuthException($"Twitch refused the {type} subscription: a required permission is missing. Authorize again."),
            409 => new TwitchAuthException($"Twitch says the {type} subscription already exists on this session."),
            _ => new HttpRequestException($"Twitch EventSub subscription {type} failed ({status}): {body}"),
        };
    }

    static string FriendlySendError(int status, string body) => status switch
    {
        401 => "Twitch rejected the sending account's token. Authorize again.",
        403 => "Twitch refused the message: the sending account lacks permission in this channel. If it is a bot, the streamer must authorize Crosstalk, or make the bot a moderator.",
        422 => "Twitch rejected the message text (too long or not allowed).",
        429 => "Twitch is rate-limiting messages from this account.",
        _ => $"HTTP {status}: {body}",
    };

    async Task<HttpRequestMessage> BuildAsync(TwitchIdentity identity, HttpMethod method, string path, CancellationToken ct)
    {
        var token = await _auth.GetAccessTokenAsync(identity, ct);
        var clientId = _store.Get().Twitch.ClientId ?? throw new TwitchAuthException("Twitch Client ID is missing.");
        var req = new HttpRequestMessage(method, Helix + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("Client-Id", clientId);
        return req;
    }
}

public sealed class TwitchApiException : Exception
{
    public int StatusCode { get; }
    public TwitchApiException(int status, string body, string action) : base(Friendly(status, body, action)) => StatusCode = status;

    static string Friendly(int status, string body, string action) => status switch
    {
        401 => $"Twitch refused to {action}: the streamer's authorization has expired. Authorize Twitch again in Setup.",
        403 => $"Twitch refused to {action}: the streamer's authorization is missing the moderation permissions. Authorize Twitch again in Setup to grant them.",
        400 when body.Contains("already banned", StringComparison.OrdinalIgnoreCase) => "That user is already banned on Twitch.",
        400 when body.Contains("may not be banned", StringComparison.OrdinalIgnoreCase) => "Twitch will not let you ban that user (a moderator or the broadcaster).",
        _ => $"Twitch refused to {action} (HTTP {status}): {body}",
    };
}
