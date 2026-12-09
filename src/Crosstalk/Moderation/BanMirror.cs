using Crosstalk.Config;
using Crosstalk.Relay;

namespace Crosstalk.Moderation;

/// <summary>
/// When a linked viewer is banned or timed out on one platform, does the same to their account on the
/// other. Listens to the ban events the platforms send us, so a ban from the dock, from Twitch's own
/// mod tools or from YouTube Studio all count. Remembers what it just did so the echo of its own
/// mirrored ban does not bounce back.
/// </summary>
public sealed class BanMirror : IHostedService
{
    static readonly TimeSpan EchoWindow = TimeSpan.FromMinutes(3);

    readonly ModerationStore _blocklist;
    readonly IdentityStore _identities;
    readonly ModerationActions _actions;
    readonly SettingsStore _settings;
    readonly RelayLog _log;
    readonly ILogger<BanMirror> _logger;
    readonly object _lock = new();
    readonly Dictionary<(Platform, string), DateTimeOffset> _justActed = new();

    public BanMirror(ModerationStore blocklist, IdentityStore identities, ModerationActions actions, SettingsStore settings, RelayLog log, ILogger<BanMirror> logger)
    {
        _blocklist = blocklist;
        _identities = identities;
        _actions = actions;
        _settings = settings;
        _log = log;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken ct)
    {
        _blocklist.BanSeen += OnBan;
        _blocklist.UnbanSeen += OnUnban;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        _blocklist.BanSeen -= OnBan;
        _blocklist.UnbanSeen -= OnUnban;
        return Task.CompletedTask;
    }

    void OnBan(Platform platform, string? authorId, string name, TimeSpan? duration) => Mirror(platform, authorId, name, duration is { } d ? "timeout" : "ban", duration);
    void OnUnban(Platform platform, string? authorId, string name) => Mirror(platform, authorId, name, "unban", null);

    void Mirror(Platform platform, string? authorId, string name, string action, TimeSpan? duration)
    {
        if (!_settings.Get().MirrorBans || string.IsNullOrEmpty(authorId)) return;
        if (WasOurs(platform, authorId)) return;
        var other = _identities.Counterpart(platform, authorId);
        if (other is null) return;
        var (otherPlatform, otherId, otherName) = other.Value;
        lock (_lock) _justActed[(otherPlatform, otherId)] = DateTimeOffset.UtcNow;
        _ = Task.Run(async () =>
        {
            try
            {
                var seconds = duration is { } d ? (int?)Math.Clamp((int)Math.Ceiling(d.TotalSeconds), 1, 1_209_600) : null;
                var outcome = await _actions.ApplyAsync(new ModerationActions.Request(otherPlatform, otherId, otherName, action, Seconds: seconds), CancellationToken.None);
                _log.Add("system", otherPlatform.ToString(), otherName, $"mirrored from {platform}: {name} was {Past(action)} there, so {outcome}");
            }
            catch (Exception ex)
            {
                lock (_lock) _justActed.Remove((otherPlatform, otherId));
                _log.Add("error", otherPlatform.ToString(), otherName, $"could not mirror the {action} of {name} from {platform}", ex.Message);
                _logger.LogDebug(ex, "Ban mirror failed");
            }
        });
    }

    static string Past(string action) => action switch { "ban" => "banned", "timeout" => "timed out", "unban" => "unbanned", _ => action };

    bool WasOurs(Platform platform, string authorId)
    {
        lock (_lock)
        {
            foreach (var old in _justActed.Where(kv => DateTimeOffset.UtcNow - kv.Value > EchoWindow).Select(kv => kv.Key).ToList()) _justActed.Remove(old);
            return _justActed.Remove((platform, authorId));
        }
    }
}
