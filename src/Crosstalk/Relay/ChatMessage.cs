namespace Crosstalk.Relay;

public enum Platform
{
    Twitch,
    YouTube,
}

/// <summary>Plain chat, or one of the paid/celebratory events both platforms raise in chat.</summary>
public enum MessageKind
{
    Chat,
    Cheer,
    Sub,
    Resub,
    GiftSub,
    Raid,
    SuperChat,
    SuperSticker,
    Membership,
    MembershipMilestone,
    MembershipGift,
}

/// <summary>A run of text, or an emote with the image to draw for it.</summary>
public sealed record Fragment(string Text, string? EmoteUrl = null);

/// <summary>A chat line or event from either platform, normalised so the relay pipeline can treat them alike.</summary>
public sealed record ChatMessage(
    Platform Platform,
    string Id,
    string AuthorId,
    string AuthorName,
    string Text,
    DateTimeOffset Timestamp,
    bool EmoteOnly = false,
    bool AuthorIsModerator = false,
    bool AuthorIsBroadcaster = false,
    MessageKind Kind = MessageKind.Chat,
    /// <summary>For events: what happened, without the author. "sent a $5.00 Super Chat", "raided with 120 viewers".</summary>
    string? EventText = null,
    /// <summary>For events: the short figure for a chip on the overlay. "$5.00", "Tier 1", "120 viewers".</summary>
    string? EventDetail = null,
    string? AvatarUrl = null,
    /// <summary>Author's name colour as #rrggbb when the platform provides one (Twitch does).</summary>
    string? Color = null,
    /// <summary>Normalised badge names: broadcaster, moderator, vip, subscriber, member, verified, founder.</summary>
    IReadOnlyList<string>? Badges = null,
    IReadOnlyList<Fragment>? Fragments = null)
{
    public bool IsEvent => Kind != MessageKind.Chat;

    /// <summary>What the activity log and announcements show: the event sentence, then the viewer's own words if any.</summary>
    public string Summary => IsEvent
        ? (string.IsNullOrWhiteSpace(Text) ? EventText ?? Kind.ToString() : $"{EventText}: {Text.Trim()}")
        : Text;
}

public static class EventDescriptions
{
    /// <summary>Default wording for an event, used by the test injector and wherever a platform gives us nothing better.</summary>
    public static string Describe(MessageKind kind, string? detail) => kind switch
    {
        MessageKind.Cheer => $"cheered {detail ?? "some bits"}",
        MessageKind.Sub => $"subscribed{Paren(detail)}",
        MessageKind.Resub => $"resubscribed{Paren(detail)}",
        MessageKind.GiftSub => $"gifted {detail ?? "a sub"}",
        MessageKind.Raid => $"raided with {detail ?? "a party"}",
        MessageKind.SuperChat => $"sent a {detail ?? ""} Super Chat".Replace("  ", " "),
        MessageKind.SuperSticker => $"sent a {detail ?? ""} Super Sticker".Replace("  ", " "),
        MessageKind.Membership => $"became a member{Paren(detail)}",
        MessageKind.MembershipMilestone => $"has been a member for {detail ?? "a while"}",
        MessageKind.MembershipGift => $"gifted {detail ?? "memberships"}",
        _ => "",
    };

    static string Paren(string? d) => string.IsNullOrWhiteSpace(d) ? "" : $" ({d})";

    public static string TwitchTier(string? tier) => tier switch
    {
        "1000" => "Tier 1",
        "2000" => "Tier 2",
        "3000" => "Tier 3",
        _ => tier ?? "",
    };
}
