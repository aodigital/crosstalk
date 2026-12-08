using Crosstalk.Config;
using Crosstalk.Credentials;
using Crosstalk.Platforms.Twitch;
using Crosstalk.Platforms.YouTube;

namespace Crosstalk.Relay;

/// <summary>
/// The relay pipeline: incoming message -> echo check -> filter -> direction -> quota budget -> send (or shadow log).
/// Owns the two chat sources: Start runs them, Stop cancels them. The dashboard's test injector feeds
/// <see cref="HandleAsync"/> directly and goes through the exact same path.
/// </summary>
public sealed class RelayEngine : BackgroundService
{
    readonly SettingsStore _settings;
    readonly CredentialStore _store;
    readonly QuotaMeter _quota;
    readonly RelayLog _log;
    readonly TwitchApi _twitch;
    readonly YouTubeApi _youtube;
    readonly TwitchChatSource _twitchSource;
    readonly YouTubeChatSource _youtubeSource;
    readonly ILogger<RelayEngine> _logger;
    readonly MessageFilter _filter = new();
    readonly EchoSuppressor _echo = new();
    readonly object _stateLock = new();

    CancellationTokenSource? _runCts;
    Task? _runTask;
    DateTimeOffset? _startedAt;
    int _relayed, _dropped, _shadowed;

    public RelayEngine(SettingsStore settings, CredentialStore store, QuotaMeter quota, RelayLog log, TwitchApi twitch, YouTubeApi youtube,
        TwitchChatSource twitchSource, YouTubeChatSource youtubeSource, ILogger<RelayEngine> logger)
    {
        _settings = settings;
        _store = store;
        _quota = quota;
        _log = log;
        _twitch = twitch;
        _youtube = youtube;
        _twitchSource = twitchSource;
        _youtubeSource = youtubeSource;
        _logger = logger;
    }

    public sealed record State(bool Running, DateTimeOffset? StartedAt, int Relayed, int Dropped, int Shadowed, bool SourcesImplemented, SourceStatus Twitch, SourceStatus YouTube);

    public State GetState()
    {
        lock (_stateLock)
            return new State(_runCts is not null, _startedAt, _relayed, _dropped, _shadowed, SourcesImplemented: true, _twitchSource.Status, _youtubeSource.Status);
    }

    public void StartRelay()
    {
        CancellationToken token;
        lock (_stateLock)
        {
            if (_runCts is not null) return;
            _runCts = new CancellationTokenSource();
            token = _runCts.Token;
            _startedAt = DateTimeOffset.UtcNow;
            _relayed = _dropped = _shadowed = 0;
        }
        var s = _settings.Get();
        _log.Add("system", null, null, s.ShadowMode ? "Relay started in SHADOW mode: nothing will be posted." : "Relay started: messages will be posted.");
        _runTask = Task.WhenAll(RunSourceAsync(_twitchSource, token), RunSourceAsync(_youtubeSource, token));
    }

    public async Task StopRelayAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_stateLock)
        {
            cts = _runCts;
            task = _runTask;
            _runCts = null;
            _runTask = null;
        }
        if (cts is null) return;
        cts.Cancel();
        if (task is not null)
        {
            try { await task.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (Exception) { /* sources log their own exit */ }
        }
        cts.Dispose();
        _log.Add("system", null, null, "Relay stopped.");
    }

    async Task RunSourceAsync(IChatSource source, CancellationToken ct)
    {
        try
        {
            await source.RunAsync(HandleAsync, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Platform} chat reader crashed", source.Platform);
            _log.Add("error", source.Platform.ToString(), null, $"{source.Platform} chat reader stopped unexpectedly", ex.Message);
        }
    }

    /// <summary>Runs one message through the pipeline. Returns a short description of what happened.</summary>
    public async Task<string> HandleAsync(ChatMessage msg, CancellationToken ct)
    {
        var settings = _settings.Get();
        var creds = _store.Get();
        var platformName = msg.Platform.ToString();

        // Our own relayed lines come back to us as ordinary chat; drop them before they reach the overlay.
        if (_echo.IsEcho(msg, creds.UsesTwitchBot ? creds.TwitchBot.AccountId : null))
        {
            lock (_stateLock) _dropped++;
            _log.Add("drop", platformName, msg.AuthorName, msg.Text, "echo of our own relay");
            return "dropped: echo of our own relay";
        }

        _log.Add("in", platformName, msg.AuthorName, msg.Text);

        var streamerName = creds.Twitch.AccountName ?? creds.YouTube.AccountName;
        var verdict = _filter.Evaluate(msg, settings, streamerName);
        if (!verdict.Relay) return Drop(msg, verdict.Reason ?? "filtered");

        var target = msg.Platform == Platform.Twitch ? Platform.YouTube : Platform.Twitch;
        if (target == Platform.YouTube && !settings.RelayTwitchToYouTube) return Drop(msg, "Twitch -> YouTube is off");
        if (target == Platform.Twitch && !settings.RelayYouTubeToTwitch) return Drop(msg, "YouTube -> Twitch is off");

        var line = FormatLine(settings, msg);

        if (target == Platform.YouTube)
        {
            var q = _quota.Current();
            if (q.Mode == QuotaMeter.Mode.Exhausted) return Drop(msg, $"YouTube quota reserve reached ({q.Remaining} units left)");
            if (q.Mode == QuotaMeter.Mode.Conserve && !MessageFilter.MentionsStreamer(msg, streamerName)) return Drop(msg, "quota conserve mode: not a mention");
            if (!_quota.CanAfford(YouTubeApi.CostInsertMessage)) return Drop(msg, "not enough YouTube quota left");
            if (string.IsNullOrWhiteSpace(settings.YouTubeLiveChatId)) return Drop(msg, "no YouTube live chat selected");
            if (!creds.YouTube.IsAuthorized) return Drop(msg, "YouTube not authorized");
        }
        else
        {
            if (!creds.Twitch.IsAuthorized || creds.Twitch.AccountId is null) return Drop(msg, "Twitch not authorized");
        }

        if (settings.ShadowMode)
        {
            lock (_stateLock) _shadowed++;
            _log.Add("shadow", target.ToString(), msg.AuthorName, line, "would have been sent");
            return "shadow";
        }

        // Remember before sending: the platform can echo the line back to us before the send call returns.
        _echo.RememberSent(target, line);
        try
        {
            if (target == Platform.YouTube)
            {
                await _youtube.SendMessageAsync(settings.YouTubeLiveChatId!, line, ct);
            }
            else
            {
                var sender = creds.UsesTwitchBot ? TwitchIdentity.Bot : TwitchIdentity.Broadcaster;
                var result = await _twitch.SendChatMessageAsync(sender, creds.Twitch.AccountId!, line, ct);
                if (!result.Sent) return Fail(msg, target, result.DropReason ?? "Twitch dropped the message");
            }
            lock (_stateLock) _relayed++;
            _log.Add("sent", target.ToString(), msg.AuthorName, line);
            return "sent";
        }
        catch (Exception ex) when (ex is TwitchAuthException or YouTubeAuthException or YouTubeApiException or HttpRequestException)
        {
            return Fail(msg, target, ex.Message);
        }
    }

    public static string FormatLine(RelaySettings settings, ChatMessage msg)
    {
        var line = settings.Format
            .Replace("{platform}", msg.Platform == Platform.YouTube ? "YT" : "Twitch", StringComparison.OrdinalIgnoreCase)
            .Replace("{author}", msg.AuthorName, StringComparison.OrdinalIgnoreCase)
            .Replace("{text}", msg.Text.Trim(), StringComparison.OrdinalIgnoreCase);
        line = line.ReplaceLineEndings(" ");
        return line.Length <= settings.MaxMessageLength ? line : line[..(settings.MaxMessageLength - 1)] + "…";
    }

    string Drop(ChatMessage msg, string reason)
    {
        lock (_stateLock) _dropped++;
        _log.Add("drop", msg.Platform.ToString(), msg.AuthorName, msg.Text, reason);
        return $"dropped: {reason}";
    }

    string Fail(ChatMessage msg, Platform target, string reason)
    {
        lock (_stateLock) _dropped++;
        _logger.LogWarning("Relay to {Target} failed: {Reason}", target, reason);
        _log.Add("error", target.ToString(), msg.AuthorName, msg.Text, reason);
        return $"failed: {reason}";
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await StopRelayAsync();
        await base.StopAsync(cancellationToken);
    }
}
