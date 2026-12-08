using System.Text.RegularExpressions;

namespace Crosstalk.Relay;

/// <summary>
/// Stops the relay feeding on itself. A line we post to YouTube comes back to us as a YouTube
/// message; without this it would be relayed to Twitch, read again, and bounce forever.
/// Matching is by text, so the streamer's own chat lines still relay. A dedicated Twitch bot
/// account is additionally ignored outright, since nothing it says is ever worth relaying.
/// </summary>
public sealed partial class EchoSuppressor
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

    public bool IsEcho(ChatMessage msg, string? twitchBotId)
    {
        if (msg.Platform == Platform.Twitch && twitchBotId is not null && msg.AuthorId == twitchBotId) return true;
        lock (_lock)
        {
            Prune();
            return _recentlySent.ContainsKey(Key(msg.Platform, msg.Text));
        }
    }

    /// <summary>Platforms may collapse whitespace or trim what we post, so compare loosely.</summary>
    static string Key(Platform p, string text) => $"{p}|{Whitespace().Replace(text.Trim(), " ").ToLowerInvariant()}";

    void Prune()
    {
        var cutoff = DateTimeOffset.UtcNow - Window;
        foreach (var k in _recentlySent.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList())
            _recentlySent.Remove(k);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
