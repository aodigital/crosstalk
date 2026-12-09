using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Crosstalk.Relay;

namespace Crosstalk.Platforms.YouTube;

/// <summary>
/// YouTube Data API v3 client. Every call records its quota cost against the streamer's own
/// 10,000-unit daily allocation so the dashboard can show what is left.
/// Costs: channels.list 1, videos.list 1, liveBroadcasts.list 50, liveChatMessages.insert 20, streamList 5.
/// </summary>
public sealed partial class YouTubeApi
{
    const string Base = "https://www.googleapis.com/youtube/v3";
    public const int CostChannelsList = 1;
    public const int CostVideosList = 1;
    public const int CostLiveBroadcastsList = 50;
    public const int CostInsertMessage = 20;
    public const int CostStreamList = 5;
    public const int CostBan = 50;
    public const int CostDeleteMessage = 50;

    readonly IHttpClientFactory _http;
    readonly YouTubeAuth _auth;
    readonly QuotaMeter _quota;

    public YouTubeApi(IHttpClientFactory http, YouTubeAuth auth, QuotaMeter quota)
    {
        _http = http;
        _auth = auth;
        _quota = quota;
    }

    public sealed record Channel(string Id, string Title);
    public sealed record LiveChatInfo(string LiveChatId, string VideoId, string Title);

    /// <summary>Who is signed in. 1 unit.</summary>
    public async Task<Channel?> GetMyChannelAsync(CancellationToken ct)
    {
        _quota.Record(CostChannelsList, "channels.list");
        using var doc = await GetAsync("/channels?part=snippet&mine=true", ct);
        var items = doc.RootElement.GetProperty("items");
        if (items.GetArrayLength() == 0) return null;
        var c = items[0];
        return new Channel(c.GetProperty("id").GetString()!, c.GetProperty("snippet").GetProperty("title").GetString() ?? "");
    }

    /// <summary>Finds the signed-in channel's currently active broadcast. Expensive at 50 units, so only on demand.</summary>
    public async Task<LiveChatInfo?> FindActiveBroadcastAsync(CancellationToken ct)
    {
        _quota.Record(CostLiveBroadcastsList, "liveBroadcasts.list");
        using var doc = await GetAsync("/liveBroadcasts?part=snippet,status&broadcastStatus=active&broadcastType=all&maxResults=5", ct);
        foreach (var item in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            var snippet = item.GetProperty("snippet");
            if (!snippet.TryGetProperty("liveChatId", out var chat) || chat.ValueKind != JsonValueKind.String) continue;
            return new LiveChatInfo(chat.GetString()!, item.GetProperty("id").GetString()!, snippet.GetProperty("title").GetString() ?? "");
        }
        return null;
    }

    /// <summary>Resolves a video URL or id to its live chat id. Cheap at 1 unit; preferred over auto-detect.</summary>
    public async Task<LiveChatInfo?> GetLiveChatFromVideoAsync(string videoId, CancellationToken ct)
    {
        _quota.Record(CostVideosList, "videos.list");
        using var doc = await GetAsync($"/videos?part=snippet,liveStreamingDetails&id={Uri.EscapeDataString(videoId)}", ct);
        var items = doc.RootElement.GetProperty("items");
        if (items.GetArrayLength() == 0) return null;
        var v = items[0];
        if (!v.TryGetProperty("liveStreamingDetails", out var details)) return null;
        if (!details.TryGetProperty("activeLiveChatId", out var chat) || chat.ValueKind != JsonValueKind.String) return null;
        return new LiveChatInfo(chat.GetString()!, videoId, v.GetProperty("snippet").GetProperty("title").GetString() ?? "");
    }

    /// <summary>Posts a message. 20 units. Caller is responsible for checking the quota budget first.</summary>
    public async Task SendMessageAsync(string liveChatId, string text, CancellationToken ct)
    {
        _quota.Record(CostInsertMessage, "liveChatMessages.insert");
        using var req = await BuildAsync(HttpMethod.Post, "/liveChat/messages?part=snippet", ct);
        req.Content = JsonContent.Create(new
        {
            snippet = new
            {
                liveChatId,
                type = "textMessageEvent",
                textMessageDetails = new { messageText = text },
            },
        });
        using var res = await _http.CreateClient().SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
            throw new YouTubeApiException((int)res.StatusCode, await res.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Permanent ban, or a timeout when a duration is given. Costs 50 units.</summary>
    public async Task BanAsync(string liveChatId, string channelId, int? durationSeconds, CancellationToken ct)
    {
        _quota.Record(CostBan, "liveChatBans.insert");
        using var req = await BuildAsync(HttpMethod.Post, "/liveChat/bans?part=snippet", ct);
        req.Content = JsonContent.Create(new
        {
            snippet = new
            {
                liveChatId,
                type = durationSeconds is > 0 ? "temporary" : "permanent",
                banDurationSeconds = durationSeconds is > 0 ? durationSeconds : null,
                bannedUserDetails = new { channelId },
            },
        });
        using var res = await _http.CreateClient().SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) throw new YouTubeApiException((int)res.StatusCode, await res.Content.ReadAsStringAsync(ct));
    }

    /// <summary>Removes one message from the live chat. Costs 50 units.</summary>
    public async Task DeleteMessageAsync(string messageId, CancellationToken ct)
    {
        _quota.Record(CostDeleteMessage, "liveChatMessages.delete");
        using var req = await BuildAsync(HttpMethod.Delete, "/liveChat/messages?id=" + Uri.EscapeDataString(messageId), ct);
        using var res = await _http.CreateClient().SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) throw new YouTubeApiException((int)res.StatusCode, await res.Content.ReadAsStringAsync(ct));
    }

    public static string? ExtractVideoId(string input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        input = input.Trim();
        if (VideoIdPattern().IsMatch(input)) return input;
        if (!Uri.TryCreate(input, UriKind.Absolute, out var uri)) return null;
        var host = uri.Host.ToLowerInvariant();
        if (host.EndsWith("youtu.be")) return uri.AbsolutePath.Trim('/').Split('/')[0];
        if (!host.EndsWith("youtube.com")) return null;
        var qs = System.Web.HttpUtility.ParseQueryString(uri.Query);
        if (qs["v"] is { Length: > 0 } v) return v;
        var segs = uri.AbsolutePath.Trim('/').Split('/');
        if (segs.Length >= 2 && segs[0] is "live" or "embed" or "shorts" or "v") return segs[1];
        return null;
    }

    async Task<JsonDocument> GetAsync(string pathAndQuery, CancellationToken ct)
    {
        using var req = await BuildAsync(HttpMethod.Get, pathAndQuery, ct);
        using var res = await _http.CreateClient().SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new YouTubeApiException((int)res.StatusCode, body);
        return JsonDocument.Parse(body);
    }

    async Task<HttpRequestMessage> BuildAsync(HttpMethod method, string pathAndQuery, CancellationToken ct)
    {
        var token = await _auth.GetAccessTokenAsync(ct);
        var req = new HttpRequestMessage(method, Base + pathAndQuery);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{11}$")]
    private static partial Regex VideoIdPattern();
}

public sealed class YouTubeApiException : Exception
{
    public int StatusCode { get; }
    public string Body { get; }

    public YouTubeApiException(int statusCode, string body) : base(Friendly(statusCode, body))
    {
        StatusCode = statusCode;
        Body = body;
    }

    static string Friendly(int status, string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var err = doc.RootElement.GetProperty("error");
            var reason = err.TryGetProperty("errors", out var errs) && errs.GetArrayLength() > 0 && errs[0].TryGetProperty("reason", out var r) ? r.GetString() : null;
            var message = err.TryGetProperty("message", out var m) ? m.GetString() : null;
            return reason switch
            {
                "accessNotConfigured" => "The YouTube Data API is not enabled on this Google Cloud project yet (wizard step 2).",
                "quotaExceeded" => "This Google Cloud project has used its YouTube API quota for today. It resets at midnight Pacific time.",
                "forbidden" when message?.Contains("insufficient", StringComparison.OrdinalIgnoreCase) == true => "The Google account did not grant YouTube permission. Authorize again and tick the YouTube box.",
                "liveChatEnded" => "That live chat has ended.",
                "liveChatDisabled" => "Live chat is disabled on that broadcast.",
                "rateLimitExceeded" => "YouTube is rate-limiting messages from this account. Slow down.",
                _ => message is null ? $"YouTube returned HTTP {status}." : $"YouTube: {message}",
            };
        }
        catch (Exception)
        {
            return $"YouTube returned HTTP {status}.";
        }
    }
}
