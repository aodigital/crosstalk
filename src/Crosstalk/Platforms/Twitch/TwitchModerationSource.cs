using System.Text.Json;
using Crosstalk.Credentials;
using Crosstalk.Relay;

namespace Crosstalk.Platforms.Twitch;

/// <summary>
/// Listens for bans, timeouts and unbans in the streamer's channel (channel.ban / channel.unban) and
/// mirrors them into the blocklist. Always runs as the streamer, because those events need the
/// channel:moderate permission that only the broadcaster can grant.
/// </summary>
public sealed class TwitchModerationSource
{
    readonly TwitchApi _api;
    readonly CredentialStore _store;
    readonly ModerationStore _moderation;
    readonly RelayLog _relayLog;
    readonly ILogger<TwitchModerationSource> _log;
    readonly object _lock = new();
    string _state = "Stopped";
    string? _detail;

    public TwitchModerationSource(TwitchApi api, CredentialStore store, ModerationStore moderation, RelayLog relayLog, ILogger<TwitchModerationSource> log)
    {
        _api = api;
        _store = store;
        _moderation = moderation;
        _relayLog = relayLog;
        _log = log;
    }

    public SourceStatus Status
    {
        get { lock (_lock) return new SourceStatus(_state, _detail, null, 0); }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var broadcaster = _store.Get().Twitch;
            if (!broadcaster.IsAuthorized || string.IsNullOrEmpty(broadcaster.AccountId))
            {
                Set("Not authorized", "Finish Twitch setup first");
                if (!await Delay(TimeSpan.FromSeconds(15), ct)) break;
                continue;
            }
            if (!broadcaster.Scopes.Contains("channel:moderate"))
            {
                Set("Not authorized", "Authorize the streamer's Twitch account again to enable ban sync");
                if (!await Delay(TimeSpan.FromSeconds(60), ct)) break;
                continue;
            }
            var broadcasterId = broadcaster.AccountId;
            var client = new TwitchEventSubClient("Twitch moderation", _log);
            try
            {
                await client.RunAsync(new TwitchEventSubClient.Hooks(
                    Subscribe: async (sessionId, token) =>
                    {
                        await _api.SubscribeAsync(TwitchIdentity.Broadcaster, "channel.ban", "1", new { broadcaster_user_id = broadcasterId }, sessionId, token);
                        await _api.SubscribeAsync(TwitchIdentity.Broadcaster, "channel.unban", "1", new { broadcaster_user_id = broadcasterId }, sessionId, token);
                    },
                    OnNotification: Handle,
                    OnStatus: Set), ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
        }
        Set("Stopped", null);
    }

    Task Handle(JsonElement payload, CancellationToken ct)
    {
        var type = payload.GetProperty("subscription").GetProperty("type").GetString();
        var ev = payload.GetProperty("event");
        var userId = ev.TryGetProperty("user_id", out var uid) ? uid.GetString() : null;
        var name = ev.TryGetProperty("user_name", out var un) ? un.GetString() ?? "" : ev.TryGetProperty("user_login", out var ul) ? ul.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(name)) return Task.CompletedTask;

        if (type == "channel.ban")
        {
            var permanent = ev.TryGetProperty("is_permanent", out var p) && p.ValueKind == JsonValueKind.True;
            TimeSpan? duration = null;
            if (!permanent && ev.TryGetProperty("ends_at", out var ends) && ends.ValueKind == JsonValueKind.String && ends.TryGetDateTimeOffset(out var endsAt))
                duration = endsAt - DateTimeOffset.UtcNow;
            var reason = ev.TryGetProperty("reason", out var r) ? r.GetString() : null;
            _moderation.BlockFromPlatform(Platform.Twitch, userId, name, duration, "Twitch ban");
            _relayLog.Add("system", "Twitch", name, permanent ? "banned on Twitch; relay blocked everywhere" : $"timed out on Twitch for {FormatDuration(duration)}; relay blocked", reason);
        }
        else if (type == "channel.unban")
        {
            var removed = _moderation.UnblockFromPlatform(Platform.Twitch, userId, name);
            if (removed > 0) _relayLog.Add("system", "Twitch", name, "unbanned on Twitch; relay block lifted");
        }
        return Task.CompletedTask;
    }

    static string FormatDuration(TimeSpan? d) => d is null ? "?" : d.Value.TotalHours >= 1 ? $"{(int)d.Value.TotalHours}h" : d.Value.TotalMinutes >= 1 ? $"{(int)d.Value.TotalMinutes}m" : $"{(int)d.Value.TotalSeconds}s";

    void Set(string state, string? detail)
    {
        lock (_lock) { _state = state; _detail = detail; }
    }

    static async Task<bool> Delay(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); return true; }
        catch (OperationCanceledException) { return false; }
    }
}
