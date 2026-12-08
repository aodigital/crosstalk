namespace Crosstalk.Relay;

public enum Platform
{
    Twitch,
    YouTube,
}

/// <summary>A chat line from either platform, normalised so the relay pipeline can treat them alike.</summary>
public sealed record ChatMessage(
    Platform Platform,
    string Id,
    string AuthorId,
    string AuthorName,
    string Text,
    DateTimeOffset Timestamp,
    bool EmoteOnly = false,
    bool AuthorIsModerator = false,
    bool AuthorIsBroadcaster = false);
