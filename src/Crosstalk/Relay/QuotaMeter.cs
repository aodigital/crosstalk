using System.Text.Json;
using Crosstalk.Config;

namespace Crosstalk.Relay;

/// <summary>
/// Tracks YouTube Data API units spent today against the streamer's own project quota.
/// Google resets quota at midnight Pacific time, so the "day" here is a Pacific calendar day.
/// Persisted to disk so a restart mid-stream does not forget what was already spent.
/// </summary>
public sealed class QuotaMeter
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    static readonly TimeZoneInfo Pacific = ResolvePacific();

    readonly object _lock = new();
    readonly SettingsStore _settings;
    readonly ILogger<QuotaMeter> _log;
    string _dayKey = "";
    int _used;
    readonly Dictionary<string, int> _byEndpoint = new();

    public QuotaMeter(SettingsStore settings, ILogger<QuotaMeter> log)
    {
        _settings = settings;
        _log = log;
        Load();
    }

    public enum Mode
    {
        Normal,
        Conserve,
        Exhausted,
    }

    public sealed record Snapshot(string Day, int Used, int Limit, int Remaining, int Reserve, int ConserveBelow, Mode Mode, DateTimeOffset ResetsAt, IReadOnlyDictionary<string, int> ByEndpoint);

    /// <summary>Records units that were (or are about to be) spent.</summary>
    public void Record(int units, string endpoint)
    {
        lock (_lock)
        {
            RollDayIfNeeded();
            _used += units;
            _byEndpoint[endpoint] = _byEndpoint.GetValueOrDefault(endpoint) + units;
            Save();
        }
    }

    /// <summary>True when spending <paramref name="units"/> would keep us above the reserve.</summary>
    public bool CanAfford(int units)
    {
        var s = Current();
        return s.Remaining - units >= s.Reserve;
    }

    public Snapshot Current()
    {
        lock (_lock)
        {
            RollDayIfNeeded();
            var cfg = _settings.Get();
            var remaining = Math.Max(cfg.QuotaLimit - _used, 0);
            var mode = remaining <= cfg.QuotaReserve ? Mode.Exhausted
                     : remaining < cfg.ConserveBelow ? Mode.Conserve
                     : Mode.Normal;
            return new Snapshot(_dayKey, _used, cfg.QuotaLimit, remaining, cfg.QuotaReserve, cfg.ConserveBelow, mode, NextReset(), new Dictionary<string, int>(_byEndpoint));
        }
    }

    public void ResetManually()
    {
        lock (_lock)
        {
            _used = 0;
            _byEndpoint.Clear();
            Save();
        }
    }

    static string TodayKey() => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Pacific).ToString("yyyy-MM-dd");

    static DateTimeOffset NextReset()
    {
        var nowPacific = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Pacific);
        var midnight = new DateTime(nowPacific.Year, nowPacific.Month, nowPacific.Day).AddDays(1);
        return new DateTimeOffset(midnight, Pacific.GetUtcOffset(midnight));
    }

    void RollDayIfNeeded()
    {
        var today = TodayKey();
        if (today == _dayKey) return;
        if (_dayKey.Length > 0) _log.LogInformation("YouTube quota day rolled over ({Old} -> {New}); counter reset.", _dayKey, today);
        _dayKey = today;
        _used = 0;
        _byEndpoint.Clear();
        Save();
    }

    void Load()
    {
        try
        {
            if (File.Exists(AppPaths.QuotaFile))
            {
                var state = JsonSerializer.Deserialize<PersistedState>(File.ReadAllText(AppPaths.QuotaFile), Json);
                if (state is not null)
                {
                    _dayKey = state.Day;
                    _used = state.Used;
                    foreach (var kv in state.ByEndpoint) _byEndpoint[kv.Key] = kv.Value;
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning("Quota state could not be read ({Message}); starting from zero.", ex.Message);
        }
        RollDayIfNeeded();
    }

    void Save()
    {
        try
        {
            File.WriteAllText(AppPaths.QuotaFile, JsonSerializer.Serialize(new PersistedState(_dayKey, _used, new Dictionary<string, int>(_byEndpoint)), Json));
        }
        catch (Exception ex)
        {
            _log.LogWarning("Quota state could not be saved: {Message}", ex.Message);
        }
    }

    static TimeZoneInfo ResolvePacific()
    {
        foreach (var id in new[] { "America/Los_Angeles", "Pacific Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.CreateCustomTimeZone("Pacific-fallback", TimeSpan.FromHours(-8), "Pacific (fallback)", "Pacific (fallback)");
    }

    sealed record PersistedState(string Day, int Used, Dictionary<string, int> ByEndpoint);
}
