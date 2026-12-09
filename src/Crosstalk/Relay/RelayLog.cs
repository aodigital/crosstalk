using System.Threading.Channels;

namespace Crosstalk.Relay;

/// <summary>In-memory activity log for the dashboard and overlay, plus a fan-out for server-sent events.</summary>
public sealed class RelayLog
{
    const int Capacity = 500;
    readonly Config.FileLogSink? _file;

    public RelayLog(Config.FileLogSink? file = null) => _file = file;
    readonly object _lock = new();
    readonly LinkedList<LogEntry> _entries = new();
    readonly List<Channel<LogEntry>> _subscribers = new();
    long _seq;

    public sealed record LogEntry(long Seq, DateTimeOffset At, string Kind, string? Platform, string? Author, string Text, string? Detail, ChatMessage? Message = null);

    public LogEntry Add(string kind, string? platform, string? author, string text, string? detail = null, ChatMessage? message = null)
    {
        LogEntry entry;
        Channel<LogEntry>[] subs;
        lock (_lock)
        {
            entry = new LogEntry(++_seq, DateTimeOffset.UtcNow, kind, platform, author, text, detail, message);
            _entries.AddLast(entry);
            while (_entries.Count > Capacity) _entries.RemoveFirst();
            subs = _subscribers.ToArray();
        }
        foreach (var s in subs) s.Writer.TryWrite(entry);
        _file?.Write($"{entry.At.ToLocalTime():HH:mm:ss.fff} RLY {kind,-6} {platform,-7} {author}: {text}{(detail is null ? "" : $" — {detail}")}");
        return entry;
    }

    public IReadOnlyList<LogEntry> After(long seq, int max = 200)
    {
        lock (_lock) return _entries.Where(e => e.Seq > seq).Take(max).ToList();
    }

    public (ChannelReader<LogEntry> Reader, IDisposable Subscription) Subscribe()
    {
        var ch = Channel.CreateBounded<LogEntry>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (_lock) _subscribers.Add(ch);
        return (ch.Reader, new Unsubscriber(this, ch));
    }

    sealed class Unsubscriber(RelayLog owner, Channel<LogEntry> ch) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._lock) owner._subscribers.Remove(ch);
            ch.Writer.TryComplete();
        }
    }
}
