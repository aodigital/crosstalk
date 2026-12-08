using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Crosstalk.Config;
using Crosstalk.Credentials;
using Crosstalk.Relay;

namespace Crosstalk.Platforms.YouTube;

/// <summary>
/// Reads the selected live chat through liveChatMessages.streamList: one long-lived HTTP response
/// that YouTube keeps appending to. Costs 5 quota units per connection instead of 5 per poll.
/// Follows the live chat selected on the dashboard and reconnects with the last page token.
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
                SetStatus(pageToken is null ? "Connecting" : "Reconnecting", settings.YouTubeVideoTitle);
                var (nextToken, ended) = await StreamAsync(chatId, pageToken, onMessage, linked.Token);
                backoff = TimeSpan.FromSeconds(1);
                if (ended)
                {
                    SetStatus("Ended", "The live chat ended");
                    ClearSelection(chatId);
                    pageToken = null;
                }
                else
                {
                    pageToken = nextToken;
                    SetStatus("Reconnecting", "YouTube closed the stream");
                    if (!await DelayAsync(TimeSpan.FromSeconds(1), ct)) break;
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
                _log.LogWarning("YouTube chat reader error ({Message}); retrying in {Delay}s", ex.Message, backoff.TotalSeconds);
                if (!await DelayAsync(backoff, ct)) break;
                backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
            }
            catch (Exception ex)
            {
                SetStatus("Reconnecting", ex.Message);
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
    async Task<(string? NextPageToken, bool Ended)> StreamAsync(string chatId, string? pageToken, Func<ChatMessage, CancellationToken, Task> onMessage, CancellationToken ct)
    {
        var token = await _auth.GetAccessTokenAsync(ct);
        var url = $"{StreamUrl}?liveChatId={Uri.EscapeDataString(chatId)}&part=id,snippet,authorDetails&maxResults=500";
        if (!string.IsNullOrEmpty(pageToken)) url += "&pageToken=" + Uri.EscapeDataString(pageToken);

        _quota.Record(YouTubeApi.CostStreamList, "liveChatMessages.streamList");
        var client = _http.CreateClient(HttpClientName);
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!res.IsSuccessStatusCode)
            throw new YouTubeApiException((int)res.StatusCode, await res.Content.ReadAsStringAsync(ct));

        var connectedAt = DateTimeOffset.UtcNow;
        var isResume = pageToken is not null;
        string? nextToken = pageToken;
        var ended = false;
        var first = true;

        await using var stream = await res.Content.ReadAsStreamAsync(ct);
        await foreach (var json in ReadJsonObjectsAsync(stream, ct))
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (first) { _log.LogInformation("YouTube chat stream connected ({Mode})", isResume ? "resumed" : "fresh"); SetStatus("Connected", _settings.Get().YouTubeVideoTitle); first = false; }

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
                await onMessage(msg, ct);
            }
            if (ended) break;
        }
        return (nextToken, ended);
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
        _moderation.Block(Platform.YouTube, channelId, name, duration, "YouTube ban");
        _relayLog.Add("system", "YouTube", name, permanent ? "banned on YouTube; relay blocked everywhere" : $"timed out on YouTube for {(duration is { } d ? (int)d.TotalMinutes : 0)}m; relay blocked");
        return true;
    }

    internal static ChatMessage? ToMessage(JsonElement item)
    {
        if (!item.TryGetProperty("snippet", out var snippet)) return null;
        var type = snippet.TryGetProperty("type", out var t) ? t.GetString() : null;
        if (type is not ("textMessageEvent" or "superChatEvent" or "superStickerEvent")) return null;
        if (snippet.TryGetProperty("hasDisplayContent", out var hdc) && hdc.ValueKind == JsonValueKind.False) return null;

        var text = snippet.TryGetProperty("displayMessage", out var dm) ? dm.GetString() ?? "" : "";
        if (type == "textMessageEvent" && snippet.TryGetProperty("textMessageDetails", out var tmd) && tmd.TryGetProperty("messageText", out var mt))
            text = mt.GetString() ?? text;
        if (string.IsNullOrWhiteSpace(text)) return null;

        var author = item.TryGetProperty("authorDetails", out var a) ? a : default;
        var authorId = author.ValueKind == JsonValueKind.Object && author.TryGetProperty("channelId", out var cid) ? cid.GetString() ?? "" : snippet.TryGetProperty("authorChannelId", out var ac) ? ac.GetString() ?? "" : "";
        var name = author.ValueKind == JsonValueKind.Object && author.TryGetProperty("displayName", out var dn) ? dn.GetString() ?? "" : "";
        var isMod = author.ValueKind == JsonValueKind.Object && author.TryGetProperty("isChatModerator", out var im) && im.ValueKind == JsonValueKind.True;
        var isOwner = author.ValueKind == JsonValueKind.Object && author.TryGetProperty("isChatOwner", out var io) && io.ValueKind == JsonValueKind.True;
        var published = snippet.TryGetProperty("publishedAt", out var pa) && pa.TryGetDateTimeOffset(out var dto) ? dto : DateTimeOffset.UtcNow;

        return new ChatMessage(
            Platform.YouTube,
            item.GetProperty("id").GetString() ?? Guid.NewGuid().ToString("N"),
            authorId,
            name,
            text,
            published,
            EmoteOnly: CustomEmojiOnly().IsMatch(text),
            AuthorIsModerator: isMod,
            AuthorIsBroadcaster: isOwner);
    }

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
