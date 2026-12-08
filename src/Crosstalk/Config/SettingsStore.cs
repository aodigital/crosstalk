using System.Text.Json;
using Crosstalk.Relay;

namespace Crosstalk.Config;

/// <summary>Plain JSON settings. Nothing secret lives here; secrets go through <see cref="Credentials.CredentialStore"/>.</summary>
public sealed class SettingsStore
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    readonly object _lock = new();
    RelaySettings _settings;

    public SettingsStore()
    {
        _settings = Load();
    }

    public RelaySettings Get()
    {
        lock (_lock) return _settings.Clone();
    }

    public RelaySettings Update(Action<RelaySettings> mutate)
    {
        lock (_lock)
        {
            var next = _settings.Clone();
            mutate(next);
            next.Normalise();
            _settings = next;
            File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(next, Json));
            return next.Clone();
        }
    }

    static RelaySettings Load()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var loaded = JsonSerializer.Deserialize<RelaySettings>(File.ReadAllText(AppPaths.SettingsFile), Json);
                if (loaded is not null) { loaded.Normalise(); return loaded; }
            }
        }
        catch (Exception)
        {
            // A corrupt settings file should not stop the app from starting; defaults are safe (shadow mode on).
        }
        return new RelaySettings();
    }
}
