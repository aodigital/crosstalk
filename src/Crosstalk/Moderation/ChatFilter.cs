using System.Text.RegularExpressions;
using Crosstalk.Relay;

namespace Crosstalk.Moderation;

/// <summary>Shared word and link rules, applied to both chats before anything is relayed. Stored in settings.json.</summary>
public sealed record FilterSettings
{
    /// <summary>Words or phrases that stop a message. Case does not matter; a single word matches whole words only.</summary>
    public string[] BlockedWords { get; set; } = [];
    public bool BlockLinks { get; set; } = false;
    /// <summary>Hosts that are fine to link, e.g. "youtube.com" (covers subdomains too).</summary>
    public string[] AllowedDomains { get; set; } = [];
    /// <summary>"mods" or "subscribers": who may post links when link blocking is on. Mods and the broadcaster always may.</summary>
    public string LinksAllowedFor { get; set; } = "subscribers";
    /// <summary>"drop" (do not relay), "delete" (also delete it on its own platform), "timeout" (delete and time the person out).</summary>
    public string Action { get; set; } = "drop";
    public int TimeoutSeconds { get; set; } = 600;

    public FilterSettings Normalise()
    {
        BlockedWords = (BlockedWords ?? []).Select(w => (w ?? "").Trim()).Where(w => w.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        AllowedDomains = (AllowedDomains ?? []).Select(ChatFilter.HostOf).Where(d => d.Length > 0).Distinct().ToArray();
        LinksAllowedFor = LinksAllowedFor is "mods" ? "mods" : "subscribers";
        Action = Action is "delete" or "timeout" ? Action : "drop";
        TimeoutSeconds = Math.Clamp(TimeoutSeconds, 1, 1_209_600);
        return this;
    }
}

public sealed record FilterHit(string Rule, string Match);

public static partial class ChatFilter
{
    static readonly string[] SubscriberBadges = ["subscriber", "founder", "member", "vip"];

    /// <summary>Null when the message is fine. Moderators and the broadcaster are never filtered.</summary>
    public static FilterHit? Check(ChatMessage msg, FilterSettings f)
    {
        if (msg.AuthorIsModerator || msg.AuthorIsBroadcaster) return null;
        var text = msg.Text ?? "";
        if (text.Length == 0) return null;

        foreach (var word in f.BlockedWords ?? [])
        {
            if (string.IsNullOrWhiteSpace(word)) continue;
            if (MatchesWord(text, word)) return new FilterHit("word", word);
        }

        if (f.BlockLinks)
        {
            var exempt = f.LinksAllowedFor != "mods" && msg.Badges is { } badges && badges.Any(b => SubscriberBadges.Contains(b, StringComparer.OrdinalIgnoreCase));
            if (!exempt)
            {
                foreach (Match m in Url().Matches(text))
                {
                    var host = HostOf(m.Value);
                    if (host.Length == 0) continue;
                    if ((f.AllowedDomains ?? []).Any(d => host == d || host.EndsWith("." + d, StringComparison.Ordinal))) continue;
                    return new FilterHit("link", m.Value.TrimEnd('.', ',', ')', '!', '?'));
                }
            }
        }
        return null;
    }

    internal static bool MatchesWord(string text, string word)
    {
        word = word.Trim();
        if (word.All(c => char.IsLetterOrDigit(c) || c == ' '))
            return Regex.IsMatch(text, @"(?<![\p{L}\p{N}])" + Regex.Escape(word).Replace("\\ ", @"\s+") + @"(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return text.Contains(word, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>"https://www.YouTube.com/watch?v=x" → "youtube.com". Empty when nothing host-like is there.</summary>
    public static string HostOf(string urlOrHost)
    {
        var s = (urlOrHost ?? "").Trim().ToLowerInvariant();
        var scheme = s.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) s = s[(scheme + 3)..];
        var end = s.IndexOfAny(['/', '?', '#', ':']);
        if (end >= 0) s = s[..end];
        if (s.StartsWith("www.", StringComparison.Ordinal)) s = s[4..];
        return s.Trim('.', ',', ')', '!', '?');
    }

    [GeneratedRegex(@"\b(?:https?://[^\s]+|(?:www\.)?[a-z0-9](?:[a-z0-9-]*[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]*[a-z0-9])?)*\.(?:com|net|org|gg|tv|io|co|me|link|xyz|app|dev|info|be|ly|to|st|ai|cc|tk|ru|uk|au|us|de|fr|ca|nl|live|stream|store|shop|site|online|club|fun|top|pw|ml|ga|cf|gq|one|wtf|lol|moe|tube|win|bet|cash|money|vip)(?:[/?#][^\s]*)?)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Url();
}
