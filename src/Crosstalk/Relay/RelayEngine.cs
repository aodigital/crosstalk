using Crosstalk.Config;
using Crosstalk.Credentials;
using Crosstalk.Platforms.Twitch;
using Crosstalk.Platforms.YouTube;

namespace Crosstalk.Relay;

/// <summary>
/// The relay pipeline: incoming message -> echo check -> mod commands -> blocklist -> filter -> direction
/// -> quota budget -> send (or shadow log). Owns the chat sources and the Twitch moderation listener:
/// Start runs them, Stop cancels them. The dashboard's test injector feeds <see cref="HandleAsync"/>
/// directly and goes through the exact same path.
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
    readonly TwitchModerationSource _twitchModeration;
    readonly ModerationStore _moderation;
    readonly SessionStore _sessions;
    readonly SessionStats _stats = new();
    readonly ILogger<RelayEngine> _logger;
    readonly MessageFilter _filter = new();
    readonly EchoSuppressor _echo = new();
    readonly object _stateLock = new();

    CancellationTokenSource? _runCts;
    Task? _runTask;
    DateTimeOffset? _startedAt;
    int _relayed, _dropped, _shadowed;

    public RelayEngine(SettingsStore settings, CredentialStore store, QuotaMeter quota, RelayLog log, TwitchApi twitch, YouTubeApi youtube,
        TwitchChatSource twitchSource, YouTubeChatSource youtubeSource, TwitchModerationSource twitchModeration, ModerationStore moderation, SessionStore sessions, ILogger<RelayEngine> logger)
    {
        _sessions = sessions;
        _settings = settings;
        _store = store;
        _quota = quota;
        _log = log;
        _twitch = twitch;
        _youtube = youtube;
        _twitchSource = twitchSource;
        _youtubeSource = youtubeSource;
        _twitchModeration = twitchModeration;
        _moderation = moderation;
        _logger = logger;
    }

    /// <summary>Raised after a run ends with its summary (Discord posts it, the dashboard shows it).</summary>
    public event Action<SessionStats.Summary>? SessionEnded;
    public SessionStats.Summary? LastSession { get; private set; }
    public SessionStats.Summary CurrentSession => _stats.Snapshot(_quota.Current().Used);

    public sealed record State(bool Running, DateTimeOffset? StartedAt, int Relayed, int Dropped, int Shadowed, bool SourcesImplemented,
        SourceStatus Twitch, SourceStatus YouTube, SourceStatus TwitchModeration, int Blocked);

    public State GetState()
    {
        lock (_stateLock)
            return new State(_runCts is not null, _startedAt, _relayed, _dropped, _shadowed, SourcesImplemented: true,
                _twitchSource.Status, _youtubeSource.Status, _twitchModeration.Status, _moderation.All().Count);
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
        _stats.Begin(s.ShadowMode, _quota.Current().Used);
        _log.Add("system", null, null, s.ShadowMode ? "Relay started in SHADOW mode: nothing will be posted." : "Relay started: messages will be posted.");
        _runTask = Task.WhenAll(
            RunSourceAsync(_twitchSource, token),
            RunSourceAsync(_youtubeSource, token),
            RunGuardedAsync("Twitch moderation", () => _twitchModeration.RunAsync(token)));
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
        var summary = _stats.End(_quota.Current().Used);
        LastSession = summary;
        _sessions.Save(summary);
        _log.Add("system", null, null, SessionStats.OneLine(summary));
        try { SessionEnded?.Invoke(summary); } catch (Exception ex) { _logger.LogDebug("SessionEnded handler failed: {Message}", ex.Message); }
    }

    Task RunSourceAsync(IChatSource source, CancellationToken ct) =>
        RunGuardedAsync($"{source.Platform} chat reader", () => source.RunAsync(HandleAsync, ct));

    async Task RunGuardedAsync(string name, Func<Task> run)
    {
        try
        {
            await run();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _logger.LogError(ex, "{Name} crashed", name);
            _log.Add("error", null, null, $"{name} stopped unexpectedly", ex.Message);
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
            _stats.DroppedOne("echo of our own relay");
            _log.Add("drop", platformName, msg.AuthorName, msg.Text, "echo of our own relay");
            return "dropped: echo of our own relay";
        }

        _log.Add("in", platformName, msg.AuthorName, msg.Summary, msg.IsEvent ? msg.EventDetail : null, msg);
        _stats.In(msg);

        if (TryHandleModCommand(msg, out var commandResult)) return commandResult;
        if (await TryHandleBothCommandAsync(msg, ct) is { } bothResult) return bothResult;

        if (_moderation.IsBlocked(msg, out var blockReason)) return Drop(msg, blockReason);

        var streamerName = creds.Twitch.AccountName ?? creds.YouTube.AccountName;
        var target = msg.Platform == Platform.Twitch ? Platform.YouTube : Platform.Twitch;

        if (msg.IsEvent)
        {
            // Events skip the noise filters: a Super Chat with no text is still worth announcing.
            if (!settings.AnnounceEvents) return Drop(msg, "event announcements are off");
            if (target == Platform.YouTube && !settings.RelayTwitchToYouTube) return Drop(msg, "Twitch -> YouTube is off");
            if (target == Platform.Twitch && !settings.RelayYouTubeToTwitch) return Drop(msg, "YouTube -> Twitch is off");
            return await DeliverAsync(msg, target, FormatEventLine(settings, msg), priority: true, settings, creds, ct);
        }

        var verdict = _filter.Evaluate(msg, settings, streamerName);
        if (!verdict.Relay) return Drop(msg, verdict.Reason ?? "filtered");

        if (target == Platform.YouTube && !settings.RelayTwitchToYouTube) return Drop(msg, "Twitch -> YouTube is off");
        if (target == Platform.Twitch && !settings.RelayYouTubeToTwitch) return Drop(msg, "YouTube -> Twitch is off");

        return await DeliverAsync(msg, target, FormatLine(settings, msg), priority: false, settings, creds, ct);
    }

    /// <summary>
    /// Posts a line the streamer or a moderator typed in the dock (or with !both) to the chosen platforms.
    /// Goes through quota and shadow mode like everything else, but never through the filters.
    /// </summary>
    public async Task<string> SayAsync(string text, IReadOnlyCollection<Platform> targets, string author, CancellationToken ct)
    {
        text = text.Trim();
        if (text.Length == 0) return "nothing to send";
        var settings = _settings.Get();
        var creds = _store.Get();
        var results = new List<string>();
        foreach (var target in targets.Distinct())
        {
            var origin = new ChatMessage(target == Platform.Twitch ? Platform.YouTube : Platform.Twitch, Guid.NewGuid().ToString("N"), "crosstalk", author, text, DateTimeOffset.UtcNow);
            var line = text.Length <= settings.MaxMessageLength ? text : text[..(settings.MaxMessageLength - 1)] + "…";
            results.Add($"{target}: {await DeliverAsync(origin, target, line, priority: true, settings, creds, ct)}");
        }
        return string.Join(", ", results);
    }

    /// <summary>Quota check, shadow mode, send, bookkeeping. Priority lines ignore conserve mode (events, the streamer's own posts).</summary>
    async Task<string> DeliverAsync(ChatMessage msg, Platform target, string line, bool priority, RelaySettings settings, CredentialSet creds, CancellationToken ct)
    {
        var streamerName = creds.Twitch.AccountName ?? creds.YouTube.AccountName;
        if (target == Platform.YouTube)
        {
            var q = _quota.Current();
            if (q.Mode == QuotaMeter.Mode.Exhausted) return Drop(msg, $"YouTube quota reserve reached ({q.Remaining} units left)");
            if (q.Mode == QuotaMeter.Mode.Conserve && !priority && !MessageFilter.MentionsStreamer(msg, streamerName)) return Drop(msg, "quota conserve mode: not a mention");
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
            _stats.ShadowedOne();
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
            _stats.Relayed(target);
            _log.Add("sent", target.ToString(), msg.AuthorName, line);
            return "sent";
        }
        catch (Exception ex) when (ex is TwitchAuthException or YouTubeAuthException or YouTubeApiException or HttpRequestException)
        {
            return Fail(msg, target, ex.Message);
        }
    }

    /// <summary>!both text: the streamer or a moderator posts the same line to both platforms at once.</summary>
    async Task<string?> TryHandleBothCommandAsync(ChatMessage msg, CancellationToken ct)
    {
        var text = msg.Text.Trim();
        if (!text.StartsWith("!both ", StringComparison.OrdinalIgnoreCase)) return null;
        if (!(msg.AuthorIsModerator || msg.AuthorIsBroadcaster)) return null;
        var body = text[6..].Trim();
        if (body.Length == 0) return "nothing to send";
        // It was already said on the platform it came from; only the other one needs it.
        var other = msg.Platform == Platform.Twitch ? Platform.YouTube : Platform.Twitch;
        return "!both -> " + await SayAsync(body, [other], msg.AuthorName, ct);
    }

    /// <summary>
    /// Moderators and the streamer can manage the cross-platform blocklist from either chat:
    /// !relayblock name, !relayunblock name, !relayblocked. Never relayed, never counted as drops.
    /// </summary>
    bool TryHandleModCommand(ChatMessage msg, out string result)
    {
        result = "";
        var text = msg.Text.Trim();
        if (!text.StartsWith("!relay", StringComparison.OrdinalIgnoreCase)) return false;
        if (!(msg.AuthorIsModerator || msg.AuthorIsBroadcaster)) return false;

        var parts = text.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var cmd = parts[0].ToLowerInvariant();
        var arg = parts.Length > 1 ? parts[1].TrimStart('@') : "";
        switch (cmd)
        {
            case "!relayblock" when arg.Length > 0:
                _moderation.BlockName(arg, $"!relayblock by {msg.AuthorName} on {msg.Platform}");
                _log.Add("system", msg.Platform.ToString(), msg.AuthorName, $"blocked \"{arg}\" from the relay on all platforms");
                result = $"blocked {arg}";
                return true;
            case "!relayunblock" when arg.Length > 0:
                var removed = _moderation.Unblock(arg);
                _log.Add("system", msg.Platform.ToString(), msg.AuthorName, removed > 0 ? $"unblocked \"{arg}\"" : $"\"{arg}\" was not on the blocklist");
                result = $"unblocked {arg} ({removed})";
                return true;
            case "!relayblocked":
                var names = _moderation.All().Select(e => e.DisplayName).Distinct().Take(20).ToList();
                _log.Add("system", msg.Platform.ToString(), msg.AuthorName, names.Count == 0 ? "blocklist is empty" : $"blocklist: {string.Join(", ", names)}");
                result = "listed";
                return true;
            default:
                return false;
        }
    }

    public static string FormatEventLine(RelaySettings settings, ChatMessage msg)
    {
        var text = string.IsNullOrWhiteSpace(msg.Text) ? "" : ": " + msg.Text.Trim();
        var line = settings.EventFormat
            .Replace("{platform}", msg.Platform == Platform.YouTube ? "YT" : "Twitch", StringComparison.OrdinalIgnoreCase)
            .Replace("{author}", msg.AuthorName, StringComparison.OrdinalIgnoreCase)
            .Replace("{event}", msg.EventText ?? msg.Kind.ToString(), StringComparison.OrdinalIgnoreCase)
            .Replace("{text}", text, StringComparison.OrdinalIgnoreCase);
        line = line.ReplaceLineEndings(" ");
        return line.Length <= settings.MaxMessageLength ? line : line[..(settings.MaxMessageLength - 1)] + "…";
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
        _stats.DroppedOne(reason);
        _log.Add("drop", msg.Platform.ToString(), msg.AuthorName, msg.Text, reason);
        return $"dropped: {reason}";
    }

    string Fail(ChatMessage msg, Platform target, string reason)
    {
        lock (_stateLock) _dropped++;
        _stats.DroppedOne("send failed");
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
