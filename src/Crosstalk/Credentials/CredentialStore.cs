using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Crosstalk.Config;

namespace Crosstalk.Credentials;

/// <summary>
/// Holds the streamer's own API credentials for each platform. On Windows the file is encrypted
/// with DPAPI for the current user; elsewhere it is written as plain JSON with a warning.
/// Secrets never leave this process except to the platform that issued them.
/// </summary>
public sealed class CredentialStore
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("crosstalk-credentials-v1");

    readonly object _lock = new();
    readonly ILogger<CredentialStore> _log;
    CredentialSet _set;

    public CredentialStore(ILogger<CredentialStore> log)
    {
        _log = log;
        _set = Load();
    }

    public CredentialSet Get()
    {
        lock (_lock) return _set.Clone();
    }

    public void Update(Action<CredentialSet> mutate)
    {
        lock (_lock)
        {
            var next = _set.Clone();
            mutate(next);
            _set = next;
            Save(next);
        }
    }

    /// <summary>A view of the store that is safe to send to the browser: no tokens, no secrets.</summary>
    public CredentialStatus Status()
    {
        var s = Get();
        return new CredentialStatus(Describe(s.Twitch, requiresSecret: false), Describe(s.TwitchBot, requiresSecret: false), Describe(s.YouTube, requiresSecret: true),
            new DiscordStatus(!string.IsNullOrWhiteSpace(s.DiscordWebhookUrl), string.IsNullOrWhiteSpace(s.DiscordWebhookUrl) ? null : "…" + s.DiscordWebhookUrl.Trim().TrimEnd('/')[^6..]));
    }

    static PlatformStatus Describe(PlatformCredentials c, bool requiresSecret) => new(
        HasApp: c.HasApp && (!requiresSecret || !string.IsNullOrWhiteSpace(c.ClientSecret)),
        Authorized: c.IsAuthorized,
        AccountName: c.AccountName,
        AccountId: c.AccountId,
        Scopes: c.Scopes,
        ClientIdHint: string.IsNullOrEmpty(c.ClientId) ? null : Mask(c.ClientId));

    static string Mask(string value) => value.Length <= 8 ? "••••" : $"{value[..4]}…{value[^4..]}";

    CredentialSet Load()
    {
        try
        {
            if (!File.Exists(AppPaths.CredentialsFile)) return new CredentialSet();
            var bytes = File.ReadAllBytes(AppPaths.CredentialsFile);
            var json = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? Encoding.UTF8.GetString(ProtectedData.Unprotect(bytes, Entropy, DataProtectionScope.CurrentUser))
                : Encoding.UTF8.GetString(bytes);
            return JsonSerializer.Deserialize<CredentialSet>(json, Json) ?? new CredentialSet();
        }
        catch (Exception ex)
        {
            _log.LogWarning("Stored credentials could not be read ({Message}). Starting with an empty credential set.", ex.Message);
            return new CredentialSet();
        }
    }

    void Save(CredentialSet set)
    {
        var json = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(set, Json));
        byte[] bytes;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            bytes = ProtectedData.Protect(json, Entropy, DataProtectionScope.CurrentUser);
        }
        else
        {
            _log.LogWarning("DPAPI is Windows-only; credentials are being stored unencrypted at {Path}.", AppPaths.CredentialsFile);
            bytes = json;
        }
        var tmp = AppPaths.CredentialsFile + ".tmp";
        File.WriteAllBytes(tmp, bytes);
        File.Move(tmp, AppPaths.CredentialsFile, overwrite: true);
    }
}

public sealed class CredentialSet
{
    /// <summary>The streamer's own Twitch account. Grants the app access to the channel and, with no bot, also posts.</summary>
    public PlatformCredentials Twitch { get; set; } = new();

    /// <summary>Optional separate Twitch account that posts relayed lines. Shares the Client ID with <see cref="Twitch"/>.</summary>
    public PlatformCredentials TwitchBot { get; set; } = new();

    /// <summary>The Google account that posts to YouTube: the streamer's own channel or a dedicated bot channel.</summary>
    public PlatformCredentials YouTube { get; set; } = new();

    /// <summary>Optional Discord webhook for alerts. Anyone holding the URL can post to that channel, so it lives here, encrypted.</summary>
    public string? DiscordWebhookUrl { get; set; }

    public bool UsesTwitchBot => TwitchBot.IsAuthorized && !string.IsNullOrEmpty(TwitchBot.AccountId);

    public CredentialSet Clone() => new() { Twitch = Twitch.Clone(), TwitchBot = TwitchBot.Clone(), YouTube = YouTube.Clone(), DiscordWebhookUrl = DiscordWebhookUrl };
}

public sealed class PlatformCredentials
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }
    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public string? AccountId { get; set; }
    public string? AccountName { get; set; }
    public string[] Scopes { get; set; } = [];

    public bool HasApp => !string.IsNullOrWhiteSpace(ClientId);

    public bool IsAuthorized =>
        !string.IsNullOrWhiteSpace(RefreshToken) ||
        (!string.IsNullOrWhiteSpace(AccessToken) && ExpiresAt is { } exp && exp > DateTimeOffset.UtcNow);

    public bool TokenNeedsRefresh(TimeSpan margin) =>
        string.IsNullOrWhiteSpace(AccessToken) || ExpiresAt is null || ExpiresAt <= DateTimeOffset.UtcNow + margin;

    public void ClearTokens()
    {
        AccessToken = null;
        RefreshToken = null;
        ExpiresAt = null;
        AccountId = null;
        AccountName = null;
        Scopes = [];
    }

    public PlatformCredentials Clone() => new()
    {
        ClientId = ClientId, ClientSecret = ClientSecret, AccessToken = AccessToken, RefreshToken = RefreshToken,
        ExpiresAt = ExpiresAt, AccountId = AccountId, AccountName = AccountName, Scopes = (string[])Scopes.Clone(),
    };
}

public sealed record CredentialStatus(PlatformStatus Twitch, PlatformStatus TwitchBot, PlatformStatus YouTube, DiscordStatus Discord);

public sealed record DiscordStatus(bool Configured, string? Hint);

public sealed record PlatformStatus(bool HasApp, bool Authorized, string? AccountName, string? AccountId, string[] Scopes, string? ClientIdHint);
