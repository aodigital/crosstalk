using Crosstalk.Relay;

namespace Crosstalk.Tests;

public class PostBudgetTests
{
    static ChatMessage Msg(string author, string text, bool mod = false, bool owner = false) =>
        new(Platform.Twitch, Guid.NewGuid().ToString("N"), author.ToLowerInvariant(), author, text, DateTimeOffset.UtcNow, AuthorIsModerator: mod, AuthorIsBroadcaster: owner);

    static PostBudget.Pending P(string author, string text, bool mention = false, bool mod = false, bool owner = false) =>
        new(Msg(author, text, mod, owner), $"[Twitch] {author}: {text}", mention);

    [Fact]
    public void Cap_off_always_allows()
    {
        var b = new PostBudget();
        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 50; i++) Assert.True(b.TryTake(0, now));
        Assert.Equal(50, b.PostsLastHour(now));
    }

    [Fact]
    public void Cap_allows_a_ten_minute_burst_then_refills_at_the_hourly_rate()
    {
        var b = new PostBudget();
        var t = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var allowed = 0;
        for (var i = 0; i < 20; i++) if (b.TryTake(60, t)) allowed++;
        Assert.Equal(10, allowed);                           // 60/h -> burst of 10
        Assert.False(b.TryTake(60, t.AddSeconds(30)));       // half a token
        Assert.True(b.TryTake(60, t.AddSeconds(61)));        // one refilled
        Assert.False(b.TryTake(60, t.AddSeconds(62)));
        Assert.Equal(11, b.PostsLastHour(t.AddSeconds(62)));
        Assert.Equal(0, b.PostsLastHour(t.AddHours(2)));
    }

    [Fact]
    public void Batches_pack_until_the_length_limit_and_keep_single_lines_as_is()
    {
        var items = new[] { P("ann", "hi"), P("bob", "hello there"), P("cat", "what's up"), P("dan", new string('x', 150)) };
        var batches = PostBudget.BuildBatches(items, "Twitch", 60);
        Assert.Equal(2, batches.Count);
        Assert.Equal("[Twitch] ann: hi · bob: hello there · cat: what's up", batches[0].Text);
        Assert.Equal(3, batches[0].Included.Count);
        Assert.Equal(items[3].Line, batches[1].Text);                        // alone: keeps the line the formatter made
        Assert.Single(batches[1].Included);
    }

    [Fact]
    public void Streamer_mods_and_mentions_go_first()
    {
        var items = new[] { P("zed", "late"), P("ann", "@streamer hi", mention: true), P("mod", "behave", mod: true), P("bob", "ok") };
        var batch = Assert.Single(PostBudget.BuildBatches(items, "Twitch", 200));
        Assert.Equal("[Twitch] mod: behave · ann: @streamer hi · zed: late · bob: ok", batch.Text);
    }

    [Fact]
    public void One_message_keeps_its_formatted_line()
    {
        var only = new PostBudget.Pending(Msg("ann", "hi"), "YT-style line", false);
        var batch = Assert.Single(PostBudget.BuildBatches([only], "Twitch", 200));
        Assert.Equal("YT-style line", batch.Text);
    }
}
