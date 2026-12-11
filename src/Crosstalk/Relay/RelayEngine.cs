using Crosstalk.Config;
using Crosstalk.Credentials;
using Crosstalk.Moderation;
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
    readonly ModerationActions _modActions;
    readonly IdentityStore _identities;
    readonly SessionStore _sessions;
    readonly SessionStats _stats = new();
    readonly ILogger<RelayEngine> _logger;
    readonly MessageFilter _filter = new();
    readonly EchoSuppressor _echo = new();
    readonly PostBudget _budget = new();
    readonly List<PostBudget.Pending> _pending = new();
    readonly object _stateLock = new();

    CancellationTokenSource? _runCts;
    Task? _runTask;
    DateTimeOffset? _startedAt;
    int _relayed, _dropped, _shadowed;

    public RelayEngine(SettingsStore settings, CredentialStore store, QuotaMeter quota, RelayLog log, TwitchApi twitch, YouTubeApi youtube,
        TwitchChatSource twitchSource, YouTubeChatSource youtubeSource, TwitchModerationSource twitchModeration, ModerationStore moderation, ModerationActions modActions, IdentityStore identities, SessionStore sessions, ILogger<RelayEngine> logger)
    {
        _sessions = sessions;
        _modActions = modActions;
        _identities = identities;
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
        SourceStatus Twitch, SourceStatus YouTube, SourceStatus TwitchModeration, int Blocked, int PostsLastHour, int Queued);

    public State GetState()
    {
        lock (_stateLock)
            return new State(_runCts is not null, _startedAt, _relayed, _dropped, _shadowed, SourcesImplemented: true,
                _twitchSource.Status, _youtubeSource.Status, _twitchModeration.Status, _moderation.All().Count,
                _budget.PostsLastHour(DateTimeOffset.UtcNow), _pending.Count);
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
            RunGuardedAsync("Twitch moderation", () => _twitchModeration.RunAsync(token)),
            RunGuardedAsync("YouTube post batcher", () => FlushLoopAsync(token)));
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
        if (await TryHandleLinkCommandAsync(msg, settings, ct) is { } linkResult) return linkResult;

        if (_moderation.IsBlocked(msg, out var blockReason)) return Drop(msg, blockReason);

        if (ChatFilter.Check(msg, settings.Filters) is { } hit)
        {
            ApplyFilterAction(msg, hit, settings.Filters);
            return Drop(msg, $"filtered: {hit.Rule} \"{hit.Match}\"");
        }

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

        var line = FormatLine(settings, msg);
        if (target == Platform.YouTube && settings.BatchWindowSeconds > 0)
        {
            lock (_stateLock) _pending.Add(new PostBudget.Pending(msg, line, MessageFilter.MentionsStreamer(msg, streamerName)));
            return "queued for the next YouTube post";
        }
        if (target == Platform.YouTube && settings.MaxPostsPerHour > 0 && !_budget.TryTake(settings.MaxPostsPerHour, DateTimeOffset.UtcNow))
            return Drop(msg, $"posting budget: over {settings.MaxPostsPerHour} posts an hour");
        return await DeliverAsync(msg, target, line, priority: false, settings, creds, ct);
    }

    /// <summary>Every batch window, packs the queued Twitch messages into as few YouTube posts as fit and sends what the hourly cap allows.</summary>
    async Task FlushLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var settings = _settings.Get();
            var window = settings.BatchWindowSeconds > 0 ? settings.BatchWindowSeconds : 2;
            try { await Task.Delay(TimeSpan.FromSeconds(window), ct); } catch (OperationCanceledException) { break; }
            List<PostBudget.Pending> items;
            lock (_stateLock) { if (_pending.Count == 0) continue; items = new List<PostBudget.Pending>(_pending); _pending.Clear(); }
            settings = _settings.Get();
            var creds = _store.Get();
            foreach (var batch in PostBudget.BuildBatches(items, "Twitch", settings.MaxMessageLength))
            {
                if (settings.MaxPostsPerHour > 0 && !_budget.TryTake(settings.MaxPostsPerHour, DateTimeOffset.UtcNow))
                {
                    foreach (var m in batch.Included) Drop(m, $"posting budget: over {settings.MaxPostsPerHour} posts an hour");
                    continue;
                }
                var first = batch.Included[0];
                var label = batch.Included.Count == 1 ? first.AuthorName : $"{batch.Included.Count} Twitch chatters";
                var result = await DeliverAsync(first, Platform.YouTube, batch.Text, priority: false, settings, creds, ct, count: batch.Included.Count, authorLabel: label);
                // The whole post stands or falls together: book the other members the same way as the first.
                if (result.StartsWith("dropped: ", StringComparison.Ordinal)) foreach (var m in batch.Included.Skip(1)) Drop(m, result[9..]);
                else if (result.StartsWith("failed: ", StringComparison.Ordinal)) foreach (var m in batch.Included.Skip(1)) Fail(m, Platform.YouTube, result[8..]);
            }
        }
        lock (_stateLock) _pending.Clear();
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
    async Task<string> DeliverAsync(ChatMessage msg, Platform target, string line, bool priority, RelaySettings settings, CredentialSet creds, CancellationToken ct, int count = 1, string? authorLabel = null)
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
            lock (_stateLock) _shadowed += count;
            for (var i = 0; i < count; i++) _stats.ShadowedOne();
            _log.Add("shadow", target.ToString(), authorLabel ?? msg.AuthorName, line, "would have been sent");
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
            lock (_stateLock) _relayed += count;
            for (var i = 0; i < count; i++) _stats.Relayed(target);
            _log.Add("sent", target.ToString(), authorLabel ?? msg.AuthorName, line, count > 1 ? $"{count} messages in one post" : null);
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
    /// <summary>Word and link hits can also act on the message's own platform: delete it, and time the person out.</summary>
    void ApplyFilterAction(ChatMessage msg, FilterHit hit, FilterSettings f)
    {
        if (f.Action == "drop") return;
        if (msg.Id.StartsWith("test-", StringComparison.Ordinal) || msg.AuthorId.StartsWith("test:", StringComparison.Ordinal))
        {
            _log.Add("system", msg.Platform.ToString(), msg.AuthorName, $"test message: would have been {(f.Action == "timeout" ? "deleted and timed out" : "deleted")} on {msg.Platform}");
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (!msg.IsEvent) await _modActions.ApplyAsync(new ModerationActions.Request(msg.Platform, msg.AuthorId, msg.AuthorName, "delete", msg.Id), CancellationToken.None);
                if (f.Action == "timeout") await _modActions.ApplyAsync(new ModerationActions.Request(msg.Platform, msg.AuthorId, msg.AuthorName, "timeout", Seconds: f.TimeoutSeconds), CancellationToken.None);
            }
            catch (Exception ex)
            {
                _log.Add("error", msg.Platform.ToString(), msg.AuthorName, $"filter hit ({hit.Rule} \"{hit.Match}\") but could not act on {msg.Platform}", ex.Message);
            }
        });
    }

    /// <summary>!link hands out a code; !link CODE in the other chat pairs the two accounts; !unlink undoes it.</summary>
    async Task<string?> TryHandleLinkCommandAsync(ChatMessage msg, RelaySettings settings, CancellationToken ct)
    {
        var text = msg.Text.Trim();
        var isLink = text.Equals("!link", StringComparison.OrdinalIgnoreCase) || text.StartsWith("!link ", StringComparison.OrdinalIgnoreCase);
        var isUnlink = text.Equals("!unlink", StringComparison.OrdinalIgnoreCase);
        if (!isLink && !isUnlink) return null;
        if (!settings.AllowLinkCommand) return "!link is turned off";
        var other = msg.Platform == Platform.Twitch ? Platform.YouTube : Platform.Twitch;
        string reply;
        if (isUnlink)
        {
            var existing = _identities.Find(msg.Platform, msg.AuthorId);
            if (existing is not null) _identities.Unlink(existing.Id);
            reply = existing is null ? $"@{msg.AuthorName} your account was not linked." : $"@{msg.AuthorName} your {msg.Platform} and {other} accounts are no longer linked.";
        }
        else
        {
            var arg = text.Length > 5 ? text[5..].Trim() : "";
            if (arg.Length == 0)
            {
                var existing = _identities.Find(msg.Platform, msg.AuthorId);
                var code = _identities.Begin(msg.Platform, msg.AuthorId, msg.AuthorName);
                reply = (existing is null ? "" : $"@{msg.AuthorName} you are already linked (type !unlink to undo). To link a different account: ")
                      + $"@{msg.AuthorName} your link code is {code}. Type \"!link {code}\" in the {other} chat within 10 minutes.";
            }
            else
            {
                reply = _identities.Complete(arg, msg.Platform, msg.AuthorId, msg.AuthorName, out var link) switch
                {
                    IdentityStore.CompleteResult.Linked => $"@{msg.AuthorName} linked: Twitch {link!.TwitchName} and YouTube {link.YouTubeName} are now the same person to Crosstalk.",
                    IdentityStore.CompleteResult.SamePlatform => $"@{msg.AuthorName} type that code in the {other} chat, not here.",
                    _ => $"@{msg.AuthorName} that code is not valid or has expired. Type !link in the {other} chat to get a new one.",
                };
            }
        }
        _log.Add("system", msg.Platform.ToString(), msg.AuthorName, reply);
        return "!link -> " + await SayAsync(reply, [msg.Platform], "Crosstalk", ct);
    }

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
            case "!relayfilter":
            {
                var sub = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var verb = sub.Length > 0 ? sub[0].ToLowerInvariant() : "list";
                var phrase = sub.Length > 1 ? sub[1] : "";
                if (verb is "add" or "remove" && phrase.Length > 0)
                {
                    _settings.Update(s => s.Filters.BlockedWords = verb == "add"
                        ? s.Filters.BlockedWords.Append(phrase).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
                        : s.Filters.BlockedWords.Where(w => !w.Equals(phrase, StringComparison.OrdinalIgnoreCase)).ToArray());
                    _log.Add("system", msg.Platform.ToString(), msg.AuthorName, verb == "add" ? $"added \"{phrase}\" to the shared word filter" : $"removed \"{phrase}\" from the shared word filter");
                    result = $"filter {verb} {phrase}";
                }
                else
                {
                    var words = _settings.Get().Filters.BlockedWords;
                    _log.Add("system", msg.Platform.ToString(), msg.AuthorName, words.Length == 0 ? "word filter is empty" : $"word filter: {string.Join(", ", words.Take(30))}");
                    result = "listed filter";
                }
                return true;
            }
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
