using System.Collections.Concurrent;
using System.Text.Json;
using Crosstalk.Credentials;
using Crosstalk.Relay;

namespace Crosstalk.Platforms.Twitch;

/// <summary>
/// Reads the channel's chat through EventSub over WebSocket (channel.chat.message plus
/// channel.chat.notification for subs, gifts and raids), as the bot when one is configured,
/// otherwise as the streamer. De-duplicates redelivered notifications and fills in avatars
/// from a cached Helix users lookup.
/// </summary>
public sealed class TwitchChatSource : ChatSourceBase
{
    const string EmoteCdn = "https://static-cdn.jtvnw.net/emoticons/v2/{0}/default/dark/2.0";
    const string CheermoteCdn = "https://d3aqoihi2n8ty8.cloudfront.net/actions/{0}/dark/animated/{1}/2.gif";

    readonly TwitchApi _api;
    readonly CredentialStore _store;
    readonly ILogger<TwitchChatSource> _log;
    readonly ConcurrentDictionary<string, string?> _avatars = new();
    DateTimeOffset _avatarBackoffUntil;

    public TwitchChatSource(TwitchApi api, CredentialStore store, ILogger<TwitchChatSource> log)
    {
        _api = api;
        _store = store;
        _log = log;
    }

    public override Platform Platform => Platform.Twitch;

    public override async Task RunAsync(Func<ChatMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var set = _store.Get();
            var broadcaster = set.Twitch;
            if (!broadcaster.IsAuthorized || string.IsNullOrEmpty(broadcaster.AccountId))
            {
                SetStatus("Not authorized", "Finish Twitch setup first");
                if (!await DelayAsync(TimeSpan.FromSeconds(15), ct)) break;
                continue;
            }
            var reader = set.UsesTwitchBot ? TwitchIdentity.Bot : TwitchIdentity.Broadcaster;
            var broadcasterId = broadcaster.AccountId;

            using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watcher = WatchIdentityChangeAsync(reader, session);
            var client = new TwitchEventSubClient($"Twitch chat ({reader})", _log);
            try
            {
                await client.RunAsync(new TwitchEventSubClient.Hooks(
                    Subscribe: async (sessionId, token) =>
                    {
                        await _api.SubscribeChatMessagesAsync(reader, broadcasterId, sessionId, token);
                        try { await _api.SubscribeChatNotificationsAsync(reader, broadcasterId, sessionId, token); }
                        catch (Exception ex) when (ex is not OperationCanceledException) { _log.LogWarning("Chat notifications (subs, raids) unavailable: {Message}", ex.Message); }
                    },
                    OnNotification: (payload, token) => HandleNotificationAsync(payload, reader, onMessage, token),
                    OnStatus: SetStatus), session.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            finally
            {
                session.Cancel();
                try { await watcher; } catch { }
            }
        }
        SetStatus("Stopped");
    }

    /// <summary>If the streamer adds or removes a bot mid-run, restart the session as the new identity.</summary>
    async Task WatchIdentityChangeAsync(TwitchIdentity current, CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cts.Token);
                var now = _store.Get().UsesTwitchBot ? TwitchIdentity.Bot : TwitchIdentity.Broadcaster;
                if (now != current) { _log.LogInformation("Twitch reader identity changed to {Identity}; reconnecting", now); cts.Cancel(); return; }
            }
        }
        catch (OperationCanceledException) { }
    }

    async Task HandleNotificationAsync(JsonElement payload, TwitchIdentity reader, Func<ChatMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        var type = payload.GetProperty("subscription").GetProperty("type").GetString();
        var ev = payload.GetProperty("event");
        var msg = type switch
        {
            "channel.chat.message" => ParseChatMessage(ev),
            "channel.chat.notification" => ParseNotification(ev),
            _ => null,
        };
        if (msg is null || !MarkSeen(msg.Id)) return;

        if (msg.AvatarUrl is null && msg.AuthorId.Length > 0)
            msg = msg with { AvatarUrl = await AvatarAsync(reader, msg.AuthorId, ct) };

        CountMessage();
        await onMessage(msg, ct);
    }

    async Task<string?> AvatarAsync(TwitchIdentity reader, string userId, CancellationToken ct)
    {
        if (_avatars.TryGetValue(userId, out var cached)) return cached;
        if (DateTimeOffset.UtcNow < _avatarBackoffUntil) return null;
        try
        {
            var found = await _api.GetProfileImagesAsync(reader, [userId], ct);
            var url = found.GetValueOrDefault(userId);
            _avatars[userId] = url;
            if (_avatars.Count > 5000) _avatars.Clear();
            return url;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogDebug("Avatar lookup failed, pausing lookups: {Message}", ex.Message);
            _avatarBackoffUntil = DateTimeOffset.UtcNow.AddMinutes(5);
            return null;
        }
    }

    // ---------------------------------------------------------------- parsing

    internal static ChatMessage? ParseChatMessage(JsonElement ev)
    {
        var id = ev.TryGetProperty("message_id", out var mid) ? mid.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
        var message = ev.GetProperty("message");
        var text = message.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        var (fragments, emoteOnly) = ParseFragments(message);
        var badges = ParseBadges(ev);

        var kind = MessageKind.Chat;
        string? eventText = null, eventDetail = null;
        if (ev.TryGetProperty("cheer", out var cheer) && cheer.ValueKind == JsonValueKind.Object && cheer.TryGetProperty("bits", out var bits) && bits.TryGetInt32(out var n) && n > 0)
        {
            kind = MessageKind.Cheer;
            eventDetail = $"{n:N0} bits";
            eventText = EventDescriptions.Describe(kind, eventDetail);
        }

        return new ChatMessage(
            Platform.Twitch,
            id,
            ev.TryGetProperty("chatter_user_id", out var uid) ? uid.GetString() ?? "" : "",
            Name(ev, "chatter_user_name", "chatter_user_login"),
            text,
            DateTimeOffset.UtcNow,
            EmoteOnly: emoteOnly,
            AuthorIsModerator: badges.Contains("moderator"),
            AuthorIsBroadcaster: badges.Contains("broadcaster"),
            Kind: kind,
            EventText: eventText,
            EventDetail: eventDetail,
            Color: ev.TryGetProperty("color", out var c) && c.GetString() is { Length: > 0 } col ? col : null,
            Badges: badges,
            Fragments: fragments);
    }

    /// <summary>channel.chat.notification: subs, resubs, gifts, raids. Announcements and the rest are ignored.</summary>
    internal static ChatMessage? ParseNotification(JsonElement ev)
    {
        var notice = ev.TryGetProperty("notice_type", out var nt) ? nt.GetString() : null;
        var id = ev.TryGetProperty("message_id", out var mid) ? mid.GetString() ?? Guid.NewGuid().ToString("N") : Guid.NewGuid().ToString("N");
        var author = Name(ev, "chatter_user_name", "chatter_user_login");
        var authorId = ev.TryGetProperty("chatter_user_id", out var uid) ? uid.GetString() ?? "" : "";
        string? avatar = null;
        var text = "";
        IReadOnlyList<Fragment>? fragments = null;
        if (ev.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.Object)
        {
            text = message.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
            (fragments, _) = ParseFragments(message);
        }

        MessageKind kind;
        string detail;
        switch (notice)
        {
            case "sub":
            {
                var sub = ev.GetProperty("sub");
                kind = MessageKind.Sub;
                detail = sub.TryGetProperty("is_prime", out var p) && p.ValueKind == JsonValueKind.True ? "Prime" : EventDescriptions.TwitchTier(Str(sub, "sub_tier"));
                break;
            }
            case "resub":
            {
                var re = ev.GetProperty("resub");
                kind = MessageKind.Resub;
                var months = re.TryGetProperty("cumulative_months", out var cm) && cm.TryGetInt32(out var m) ? m : 0;
                var tier = re.TryGetProperty("is_prime", out var p) && p.ValueKind == JsonValueKind.True ? "Prime" : EventDescriptions.TwitchTier(Str(re, "sub_tier"));
                detail = months > 0 ? $"{months} months, {tier}" : tier;
                break;
            }
            case "sub_gift":
            {
                var g = ev.GetProperty("sub_gift");
                kind = MessageKind.GiftSub;
                detail = $"a {EventDescriptions.TwitchTier(Str(g, "sub_tier"))} sub to {Str(g, "recipient_user_name") ?? "someone"}";
                break;
            }
            case "community_sub_gift":
            {
                var g = ev.GetProperty("community_sub_gift");
                kind = MessageKind.GiftSub;
                var total = g.TryGetProperty("total", out var tt) && tt.TryGetInt32(out var n) ? n : 1;
                detail = $"{total} {EventDescriptions.TwitchTier(Str(g, "sub_tier"))} subs";
                break;
            }
            case "raid":
            {
                var r = ev.GetProperty("raid");
                kind = MessageKind.Raid;
                var viewers = r.TryGetProperty("viewer_count", out var vc) && vc.TryGetInt32(out var n) ? n : 0;
                detail = $"{viewers:N0} viewers";
                author = Str(r, "user_name") ?? author;
                authorId = Str(r, "user_id") ?? authorId;
                avatar = Str(r, "profile_image_url");
                break;
            }
            default:
                return null; // announcements, pay-it-forward, charity, shared-chat copies: not relayed
        }

        var badges = ParseBadges(ev);
        return new ChatMessage(
            Platform.Twitch,
            id,
            authorId,
            author,
            text,
            DateTimeOffset.UtcNow,
            AuthorIsModerator: badges.Contains("moderator"),
            AuthorIsBroadcaster: badges.Contains("broadcaster"),
            Kind: kind,
            EventText: EventDescriptions.Describe(kind, detail),
            EventDetail: detail,
            AvatarUrl: avatar,
            Color: ev.TryGetProperty("color", out var c) && c.GetString() is { Length: > 0 } col ? col : null,
            Badges: badges,
            Fragments: fragments);
    }

    static (IReadOnlyList<Fragment> Fragments, bool EmoteOnly) ParseFragments(JsonElement message)
    {
        var list = new List<Fragment>();
        var emoteOnly = true;
        if (message.TryGetProperty("fragments", out var fragments) && fragments.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in fragments.EnumerateArray())
            {
                var ft = f.TryGetProperty("type", out var t) ? t.GetString() : "text";
                var fText = f.TryGetProperty("text", out var tx) ? tx.GetString() ?? "" : "";
                switch (ft)
                {
                    case "emote" when f.TryGetProperty("emote", out var e) && e.TryGetProperty("id", out var eid):
                        list.Add(new Fragment(fText, string.Format(EmoteCdn, eid.GetString())));
                        break;
                    case "cheermote" when f.TryGetProperty("cheermote", out var cm):
                        list.Add(new Fragment(fText, string.Format(CheermoteCdn, (Str(cm, "prefix") ?? "cheer").ToLowerInvariant(), cm.TryGetProperty("tier", out var tier) ? tier.GetInt32() : 1)));
                        break;
                    default:
                        list.Add(new Fragment(fText));
                        if (!string.IsNullOrWhiteSpace(fText)) emoteOnly = false;
                        break;
                }
            }
        }
        else emoteOnly = false;
        if (list.Count == 0) emoteOnly = false;
        return (list, emoteOnly);
    }

    static List<string> ParseBadges(JsonElement ev)
    {
        var result = new List<string>();
        if (!ev.TryGetProperty("badges", out var badges) || badges.ValueKind != JsonValueKind.Array) return result;
        foreach (var b in badges.EnumerateArray())
        {
            var set = b.TryGetProperty("set_id", out var s) ? s.GetString() : null;
            var name = set switch
            {
                "broadcaster" => "broadcaster",
                "moderator" => "moderator",
                "vip" => "vip",
                "subscriber" => "subscriber",
                "founder" => "founder",
                "partner" => "verified",
                _ => null,
            };
            if (name is not null && !result.Contains(name)) result.Add(name);
        }
        return result;
    }

    static string Name(JsonElement ev, string display, string login) =>
        ev.TryGetProperty(display, out var d) && d.GetString() is { Length: > 0 } n ? n : ev.TryGetProperty(login, out var l) ? l.GetString() ?? "" : "";

    static string? Str(JsonElement el, string name) => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
