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

    public async Task<TwitchUser?> GetCurrentUserAsync(CancellationToken ct)
    {
        using var req = await BuildAsync(HttpMethod.Get, "/users", ct);
        using var res = await _http.CreateClient().SendAsync(req, ct);
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        var data = doc.RootElement.GetProperty("data");
        if (data.GetArrayLength() == 0) return null;
        var u = data[0];
        return new TwitchUser(u.GetProperty("id").GetString()!, u.GetProperty("login").GetString()!, u.GetProperty("display_name").GetString()!);
    }

    /// <summary>Posts a chat message. Sender must hold user:write:chat; if sender is not the broadcaster it also needs user:bot and channel:bot (or be a moderator).</summary>
    public async Task<SendResult> SendChatMessageAsync(string broadcasterId, string senderId, string text, CancellationToken ct)
    {
        using var req = await BuildAsync(HttpMethod.Post, "/chat/messages", ct);
        req.Content = JsonContent.Create(new { broadcaster_id = broadcasterId, sender_id = senderId, message = text });
        using var res = await _http.CreateClient().SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) return new SendResult(false, $"HTTP {(int)res.StatusCode}: {body}");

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

    /// <summary>Subscribes a WebSocket EventSub session to channel.chat.message. Needs user:read:chat on the user token.</summary>
    public async Task SubscribeChatMessagesAsync(string broadcasterId, string userId, string sessionId, CancellationToken ct)
    {
        using var req = await BuildAsync(HttpMethod.Post, "/eventsub/subscriptions", ct);
        req.Content = JsonContent.Create(new
        {
            type = "channel.chat.message",
            version = "1",
            condition = new { broadcaster_user_id = broadcasterId, user_id = userId },
            transport = new { method = "websocket", session_id = sessionId },
        });
        using var res = await _http.CreateClient().SendAsync(req, ct);
        if (res.IsSuccessStatusCode) return;
        var body = await res.Content.ReadAsStringAsync(ct);
        var status = (int)res.StatusCode;
        throw status switch
        {
            401 => new TwitchAuthException("Twitch rejected the token for chat subscription. Authorize again."),
            403 => new TwitchAuthException("Twitch refused the chat subscription: the account is missing the user:read:chat or user:bot permission. Authorize again."),
            _ => new HttpRequestException($"Twitch EventSub subscription failed ({status}): {body}"),
        };
    }

    async Task<HttpRequestMessage> BuildAsync(HttpMethod method, string path, CancellationToken ct)
    {
        var token = await _auth.GetAccessTokenAsync(ct);
        var clientId = _store.Get().Twitch.ClientId ?? throw new TwitchAuthException("Twitch Client ID is missing.");
        var req = new HttpRequestMessage(method, Helix + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("Client-Id", clientId);
        return req;
    }
}
