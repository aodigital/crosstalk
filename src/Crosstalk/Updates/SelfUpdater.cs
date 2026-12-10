using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Crosstalk.Config;

namespace Crosstalk.Updates;

public sealed record UpdaterState(
    string Phase,            // Idle, Downloading, Verifying, Ready, Applying, Failed
    int Percent,
    string? Message,
    string? StagedVersion,
    bool Supported,
    string? UnsupportedReason,
    bool CanRollBack,
    string? PreviousVersion,
    string? JustUpdatedFrom);

/// <summary>
/// Downloads a release zip, checks it against the SHA-256 the release publishes, stages the new exe
/// next to the running one, and hands over to a tiny cmd script that swaps the files once this process
/// has exited and starts the new version. The previous exe is kept as Crosstalk.exe.old so a bad
/// update can be rolled back from Settings. Nothing starts without a click.
/// </summary>
public sealed class SelfUpdater
{
    const string NewSuffix = ".new", OldSuffix = ".old";

    readonly IHttpClientFactory _http;
    readonly IHostApplicationLifetime _lifetime;
    readonly ILogger<SelfUpdater> _log;
    readonly object _lock = new();
    readonly string? _exePath;
    string _phase = "Idle";
    int _percent;
    string? _message, _staged, _justUpdatedFrom;
    CancellationTokenSource? _download;

    public SelfUpdater(IHttpClientFactory http, IHostApplicationLifetime lifetime, ILogger<SelfUpdater> log)
    {
        _http = http;
        _lifetime = lifetime;
        _log = log;
        _exePath = CurrentExePath();
        ReadMarker();
    }

    public UpdaterState State
    {
        get
        {
            lock (_lock)
            {
                var old = _exePath is null ? null : _exePath + OldSuffix;
                var canRoll = old is not null && File.Exists(old);
                return new UpdaterState(_phase, _percent, _message, _staged,
                    Supported: _exePath is not null,
                    UnsupportedReason: _exePath is null ? "Available when running the published Crosstalk.exe." : null,
                    CanRollBack: canRoll,
                    PreviousVersion: canRoll ? FileVersion(old!) : null,
                    JustUpdatedFrom: _justUpdatedFrom);
            }
        }
    }

    /// <summary>Starts the download in the background; progress shows up in <see cref="State"/>.</summary>
    public UpdaterState BeginDownload(UpdateState update)
    {
        lock (_lock)
        {
            if (_exePath is null) return Fail("Updating from inside the app only works for the published Crosstalk.exe.");
            if (!update.Available || string.IsNullOrEmpty(update.ZipUrl)) return Fail("No newer release is known. Click Check now first.");
            if (string.IsNullOrEmpty(update.ChecksumUrl)) return Fail("This release has no checksum file, so Crosstalk will not install it automatically. Download it from the release page instead.");
            if (_phase is "Downloading" or "Verifying" or "Applying") return State;
            _phase = "Downloading"; _percent = 0; _message = null; _staged = null;
            _download = new CancellationTokenSource();
        }
        var ct = _download.Token;
        _ = Task.Run(() => DownloadAsync(update, ct), ct);
        return State;
    }

    async Task DownloadAsync(UpdateState update, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.UpdatesDir);
            var zipPath = Path.Combine(AppPaths.UpdatesDir, $"Crosstalk-v{update.LatestVersion}-win-x64.zip");
            var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromMinutes(10);
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Crosstalk", AppVersion.Current));

            var expected = ParseChecksum(await client.GetStringAsync(update.ChecksumUrl!, ct));
            if (expected is null) throw new InvalidOperationException("The release's checksum file could not be read.");

            using (var res = await client.GetAsync(update.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                res.EnsureSuccessStatusCode();
                var total = res.Content.Headers.ContentLength ?? update.ZipSize ?? 0;
                await using var src = await res.Content.ReadAsStreamAsync(ct);
                await using var dst = File.Create(zipPath);
                var buffer = new byte[1 << 16];
                long done = 0; int read;
                while ((read = await src.ReadAsync(buffer, ct)) > 0)
                {
                    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    if (total > 0) Set("Downloading", (int)(done * 100 / total));
                }
            }

            Set("Verifying", 100);
            var actual = await Sha256Async(zipPath, ct);
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(zipPath);
                throw new InvalidOperationException("The downloaded file did not match the release's checksum, so it was discarded. Try again; if it keeps happening, download from the release page.");
            }

            var staged = _exePath! + NewSuffix;
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var entry = zip.GetEntry("Crosstalk.exe") ?? zip.Entries.FirstOrDefault(e => e.Name.Equals("Crosstalk.exe", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException("The release zip does not contain Crosstalk.exe.");
                try { entry.ExtractToFile(staged, overwrite: true); }
                catch (UnauthorizedAccessException)
                {
                    throw new InvalidOperationException($"Crosstalk cannot write to its own folder ({Path.GetDirectoryName(_exePath)}). Move Crosstalk.exe to a folder you own, such as Documents, or update by hand from the release page.");
                }
            }
            File.Delete(zipPath);
            lock (_lock) { _phase = "Ready"; _percent = 100; _staged = update.LatestVersion; _message = null; }
            _log.LogInformation("Crosstalk v{Version} downloaded, verified and staged at {Path}", update.LatestVersion, staged);
        }
        catch (OperationCanceledException) { lock (_lock) { _phase = "Idle"; _percent = 0; _message = null; } }
        catch (Exception ex)
        {
            _log.LogWarning("Update download failed: {Message}", ex.Message);
            lock (_lock) Fail(ex.Message);
        }
    }

    public UpdaterState Cancel()
    {
        lock (_lock)
        {
            _download?.Cancel();
            if (_phase == "Ready" && _exePath is not null) TryDelete(_exePath + NewSuffix);
            _phase = "Idle"; _percent = 0; _message = null; _staged = null;
        }
        return State;
    }

    /// <summary>Hands over to the swap script and shuts the app down. Returns the error text if it could not start.</summary>
    public string? Apply()
    {
        lock (_lock)
        {
            if (_exePath is null) return "Not running as the published exe.";
            var staged = _exePath + NewSuffix;
            if (_phase != "Ready" || !File.Exists(staged)) return "No update has been downloaded yet.";
            var err = Swap(incoming: staged, keepCurrentAs: _exePath + OldSuffix, to: _staged ?? "?");
            if (err is null) { _phase = "Applying"; _message = "Restarting with the new version…"; }
            return err;
        }
    }

    public string? RollBack()
    {
        lock (_lock)
        {
            if (_exePath is null) return "Not running as the published exe.";
            var old = _exePath + OldSuffix;
            if (!File.Exists(old)) return "There is no previous version to go back to.";
            var err = Swap(incoming: old, keepCurrentAs: _exePath + ".rolledback", to: FileVersion(old) ?? "previous");
            if (err is null) { _phase = "Applying"; _message = "Restarting with the previous version…"; }
            return err;
        }
    }

    string? Swap(string incoming, string keepCurrentAs, string to)
    {
        try
        {
            Directory.CreateDirectory(AppPaths.UpdatesDir);
            // The dashboard tab that asked for the update reloads itself, so the restarted app should not open another one.
            var args = Environment.GetCommandLineArgs().Skip(1).Where(a => !a.Equals("--autostart", StringComparison.OrdinalIgnoreCase)).ToList();
            if (!args.Contains("--no-browser", StringComparer.OrdinalIgnoreCase)) args.Add("--no-browser");
            var script = Path.Combine(AppPaths.UpdatesDir, "apply-update.cmd");
            File.WriteAllText(script, BuildSwapScript(_exePath!, incoming, keepCurrentAs, Environment.ProcessId, args.ToArray()), Encoding.ASCII);
            File.WriteAllText(MarkerPath, JsonSerializer.Serialize(new Marker(AppVersion.Current, to, DateTimeOffset.UtcNow)));
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WorkingDirectory = AppPaths.UpdatesDir,
            });
            _log.LogInformation("Update script started; shutting down to let it swap the exe.");
            _ = Task.Run(async () => { await Task.Delay(400); _lifetime.StopApplication(); });
            return null;
        }
        catch (Exception ex) { return "Could not start the update: " + ex.Message; }
    }

    /// <summary>
    /// Waits for this process to exit (Wait-Process), moves the running exe aside, moves the incoming file into place
    /// (retrying for a while, since antivirus can hold a just-closed exe), restores the old one if the
    /// swap leaves nothing runnable, then starts Crosstalk again with the same arguments.
    /// </summary>
    internal static string BuildSwapScript(string exe, string incoming, string keepCurrentAs, int pid, string[] args)
    {
        var quotedArgs = string.Join(' ', args.Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("setlocal EnableDelayedExpansion");
        sb.AppendLine($"set \"EXE={exe}\"");
        sb.AppendLine($"set \"NEW={incoming}\"");
        sb.AppendLine($"set \"OLD={keepCurrentAs}\"");
        // Wait-Process is on every Windows 10/11 box and is not affected by script execution policy when used via -Command.
        sb.AppendLine($"powershell -NoProfile -Command \"try {{ Wait-Process -Id {pid} -Timeout 120 -ErrorAction Stop }} catch {{ }}\" >NUL 2>&1");
        sb.AppendLine("set tries=0");
        sb.AppendLine(":swap");
        sb.AppendLine("if exist \"%OLD%\" del /f /q \"%OLD%\" >NUL 2>&1");
        sb.AppendLine("move /y \"%EXE%\" \"%OLD%\" >NUL 2>&1");
        sb.AppendLine("if errorlevel 1 (");
        sb.AppendLine("  set /a tries+=1");
        sb.AppendLine("  if !tries! geq 30 goto fail");
        sb.AppendLine("  timeout /t 1 /nobreak >NUL");
        sb.AppendLine("  goto swap");
        sb.AppendLine(")");
        sb.AppendLine("move /y \"%NEW%\" \"%EXE%\" >NUL 2>&1");
        sb.AppendLine("if not exist \"%EXE%\" move /y \"%OLD%\" \"%EXE%\" >NUL 2>&1");
        sb.AppendLine("if exist \"%EXE%.rolledback\" del /f /q \"%EXE%.rolledback\" >NUL 2>&1");
        sb.AppendLine($"start \"\" \"%EXE%\" {quotedArgs}");
        sb.AppendLine("exit /b 0");
        sb.AppendLine(":fail");
        sb.AppendLine($"start \"\" \"%EXE%\" {quotedArgs}");
        sb.AppendLine("exit /b 1");
        return sb.ToString();
    }

    /// <summary>"abc123...  Crosstalk-v1.zip" or just the hex: returns the 64-char hash, or null.</summary>
    internal static string? ParseChecksum(string text)
    {
        var token = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return token is { Length: 64 } && token.All(Uri.IsHexDigit) ? token.ToLowerInvariant() : null;
    }

    static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
    }

    UpdaterState Fail(string message) { _phase = "Failed"; _percent = 0; _message = message; _staged = null; return State; }

    void Set(string phase, int percent) { lock (_lock) { _phase = phase; _percent = percent; } }

    // ---- restart marker: tells the next start whether the swap worked ----
    sealed record Marker(string From, string To, DateTimeOffset At);
    static string MarkerPath => Path.Combine(AppPaths.UpdatesDir, "pending.json");

    void ReadMarker()
    {
        try
        {
            if (!File.Exists(MarkerPath)) return;
            var m = JsonSerializer.Deserialize<Marker>(File.ReadAllText(MarkerPath));
            File.Delete(MarkerPath);
            if (m is null) return;
            if (AppVersion.Current != m.From)
            {
                _justUpdatedFrom = m.From;
                _log.LogInformation("Crosstalk was updated from v{From} to v{To}", m.From, AppVersion.Current);
            }
            else
            {
                _phase = "Failed";
                _message = $"The switch to v{m.To} did not take: Crosstalk is still v{m.From}. Windows may have blocked the swap. Download it from the release page and replace Crosstalk.exe by hand.";
            }
            if (_exePath is not null) TryDelete(_exePath + NewSuffix);
        }
        catch (Exception ex) { _log.LogDebug("Update marker unreadable: {Message}", ex.Message); }
    }

    public static string? CurrentExePath()
    {
        var path = Environment.ProcessPath;
        if (path is null || !OperatingSystem.IsWindows()) return null;
        return Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? null : path;
    }

    static string? FileVersion(string path)
    {
        try { var v = FileVersionInfo.GetVersionInfo(path).ProductVersion; var plus = v?.IndexOf('+') ?? -1; return plus > 0 ? v![..plus] : v; }
        catch { return null; }
    }

    static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }
}
