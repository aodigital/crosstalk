namespace Crosstalk.Relay;

/// <summary>User-editable relay behaviour. Defaults are deliberately cautious: shadow mode is on until turned off.</summary>
public sealed class RelaySettings
{
    /// <summary>Log what would be relayed, send nothing. Use this for the first real streams to measure volume.</summary>
    public bool ShadowMode { get; set; } = true;

    /// <summary>Ask GitHub for the newest release every few hours and show a notice on the dashboard.</summary>
    public bool CheckForUpdates { get; set; } = true;

    public bool RelayTwitchToYouTube { get; set; } = true;
    public bool RelayYouTubeToTwitch { get; set; } = true;

    /// <summary>Placeholders: {platform} {author} {text}</summary>
    public string Format { get; set; } = "[{platform}] {author}: {text}";

    public bool DropCommands { get; set; } = true;
    public bool DropEmoteOnly { get; set; } = true;
    public bool DropDuplicates { get; set; } = true;
    public int DuplicateWindowSeconds { get; set; } = 30;

    /// <summary>Lower-case author names whose messages are never relayed (other bots, mostly).</summary>
    public string[] IgnoredAuthors { get; set; } = ["nightbot", "streamelements", "streamlabs", "moobot", "fossabot", "wizebot", "sery_bot", "soundalerts"];

    /// <summary>YouTube's own limit is 200 characters; Twitch allows 500. Relayed lines are cut to this.</summary>
    public int MaxMessageLength { get; set; } = 200;

    // ---- YouTube quota budget (units per day on the streamer's own project) ----
    public int QuotaLimit { get; set; } = 10_000;
    /// <summary>Never spend below this: keeps reads and the next day's reconnect working.</summary>
    public int QuotaReserve { get; set; } = 500;
    /// <summary>When remaining units fall below this, only relay messages that mention the streamer.</summary>
    public int ConserveBelow { get; set; } = 2_000;

    /// <summary>The YouTube live chat currently being relayed. Set from the dashboard each stream.</summary>
    public string? YouTubeLiveChatId { get; set; }
    public string? YouTubeVideoId { get; set; }
    public string? YouTubeVideoTitle { get; set; }

    public RelaySettings Clone()
    {
        var copy = (RelaySettings)MemberwiseClone();
        copy.IgnoredAuthors = (string[])IgnoredAuthors.Clone();
        return copy;
    }

    public void Normalise()
    {
        Format = string.IsNullOrWhiteSpace(Format) ? "[{platform}] {author}: {text}" : Format.Trim();
        MaxMessageLength = Math.Clamp(MaxMessageLength, 20, 500);
        QuotaLimit = Math.Max(QuotaLimit, 1_000);
        QuotaReserve = Math.Clamp(QuotaReserve, 0, QuotaLimit);
        ConserveBelow = Math.Clamp(ConserveBelow, QuotaReserve, QuotaLimit);
        DuplicateWindowSeconds = Math.Clamp(DuplicateWindowSeconds, 0, 600);
        IgnoredAuthors = IgnoredAuthors.Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0).Distinct().ToArray();
    }
}
