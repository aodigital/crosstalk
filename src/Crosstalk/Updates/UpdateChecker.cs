using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using Crosstalk.Config;

namespace Crosstalk.Updates;

public static class AppVersion
{
    public static readonly string Current = Compute();

    static string Compute()
    {
        var asm = typeof(AppVersion).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(info))
        {
            var plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString(3) ?? "0.0.0";
    }
}

public sealed record UpdateState(string CurrentVersion, string? LatestVersion, string? Url, string? Name, bool Available, DateTimeOffset? CheckedAt, string? Error,
    string? ZipUrl = null, string? ChecksumUrl = null, long? ZipSize = null);

/// <summary>
/// Looks at the newest GitHub release every few hours and tells the dashboard when a newer version exists.
/// Nothing is downloaded until the streamer clicks Update; <see cref="SelfUpdater"/> does that part.
/// Settings live in %LOCALAPPDATA%\Crosstalk, not next to the exe, so they survive the swap.
/// </summary>
public sealed class UpdateChecker : BackgroundService
{
    public const string ReleasesApi = "https://api.github.com/repos/aodigital/crosstalk/releases/latest";
    public const string ReleasesPage = "https://github.com/aodigital/crosstalk/releases";
    static readonly TimeSpan Interval = TimeSpan.FromHours(6);

    readonly IHttpClientFactory _http;
    readonly SettingsStore _settings;
    readonly ILogger<UpdateChecker> _log;
    readonly object _lock = new();
    UpdateState _state = new(AppVersion.Current, null, null, null, false, null, null);
    public const string ZipSuffix = "-win-x64.zip";

    public UpdateChecker(IHttpClientFactory http, SettingsStore settings, ILogger<UpdateChecker> log)
    {
        _http = http;
        _settings = settings;
        _log = log;
    }

    public UpdateState Current { get { lock (_lock) return _state; } }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(15), ct); } catch (OperationCanceledException) { return; }
        while (!ct.IsCancellationRequested)
        {
            if (_settings.Get().CheckForUpdates) await CheckAsync(ct);
            try { await Task.Delay(Interval, ct); } catch (OperationCanceledException) { return; }
        }
    }

    public async Task<UpdateState> CheckAsync(CancellationToken ct)
    {
        UpdateState next;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, ReleasesApi);
            req.Headers.UserAgent.Add(new ProductInfoHeaderValue("Crosstalk", AppVersion.Current));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            using var res = await _http.CreateClient().SendAsync(req, ct);
            if (!res.IsSuccessStatusCode)
            {
                // 404 while the repository is private or has no release yet: not worth alarming anyone.
                next = Current with { CheckedAt = DateTimeOffset.UtcNow, Error = $"Release feed returned {(int)res.StatusCode}" };
            }
            else
            {
                using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
                next = ParseRelease(doc.RootElement);
                if (next.Available) _log.LogInformation("Crosstalk {Latest} is available (running {Current}): {Url}", next.LatestVersion, AppVersion.Current, next.Url);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            next = Current with { CheckedAt = DateTimeOffset.UtcNow, Error = ex.Message };
        }
        lock (_lock) _state = next;
        return next;
    }

    internal static UpdateState ParseRelease(JsonElement root)
    {
        var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        var url = root.TryGetProperty("html_url", out var u) ? u.GetString() : null;
        var name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
        var latest = tag.TrimStart('v', 'V');
        string? zipUrl = null, sumUrl = null; long? size = null;
        if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in assets.EnumerateArray())
            {
                var an = a.TryGetProperty("name", out var nn) ? nn.GetString() ?? "" : "";
                var dl = a.TryGetProperty("browser_download_url", out var du) ? du.GetString() : null;
                if (an.EndsWith(ZipSuffix, StringComparison.OrdinalIgnoreCase)) { zipUrl = dl; size = a.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var l) ? l : null; }
                else if (an.EndsWith(ZipSuffix + ".sha256", StringComparison.OrdinalIgnoreCase)) sumUrl = dl;
            }
        }
        return new UpdateState(AppVersion.Current, latest, url ?? ReleasesPage, name, IsNewer(latest, AppVersion.Current), DateTimeOffset.UtcNow, null, zipUrl, sumUrl, size);
    }

    internal static bool IsNewer(string candidate, string current)
    {
        static Version? Parse(string s)
        {
            s = s.Trim().TrimStart('v', 'V');
            var dash = s.IndexOf('-');
            if (dash > 0) s = s[..dash];
            return Version.TryParse(s.Count(c => c == '.') == 0 ? s + ".0" : s, out var v) ? v : null;
        }
        var a = Parse(candidate);
        var b = Parse(current);
        return a is not null && b is not null && a > b;
    }
}
