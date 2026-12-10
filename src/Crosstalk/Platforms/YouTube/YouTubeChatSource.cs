using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Crosstalk.Config;
using Crosstalk.Credentials;
using Crosstalk.Relay;

namespace Crosstalk.Platforms.YouTube;

/// <summary>
/// Reads the selected live chat through liveChatMessages.streamList: an HTTP response that YouTube
/// keeps appending to. In practice YouTube ends the response every ten seconds or so and the client
/// resumes with the last page token, which costs 5 quota units each time, so a quiet chat is resumed
/// with a growing pause (longer again in Conserve mode) and a busy one straight away. Nothing is lost
/// in the pause: the page token picks up exactly where the previous response stopped.
/// Follows the live chat selected on the dashboard.
/// </summary>
public sealed partial class YouTubeChatSource : ChatSourceBase
{
    public const string HttpClientName = "youtube-stream";
    const string StreamUrl = "https://youtube.googleapis.com/youtube/v3/liveChat/messages/stream";
    static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    static readonly TimeSpan BacklogGrace = TimeSpan.FromSeconds(15);

    readonly IHttpClientFactory _http;
    readonly YouTubeAuth _auth;
    readonly SettingsStore _settings;
    readonly CredentialStore _store;
    readonly QuotaMeter _quota;
    readonly ModerationStore _moderation;
    readonly RelayLog _relayLog;
    readonly ILogger<YouTubeChatSource> _log;

    public YouTubeChatSource(IHttpClientFactory http, YouTubeAuth auth, SettingsStore settings, CredentialStore store, QuotaMeter quota, ModerationStore moderation, RelayLog relayLog, ILogger<YouTubeChatSource> log)
    {
        _moderation = moderation;
        _relayLog = relayLog;
        _http = http;
        _auth = auth;
        _settings = settings;
        _store = store;
        _quota = quota;
        _log = log;
    }

    public override Platform Platform => Platform.YouTube;

    public override async Task RunAsync(Func<ChatMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        string? pageToken = null;
        string? streamingChatId = null;
        var announce = true;      // log the next successful connection (first one, or first after trouble)
        var idleRotations = 0;    // consecutive server-side rotations that delivered nothing

        while (!ct.IsCancellationRequested)
        {
            var settings = _settings.Get();
            var chatId = settings.YouTubeLiveChatId;
            if (string.IsNullOrEmpty(chatId))
            {
                SetStatus("Idle", "No live chat selected");
                pageToken = null;
                if (!await DelayAsync(TimeSpan.FromSeconds(3), ct)) break;
                continue;
            }
            if (chatId != streamingChatId) { pageToken = null; streamingChatId = chatId; }

            if (!_store.Get().YouTube.IsAuthorized)
            {
                SetStatus("Not authorized", "Finish YouTube setup first");
                if (!await DelayAsync(TimeSpan.FromSeconds(15), ct)) break;
                continue;
            }
            if (_quota.Current().Remaining < YouTubeApi.CostStreamList)
            {
                SetStatus("Quota", "No YouTube quota left to read chat today");
                if (!await DelayAsync(TimeSpan.FromMinutes(1), ct)) break;
                continue;
            }

            // Cancel the current stream if the user picks a different live chat while connected.
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var watcher = WatchForChatChangeAsync(chatId, linked);

            try
            {
                if (announce || pageToken is null) SetStatus(pageToken is null ? "Connecting" : "Reconnecting", settings.YouTubeVideoTitle);
                var (nextToken, ended, delivered) = await StreamAsync(chatId, pageToken, announce, onMessage, linked.Token);
                backoff = TimeSpan.FromSeconds(1);
                announce = false;
                if (ended)
                {
                    SetStatus("Ended", "The live chat ended");
                    ClearSelection(chatId);
                    pageToken = null;
                    announce = true;
                }
                else
                {
                    // Routine rotation: YouTube ended the response with a token to resume from. Stay "Connected".
                    pageToken = nextToken;
                    idleRotations = delivered > 0 ? 0 : idleRotations + 1;
                    var pause = ResumePause(idleRotations, _quota.Current().Mode);
                    if (pause > TimeSpan.Zero && !await DelayAsync(pause, ct)) break;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException)
            {
                // Chat selection changed: loop around and pick up the new id.
                pageToken = null;
                announce = true;
            }
            catch (YouTubeAuthException ex)
            {
                SetStatus("Not authorized", ex.Message);
                _log.LogWarning("YouTube chat reader: {Message}", ex.Message);
                if (!await DelayAsync(TimeSpan.FromSeconds(30), ct)) break;
            }
            catch (YouTubeApiException ex)
            {
                if (ex.Body.Contains("liveChatEnded") || ex.Body.Contains("liveChatNotFound") || ex.Body.Contains("liveChatDisabled"))
                {
                    SetStatus("Ended", ex.Message);
                    ClearSelection(chatId);
                    pageToken = null;
                    continue;
                }
                if (ex.Body.Contains("quotaExceeded"))
                {
                    SetStatus("Quota", ex.Message);
                    if (!await DelayAsync(TimeSpan.FromMinutes(5), ct)) break;
                    continue;
                }
                SetStatus("Reconnecting", ex.Message);
                announce = true;
                _log.LogWarning("YouTube chat reader error ({Message}); retrying in {Delay}s", ex.Message, backoff.TotalSeconds);
                if (!await DelayAsync(backoff, ct)) break;
                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
            }
            catch (Exception ex)
            {
                SetStatus("Reconnecting", ex.Message);
                announce = true;
                _log.LogWarning("YouTube chat reader dropped ({Message}); retrying in {Delay}s", ex.Message, backoff.TotalSeconds);
                if (!await DelayAsync(backoff, ct)) break;
                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
            }
            finally
            {
                linked.Cancel();
                try { await watcher; } catch { }
            }
        }
        SetStatus("Stopped");
    }

    /// <summary>
    /// How long to wait before resuming after YouTube ends a response that carried no messages.
    /// Busy chat resumes at once; quiet chat backs off to a few seconds (longer when quota is short),
    /// which cuts the 5-unit reconnects by two thirds or more while adding at most that pause of latency.
    /// </summary>
    internal static TimeSpan ResumePause(int idleRotations, QuotaMeter.Mode mode)
    {
        if (idleRotations <= 0) return TimeSpan.Zero;
        var cap = mode switch
        {
            QuotaMeter.Mode.Conserve => TimeSpan.FromSeconds(20),
            QuotaMeter.Mode.Exhausted => TimeSpan.FromSeconds(60),
            _ => TimeSpan.FromSeconds(6),
        };
        var seconds = Math.Min(cap.TotalSeconds, Math.Pow(2, Math.Min(idleRotations - 1, 6)));
        return TimeSpan.FromSeconds(seconds);
    }

    async Task WatchForChatChangeAsync(string chatId, CancellationTokenSource cts)
    {
        try
        {
            while (!cts.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), cts.Token);
                if (_settings.Get().YouTubeLiveChatId != chatId) { cts.Cancel(); return; }
            }
        }
        catch (OperationCanceledException) { }
    }

    void ClearSelection(string chatId) => _settings.Update(s =>
    {
        if (s.YouTubeLiveChatId == chatId) { s.YouTubeLiveChatId = null; s.YouTubeVideoId = null; s.YouTubeVideoTitle = null; }
    });

    /// <summary>Holds one streaming connection open and delivers messages until YouTube closes it.</summary>
    async Task<(string? NextPageToken, bool Ended, int Delivered)> StreamAsync(string chatId, string? pageToken, bool announce, Func<ChatMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        var token = await _auth.GetAccessTokenAsync(ct);
        var url = $"{StreamUrl}?liveChatId={Uri.EscapeDataString(chatId)}&part=id,snippet,authorDetails&maxResults=500";
        if (!string.IsNullOrEmpty(pageToken)) url += "&pageToken=" + Uri.EscapeDataString(pageToken);

        _quota.Record(YouTubeApi.CostStreamList, "liveChatMessages.streamList");
        var client = _http.CreateClient(HttpClientName);
        using var req = new HttpRequestMessage(HttpMethod.Get, url) { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode)
            throw new YouTubeApiException((int)res.StatusCode, await res.Content.ReadAsStringAsync(ct));

        var connectedAt = DateTimeOffset.UtcNow;
        var isResume = pageToken is not null;
        string? nextToken = pageToken;
        var ended = false;
        var first = true;
        var delivered = 0;

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        await foreach (var json in ReadJsonObjectsAsync(stream, ct))
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (first)
            {
                if (announce) _log.LogInformation("YouTube chat stream connected ({Mode}, HTTP/{Version})", isResume ? "resumed" : "fresh", res.Version);
                else _log.LogDebug("YouTube chat stream resumed");
                SetStatus("Connected", _settings.Get().YouTubeVideoTitle);
                first = false;
            }

            if (root.TryGetProperty("nextPageToken", out var npt) && npt.ValueKind == JsonValueKind.String) nextToken = npt.GetString();
            if (root.TryGetProperty("offlineAt", out var off) && off.ValueKind == JsonValueKind.String) ended = true;
            if (!root.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) continue;

            foreach (var item in items.EnumerateArray())
            {
                if (TryHandleBan(item)) continue;
                var msg = ToMessage(item);
                if (msg is null) continue;
                // A fresh connection replays recent history; skip anything from before we connected.
                if (!isResume && msg.Timestamp < connectedAt - BacklogGrace) { MarkSeen(msg.Id); continue; }
                if (!MarkSeen(msg.Id)) continue;
                CountMessage();
                delivered++;
                await onMessage(msg, ct);
            }
            if (ended) break;
        }
        return (nextToken, ended, delivered);
    }

    /// <summary>Mirrors YouTube bans and timeouts into the blocklist. Returns true when the item was a ban event.</summary>
    bool TryHandleBan(JsonElement item)
    {
        if (!item.TryGetProperty("snippet", out var snippet)) return false;
        if (!(snippet.TryGetProperty("type", out var t) && t.GetString() == "userBannedEvent")) return false;
        if (!snippet.TryGetProperty("userBannedDetails", out var details)) return true;
        var banned = details.TryGetProperty("bannedUserDetails", out var b) ? b : default;
        if (banned.ValueKind != JsonValueKind.Object) return true;
        var channelId = banned.TryGetProperty("channelId", out var cid) ? cid.GetString() : null;
        var name = banned.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? "" : "";
        if (name.Length == 0 && channelId is null) return true;
        var permanent = details.TryGetProperty("banType", out var bt) && bt.GetString() == "permanent";
        TimeSpan? duration = !permanent && details.TryGetProperty("banDurationSeconds", out var secs) && secs.TryGetInt64(out var s) ? TimeSpan.FromSeconds(s) : null;
        _moderation.BlockFromPlatform(Platform.YouTube, channelId, name, duration, "YouTube ban");
        _relayLog.Add("system", "YouTube", name, permanent ? "banned on YouTube; relay blocked everywhere" : $"timed out on YouTube for {(duration is { } d ? (int)d.TotalMinutes : 0)}m; relay blocked");
        return true;
    }

    internal static ChatMessage? ToMessage(JsonElement item)
    {
        if (!item.TryGetProperty("snippet", out var snippet)) return null;
        var type = snippet.TryGetProperty("type", out var t) ? t.GetString() : null;

        var text = snippet.TryGetProperty("displayMessage", out var dm) ? dm.GetString() ?? "" : "";
        var kind = MessageKind.Chat;
        string? detail = null;
        switch (type)
        {
            case "textMessageEvent":
                if (snippet.TryGetProperty("hasDisplayContent", out var hdc) && hdc.ValueKind == JsonValueKind.False) return null;
                if (snippet.TryGetProperty("textMessageDetails", out var tmd) && tmd.TryGetProperty("messageText", out var mt)) text = mt.GetString() ?? text;
                if (string.IsNullOrWhiteSpace(text)) return null;
                break;
            case "superChatEvent":
            {
                kind = MessageKind.SuperChat;
                var d = Prop(snippet, "superChatDetails");
                detail = Str(d, "amountDisplayString");
                text = Str(d, "userComment") ?? "";
                break;
            }
            case "superStickerEvent":
            {
                kind = MessageKind.SuperSticker;
                var d = Prop(snippet, "superStickerDetails");
                detail = Str(d, "amountDisplayString");
                text = Str(Prop(d, "superStickerMetadata"), "altText") ?? "";
                break;
            }
            case "newSponsorEvent":
            {
                kind = MessageKind.Membership;
                var d = Prop(snippet, "newSponsorDetails");
                detail = Str(d, "memberLevelName");
                text = "";
                break;
            }
            case "memberMilestoneChatEvent":
            {
                kind = MessageKind.MembershipMilestone;
                var d = Prop(snippet, "memberMilestoneChatDetails");
                var months = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("memberMonth", out var mm) && mm.TryGetInt32(out var n) ? n : 0;
                detail = months > 0 ? $"{months} months" : Str(d, "memberLevelName");
                text = Str(d, "userComment") ?? "";
                break;
            }
            case "membershipGiftingEvent":
            {
                kind = MessageKind.MembershipGift;
                var d = Prop(snippet, "membershipGiftingDetails");
                var count = d.ValueKind == JsonValueKind.Object && d.TryGetProperty("giftMembershipsCount", out var gc) && gc.TryGetInt32(out var n) ? n : 1;
                detail = $"{count} memberships";
                text = "";
                break;
            }
            default:
                return null;
        }

        var author = item.TryGetProperty("authorDetails", out var a) ? a : default;
        var authorId = Str(author, "channelId") ?? Str(snippet, "authorChannelId") ?? "";
        var name = Str(author, "displayName") ?? "";
        var isMod = Flag(author, "isChatModerator");
        var isOwner = Flag(author, "isChatOwner");
        var badges = new List<string>();
        if (isOwner) badges.Add("broadcaster");
        if (isMod) badges.Add("moderator");
        if (Flag(author, "isChatSponsor")) badges.Add("member");
        if (Flag(author, "isVerified")) badges.Add("verified");
        var published = snippet.TryGetProperty("publishedAt", out var pa) && pa.TryGetDateTimeOffset(out var dto) ? dto : DateTimeOffset.UtcNow;

        return new ChatMessage(
            Platform.YouTube,
            item.GetProperty("id").GetString() ?? Guid.NewGuid().ToString("N"),
            authorId,
            name,
            text,
            published,
            EmoteOnly: kind == MessageKind.Chat && CustomEmojiOnly().IsMatch(text),
            AuthorIsModerator: isMod,
            AuthorIsBroadcaster: isOwner,
            Kind: kind,
            EventText: kind == MessageKind.Chat ? null : EventDescriptions.Describe(kind, detail),
            EventDetail: detail,
            AvatarUrl: Str(author, "profileImageUrl"),
            Badges: badges,
            Fragments: text.Length > 0 ? [new Fragment(text)] : null);
    }

    static JsonElement Prop(JsonElement el, string name) => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) ? v : default;
    static string? Str(JsonElement el, string name) => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    static bool Flag(JsonElement el, string name) => el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>
    /// Splits a streamed body into top-level JSON objects as they arrive, whether YouTube separates
    /// them with newlines, concatenates them, or wraps them in an array. String-aware so braces inside
    /// message text do not confuse it.
    /// </summary>
    internal static async IAsyncEnumerable<string> ReadJsonObjectsAsync(Stream stream, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var decoder = Encoding.UTF8.GetDecoder();
        var bytes = new byte[32 * 1024];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        var sb = new StringBuilder();
        int depth = 0;
        bool inString = false, escaped = false;

        while (true)
        {
            var read = await stream.ReadAsync(bytes, ct);
            if (read == 0) yield break;
            var n = decoder.GetChars(bytes, 0, read, chars, 0);
            for (var i = 0; i < n; i++)
            {
                var c = chars[i];
                if (depth == 0 && c != '{') continue; // skip whitespace, commas and array brackets between objects
                sb.Append(c);
                if (inString)
                {
                    if (escaped) escaped = false;
                    else if (c == '\\') escaped = true;
                    else if (c == '"') inString = false;
                    continue;
                }
                switch (c)
                {
                    case '"': inString = true; break;
                    case '{': depth++; break;
                    case '}':
                        depth--;
                        if (depth == 0)
                        {
                            yield return sb.ToString();
                            sb.Clear();
                        }
                        break;
                }
            }
        }
    }

    [GeneratedRegex(@"^(\s*:[A-Za-z0-9_\-]+:\s*)+$")]
    private static partial Regex CustomEmojiOnly();
}
