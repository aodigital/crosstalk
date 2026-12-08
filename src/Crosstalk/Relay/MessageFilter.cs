using System.Text.RegularExpressions;

namespace Crosstalk.Relay;

/// <summary>
/// Decides whether an incoming message is worth relaying. Most Twitch volume is noise that the
/// other platform's viewers do not need, and every YouTube send costs 20 quota units.
/// </summary>
public sealed partial class MessageFilter
{
    readonly Dictionary<string, (string Text, DateTimeOffset At)> _lastByAuthor = new();
    readonly object _lock = new();

    public sealed record Verdict(bool Relay, string? Reason)
    {
        public static readonly Verdict Ok = new(true, null);
        public static Verdict Drop(string reason) => new(false, reason);
    }

    public Verdict Evaluate(ChatMessage msg, RelaySettings settings, string? streamerName)
    {
        var text = msg.Text.Trim();
        if (text.Length == 0) return Verdict.Drop("empty");

        if (settings.IgnoredAuthors.Contains(msg.AuthorName.ToLowerInvariant())) return Verdict.Drop("ignored author");
        if (settings.DropCommands && text[0] is '!' or '/') return Verdict.Drop("command");
        if (settings.DropEmoteOnly && (msg.EmoteOnly || !HasLetterOrDigit().IsMatch(text))) return Verdict.Drop("emote-only");

        if (settings.DropDuplicates && settings.DuplicateWindowSeconds > 0)
        {
            var key = $"{msg.Platform}:{msg.AuthorId}";
            lock (_lock)
            {
                if (_lastByAuthor.TryGetValue(key, out var last)
                    && string.Equals(last.Text, text, StringComparison.OrdinalIgnoreCase)
                    && msg.Timestamp - last.At < TimeSpan.FromSeconds(settings.DuplicateWindowSeconds))
                    return Verdict.Drop("duplicate");
                _lastByAuthor[key] = (text, msg.Timestamp);
                if (_lastByAuthor.Count > 2000) Prune(msg.Timestamp);
            }
        }

        return Verdict.Ok;
    }

    /// <summary>Used in quota-conserve mode: only lines that look aimed at the streamer get through.</summary>
    public static bool MentionsStreamer(ChatMessage msg, string? streamerName)
    {
        if (string.IsNullOrWhiteSpace(streamerName)) return false;
        return msg.Text.Contains(streamerName, StringComparison.OrdinalIgnoreCase)
            || msg.Text.Contains('@' + streamerName, StringComparison.OrdinalIgnoreCase);
    }

    void Prune(DateTimeOffset now)
    {
        foreach (var k in _lastByAuthor.Where(kv => now - kv.Value.At > TimeSpan.FromMinutes(10)).Select(kv => kv.Key).ToList())
            _lastByAuthor.Remove(k);
    }

    [GeneratedRegex(@"\p{L}|\p{N}")]
    private static partial Regex HasLetterOrDigit();
}
