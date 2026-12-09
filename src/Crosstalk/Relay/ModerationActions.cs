using Crosstalk.Config;
using Crosstalk.Credentials;
using Crosstalk.Moderation;
using Crosstalk.Platforms.Twitch;
using Crosstalk.Platforms.YouTube;

namespace Crosstalk.Relay;

/// <summary>
/// Moderation from the OBS dock: act on the viewer's own platform (timeout, ban, unban, delete) and,
/// for "block", only on the relay. Platform bans come back to us as ban events and land on the
/// blocklist by themselves, so a ban here also stops the relay everywhere.
/// </summary>
public sealed class ModerationActions
{
    public sealed record Request(Platform Platform, string AuthorId, string AuthorName, string Action, string? MessageId = null, int? Seconds = null);

    readonly TwitchApi _twitch;
    readonly YouTubeApi _youtube;
    readonly CredentialStore _store;
    readonly SettingsStore _settings;
    readonly ModerationStore _blocklist;
    readonly IdentityStore _identities;
    readonly RelayLog _log;

    public ModerationActions(TwitchApi twitch, YouTubeApi youtube, CredentialStore store, SettingsStore settings, ModerationStore blocklist, IdentityStore identities, RelayLog log)
    {
        _identities = identities;
        _twitch = twitch;
        _youtube = youtube;
        _store = store;
        _settings = settings;
        _blocklist = blocklist;
        _log = log;
    }

    public async Task<string> ApplyAsync(Request req, CancellationToken ct)
    {
        var name = string.IsNullOrWhiteSpace(req.AuthorName) ? req.AuthorId : req.AuthorName.Trim();
        var action = req.Action.ToLowerInvariant();
        string outcome;
        switch (action)
        {
            case "block":
                _blocklist.Block(req.Platform, req.AuthorId, name, null, "dock");
                if (_identities.Counterpart(req.Platform, req.AuthorId) is { } twin) _blocklist.Block(twin.Platform, twin.Id, twin.Name, null, "dock (linked account)");
                outcome = $"{name} is blocked from the relay on all platforms";
                break;
            case "unblock":
                _blocklist.UnblockOnPlatform(req.Platform, req.AuthorId, name);
                _blocklist.Unblock(name);
                if (_identities.Counterpart(req.Platform, req.AuthorId) is { } other) { _blocklist.UnblockOnPlatform(other.Platform, other.Id, other.Name); _blocklist.Unblock(other.Name); }
                outcome = $"{name} is no longer blocked from the relay";
                break;
            case "timeout":
            case "ban":
            {
                var seconds = action == "timeout" ? Math.Clamp(req.Seconds ?? 600, 1, 1_209_600) : (int?)null;
                if (req.Platform == Platform.Twitch)
                {
                    var broadcasterId = _store.Get().Twitch.AccountId ?? throw new InvalidOperationException("Twitch is not authorized.");
                    await _twitch.BanAsync(broadcasterId, req.AuthorId, seconds, "via Crosstalk dock", ct);
                }
                else
                {
                    var liveChatId = _settings.Get().YouTubeLiveChatId ?? throw new InvalidOperationException("No YouTube live chat is selected.");
                    await _youtube.BanAsync(liveChatId, req.AuthorId, seconds, ct);
                }
                // The platform's own ban event will arrive too; blocking now keeps the relay consistent even if it is late.
                _blocklist.Block(req.Platform, req.AuthorId, name, seconds is { } s ? TimeSpan.FromSeconds(s) : null, $"{req.Platform} {action} from dock");
                outcome = seconds is { } sec ? $"{name} timed out on {req.Platform} for {FormatDuration(sec)}" : $"{name} banned on {req.Platform}";
                break;
            }
            case "unban":
                if (req.Platform == Platform.Twitch)
                {
                    var broadcasterId = _store.Get().Twitch.AccountId ?? throw new InvalidOperationException("Twitch is not authorized.");
                    await _twitch.UnbanAsync(broadcasterId, req.AuthorId, ct);
                }
                else throw new InvalidOperationException("YouTube bans can only be lifted in YouTube Studio.");
                _blocklist.UnblockOnPlatform(req.Platform, req.AuthorId, name);
                outcome = $"{name} unbanned on {req.Platform}";
                break;
            case "delete":
                if (string.IsNullOrEmpty(req.MessageId)) throw new InvalidOperationException("No message id.");
                if (req.MessageId.StartsWith("test", StringComparison.Ordinal) || req.MessageId.Length == 32 && !req.MessageId.Contains('-') && req.Platform == Platform.Twitch)
                    throw new InvalidOperationException("That was a test message, there is nothing to delete on the platform.");
                if (req.Platform == Platform.Twitch)
                {
                    var broadcasterId = _store.Get().Twitch.AccountId ?? throw new InvalidOperationException("Twitch is not authorized.");
                    await _twitch.DeleteMessageAsync(broadcasterId, req.MessageId, ct);
                }
                else await _youtube.DeleteMessageAsync(req.MessageId, ct);
                outcome = $"message from {name} deleted on {req.Platform}";
                break;
            default:
                throw new InvalidOperationException($"Unknown action '{req.Action}'.");
        }
        _log.Add("system", req.Platform.ToString(), name, outcome);
        return outcome;
    }

    static string FormatDuration(int seconds) => seconds switch
    {
        < 60 => $"{seconds}s",
        < 3600 => $"{seconds / 60}m",
        < 86400 => $"{seconds / 3600}h",
        _ => $"{seconds / 86400}d",
    };
}
