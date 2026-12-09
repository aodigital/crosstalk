using System.Text.Json;
using System.Text.RegularExpressions;
using Crosstalk.Config;

namespace Crosstalk.Relay;

/// <summary>
/// The cross-platform blocklist. A person banned on one platform should not get their words onto the
/// other through the relay. Entries come from ban events (Twitch channel.ban, YouTube userBannedEvent),
/// from moderators typing !relayblock, and from the settings page. Matching is by exact platform id
/// when known and by normalised display name across platforms, because the same person usually uses
/// the same name. Timeouts expire on their own; bans stay until unblocked.
/// </summary>
public sealed partial class ModerationStore
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    readonly object _lock = new();
    readonly ILogger<ModerationStore> _log;
    List<Entry> _entries = new();

    public ModerationStore(ILogger<ModerationStore> log)
    {
        _log = log;
        Load();
    }

    public sealed record Entry(
        string Id,
        Platform? Platform,
        string? AuthorId,
        string NameKey,
        string DisplayName,
        DateTimeOffset? Until,
        string Source,
        DateTimeOffset AddedAt);

    /// <summary>Raised for bans and timeouts the platforms report (not for dock or settings-page blocks).</summary>
    public event Action<Platform, string?, string, TimeSpan?>? BanSeen;
    public event Action<Platform, string?, string>? UnbanSeen;

    /// <summary>A ban or timeout reported by the platform itself: goes on the blocklist and out to the mirror.</summary>
    public Entry BlockFromPlatform(Platform platform, string? authorId, string displayName, TimeSpan? duration, string source)
    {
        var entry = Block(platform, authorId, displayName, duration, source);
        try { BanSeen?.Invoke(platform, authorId, displayName, duration); } catch (Exception ex) { _log.LogDebug("BanSeen handler failed: {Message}", ex.Message); }
        return entry;
    }

    public int UnblockFromPlatform(Platform platform, string? authorId, string displayName)
    {
        var removed = UnblockOnPlatform(platform, authorId, displayName);
        try { UnbanSeen?.Invoke(platform, authorId, displayName); } catch (Exception ex) { _log.LogDebug("UnbanSeen handler failed: {Message}", ex.Message); }
        return removed;
    }

    /// <summary>Records a ban or timeout seen on a platform.</summary>
    public Entry Block(Platform platform, string? authorId, string displayName, TimeSpan? duration, string source)
    {
        var until = duration is { } d ? DateTimeOffset.UtcNow + d : (DateTimeOffset?)null;
        var entry = new Entry(Guid.NewGuid().ToString("N"), platform, string.IsNullOrEmpty(authorId) ? null : authorId, Normalise(displayName), displayName, until, source, DateTimeOffset.UtcNow);
        lock (_lock)
        {
            // Replace an existing entry for the same person on the same platform (e.g. timeout extended to ban).
            _entries.RemoveAll(e => e.Platform == platform && ((authorId is not null && e.AuthorId == authorId) || e.NameKey == entry.NameKey));
            _entries.Add(entry);
            Save();
        }
        _log.LogInformation("Blocklist: {Name} on {Platform} ({Source}){Until}", displayName, platform, source, until is null ? "" : $" until {until:HH:mm}");
        return entry;
    }

    /// <summary>Blocks a name on every platform, with no expiry. Used by !relayblock and the settings page.</summary>
    public Entry BlockName(string displayName, string source)
    {
        var entry = new Entry(Guid.NewGuid().ToString("N"), null, null, Normalise(displayName), displayName.Trim(), null, source, DateTimeOffset.UtcNow);
        lock (_lock)
        {
            _entries.RemoveAll(e => e.Platform is null && e.NameKey == entry.NameKey);
            _entries.Add(entry);
            Save();
        }
        _log.LogInformation("Blocklist: {Name} on all platforms ({Source})", displayName, source);
        return entry;
    }

    /// <summary>Removes every entry matching the name (any platform) or an entry id. Returns how many went.</summary>
    public int Unblock(string nameOrId)
    {
        var key = Normalise(nameOrId);
        int removed;
        lock (_lock)
        {
            removed = _entries.RemoveAll(e => e.Id == nameOrId || e.NameKey == key || (e.AuthorId is not null && e.AuthorId == nameOrId));
            if (removed > 0) Save();
        }
        if (removed > 0) _log.LogInformation("Blocklist: removed {Count} entries for {Name}", removed, nameOrId);
        return removed;
    }

    /// <summary>Removes the platform-specific entries for a person after an unban event; manual all-platform blocks stay.</summary>
    public int UnblockOnPlatform(Platform platform, string? authorId, string displayName)
    {
        var key = Normalise(displayName);
        int removed;
        lock (_lock)
        {
            removed = _entries.RemoveAll(e => e.Platform == platform && ((authorId is not null && e.AuthorId == authorId) || e.NameKey == key));
            if (removed > 0) Save();
        }
        return removed;
    }

    public bool IsBlocked(ChatMessage msg, out string reason)
    {
        var key = Normalise(msg.AuthorName);
        lock (_lock)
        {
            PruneExpired();
            foreach (var e in _entries)
            {
                var idMatch = e.Platform == msg.Platform && e.AuthorId is not null && e.AuthorId == msg.AuthorId;
                var nameMatch = e.NameKey.Length > 0 && e.NameKey == key;
                if (idMatch || nameMatch)
                {
                    reason = e.Platform is null ? $"blocked on all platforms ({e.Source})" : $"banned on {e.Platform} ({e.Source})";
                    return true;
                }
            }
        }
        reason = "";
        return false;
    }

    public IReadOnlyList<Entry> All()
    {
        lock (_lock)
        {
            PruneExpired();
            return _entries.OrderByDescending(e => e.AddedAt).ToList();
        }
    }

    public static string Normalise(string name) => NonAlnum().Replace(name ?? "", "").ToLowerInvariant();

    void PruneExpired()
    {
        var now = DateTimeOffset.UtcNow;
        if (_entries.RemoveAll(e => e.Until is { } u && u <= now) > 0) Save();
    }

    void Load()
    {
        try
        {
            if (File.Exists(AppPaths.ModerationFile))
                _entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(AppPaths.ModerationFile), Json) ?? new();
        }
        catch (Exception ex)
        {
            _log.LogWarning("Blocklist could not be read ({Message}); starting empty.", ex.Message);
        }
    }

    void Save()
    {
        try { File.WriteAllText(AppPaths.ModerationFile, JsonSerializer.Serialize(_entries, Json)); }
        catch (Exception ex) { _log.LogWarning("Blocklist could not be saved: {Message}", ex.Message); }
    }

    [GeneratedRegex(@"[^\p{L}\p{N}]")]
    private static partial Regex NonAlnum();
}
