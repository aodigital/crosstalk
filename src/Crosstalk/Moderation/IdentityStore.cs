using System.Security.Cryptography;
using System.Text.Json;
using Crosstalk.Config;
using Crosstalk.Relay;

namespace Crosstalk.Moderation;

/// <summary>
/// Which Twitch account and which YouTube channel belong to the same person. Viewers link themselves:
/// "!link" in one chat hands out a short code, "!link CODE" in the other chat completes it. Once linked,
/// a ban or timeout on one platform can be mirrored to the other for real, not just on the relay.
/// </summary>
public sealed class IdentityStore
{
    public sealed record Link(string Id, string TwitchId, string TwitchName, string YouTubeId, string YouTubeName, DateTimeOffset LinkedAt);
    sealed record Pending(string Code, Platform Platform, string AuthorId, string AuthorName, DateTimeOffset Expires);
    public enum CompleteResult { Linked, UnknownCode, SamePlatform }

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);
    const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    readonly object _lock = new();
    readonly ILogger<IdentityStore> _log;
    readonly string _path;
    List<Link> _links = new();
    readonly List<Pending> _pending = new();

    public IdentityStore(ILogger<IdentityStore> log, string? path = null)
    {
        _log = log;
        _path = path ?? AppPaths.IdentitiesFile;
        Load();
    }

    /// <summary>Hands out a code for this viewer; a second !link replaces the first code.</summary>
    public string Begin(Platform platform, string authorId, string authorName)
    {
        var code = NewCode();
        lock (_lock)
        {
            _pending.RemoveAll(p => p.Expires <= DateTimeOffset.UtcNow || (p.Platform == platform && p.AuthorId == authorId));
            _pending.Add(new Pending(code, platform, authorId, authorName, DateTimeOffset.UtcNow + CodeLifetime));
        }
        return code;
    }

    public CompleteResult Complete(string code, Platform platform, string authorId, string authorName, out Link? link)
    {
        link = null;
        code = (code ?? "").Trim().ToUpperInvariant();
        lock (_lock)
        {
            _pending.RemoveAll(p => p.Expires <= DateTimeOffset.UtcNow);
            var p = _pending.FirstOrDefault(p => p.Code == code);
            if (p is null) return CompleteResult.UnknownCode;
            if (p.Platform == platform) return CompleteResult.SamePlatform;
            _pending.Remove(p);
            var (tw, yt) = platform == Platform.Twitch ? ((authorId, authorName), (p.AuthorId, p.AuthorName)) : ((p.AuthorId, p.AuthorName), (authorId, authorName));
            // One account per side: relinking replaces whatever either account was linked to before.
            _links.RemoveAll(l => l.TwitchId == tw.Item1 || l.YouTubeId == yt.Item1);
            link = new Link(Guid.NewGuid().ToString("N"), tw.Item1, tw.Item2, yt.Item1, yt.Item2, DateTimeOffset.UtcNow);
            _links.Add(link);
            Save();
        }
        _log.LogInformation("Linked Twitch {Twitch} with YouTube {YouTube}", link.TwitchName, link.YouTubeName);
        return CompleteResult.Linked;
    }

    public Link? Find(Platform platform, string? authorId)
    {
        if (string.IsNullOrEmpty(authorId)) return null;
        lock (_lock) return _links.FirstOrDefault(l => platform == Platform.Twitch ? l.TwitchId == authorId : l.YouTubeId == authorId);
    }

    /// <summary>The same person's account on the other platform, if linked.</summary>
    public (Platform Platform, string Id, string Name)? Counterpart(Platform platform, string? authorId)
    {
        var l = Find(platform, authorId);
        if (l is null) return null;
        return platform == Platform.Twitch ? (Platform.YouTube, l.YouTubeId, l.YouTubeName) : (Platform.Twitch, l.TwitchId, l.TwitchName);
    }

    public bool Unlink(string id)
    {
        bool removed;
        lock (_lock)
        {
            removed = _links.RemoveAll(l => l.Id == id) > 0;
            if (removed) Save();
        }
        return removed;
    }

    public IReadOnlyList<Link> All() { lock (_lock) return _links.OrderByDescending(l => l.LinkedAt).ToList(); }

    internal static string NewCode()
    {
        Span<char> c = stackalloc char[6];
        for (var i = 0; i < c.Length; i++) c[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
        return new string(c);
    }

    void Load()
    {
        try { if (File.Exists(_path)) _links = JsonSerializer.Deserialize<List<Link>>(File.ReadAllText(_path), Json) ?? new(); }
        catch (Exception ex) { _log.LogWarning("Linked identities could not be read ({Message}); starting empty.", ex.Message); }
    }

    void Save()
    {
        try { File.WriteAllText(_path, JsonSerializer.Serialize(_links, Json)); }
        catch (Exception ex) { _log.LogWarning("Linked identities could not be saved: {Message}", ex.Message); }
    }
}
