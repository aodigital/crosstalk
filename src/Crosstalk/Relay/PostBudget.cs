namespace Crosstalk.Relay;

/// <summary>
/// Keeps Twitch -> YouTube posting inside a budget, because every post costs 20 of the 10,000 free
/// quota units a day. Two tools, both off by default:
/// an hourly cap (a token bucket, so a short burst is fine but the hourly average holds), and
/// batching, which groups the Twitch messages of the last few seconds into one YouTube post.
/// Events, the streamer's own lines and dock posts never go through here.
/// </summary>
public sealed class PostBudget
{
    readonly object _lock = new();
    readonly Queue<DateTimeOffset> _recent = new();
    double _tokens;
    DateTimeOffset? _last;
    int _perHour;

    /// <summary>Posts made in the last hour (for the dashboard).</summary>
    public int PostsLastHour(DateTimeOffset now)
    {
        lock (_lock) { Trim(now); return _recent.Count; }
    }

    /// <summary>Takes one post from the budget. Always true when the cap is 0 (off).</summary>
    public bool TryTake(int perHour, DateTimeOffset now)
    {
        lock (_lock)
        {
            Trim(now);
            if (perHour <= 0) { _recent.Enqueue(now); return true; }
            var burst = Math.Max(1.0, perHour / 6.0); // ten minutes' worth may go out at once
            if (_perHour != perHour || _last is null) { _tokens = burst; _perHour = perHour; }
            else _tokens = Math.Min(burst, _tokens + (now - _last.Value).TotalHours * perHour);
            _last = now;
            if (_tokens < 1) return false;
            _tokens -= 1;
            _recent.Enqueue(now);
            return true;
        }
    }

    void Trim(DateTimeOffset now)
    {
        while (_recent.Count > 0 && now - _recent.Peek() > TimeSpan.FromHours(1)) _recent.Dequeue();
    }

    public sealed record Pending(ChatMessage Message, string Line, bool Mention);
    public sealed record Batch(string Text, IReadOnlyList<ChatMessage> Included);

    /// <summary>
    /// Packs pending messages into as few posts as fit. Order inside a flush: the streamer and mods first,
    /// then mentions of the streamer, then everyone else oldest first. A message that is alone in its
    /// post keeps the normal single-line format; a shared post reads "[Twitch] ann: hi · bob: hello".
    /// </summary>
    public static List<Batch> BuildBatches(IReadOnlyList<Pending> pending, string platformLabel, int maxLength)
    {
        var ordered = pending
            .Select((p, i) => (p, i))
            .OrderBy(x => x.p.Message.AuthorIsBroadcaster || x.p.Message.AuthorIsModerator ? 0 : x.p.Mention ? 1 : 2)
            .ThenBy(x => x.i)
            .Select(x => x.p)
            .ToList();
        var prefix = $"[{platformLabel}] ";
        var batches = new List<Batch>();
        var members = new List<Pending>();
        var text = "";
        foreach (var p in ordered)
        {
            var piece = $"{p.Message.AuthorName}: {p.Message.Text.Trim().ReplaceLineEndings(" ")}";
            var candidate = members.Count == 0 ? prefix + piece : text + " · " + piece;
            if (members.Count > 0 && candidate.Length > maxLength)
            {
                batches.Add(Close(members, text));
                members = new List<Pending>();
                candidate = prefix + piece;
            }
            members.Add(p);
            text = candidate;
        }
        if (members.Count > 0) batches.Add(Close(members, text));
        return batches;

        Batch Close(List<Pending> group, string joined) => group.Count == 1
            ? new Batch(group[0].Line, [group[0].Message])
            : new Batch(joined.Length <= maxLength ? joined : joined[..(maxLength - 1)] + "…", group.Select(g => g.Message).ToList());
    }
}
