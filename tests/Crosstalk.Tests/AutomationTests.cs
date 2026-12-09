using Crosstalk.Alerts;
using Crosstalk.Relay;

namespace Crosstalk.Tests;

public class SessionStatsTests
{
    static ChatMessage Msg(Platform p, string author, MessageKind kind = MessageKind.Chat) =>
        new(p, Guid.NewGuid().ToString("N"), author.ToLowerInvariant(), author, "hi", DateTimeOffset.UtcNow, Kind: kind, EventText: kind == MessageKind.Chat ? null : "did a thing");

    [Fact]
    public void Counts_everything_and_ranks_chatters()
    {
        var stats = new SessionStats();
        stats.In(Msg(Platform.Twitch, "ignored before begin"));
        stats.Begin(shadowMode: false, quotaUsedNow: 100);

        for (var i = 0; i < 3; i++) stats.In(Msg(Platform.Twitch, "Dave"));
        stats.In(Msg(Platform.YouTube, "Mia"));
        stats.In(Msg(Platform.YouTube, "Mia", MessageKind.SuperChat));
        stats.Relayed(Platform.YouTube); stats.Relayed(Platform.YouTube); stats.Relayed(Platform.Twitch);
        stats.ShadowedOne();
        stats.DroppedOne("YouTube quota reserve reached (412 units left)");
        stats.DroppedOne("YouTube quota reserve reached (411 units left)");
        stats.DroppedOne("command");

        var s = stats.End(quotaUsedNow: 160);
        Assert.Equal(3, s.TwitchIn);
        Assert.Equal(2, s.YouTubeIn);
        Assert.Equal(2, s.RelayedToYouTube);
        Assert.Equal(1, s.RelayedToTwitch);
        Assert.Equal(1, s.Shadowed);
        Assert.Equal(3, s.Dropped);
        Assert.Equal(2, s.DropReasons["youtube quota reserve reached"]);
        Assert.Equal(1, s.DropReasons["command"]);
        Assert.Equal(1, s.Events["SuperChat"]);
        Assert.Equal(60, s.QuotaUnitsUsed);
        Assert.Equal(2, s.UniqueChatters);
        Assert.Equal("Dave", s.TopChatters[0].Name);
        Assert.Equal(3, s.TopChatters[0].Messages);
        Assert.False(stats.Active);
        Assert.Contains("5 messages in", SessionStats.OneLine(s));

        var csv = SessionStats.Csv(s);
        Assert.Contains("messages,twitch in,3", csv);
        Assert.Contains("top chatter,Twitch: Dave,3", csv);
    }

    [Fact]
    public void Quota_across_the_daily_reset_never_goes_negative()
    {
        var stats = new SessionStats();
        stats.Begin(false, quotaUsedNow: 9000);
        Assert.Equal(0, stats.End(quotaUsedNow: 40).QuotaUnitsUsed);
    }
}

public class AlertRulesTests
{
    static readonly SourceStatus Ok = new("Connected", null, DateTimeOffset.UtcNow, 10);
    static readonly SourceStatus Down = new("Reconnecting", "socket closed", null, 10);
    static readonly SourceStatus NoAuth = new("Not authorized", "token expired", null, 0);

    static AlertRules.Snapshot Snap(bool running, SourceStatus tw, SourceStatus yt, QuotaMeter.Mode mode, DateTimeOffset at) =>
        new(running, false, tw, yt, mode, 5000, at);

    [Fact]
    public void Reconnecting_is_reported_only_after_a_minute_and_recovery_once()
    {
        var settings = new AlertSettings();
        var since = new Dictionary<string, DateTimeOffset>();
        var t0 = DateTimeOffset.UtcNow;

        var a1 = AlertRules.Evaluate(null, Snap(true, Down, Ok, QuotaMeter.Mode.Normal, t0), settings, since);
        Assert.Empty(a1);
        var a2 = AlertRules.Evaluate(null, Snap(true, Down, Ok, QuotaMeter.Mode.Normal, t0.AddSeconds(30)), settings, since);
        Assert.Empty(a2);
        var a3 = AlertRules.Evaluate(null, Snap(true, Down, Ok, QuotaMeter.Mode.Normal, t0.AddSeconds(90)), settings, since);
        var down = Assert.Single(a3);
        Assert.Equal("twitch-down", down.Key);
        Assert.Equal(AlertLevel.Warn, down.Level);
        Assert.Contains("socket closed", down.Text);
        // still down: no repeat
        Assert.Empty(AlertRules.Evaluate(null, Snap(true, Down, Ok, QuotaMeter.Mode.Normal, t0.AddSeconds(200)), settings, since));
        // back: one recovery
        var ok = Assert.Single(AlertRules.Evaluate(null, Snap(true, Ok, Ok, QuotaMeter.Mode.Normal, t0.AddSeconds(260)), settings, since));
        Assert.Equal("twitch-ok", ok.Key);
        Assert.Empty(AlertRules.Evaluate(null, Snap(true, Ok, Ok, QuotaMeter.Mode.Normal, t0.AddSeconds(300)), settings, since));
    }

    [Fact]
    public void Stopped_relay_is_never_a_disconnect_and_auth_loss_is_bad()
    {
        var settings = new AlertSettings();
        var since = new Dictionary<string, DateTimeOffset>();
        var t0 = DateTimeOffset.UtcNow;
        Assert.Empty(AlertRules.Evaluate(null, Snap(false, NoAuth, NoAuth, QuotaMeter.Mode.Normal, t0), settings, since));
        Assert.Empty(AlertRules.Evaluate(null, Snap(false, NoAuth, NoAuth, QuotaMeter.Mode.Normal, t0.AddMinutes(5)), settings, since));

        AlertRules.Evaluate(null, Snap(true, Ok, NoAuth, QuotaMeter.Mode.Normal, t0), settings, since);
        var a = Assert.Single(AlertRules.Evaluate(null, Snap(true, Ok, NoAuth, QuotaMeter.Mode.Normal, t0.AddSeconds(120)), settings, since));
        Assert.Equal("youtube-down", a.Key);
        Assert.Equal(AlertLevel.Bad, a.Level);
        Assert.Contains("authorize", a.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Quota_and_start_stop_transitions()
    {
        var settings = new AlertSettings { StartStop = true };
        var since = new Dictionary<string, DateTimeOffset>();
        var t0 = DateTimeOffset.UtcNow;
        var prev = Snap(false, Ok, Ok, QuotaMeter.Mode.Normal, t0);
        var now = Snap(true, Ok, Ok, QuotaMeter.Mode.Conserve, t0.AddSeconds(15));
        var alerts = AlertRules.Evaluate(prev, now, settings, since);
        Assert.Contains(alerts, a => a.Key == "relay-start");
        Assert.Contains(alerts, a => a.Key == "quota-conserve");
        var back = AlertRules.Evaluate(now, Snap(true, Ok, Ok, QuotaMeter.Mode.Normal, t0.AddSeconds(30)), settings, since);
        Assert.Contains(back, a => a.Key == "quota-normal");
    }

    [Theory]
    [InlineData("https://discord.com/api/webhooks/123456789/abcDEF_ghi-jkl", true)]
    [InlineData("https://discordapp.com/api/webhooks/123/abc", true)]
    [InlineData("https://ptb.discord.com/api/webhooks/123/abc/", true)]
    [InlineData("https://example.com/api/webhooks/123/abc", false)]
    [InlineData("discord.com/api/webhooks/123/abc", false)]
    [InlineData("", false)]
    public void Webhook_url_validation(string url, bool ok)
    {
        Assert.Equal(ok, DiscordAlerts.LooksLikeWebhook(url));
    }
}
