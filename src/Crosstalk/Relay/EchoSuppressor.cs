namespace Crosstalk.Relay;

/// <summary>
/// Stops the relay feeding on itself. A line we post to YouTube comes back to us as a YouTube
/// message; without this it would be relayed to Twitch, read again, and bounce forever.
/// Two guards: messages from our own accounts are ignored, and any text we sent recently is ignored.
/// </summary>
public sealed class EchoSuppressor
{
    static readonly TimeSpan Window = TimeSpan.FromMinutes(2);
    readonly object _lock = new();
    readonly Dictionary<string, DateTimeOffset> _recentlySent = new();

    public void RememberSent(Platform target, string text)
    {
        lock (_lock)
        {
            _recentlySent[Key(target, text)] = DateTimeOffset.UtcNow;
            if (_recentlySent.Count > 5000) Prune();
        }
    }

    public bool IsEcho(ChatMessage msg, string? ownTwitchId, string? ownYouTubeChannelId)
    {
        if (msg.Platform == Platform.Twitch && ownTwitchId is not null && msg.AuthorId == ownTwitchId) return true;
        if (msg.Platform == Platform.YouTube && ownYouTubeChannelId is not null && msg.AuthorId == ownYouTubeChannelId) return true;
        lock (_lock)
        {
            Prune();
            return _recentlySent.ContainsKey(Key(msg.Platform, msg.Text));
        }
    }

    static string Key(Platform p, string text) => $"{p}|{text.Trim()}";

    void Prune()
    {
        var cutoff = DateTimeOffset.UtcNow - Window;
        foreach (var k in _recentlySent.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
            _recentlySent.Remove(k);
    }
}
