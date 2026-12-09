using System.Text;
using System.Text.Json;
using Crosstalk.Config;

namespace Crosstalk.Relay;

/// <summary>
/// Counts what happened during one relay run (one stream, usually): volume per platform, what was
/// relayed or dropped and why, events, top chatters and the YouTube quota it cost. Cheap to keep,
/// and the first thing a streamer asks for after the stream: "how much actually came through?"
/// </summary>
public sealed class SessionStats
{
    public sealed record Chatter(string Platform, string Name, int Messages);

    public sealed record Summary(
        string Id,
        DateTimeOffset StartedAt,
        DateTimeOffset? EndedAt,
        double Minutes,
        bool ShadowMode,
        int TwitchIn,
        int YouTubeIn,
        int RelayedToTwitch,
        int RelayedToYouTube,
        int Shadowed,
        int Dropped,
        IReadOnlyDictionary<string, int> DropReasons,
        IReadOnlyDictionary<string, int> Events,
        IReadOnlyList<Chatter> TopChatters,
        int UniqueChatters,
        int QuotaUnitsUsed)
    {
        public int TotalIn => TwitchIn + YouTubeIn;
        public int Relayed => RelayedToTwitch + RelayedToYouTube;
    }

    readonly object _lock = new();
    bool _active;
    string _id = "";
    DateTimeOffset _startedAt;
    bool _shadow;
    int _quotaAtStart;
    int _twitchIn, _youTubeIn, _toTwitch, _toYouTube, _shadowed, _dropped;
    readonly Dictionary<string, int> _dropReasons = new();
    readonly Dictionary<string, int> _events = new();
    readonly Dictionary<(Platform, string), int> _chatters = new();

    public bool Active { get { lock (_lock) return _active; } }

    public void Begin(bool shadowMode, int quotaUsedNow)
    {
        lock (_lock)
        {
            _active = true;
            _startedAt = DateTimeOffset.UtcNow;
            _id = _startedAt.ToLocalTime().ToString("yyyy-MM-dd-HHmm");
            _shadow = shadowMode;
            _quotaAtStart = quotaUsedNow;
            _twitchIn = _youTubeIn = _toTwitch = _toYouTube = _shadowed = _dropped = 0;
            _dropReasons.Clear();
            _events.Clear();
            _chatters.Clear();
        }
    }

    public void In(ChatMessage msg)
    {
        lock (_lock)
        {
            if (!_active) return;
            if (msg.Platform == Platform.Twitch) _twitchIn++; else _youTubeIn++;
            if (msg.IsEvent) _events[msg.Kind.ToString()] = _events.GetValueOrDefault(msg.Kind.ToString()) + 1;
            var key = (msg.Platform, msg.AuthorName);
            _chatters[key] = _chatters.GetValueOrDefault(key) + 1;
        }
    }

    public void Relayed(Platform target)
    {
        lock (_lock)
        {
            if (!_active) return;
            if (target == Platform.Twitch) _toTwitch++; else _toYouTube++;
        }
    }

    public void ShadowedOne()
    {
        lock (_lock) { if (_active) _shadowed++; }
    }

    public void DroppedOne(string reason)
    {
        lock (_lock)
        {
            if (!_active) return;
            _dropped++;
            var key = NormaliseReason(reason);
            _dropReasons[key] = _dropReasons.GetValueOrDefault(key) + 1;
        }
    }

    /// <summary>"YouTube quota reserve reached (412 units left)" and friends collapse to one bucket.</summary>
    internal static string NormaliseReason(string reason)
    {
        var cut = reason.IndexOf('(');
        if (cut > 0) reason = reason[..cut];
        cut = reason.IndexOf(':');
        if (cut > 0 && reason.StartsWith("blocked", StringComparison.OrdinalIgnoreCase) is false && reason.Contains("mode:")) reason = reason[..cut];
        return reason.Trim().ToLowerInvariant();
    }

    /// <summary>The run so far (or the last finished run if none is active).</summary>
    public Summary Snapshot(int quotaUsedNow) { lock (_lock) return Build(_active ? null : (DateTimeOffset?)_startedAt, quotaUsedNow); }

    public Summary End(int quotaUsedNow)
    {
        lock (_lock)
        {
            var summary = Build(DateTimeOffset.UtcNow, quotaUsedNow);
            _active = false;
            return summary;
        }
    }

    Summary Build(DateTimeOffset? endedAt, int quotaUsedNow)
    {
        var end = endedAt ?? DateTimeOffset.UtcNow;
        var top = _chatters.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key.Item2).Take(10)
            .Select(kv => new Chatter(kv.Key.Item1.ToString(), kv.Key.Item2, kv.Value)).ToList();
        // Quota resets at midnight Pacific; a run across the reset shows up as a smaller number, never negative.
        var quota = Math.Max(0, quotaUsedNow - _quotaAtStart);
        return new Summary(_id, _startedAt, endedAt, Math.Round((end - _startedAt).TotalMinutes, 1), _shadow,
            _twitchIn, _youTubeIn, _toTwitch, _toYouTube, _shadowed, _dropped,
            new Dictionary<string, int>(_dropReasons), new Dictionary<string, int>(_events), top, _chatters.Count, quota);
    }

    public static string OneLine(Summary s) =>
        $"Stream summary: {s.Minutes:0} min, {s.TotalIn} messages in (Twitch {s.TwitchIn}, YouTube {s.YouTubeIn}), " +
        (s.ShadowMode ? $"{s.Shadowed} would have been relayed (shadow mode)" : $"{s.Relayed} relayed ({s.RelayedToYouTube} to YouTube, {s.RelayedToTwitch} to Twitch)") +
        $", {s.Dropped} dropped, {s.QuotaUnitsUsed} YouTube units spent, {s.UniqueChatters} chatters.";

    public static string Csv(Summary s)
    {
        var sb = new StringBuilder();
        sb.AppendLine("section,key,value");
        void Row(string section, string key, object value) => sb.Append(section).Append(',').Append(Quote(key)).Append(',').Append(Quote(value.ToString() ?? "")).AppendLine();
        Row("run", "id", s.Id);
        Row("run", "started", s.StartedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm"));
        Row("run", "ended", s.EndedAt?.ToLocalTime().ToString("yyyy-MM-dd HH:mm") ?? "");
        Row("run", "minutes", s.Minutes);
        Row("run", "shadow mode", s.ShadowMode);
        Row("messages", "twitch in", s.TwitchIn);
        Row("messages", "youtube in", s.YouTubeIn);
        Row("messages", "relayed to twitch", s.RelayedToTwitch);
        Row("messages", "relayed to youtube", s.RelayedToYouTube);
        Row("messages", "shadowed", s.Shadowed);
        Row("messages", "dropped", s.Dropped);
        Row("messages", "unique chatters", s.UniqueChatters);
        Row("quota", "youtube units spent", s.QuotaUnitsUsed);
        foreach (var kv in s.DropReasons.OrderByDescending(kv => kv.Value)) Row("drop reason", kv.Key, kv.Value);
        foreach (var kv in s.Events.OrderByDescending(kv => kv.Value)) Row("event", kv.Key, kv.Value);
        foreach (var c in s.TopChatters) Row("top chatter", $"{c.Platform}: {c.Name}", c.Messages);
        return sb.ToString();
    }

    static string Quote(string v) => v.Contains(',') || v.Contains('"') || v.Contains('\n') ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
}

/// <summary>Keeps the last sessions as JSON files under the data folder.</summary>
public sealed class SessionStore
{
    const int Keep = 60;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    readonly ILogger<SessionStore> _log;

    public SessionStore(ILogger<SessionStore> log) => _log = log;

    public void Save(SessionStats.Summary summary)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.SessionsDir);
            File.WriteAllText(Path.Combine(AppPaths.SessionsDir, summary.Id + ".json"), JsonSerializer.Serialize(summary, Json));
            foreach (var old in Directory.GetFiles(AppPaths.SessionsDir, "*.json").OrderByDescending(f => f).Skip(Keep))
                File.Delete(old);
        }
        catch (Exception ex) { _log.LogWarning("Could not save the stream summary: {Message}", ex.Message); }
    }

    public IReadOnlyList<SessionStats.Summary> List()
    {
        if (!Directory.Exists(AppPaths.SessionsDir)) return [];
        var list = new List<SessionStats.Summary>();
        foreach (var f in Directory.GetFiles(AppPaths.SessionsDir, "*.json").OrderByDescending(f => f))
        {
            try { var s = JsonSerializer.Deserialize<SessionStats.Summary>(File.ReadAllText(f), Json); if (s is not null) list.Add(s); }
            catch (Exception) { /* a corrupt file is not worth failing the page for */ }
        }
        return list;
    }

    public SessionStats.Summary? Get(string id)
    {
        if (id.Any(c => !char.IsLetterOrDigit(c) && c != '-')) return null;
        var path = Path.Combine(AppPaths.SessionsDir, id + ".json");
        if (!File.Exists(path)) return null;
        try { return JsonSerializer.Deserialize<SessionStats.Summary>(File.ReadAllText(path), Json); }
        catch (Exception) { return null; }
    }
}
