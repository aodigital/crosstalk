using Crosstalk.Platforms.YouTube;
using Crosstalk.Relay;

namespace Crosstalk.Tests;

public class RelayPipelineTests
{
    static ChatMessage Msg(Platform p, string author, string text, string? authorId = null, bool emoteOnly = false) =>
        new(p, Guid.NewGuid().ToString("N"), authorId ?? author.ToLowerInvariant(), author, text, DateTimeOffset.UtcNow, EmoteOnly: emoteOnly);

    [Theory]
    [InlineData("!so friend", "command")]
    [InlineData("/me waves", "command")]
    [InlineData("😂😂😂", "emote-only")]
    [InlineData("   ", "empty")]
    public void Filter_drops_noise(string text, string reason)
    {
        var v = new MessageFilter().Evaluate(Msg(Platform.Twitch, "bob", text), new RelaySettings(), "streamer");
        Assert.False(v.Relay);
        Assert.Equal(reason, v.Reason);
    }

    [Fact]
    public void Filter_drops_ignored_authors_and_repeats()
    {
        var f = new MessageFilter();
        var s = new RelaySettings();
        Assert.Equal("ignored author", f.Evaluate(Msg(Platform.Twitch, "Nightbot", "follow!"), s, null).Reason);
        Assert.True(f.Evaluate(Msg(Platform.Twitch, "bob", "hi there"), s, null).Relay);
        Assert.Equal("duplicate", f.Evaluate(Msg(Platform.Twitch, "bob", "hi there"), s, null).Reason);
        Assert.True(f.Evaluate(Msg(Platform.YouTube, "bob", "hi there"), s, null).Relay); // different platform, different author key
    }

    [Fact]
    public void Echo_suppressor_catches_bot_account_and_recently_sent_text()
    {
        var e = new EchoSuppressor();
        Assert.True(e.IsEcho(Msg(Platform.Twitch, "relaybot", "anything", authorId: "bot1"), twitchBotId: "bot1"));
        Assert.False(e.IsEcho(Msg(Platform.Twitch, "streamer", "anything", authorId: "123"), twitchBotId: "bot1")); // streamer's own lines relay
        Assert.False(e.IsEcho(Msg(Platform.Twitch, "streamer", "anything", authorId: "123"), twitchBotId: null));
        e.RememberSent(Platform.YouTube, "[Twitch] bob:  hello ");
        Assert.True(e.IsEcho(Msg(Platform.YouTube, "relaybot", "[Twitch] bob: hello", authorId: "x"), null)); // whitespace-insensitive
        Assert.False(e.IsEcho(Msg(Platform.Twitch, "relaybot", "[Twitch] bob: hello", authorId: "x"), null)); // other platform
    }

    [Fact]
    public void Format_line_applies_template_and_truncates()
    {
        var s = new RelaySettings { Format = "[{platform}] {author}: {text}", MaxMessageLength = 30 };
        Assert.Equal("[YT] Dave: hi", RelayEngine.FormatLine(s, Msg(Platform.YouTube, "Dave", "hi")));
        var long1 = RelayEngine.FormatLine(s, Msg(Platform.Twitch, "Dave", new string('x', 100)));
        Assert.Equal(30, long1.Length);
        Assert.EndsWith("…", long1);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://youtu.be/dQw4w9WgXcQ?t=5", "dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/live/dQw4w9WgXcQ?feature=share", "dQw4w9WgXcQ")]
    [InlineData("dQw4w9WgXcQ", "dQw4w9WgXcQ")]
    [InlineData("https://example.com/watch?v=dQw4w9WgXcQ", null)]
    [InlineData("not a url", null)]
    public void Extracts_video_ids(string input, string? expected)
    {
        Assert.Equal(expected, YouTubeApi.ExtractVideoId(input));
    }
}
