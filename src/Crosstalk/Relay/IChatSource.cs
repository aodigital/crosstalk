namespace Crosstalk.Relay;

/// <summary>A live chat reader for one platform. Runs until cancelled, reconnecting on its own.</summary>
public interface IChatSource
{
    Platform Platform { get; }
    SourceStatus Status { get; }
    Task RunAsync(Func<ChatMessage, CancellationToken, Task> onMessage, CancellationToken ct);
}

/// <summary>What the dashboard shows for a source. State is one of: Stopped, Idle, Not authorized, Connecting, Connected, Reconnecting, Ended, Quota.</summary>
public sealed record SourceStatus(string State, string? Detail, DateTimeOffset? LastMessageAt, long MessagesReceived);

/// <summary>Shared bookkeeping for sources: status, counters, and a bounded "seen ids" set for de-duplication.</summary>
public abstract class ChatSourceBase : IChatSource
{
    readonly object _lock = new();
    readonly HashSet<string> _seen = new();
    readonly Queue<string> _seenOrder = new();
    string _state = "Stopped";
    string? _detail;
    DateTimeOffset? _lastMessageAt;
    long _received;

    public abstract Platform Platform { get; }

    public SourceStatus Status
    {
        get { lock (_lock) return new SourceStatus(_state, _detail, _lastMessageAt, _received); }
    }

    public abstract Task RunAsync(Func<ChatMessage, CancellationToken, Task> onMessage, CancellationToken ct);

    protected void SetStatus(string state, string? detail = null)
    {
        lock (_lock) { _state = state; _detail = detail; }
    }

    protected void CountMessage()
    {
        lock (_lock) { _received++; _lastMessageAt = DateTimeOffset.UtcNow; }
    }

    /// <summary>Returns false if this id was already delivered.</summary>
    protected bool MarkSeen(string id)
    {
        lock (_lock)
        {
            if (!_seen.Add(id)) return false;
            _seenOrder.Enqueue(id);
            while (_seenOrder.Count > 5000) _seen.Remove(_seenOrder.Dequeue());
            return true;
        }
    }

    protected static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try { await Task.Delay(delay, ct); return true; }
        catch (OperationCanceledException) { return false; }
    }
}
