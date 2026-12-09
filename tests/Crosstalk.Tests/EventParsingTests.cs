using System.Text.Json;
using Crosstalk.Platforms.Twitch;
using Crosstalk.Platforms.YouTube;
using Crosstalk.Relay;

namespace Crosstalk.Tests;

public class EventParsingTests
{
    static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void Twitch_chat_message_with_emote_and_cheer()
    {
        var ev = J("""
        {
          "message_id": "m1", "chatter_user_id": "42", "chatter_user_login": "dave", "chatter_user_name": "Dave", "color": "#FF4500",
          "badges": [ { "set_id": "subscriber", "id": "12" }, { "set_id": "vip", "id": "1" } ],
          "cheer": { "bits": 500 },
          "message": { "text": "Cheer500 nice Kappa", "fragments": [
            { "type": "cheermote", "text": "Cheer500", "cheermote": { "prefix": "Cheer", "bits": 500, "tier": 100 } },
            { "type": "text", "text": " nice " },
            { "type": "emote", "text": "Kappa", "emote": { "id": "25", "emote_set_id": "0", "format": ["static"] } } ] }
        }
        """);
        var m = TwitchChatSource.ParseChatMessage(ev)!;
        Assert.Equal(MessageKind.Cheer, m.Kind);
        Assert.Equal("500 bits", m.EventDetail);
        Assert.Equal("cheered 500 bits", m.EventText);
        Assert.Equal("#FF4500", m.Color);
        Assert.Equal(["subscriber", "vip"], m.Badges!);
        Assert.False(m.EmoteOnly);
        Assert.Equal(3, m.Fragments!.Count);
        Assert.Contains("emoticons/v2/25/", m.Fragments[2].EmoteUrl);
        Assert.Contains("/actions/cheer/", m.Fragments[0].EmoteUrl);
        Assert.Equal("cheered 500 bits: Cheer500 nice Kappa", m.Summary);
    }

    [Fact]
    public void Twitch_emote_only_message_is_flagged()
    {
        var ev = J("""{ "message_id": "m2", "chatter_user_id": "1", "chatter_user_login": "x", "message": { "text": "Kappa", "fragments": [ { "type": "emote", "text": "Kappa", "emote": { "id": "25" } } ] } }""");
        Assert.True(TwitchChatSource.ParseChatMessage(ev)!.EmoteOnly);
    }

    [Fact]
    public void Twitch_resub_notification()
    {
        var ev = J("""
        {
          "message_id": "n1", "notice_type": "resub", "chatter_user_id": "7", "chatter_user_login": "aurora", "chatter_user_name": "Aurora",
          "badges": [ { "set_id": "moderator", "id": "1" } ],
          "message": { "text": "love it here", "fragments": [ { "type": "text", "text": "love it here" } ] },
          "resub": { "cumulative_months": 12, "duration_months": 1, "sub_tier": "1000", "is_prime": false, "is_gift": false }
        }
        """);
        var m = TwitchChatSource.ParseNotification(ev)!;
        Assert.Equal(MessageKind.Resub, m.Kind);
        Assert.Equal("12 months, Tier 1", m.EventDetail);
        Assert.Equal("resubscribed (12 months, Tier 1)", m.EventText);
        Assert.True(m.AuthorIsModerator);
        Assert.Equal("love it here", m.Text);
    }

    [Fact]
    public void Twitch_raid_uses_raider_identity_and_announcements_are_ignored()
    {
        var raid = J("""{ "message_id": "n2", "notice_type": "raid", "chatter_user_id": "1", "chatter_user_login": "streamer", "raid": { "user_id": "99", "user_name": "BigRaider", "viewer_count": 1200, "profile_image_url": "https://img/x.png" } }""");
        var m = TwitchChatSource.ParseNotification(raid)!;
        Assert.Equal(MessageKind.Raid, m.Kind);
        Assert.Equal("BigRaider", m.AuthorName);
        Assert.Equal("99", m.AuthorId);
        Assert.Equal("raided with 1,200 viewers", m.EventText);
        Assert.Equal("https://img/x.png", m.AvatarUrl);

        var ann = J("""{ "message_id": "n3", "notice_type": "announcement", "chatter_user_id": "1", "chatter_user_login": "mod", "announcement": { "color": "PRIMARY" } }""");
        Assert.Null(TwitchChatSource.ParseNotification(ann));
    }

    [Fact]
    public void Twitch_community_gift_and_prime_sub()
    {
        var gift = J("""{ "message_id": "n4", "notice_type": "community_sub_gift", "chatter_user_id": "1", "chatter_user_login": "santa", "community_sub_gift": { "total": 5, "sub_tier": "1000" } }""");
        Assert.Equal("gifted 5 Tier 1 subs", TwitchChatSource.ParseNotification(gift)!.EventText);
        var prime = J("""{ "message_id": "n5", "notice_type": "sub", "chatter_user_id": "1", "chatter_user_login": "p", "sub": { "sub_tier": "1000", "is_prime": true, "duration_months": 1 } }""");
        Assert.Equal("subscribed (Prime)", TwitchChatSource.ParseNotification(prime)!.EventText);
    }

    [Fact]
    public void YouTube_super_chat_and_membership()
    {
        var sc = J("""
        { "id": "y1", "snippet": { "type": "superChatEvent", "publishedAt": "2026-12-10T10:00:00Z", "displayMessage": "$5.00 from Dave: thanks!",
            "superChatDetails": { "amountDisplayString": "$5.00", "tier": 2, "userComment": "thanks!", "currency": "USD" } },
          "authorDetails": { "channelId": "UC1", "displayName": "Dave", "profileImageUrl": "https://yt/av.jpg", "isChatOwner": false, "isChatModerator": false, "isChatSponsor": true, "isVerified": false } }
        """);
        var m = YouTubeChatSource.ToMessage(sc)!;
        Assert.Equal(MessageKind.SuperChat, m.Kind);
        Assert.Equal("$5.00", m.EventDetail);
        Assert.Equal("sent a $5.00 Super Chat", m.EventText);
        Assert.Equal("thanks!", m.Text);
        Assert.Equal("https://yt/av.jpg", m.AvatarUrl);
        Assert.Equal(["member"], m.Badges!);

        var member = J("""{ "id": "y2", "snippet": { "type": "newSponsorEvent", "newSponsorDetails": { "memberLevelName": "Supporter", "isUpgrade": false } }, "authorDetails": { "channelId": "UC2", "displayName": "Mia", "isChatOwner": true } }""");
        var mm = YouTubeChatSource.ToMessage(member)!;
        Assert.Equal(MessageKind.Membership, mm.Kind);
        Assert.Equal("became a member (Supporter)", mm.EventText);
        Assert.True(mm.AuthorIsBroadcaster);
        Assert.Equal("became a member (Supporter)", mm.Summary);
    }

    [Fact]
    public void YouTube_plain_message_still_parses()
    {
        var item = J("""{ "id": "y3", "snippet": { "type": "textMessageEvent", "textMessageDetails": { "messageText": "hi" } }, "authorDetails": { "channelId": "UC3", "displayName": "Bo", "isChatModerator": true } }""");
        var m = YouTubeChatSource.ToMessage(item)!;
        Assert.Equal(MessageKind.Chat, m.Kind);
        Assert.Null(m.EventText);
        Assert.Equal(["moderator"], m.Badges!);
        Assert.Single(m.Fragments!);
    }

    [Fact]
    public void Event_line_formatting()
    {
        var s = new RelaySettings();
        var sc = new ChatMessage(Platform.YouTube, "1", "UC1", "Dave", "thanks!", DateTimeOffset.UtcNow, Kind: MessageKind.SuperChat, EventText: "sent a $5.00 Super Chat", EventDetail: "$5.00");
        Assert.Equal("[YT] ★ Dave sent a $5.00 Super Chat: thanks!", RelayEngine.FormatEventLine(s, sc));
        var raid = new ChatMessage(Platform.Twitch, "2", "9", "BigRaider", "", DateTimeOffset.UtcNow, Kind: MessageKind.Raid, EventText: "raided with 120 viewers");
        Assert.Equal("[Twitch] ★ BigRaider raided with 120 viewers", RelayEngine.FormatEventLine(s, raid));
    }

    [Fact]
    public void Overlay_settings_normalise()
    {
        var o = new OverlaySettings { Theme = "neon", FontSize = 200, MaxMessages = 0, Align = "sideways" };
        o.Normalise();
        Assert.Equal("clean", o.Theme);
        Assert.Equal(48, o.FontSize);
        Assert.Equal(1, o.MaxMessages);
        Assert.Equal("bottom", o.Align);
        var s = new RelaySettings { Overlay = new OverlaySettings { Theme = "bubbles" } };
        var c = s.Clone();
        c.Overlay.Theme = "compact";
        Assert.Equal("bubbles", s.Overlay.Theme);
    }
}
