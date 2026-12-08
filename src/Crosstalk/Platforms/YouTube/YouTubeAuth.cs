using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Crosstalk.Credentials;

namespace Crosstalk.Platforms.YouTube;

/// <summary>
/// Google OAuth for an installed ("Desktop app") client: authorization code + PKCE, with the
/// browser redirected back to this app's loopback address. The streamer supplies their own
/// Client ID and secret from their own Google Cloud project.
/// </summary>
public sealed class YouTubeAuth
{
    public const string Scope = "https://www.googleapis.com/auth/youtube.force-ssl";
    const string AuthEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(5);

    readonly IHttpClientFactory _http;
    readonly CredentialStore _store;
    readonly ILogger<YouTubeAuth> _log;
    readonly SemaphoreSlim _refreshLock = new(1, 1);
    Pending? _pending;

    public YouTubeAuth(IHttpClientFactory http, CredentialStore store, ILogger<YouTubeAuth> log)
    {
        _http = http;
        _store = store;
        _log = log;
    }

    sealed record Pending(string State, string Verifier, string RedirectUri, DateTimeOffset ExpiresAt);

    /// <summary>Builds the Google consent URL. The browser will land on <paramref name="redirectUri"/> afterwards.</summary>
    public string StartAuthorization(string redirectUri)
    {
        var creds = _store.Get().YouTube;
        if (!creds.HasApp || string.IsNullOrWhiteSpace(creds.ClientSecret))
            throw new YouTubeAuthException("Save your Google Client ID and Client secret first.");

        var state = RandomUrlSafe(24);
        var verifier = RandomUrlSafe(64);
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        _pending = new Pending(state, verifier, redirectUri, DateTimeOffset.UtcNow.AddMinutes(15));

        var q = new Dictionary<string, string>
        {
            ["client_id"] = creds.ClientId!,
            ["redirect_uri"] = redirectUri,
            ["response_type"] = "code",
            ["scope"] = Scope,
            ["state"] = state,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["access_type"] = "offline",
            ["prompt"] = "consent",
            ["include_granted_scopes"] = "true",
        };
        return AuthEndpoint + "?" + string.Join('&', q.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
    }

    /// <summary>Handles the loopback redirect: verifies state, exchanges the code, stores tokens.</summary>
    public async Task CompleteAuthorizationAsync(string? code, string? state, string? error, CancellationToken ct)
    {
        var pending = _pending;
        _pending = null;
        if (!string.IsNullOrEmpty(error)) throw new YouTubeAuthException($"Google reported: {error}");
        if (pending is null || pending.ExpiresAt < DateTimeOffset.UtcNow) throw new YouTubeAuthException("The sign-in took too long or was not started from Crosstalk. Start again.");
        if (string.IsNullOrEmpty(code) || state != pending.State) throw new YouTubeAuthException("The sign-in response did not match the request. Start again.");

        var creds = _store.Get().YouTube;
        var client = _http.CreateClient();
        using var res = await client.PostAsync(TokenEndpoint, Form(
            ("code", code),
            ("client_id", creds.ClientId!),
            ("client_secret", creds.ClientSecret!),
            ("redirect_uri", pending.RedirectUri),
            ("grant_type", "authorization_code"),
            ("code_verifier", pending.Verifier)), ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new YouTubeAuthException(ExtractError(body) ?? $"Google rejected the token exchange ({(int)res.StatusCode}).");

        var token = JsonSerializer.Deserialize<TokenResponse>(body) ?? throw new YouTubeAuthException("Google returned an unreadable token response.");
        if (string.IsNullOrWhiteSpace(token.RefreshToken))
            throw new YouTubeAuthException("Google did not return a refresh token. Remove Crosstalk from your Google account's third-party access page and authorize again.");
        ApplyToken(token);
    }

    public async Task<string> GetAccessTokenAsync(CancellationToken ct)
    {
        var creds = _store.Get().YouTube;
        if (!creds.IsAuthorized) throw new YouTubeAuthException("YouTube is not authorized yet.");
        if (!creds.TokenNeedsRefresh(RefreshMargin)) return creds.AccessToken!;

        await _refreshLock.WaitAsync(ct);
        try
        {
            creds = _store.Get().YouTube;
            if (!creds.TokenNeedsRefresh(RefreshMargin)) return creds.AccessToken!;

            var client = _http.CreateClient();
            using var res = await client.PostAsync(TokenEndpoint, Form(
                ("client_id", creds.ClientId!),
                ("client_secret", creds.ClientSecret ?? ""),
                ("grant_type", "refresh_token"),
                ("refresh_token", creds.RefreshToken!)), ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
            {
                _log.LogWarning("Google token refresh failed: {Body}", body);
                var err = ExtractError(body) ?? "";
                // invalid_grant = revoked, or the consent screen is still in Testing mode and the 7-day limit hit.
                if (err.Contains("invalid_grant", StringComparison.OrdinalIgnoreCase))
                {
                    _store.Update(c => c.YouTube.ClearTokens());
                    throw new YouTubeAuthException("Google authorization has expired or was revoked. If this keeps happening weekly, publish the consent screen (wizard step 3). Authorize again.");
                }
                throw new YouTubeAuthException(err.Length > 0 ? err : "Google refused to refresh the token.");
            }
            var token = JsonSerializer.Deserialize<TokenResponse>(body) ?? throw new YouTubeAuthException("Google returned an unreadable token response.");
            ApplyToken(token);
            return token.AccessToken;
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    void ApplyToken(TokenResponse token) => _store.Update(c =>
    {
        c.YouTube.AccessToken = token.AccessToken;
        if (!string.IsNullOrWhiteSpace(token.RefreshToken)) c.YouTube.RefreshToken = token.RefreshToken;
        c.YouTube.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn);
        if (!string.IsNullOrWhiteSpace(token.Scope)) c.YouTube.Scopes = token.Scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    });

    static FormUrlEncodedContent Form(params (string Key, string Value)[] pairs) =>
        new(pairs.Select(p => new KeyValuePair<string, string>(p.Key, p.Value)));

    static string? ExtractError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var r = doc.RootElement;
            var err = r.TryGetProperty("error", out var e) ? (e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString()) : null;
            var desc = r.TryGetProperty("error_description", out var d) ? d.GetString() : null;
            return desc is null ? err : $"{err}: {desc}";
        }
        catch (JsonException) { return null; }
    }

    static string RandomUrlSafe(int bytes) => Base64Url(RandomNumberGenerator.GetBytes(bytes));
    static string Base64Url(byte[] data) => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    sealed record TokenResponse(
        [property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("scope")] string? Scope);
}

public sealed class YouTubeAuthException(string message) : Exception(message);
