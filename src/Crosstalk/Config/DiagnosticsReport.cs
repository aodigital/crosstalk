using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Crosstalk.Credentials;
using Crosstalk.Relay;

namespace Crosstalk.Config;

/// <summary>
/// Builds the "Copy diagnostics" report: enough to debug a remote streamer's problem from one paste,
/// with anything that looks like a token or secret blanked out before it leaves the machine.
/// </summary>
public sealed partial class DiagnosticsReport
{
    static readonly DateTimeOffset StartedAt = DateTimeOffset.UtcNow;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };

    readonly CredentialStore _store;
    readonly SettingsStore _settings;
    readonly QuotaMeter _quota;
    readonly RelayEngine _relay;
    readonly RelayLog _relayLog;
    readonly FileLogSink _files;
    readonly AppOptions _options;

    public DiagnosticsReport(CredentialStore store, SettingsStore settings, QuotaMeter quota, RelayEngine relay, RelayLog relayLog, FileLogSink files, AppOptions options)
    {
        _store = store;
        _settings = settings;
        _quota = quota;
        _relay = relay;
        _relayLog = relayLog;
        _files = files;
        _options = options;
    }

    public string Build(int logLines = 300)
    {
        var sb = new StringBuilder();
        var version = typeof(DiagnosticsReport).Assembly.GetName().Version?.ToString(3) ?? "dev";
        sb.AppendLine($"Crosstalk diagnostics  v{version}  generated {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture}); .NET {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"Uptime: {Fmt(DateTimeOffset.UtcNow - StartedAt)}; listening on {_options.BaseUrl}; data in {AppPaths.DataDir}");
        sb.AppendLine($"Local time zone: {TimeZoneInfo.Local.Id} (UTC{DateTimeOffset.Now:zzz})");
        sb.AppendLine();

        sb.AppendLine("== Accounts ==");
        var c = _store.Status();
        sb.AppendLine($"Twitch streamer: {Describe(c.Twitch)}");
        sb.AppendLine($"Twitch bot:      {Describe(c.TwitchBot)}");
        sb.AppendLine($"YouTube:         {Describe(c.YouTube)}");
        sb.AppendLine();

        sb.AppendLine("== Relay ==");
        var r = _relay.GetState();
        sb.AppendLine($"Running: {r.Running}{(r.StartedAt is { } s ? $" since {s.ToLocalTime():HH:mm:ss}" : "")}; relayed {r.Relayed}, shadowed {r.Shadowed}, dropped {r.Dropped}");
        sb.AppendLine($"Twitch reader:  {Describe(r.Twitch)}");
        sb.AppendLine($"YouTube reader: {Describe(r.YouTube)}");
        sb.AppendLine();

        sb.AppendLine("== YouTube quota ==");
        var q = _quota.Current();
        sb.AppendLine($"Day {q.Day} (Pacific): used {q.Used} of {q.Limit}, remaining {q.Remaining}, mode {q.Mode}, resets {q.ResetsAt.ToLocalTime():yyyy-MM-dd HH:mm}");
        foreach (var kv in q.ByEndpoint.OrderByDescending(kv => kv.Value)) sb.AppendLine($"  {kv.Key}: {kv.Value}");
        sb.AppendLine();

        sb.AppendLine("== Settings ==");
        var settings = _settings.Get();
        settings.YouTubeLiveChatId = settings.YouTubeLiveChatId is null ? null : "(set)";
        sb.AppendLine(JsonSerializer.Serialize(settings, Json));
        sb.AppendLine();

        sb.AppendLine($"== Recent activity (last {Math.Min(logLines, 100)} relay events) ==");
        foreach (var e in _relayLog.After(0, int.MaxValue).TakeLast(Math.Min(logLines, 100)))
            sb.AppendLine($"{e.At.ToLocalTime():HH:mm:ss} {e.Kind,-6} {e.Platform,-7} {e.Author}: {e.Text}{(e.Detail is null ? "" : $" — {e.Detail}")}");
        sb.AppendLine();

        sb.AppendLine($"== Log file tail (last {logLines} lines of {_files.CurrentFile}) ==");
        foreach (var line in _files.Tail(logLines)) sb.AppendLine(line);

        return Redact(sb.ToString());
    }

    public void OpenLogFolder()
    {
        try { Process.Start(new ProcessStartInfo(_files.Directory_) { UseShellExecute = true }); }
        catch (Exception) { }
    }

    /// <summary>Blanks anything shaped like a credential. Over-redacting a harmless id is fine; leaking a token is not.</summary>
    public static string Redact(string text)
    {
        text = DiscordWebhook().Replace(text, "discord.com/api/webhooks/[redacted]");
        text = GoogleSecret().Replace(text, "GOCSPX-[redacted]");
        text = GoogleAccessToken().Replace(text, "ya29.[redacted]");
        text = BearerToken().Replace(text, "$1[redacted]");
        text = LongOpaqueToken().Replace(text, "[redacted]");
        text = TwitchToken().Replace(text, "[redacted]");
        return text;
    }

    static string Describe(PlatformStatus p) => !p.HasApp ? "no app credentials" : !p.Authorized ? $"app saved ({p.ClientIdHint}), not authorized" : $"{p.AccountName ?? "?"} (id {p.AccountId ?? "?"}), scopes: {string.Join(' ', p.Scopes)}";

    static string Describe(SourceStatus s) => $"{s.State}{(s.Detail is null ? "" : $" ({s.Detail})")}; {s.MessagesReceived} messages{(s.LastMessageAt is { } t ? $", last {t.ToLocalTime():HH:mm:ss}" : "")}";

    static string Fmt(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" : $"{t.Minutes}m {t.Seconds}s";

    [GeneratedRegex(@"discord(?:app)?\.com/api/webhooks/\d+/[A-Za-z0-9_\-]+", RegexOptions.IgnoreCase)]
    private static partial Regex DiscordWebhook();

    [GeneratedRegex(@"GOCSPX-[A-Za-z0-9_\-]+")]
    private static partial Regex GoogleSecret();

    [GeneratedRegex(@"ya29\.[A-Za-z0-9_\-\.]+")]
    private static partial Regex GoogleAccessToken();

    [GeneratedRegex(@"((?:Bearer|OAuth)\s+)[A-Za-z0-9_\-\.]+", RegexOptions.IgnoreCase)]
    private static partial Regex BearerToken();

    // Refresh tokens, Google tokens, live chat ids: long opaque strings with no spaces.
    [GeneratedRegex(@"\b[A-Za-z0-9_\-/+]{40,}\b")]
    private static partial Regex LongOpaqueToken();

    // Twitch access tokens and client ids are exactly 30 lower-case alphanumerics.
    [GeneratedRegex(@"\b[a-z0-9]{30}\b")]
    private static partial Regex TwitchToken();
}
