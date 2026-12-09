using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Crosstalk.Credentials;

namespace Crosstalk.Platforms.Twitch;

/// <summary>Which Twitch account a token belongs to. Both use the same Client ID.</summary>
public enum TwitchIdentity
{
    /// <summary>The streamer. Grants the app channel access; also posts when there is no bot.</summary>
    Broadcaster,
    /// <summary>Optional dedicated account that reads and posts in the streamer's channel.</summary>
    Bot,
}

/// <summary>
/// Twitch authorization using the Device Code Grant flow. This needs only the streamer's own
/// Client ID (a "Public" client type app), no secret and no redirect URL to type in.
/// Handles two identities: the broadcaster and an optional bot account.
/// </summary>
public sealed class TwitchAuth
{
    /// <summary>The broadcaster grants everything so the app works with or without a bot.</summary>
    public static readonly string[] BroadcasterScopes = ["user:read:chat", "user:write:chat", "user:bot", "channel:bot", "channel:moderate", "moderator:manage:banned_users", "moderator:manage:chat_messages"];
    /// <summary>The bot only needs to act as itself; channel access comes from the broadcaster's channel:bot grant.</summary>
    public static readonly string[] BotScopes = ["user:read:chat", "user:write:chat", "user:bot"];

    const string IdBase = "https://id.twitch.tv/oauth2";
    static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    readonly IHttpClientFactory _http;
    readonly CredentialStore _store;
    readonly ILogger<TwitchAuth> _log;
    readonly SemaphoreSlim _refreshLock = new(1, 1);
    readonly Dictionary<TwitchIdentity, DeviceFlowState> _pending = new();

    public TwitchAuth(IHttpClientFactory http, CredentialStore store, ILogger<TwitchAuth> log)
    {
        _http = http;
        _store = store;
        _log = log;
    }

    public sealed record DeviceFlowStart(string UserCode, string VerificationUri, int ExpiresIn, int Interval);
    public sealed record PollResult(string Status, string? Message, string? AccountName);
    public sealed record Validation(string Login, string UserId, string[] Scopes, int ExpiresIn);
    sealed record DeviceFlowState(string DeviceCode, int Interval, DateTimeOffset ExpiresAt);

    public static string[] ScopesFor(TwitchIdentity identity) => identity == TwitchIdentity.Bot ? BotScopes : BroadcasterScopes;

    static PlatformCredentials Slot(CredentialSet set, TwitchIdentity identity) => identity == TwitchIdentity.Bot ? set.TwitchBot : set.Twitch;

    public PlatformCredentials Get(TwitchIdentity identity) => Slot(_store.Get(), identity);

    public async Task<DeviceFlowStart> StartDeviceFlowAsync(TwitchIdentity identity, CancellationToken ct)
    {
        var clientId = _store.Get().Twitch.ClientId;
        if (string.IsNullOrWhiteSpace(clientId)) throw new TwitchAuthException("Save your Twitch Client ID first.");

        var client = _http.CreateClient();
        using var res = await client.PostAsync($"{IdBase}/device", Form(
            ("client_id", clientId),
            ("scopes", string.Join(' ', ScopesFor(identity)))), ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode)
            throw new TwitchAuthException(ExtractMessage(body) ?? $"Twitch rejected the request ({(int)res.StatusCode}). Check the Client ID.");

        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        var expires = r.GetProperty("expires_in").GetInt32();
        var interval = r.TryGetProperty("interval", out var i) ? Math.Max(i.GetInt32(), 1) : 5;
        lock (_pending)
            _pending[identity] = new DeviceFlowState(r.GetProperty("device_code").GetString()!, interval, DateTimeOffset.UtcNow.AddSeconds(expires));
        return new DeviceFlowStart(r.GetProperty("user_code").GetString()!, r.GetProperty("verification_uri").GetString()!, expires, interval);
    }

    public async Task<PollResult> PollDeviceFlowAsync(TwitchIdentity identity, CancellationToken ct)
    {
        DeviceFlowState? pending;
        lock (_pending) _pending.TryGetValue(identity, out pending);
        if (pending is null) return new("error", "No Twitch authorization is in progress. Start again.", null);
        if (pending.ExpiresAt < DateTimeOffset.UtcNow) { ClearPending(identity); return new("error", "The code expired before it was entered. Start again.", null); }

        var clientId = _store.Get().Twitch.ClientId!;
        var client = _http.CreateClient();
        using var res = await client.PostAsync($"{IdBase}/token", Form(
            ("client_id", clientId),
            ("scopes", string.Join(' ', ScopesFor(identity))),
            ("device_code", pending.DeviceCode),
            ("grant_type", "urn:ietf:params:oauth:grant-type:device_code")), ct);
        var body = await res.Content.ReadAsStringAsync(ct);

        if (res.StatusCode == HttpStatusCode.BadRequest)
        {
            var msg = ExtractMessage(body) ?? "";
            if (msg.Contains("authorization_pending", StringComparison.OrdinalIgnoreCase)) return new("pending", null, null);
            if (msg.Contains("slow_down", StringComparison.OrdinalIgnoreCase)) return new("pending", null, null);
            ClearPending(identity);
            return new("error", msg.Length > 0 ? msg : "Twitch rejected the device code.", null);
        }
        if (!res.IsSuccessStatusCode)
            return new("error", ExtractMessage(body) ?? $"Twitch returned {(int)res.StatusCode}.", null);

        ClearPending(identity);
        var token = JsonSerializer.Deserialize<TokenResponse>(body) ?? throw new TwitchAuthException("Twitch returned an unreadable token response.");
        ApplyToken(identity, token);
        var validation = await ValidateAsync(identity, ct);

        // A bot that is actually the same account as the broadcaster defeats the purpose; flag it.
        if (identity == TwitchIdentity.Bot && validation is not null && validation.UserId == _store.Get().Twitch.AccountId)
        {
            _store.Update(c => c.TwitchBot = new PlatformCredentials());
            return new("error", $"That is the streamer's own account ({validation.Login}). Sign in to Twitch as the bot account first, then start again.", null);
        }
        return new("complete", null, validation?.Login);
    }

    /// <summary>Calls Twitch's validate endpoint, which also refreshes the stored login and user id.</summary>
    public async Task<Validation?> ValidateAsync(TwitchIdentity identity, CancellationToken ct)
    {
        var token = await GetAccessTokenAsync(identity, ct);
        var client = _http.CreateClient();
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{IdBase}/validate");
        req.Headers.Authorization = new AuthenticationHeaderValue("OAuth", token);
        using var res = await client.SendAsync(req, ct);
        if (res.StatusCode == HttpStatusCode.Unauthorized) return null;
        res.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        var r = doc.RootElement;
        var login = r.GetProperty("login").GetString() ?? "";
        var userId = r.GetProperty("user_id").GetString() ?? "";
        var scopes = r.TryGetProperty("scopes", out var s) ? s.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [];
        var expiresIn = r.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 0;

        _store.Update(c =>
        {
            var slot = Slot(c, identity);
            slot.AccountName = login;
            slot.AccountId = userId;
            slot.Scopes = scopes;
        });
        return new Validation(login, userId, scopes, expiresIn);
    }

    /// <summary>Returns a usable access token for the identity, refreshing it first when it is close to expiry.</summary>
    public async Task<string> GetAccessTokenAsync(TwitchIdentity identity, CancellationToken ct)
    {
        var creds = Get(identity);
        if (!creds.IsAuthorized) throw new TwitchAuthException(identity == TwitchIdentity.Bot ? "The Twitch bot account is not authorized." : "Twitch is not authorized yet.");
        if (!creds.TokenNeedsRefresh(RefreshMargin)) return creds.AccessToken!;

        await _refreshLock.WaitAsync(ct);
        try
        {
            creds = Get(identity);
            if (!creds.TokenNeedsRefresh(RefreshMargin)) return creds.AccessToken!;
            if (string.IsNullOrWhiteSpace(creds.RefreshToken)) throw new TwitchAuthException("The Twitch token expired and cannot be refreshed. Authorize again.");

            var clientId = _store.Get().Twitch.ClientId!;
            var client = _http.CreateClient();
            using var res = await client.PostAsync($"{IdBase}/token", Form(
                ("client_id", clientId),
                ("grant_type", "refresh_token"),
                ("refresh_token", creds.RefreshToken!)), ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
            {
                _log.LogWarning("Twitch token refresh failed for {Identity}: {Body}", identity, body);
                _store.Update(c => Slot(c, identity).ClearTokens());
                throw new TwitchAuthException($"Twitch authorization for the {(identity == TwitchIdentity.Bot ? "bot" : "streamer")} account has expired or was revoked. Authorize again.");
            }
            var token = JsonSerializer.Deserialize<TokenResponse>(body) ?? throw new TwitchAuthException("Twitch returned an unreadable token response.");
            ApplyToken(identity, token);
            return token.AccessToken;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    void ClearPending(TwitchIdentity identity)
    {
        lock (_pending) _pending.Remove(identity);
    }

    void ApplyToken(TwitchIdentity identity, TokenResponse token) => _store.Update(c =>
    {
        var slot = Slot(c, identity);
        slot.AccessToken = token.AccessToken;
        if (!string.IsNullOrWhiteSpace(token.RefreshToken)) slot.RefreshToken = token.RefreshToken;
        slot.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn);
        if (token.Scope is { Length: > 0 }) slot.Scopes = token.Scope;
    });

    static FormUrlEncodedContent Form(params (string Key, string Value)[] pairs) =>
        new(pairs.Select(p => new KeyValuePair<string, string>(p.Key, p.Value)));

    static string? ExtractMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var m)) return m.GetString();
        }
        catch (JsonException) { }
        return null;
    }

    sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("scope")] string[]? Scope);
}

public sealed class TwitchAuthException(string message) : Exception(message);
