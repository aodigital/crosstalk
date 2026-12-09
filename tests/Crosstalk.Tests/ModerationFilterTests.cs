using Crosstalk.Moderation;
using Crosstalk.Relay;
using Microsoft.Extensions.Logging.Abstractions;

namespace Crosstalk.Tests;

public class ChatFilterTests
{
    static ChatMessage Msg(string text, bool mod = false, string[]? badges = null) =>
        new(Platform.Twitch, "m1", "u1", "viewer", text, DateTimeOffset.UtcNow, AuthorIsModerator: mod, Badges: badges);

    [Theory]
    [InlineData("you are a scamster", "scam", false)]
    [InlineData("that is a scam", "scam", true)]
    [InlineData("SCAM alert!", "scam", true)]
    [InlineData("free   nitro here", "free nitro", true)]
    [InlineData("freenitro", "free nitro", false)]
    [InlineData("say :-( ok", ":-(", true)]
    [InlineData("nothing wrong", "scam", false)]
    public void Word_rules_match_whole_words_and_phrases(string text, string word, bool expected)
    {
        var f = new FilterSettings { BlockedWords = [word] };
        Assert.Equal(expected, ChatFilter.Check(Msg(text), f) is not null);
    }

    [Theory]
    [InlineData("check https://bit.ly/abc now", true)]
    [InlineData("check bit.ly/abc now", true)]
    [InlineData("www.example.com", true)]
    [InlineData("go to twitch.tv/someone", false)]
    [InlineData("https://clips.twitch.tv/xyz", false)]
    [InlineData("lol that was great", false)]
    [InlineData("e.g. this is fine", false)]
    [InlineData("I'm at 10.5 kills", false)]
    public void Link_rules_respect_allowed_domains(string text, bool blocked)
    {
        var f = new FilterSettings { BlockLinks = true, AllowedDomains = ["twitch.tv"] }.Normalise();
        var hit = ChatFilter.Check(Msg(text), f);
        Assert.Equal(blocked, hit is not null);
        if (hit is not null) Assert.Equal("link", hit.Rule);
    }

    [Fact]
    public void Mods_and_subscribers_are_exempt_as_configured()
    {
        var f = new FilterSettings { BlockLinks = true, BlockedWords = ["scam"] }.Normalise();
        Assert.Null(ChatFilter.Check(Msg("scam https://x.com", mod: true), f));
        Assert.Null(ChatFilter.Check(Msg("https://x.com", badges: ["subscriber"]), f));
        Assert.NotNull(ChatFilter.Check(Msg("scam", badges: ["subscriber"]), f));
        f.LinksAllowedFor = "mods";
        Assert.NotNull(ChatFilter.Check(Msg("https://x.com", badges: ["member"]), f));
    }

    [Fact]
    public void Normalise_cleans_domains_and_bounds()
    {
        var f = new FilterSettings { AllowedDomains = ["https://www.YouTube.com/watch", " ", "Twitch.tv"], Action = "nuke", TimeoutSeconds = 0, LinksAllowedFor = "aliens", BlockedWords = [" a ", "a", ""] }.Normalise();
        Assert.Equal(["youtube.com", "twitch.tv"], f.AllowedDomains);
        Assert.Equal("drop", f.Action);
        Assert.Equal(1, f.TimeoutSeconds);
        Assert.Equal("subscribers", f.LinksAllowedFor);
        Assert.Equal(["a"], f.BlockedWords);
    }
}

public class IdentityStoreTests
{
    static IdentityStore NewStore() => new(NullLogger<IdentityStore>.Instance, Path.Combine(Path.GetTempPath(), "crosstalk-ids-" + Guid.NewGuid().ToString("N") + ".json"));

    [Fact]
    public void Link_flow_pairs_accounts_and_finds_counterparts()
    {
        var store = NewStore();
        var code = store.Begin(Platform.Twitch, "t1", "Dave");
        Assert.Equal(6, code.Length);

        Assert.Equal(IdentityStore.CompleteResult.SamePlatform, store.Complete(code, Platform.Twitch, "t9", "Other", out _));
        Assert.Equal(IdentityStore.CompleteResult.UnknownCode, store.Complete("NOPE", Platform.YouTube, "y1", "Dave YT", out _));
        Assert.Equal(IdentityStore.CompleteResult.Linked, store.Complete(code.ToLowerInvariant(), Platform.YouTube, "y1", "Dave YT", out var link));
        Assert.NotNull(link);
        Assert.Equal("t1", link!.TwitchId);
        Assert.Equal("y1", link.YouTubeId);

        var twin = store.Counterpart(Platform.Twitch, "t1");
        Assert.Equal((Platform.YouTube, "y1", "Dave YT"), twin);
        Assert.Equal((Platform.Twitch, "t1", "Dave"), store.Counterpart(Platform.YouTube, "y1"));
        Assert.Null(store.Counterpart(Platform.Twitch, "unknown"));

        // the code is single use
        Assert.Equal(IdentityStore.CompleteResult.UnknownCode, store.Complete(code, Platform.YouTube, "y2", "Imposter", out _));
    }

    [Fact]
    public void Relinking_replaces_and_unlink_removes()
    {
        var store = NewStore();
        store.Complete(store.Begin(Platform.Twitch, "t1", "Dave"), Platform.YouTube, "y1", "Dave YT", out _);
        store.Complete(store.Begin(Platform.YouTube, "y2", "New YT"), Platform.Twitch, "t1", "Dave", out var second);
        Assert.Single(store.All());
        Assert.Equal("y2", store.Counterpart(Platform.Twitch, "t1")!.Value.Id);
        Assert.True(store.Unlink(second!.Id));
        Assert.Empty(store.All());
        Assert.False(store.Unlink(second.Id));
    }
}
