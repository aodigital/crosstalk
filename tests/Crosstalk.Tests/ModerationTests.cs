using Crosstalk.Relay;
using Microsoft.Extensions.Logging.Abstractions;

namespace Crosstalk.Tests;

public class ModerationTests
{
    static ChatMessage Msg(Platform p, string author, string authorId) =>
        new(p, Guid.NewGuid().ToString("N"), authorId, author, "hi", DateTimeOffset.UtcNow);

    static ModerationStore NewStore()
    {
        // The store persists to the app data folder; isolate each test behind a unique name-space of entries by clearing.
        var store = new ModerationStore(NullLogger<ModerationStore>.Instance);
        foreach (var e in store.All()) store.Unblock(e.Id);
        return store;
    }

    [Fact]
    public void Ban_on_one_platform_blocks_same_name_on_the_other()
    {
        var store = NewStore();
        store.Block(Platform.Twitch, "t123", "Dave_Smith", null, "test");
        Assert.True(store.IsBlocked(Msg(Platform.YouTube, "dave smith", "UCyt"), out var reason));
        Assert.Contains("Twitch", reason);
        Assert.True(store.IsBlocked(Msg(Platform.Twitch, "renamed", "t123"), out _)); // same platform id, new name
        Assert.False(store.IsBlocked(Msg(Platform.YouTube, "someone else", "UCother"), out _));
        store.Unblock("Dave_Smith");
    }

    [Fact]
    public void Timeouts_expire_and_unban_lifts_platform_block_but_not_manual_block()
    {
        var store = NewStore();
        store.Block(Platform.YouTube, "UC1", "Troll", TimeSpan.FromMilliseconds(-1), "test"); // already expired
        Assert.False(store.IsBlocked(Msg(Platform.YouTube, "Troll", "UC1"), out _));

        store.Block(Platform.Twitch, "t9", "Pest", null, "test");
        store.BlockName("Pest", "mod");
        Assert.Equal(1, store.UnblockOnPlatform(Platform.Twitch, "t9", "Pest"));
        Assert.True(store.IsBlocked(Msg(Platform.Twitch, "Pest", "t9"), out var reason));
        Assert.Contains("all platforms", reason);
        store.Unblock("Pest");
    }

    [Theory]
    [InlineData("Dave_Smith", "davesmith")]
    [InlineData("  dave  SMITH ", "davesmith")]
    [InlineData("Ñandú-99", "ñandú99")]
    public void Names_normalise(string input, string expected)
    {
        Assert.Equal(expected, ModerationStore.Normalise(input));
    }
}
