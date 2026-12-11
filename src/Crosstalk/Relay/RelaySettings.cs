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

    /// <summary>Announce Super Chats, memberships, subs, raids and cheers in the other platform's chat.</summary>
    public bool AnnounceEvents { get; set; } = true;
    /// <summary>Placeholders: {platform} {author} {event} {text}. {text} is the viewer's own words, if any.</summary>
    public string EventFormat { get; set; } = "[{platform}] ★ {author} {event}{text}";

    public OverlaySettings Overlay { get; set; } = new();

    // ---- Automation ----
    /// <summary>Start the relay when Twitch reports the channel live (free EventSub events); stop it after the stream ends.</summary>
    public bool AutoStart { get; set; } = false;
    public bool AutoStop { get; set; } = true;
    /// <summary>Grace period after stream.offline before stopping, so a dropped encoder does not end the session.</summary>
    public int AutoStopDelayMinutes { get; set; } = 5;
    /// <summary>On auto start, look for the YouTube broadcast a few times (50 units per look) so its chat gets selected.</summary>
    public bool AutoDetectYouTube { get; set; } = true;

    public Crosstalk.Alerts.AlertSettings Alerts { get; set; } = new();

    // ---- Moderation ----
    public Crosstalk.Moderation.FilterSettings Filters { get; set; } = new();
    /// <summary>Ban or time out a linked viewer's other account when one of them is banned.</summary>
    public bool MirrorBans { get; set; } = true;
    /// <summary>Let viewers type !link to pair their Twitch and YouTube accounts.</summary>
    public bool AllowLinkCommand { get; set; } = true;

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

    /// <summary>Most Twitch -> YouTube chat posts per hour, averaged (short bursts allowed). 0 = no cap. Events and the streamer's own lines are not counted.</summary>
    public int MaxPostsPerHour { get; set; } = 0;
    /// <summary>Group the Twitch chat of the last N seconds into one YouTube post. 0 = post each message on its own.</summary>
    public int BatchWindowSeconds { get; set; } = 0;

    /// <summary>The YouTube live chat currently being relayed. Set from the dashboard each stream.</summary>
    public string? YouTubeLiveChatId { get; set; }
    public string? YouTubeVideoId { get; set; }
    public string? YouTubeVideoTitle { get; set; }

    public RelaySettings Clone()
    {
        var copy = (RelaySettings)MemberwiseClone();
        copy.IgnoredAuthors = (string[])IgnoredAuthors.Clone();
        copy.Overlay = Overlay with { };
        copy.Alerts = Alerts with { };
        copy.Filters = Filters with { BlockedWords = (string[])Filters.BlockedWords.Clone(), AllowedDomains = (string[])Filters.AllowedDomains.Clone() };
        return copy;
    }

    public void Normalise()
    {
        Format = string.IsNullOrWhiteSpace(Format) ? "[{platform}] {author}: {text}" : Format.Trim();
        EventFormat = string.IsNullOrWhiteSpace(EventFormat) ? "[{platform}] ★ {author} {event}{text}" : EventFormat.Trim();
        Overlay ??= new OverlaySettings();
        Alerts ??= new Crosstalk.Alerts.AlertSettings();
        (Filters ??= new Crosstalk.Moderation.FilterSettings()).Normalise();
        AutoStopDelayMinutes = Math.Clamp(AutoStopDelayMinutes, 0, 120);
        Overlay.Normalise();
        MaxMessageLength = Math.Clamp(MaxMessageLength, 20, 500);
        QuotaLimit = Math.Max(QuotaLimit, 1_000);
        QuotaReserve = Math.Clamp(QuotaReserve, 0, QuotaLimit);
        ConserveBelow = Math.Clamp(ConserveBelow, QuotaReserve, QuotaLimit);
        DuplicateWindowSeconds = Math.Clamp(DuplicateWindowSeconds, 0, 600);
        MaxPostsPerHour = Math.Clamp(MaxPostsPerHour, 0, 2_000);
        BatchWindowSeconds = Math.Clamp(BatchWindowSeconds, 0, 60);
        IgnoredAuthors = IgnoredAuthors.Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0).Distinct().ToArray();
    }
}

/// <summary>How the OBS overlay draws chat. Query-string parameters on overlay.html override any of these.</summary>
public sealed record OverlaySettings
{
    public static readonly string[] Themes = ["clean", "bubbles", "compact"];

    public string Theme { get; set; } = "clean";
    public bool ShowAvatars { get; set; } = true;
    public bool ShowBadges { get; set; } = true;
    public bool ShowPlatform { get; set; } = true;
    public bool ShowEmotes { get; set; } = true;
    public bool ShowEvents { get; set; } = true;
    public bool Animate { get; set; } = true;
    /// <summary>bottom: newest at the bottom (default). top: newest at the top.</summary>
    public string Align { get; set; } = "bottom";
    public int FontSize { get; set; } = 20;
    public int MaxMessages { get; set; } = 12;
    /// <summary>Seconds before a line fades out; 0 keeps lines until pushed off.</summary>
    public int FadeSeconds { get; set; } = 60;

    public void Normalise()
    {
        Theme = Themes.Contains(Theme) ? Theme : "clean";
        Align = Align == "top" ? "top" : "bottom";
        FontSize = Math.Clamp(FontSize, 10, 48);
        MaxMessages = Math.Clamp(MaxMessages, 1, 50);
        FadeSeconds = Math.Clamp(FadeSeconds, 0, 3600);
    }
}
