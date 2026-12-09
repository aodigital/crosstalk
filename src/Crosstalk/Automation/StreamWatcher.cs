using System.Text.Json;
using Crosstalk.Config;
using Crosstalk.Credentials;
using Crosstalk.Platforms.Twitch;
using Crosstalk.Platforms.YouTube;
using Crosstalk.Relay;

namespace Crosstalk.Automation;

/// <summary>
/// Starts the relay when the Twitch channel goes live and stops it a few minutes after it ends,
/// using the free stream.online / stream.offline EventSub events. On start it also looks for the
/// YouTube broadcast a few times so the live chat gets selected without anyone touching the dashboard.
/// Runs only while "Start automatically" is on in Settings.
/// </summary>
public sealed class StreamWatcher : BackgroundService
{
    static readonly TimeSpan YouTubeLookupInterval = TimeSpan.FromMinutes(3);
    const int YouTubeLookupAttempts = 8; // 8 × 50 units = 400 units worst case per stream

    readonly SettingsStore _settings;
    readonly CredentialStore _store;
    readonly TwitchApi _twitch;
    readonly YouTubeApi _youtube;
    readonly RelayEngine _relay;
    readonly RelayLog _log;
    readonly ILogger<StreamWatcher> _logger;
    readonly object _lock = new();

    SourceStatus _status = new("Off", null, null, 0);
    DateTimeOffset? _liveSince;
    CancellationTokenSource? _pendingStop;
    CancellationTokenSource? _youtubeLookup;

    public StreamWatcher(SettingsStore settings, CredentialStore store, TwitchApi twitch, YouTubeApi youtube, RelayEngine relay, RelayLog log, ILogger<StreamWatcher> logger)
    {
        _settings = settings;
        _store = store;
        _twitch = twitch;
        _youtube = youtube;
        _relay = relay;
        _log = log;
        _logger = logger;
    }

    public SourceStatus Status { get { lock (_lock) return _status; } }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var settings = _settings.Get();
            var creds = _store.Get();
            if (!settings.AutoStart)
            {
                Set("Off", "Turn on \"Start automatically\" in Settings");
                if (!await Wait(TimeSpan.FromSeconds(5), ct)) break;
                continue;
            }
            if (!creds.Twitch.IsAuthorized || string.IsNullOrEmpty(creds.Twitch.AccountId))
            {
                Set("Not authorized", "Finish Twitch setup first");
                if (!await Wait(TimeSpan.FromSeconds(15), ct)) break;
                continue;
            }

            var broadcasterId = creds.Twitch.AccountId;
            using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watcher = WatchSettingsAsync(session);
            var client = new TwitchEventSubClient("Stream watcher", _logger);
            try
            {
                await client.RunAsync(new TwitchEventSubClient.Hooks(
                    Subscribe: async (sessionId, token) =>
                    {
                        await _twitch.SubscribeStreamStatusAsync(broadcasterId, sessionId, token);
                        await CheckAlreadyLiveAsync(broadcasterId, token);
                    },
                    OnNotification: (payload, token) => HandleAsync(payload, token),
                    OnStatus: (state, detail) => Set(state == "Connected" ? "Connected" : state, state == "Connected" ? Describe() : detail)), session.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Stream watcher stopped unexpectedly; retrying");
                Set("Reconnecting", ex.Message);
                if (!await Wait(TimeSpan.FromSeconds(30), ct)) break;
            }
            finally
            {
                session.Cancel();
                try { await watcher; } catch { }
            }
        }
        Set("Off");
    }

    /// <summary>stream.online only fires on the transition, so ask once whether the channel is live right now.</summary>
    async Task CheckAlreadyLiveAsync(string broadcasterId, CancellationToken ct)
    {
        try
        {
            if (await _twitch.IsLiveAsync(broadcasterId, ct)) await WentLiveAsync("already live when the watcher connected", ct);
            else { lock (_lock) _liveSince = null; }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug("Live check failed: {Message}", ex.Message); }
    }

    async Task HandleAsync(JsonElement payload, CancellationToken ct)
    {
        var type = payload.GetProperty("subscription").GetProperty("type").GetString();
        if (type == "stream.online") await WentLiveAsync("Twitch reports the stream is live", ct);
        else if (type == "stream.offline") WentOffline();
    }

    async Task WentLiveAsync(string why, CancellationToken ct)
    {
        CancellationTokenSource? pending;
        lock (_lock) { pending = _pendingStop; _pendingStop = null; _liveSince ??= DateTimeOffset.UtcNow; }
        pending?.Cancel();
        Set("Connected", Describe());

        if (!_relay.GetState().Running)
        {
            _log.Add("system", "Twitch", null, $"Auto start: {why}; starting the relay");
            _relay.StartRelay();
        }
        var settings = _settings.Get();
        if (settings.AutoDetectYouTube && _store.Get().YouTube.IsAuthorized && string.IsNullOrEmpty(settings.YouTubeLiveChatId))
            StartYouTubeLookup(ct);
    }

    void WentOffline()
    {
        var settings = _settings.Get();
        lock (_lock) _liveSince = null;
        Set("Connected", Describe());
        if (!settings.AutoStop) return;
        var delay = TimeSpan.FromMinutes(Math.Clamp(settings.AutoStopDelayMinutes, 0, 120));
        CancellationTokenSource cts;
        lock (_lock)
        {
            _pendingStop?.Cancel();
            _pendingStop = cts = new CancellationTokenSource();
            _youtubeLookup?.Cancel();
        }
        _log.Add("system", "Twitch", null, delay == TimeSpan.Zero ? "Twitch reports the stream ended; stopping the relay" : $"Twitch reports the stream ended; stopping the relay in {delay.TotalMinutes:0} min unless it comes back");
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, cts.Token);
                if (_relay.GetState().Running) await _relay.StopRelayAsync();
            }
            catch (OperationCanceledException) { }
        });
    }

    void StartYouTubeLookup(CancellationToken ct)
    {
        CancellationTokenSource cts;
        lock (_lock)
        {
            _youtubeLookup?.Cancel();
            _youtubeLookup = cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        }
        _ = Task.Run(async () =>
        {
            for (var attempt = 1; attempt <= YouTubeLookupAttempts && !cts.IsCancellationRequested; attempt++)
            {
                try
                {
                    if (!string.IsNullOrEmpty(_settings.Get().YouTubeLiveChatId)) return;
                    var info = await _youtube.FindActiveBroadcastAsync(cts.Token);
                    if (info is not null)
                    {
                        _settings.Update(s => { s.YouTubeLiveChatId = info.LiveChatId; s.YouTubeVideoId = info.VideoId; s.YouTubeVideoTitle = info.Title; });
                        _log.Add("system", "YouTube", null, $"Auto start: found the YouTube broadcast \"{info.Title}\"");
                        return;
                    }
                    _log.Add("system", "YouTube", null, $"Auto start: no YouTube broadcast yet (check {attempt} of {YouTubeLookupAttempts}, 50 units each)");
                }
                catch (OperationCanceledException) { return; }
                catch (Exception ex)
                {
                    _log.Add("error", "YouTube", null, "Auto start: could not look for the YouTube broadcast", ex.Message);
                    return;
                }
                try { await Task.Delay(YouTubeLookupInterval, cts.Token); } catch (OperationCanceledException) { return; }
            }
            _log.Add("system", "YouTube", null, "Auto start: gave up looking for a YouTube broadcast; paste the stream URL on the dashboard if you are live there");
        });
    }

    async Task WatchSettingsAsync(CancellationTokenSource session)
    {
        try
        {
            while (!session.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), session.Token);
                var creds = _store.Get();
                if (!_settings.Get().AutoStart || !creds.Twitch.IsAuthorized) session.Cancel();
            }
        }
        catch (OperationCanceledException) { }
    }

    string Describe()
    {
        lock (_lock)
            return _liveSince is { } t ? $"live since {t.ToLocalTime():HH:mm}" : "waiting for the stream to start";
    }

    void Set(string state, string? detail = null)
    {
        lock (_lock) _status = new SourceStatus(state, detail, _status.LastMessageAt, _status.MessagesReceived);
    }

    static async Task<bool> Wait(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); return true; }
        catch (OperationCanceledException) { return false; }
    }
}
