using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Crosstalk.Config;
using Crosstalk.Credentials;
using Crosstalk.Relay;

namespace Crosstalk.Alerts;

/// <summary>What the streamer wants to hear about on Discord. Stored in settings.json.</summary>
public sealed record AlertSettings
{
    public bool Disconnects { get; set; } = true;
    public bool Quota { get; set; } = true;
    public bool StartStop { get; set; } = false;
    public bool Summary { get; set; } = true;
}

/// <summary>One thing worth telling the streamer. Key de-duplicates repeats of the same incident.</summary>
public sealed record Alert(string Key, string Title, string Text, AlertLevel Level);

public enum AlertLevel { Info, Warn, Bad, Good }

/// <summary>
/// Pure decision logic, kept apart from the timing and HTTP so it can be tested: compares the
/// previous and current snapshot of the relay and says what changed enough to mention.
/// </summary>
public static class AlertRules
{
    public sealed record Snapshot(bool Running, bool Shadow, SourceStatus Twitch, SourceStatus YouTube, QuotaMeter.Mode QuotaMode, int QuotaRemaining, DateTimeOffset At);

    static readonly TimeSpan UnhealthyAfter = TimeSpan.FromSeconds(75);

    public static IReadOnlyList<Alert> Evaluate(Snapshot? previous, Snapshot current, AlertSettings settings, IDictionary<string, DateTimeOffset> unhealthySince)
    {
        var alerts = new List<Alert>();

        if (settings.StartStop && previous is not null && previous.Running != current.Running)
            alerts.Add(current.Running
                ? new Alert("relay-start", "Relay started", current.Shadow ? "Shadow mode is on: nothing will be posted." : "Messages are being relayed.", AlertLevel.Info)
                : new Alert("relay-stop", "Relay stopped", "The relay is no longer running.", AlertLevel.Info));

        if (settings.Disconnects)
        {
            Track("twitch", "Twitch chat", current.Twitch, current, alerts, unhealthySince);
            Track("youtube", "YouTube chat", current.YouTube, current, alerts, unhealthySince);
        }
        else unhealthySince.Clear();

        if (settings.Quota && previous is not null && previous.QuotaMode != current.QuotaMode)
        {
            if (current.QuotaMode == QuotaMeter.Mode.Conserve)
                alerts.Add(new Alert("quota-conserve", "YouTube quota running low", $"{current.QuotaRemaining:N0} units left for today. Only messages that mention the streamer are relayed to YouTube now.", AlertLevel.Warn));
            else if (current.QuotaMode == QuotaMeter.Mode.Exhausted)
                alerts.Add(new Alert("quota-exhausted", "YouTube quota used up", $"{current.QuotaRemaining:N0} units left, which is the reserve. Nothing more goes to YouTube until the reset at midnight Pacific. YouTube to Twitch keeps working.", AlertLevel.Bad));
            else if (previous.QuotaMode != QuotaMeter.Mode.Normal)
                alerts.Add(new Alert("quota-normal", "YouTube quota reset", "A new quota day started; relaying to YouTube is back to normal.", AlertLevel.Good));
        }

        return alerts;
    }

    static void Track(string key, string label, SourceStatus status, Snapshot now, List<Alert> alerts, IDictionary<string, DateTimeOffset> since)
    {
        var unhealthy = now.Running && status.State is "Reconnecting" or "Not authorized" or "Quota" or "Ended";
        var wasFlagged = since.TryGetValue(key + ":flagged", out _);
        if (!unhealthy)
        {
            since.Remove(key);
            if (wasFlagged)
            {
                since.Remove(key + ":flagged");
                if (now.Running) alerts.Add(new Alert(key + "-ok", $"{label} is back", $"{label} reader is {status.State.ToLowerInvariant()} again.", AlertLevel.Good));
            }
            return;
        }
        if (!since.TryGetValue(key, out var start)) { since[key] = now.At; return; }
        if (wasFlagged || now.At - start < UnhealthyAfter) return;
        since[key + ":flagged"] = now.At;
        var level = status.State == "Not authorized" ? AlertLevel.Bad : AlertLevel.Warn;
        var hint = status.State switch
        {
            "Not authorized" => "Open Crosstalk and authorize the account again in Setup.",
            "Ended" => "The YouTube broadcast ended or the live chat was closed. Pick the new stream on the dashboard if you are still live.",
            "Quota" => "The YouTube quota for today is gone; reads resume after the reset at midnight Pacific.",
            _ => "Crosstalk keeps reconnecting on its own; if this lasts, check the internet connection and the Crosstalk log.",
        };
        alerts.Add(new Alert(key + "-down", $"{label} reader has been {status.State.ToLowerInvariant()} for over a minute",
            (string.IsNullOrEmpty(status.Detail) ? "" : status.Detail + " ") + hint, level));
    }
}

/// <summary>Posts alerts and stream summaries to a Discord webhook. Nothing is sent without a webhook URL.</summary>
public sealed partial class DiscordAlerts : BackgroundService
{
    static readonly TimeSpan Poll = TimeSpan.FromSeconds(15);
    static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(10);

    readonly IHttpClientFactory _http;
    readonly SettingsStore _settings;
    readonly CredentialStore _store;
    readonly RelayEngine _relay;
    readonly QuotaMeter _quota;
    readonly RelayLog _log;
    readonly ILogger<DiscordAlerts> _logger;
    readonly Dictionary<string, DateTimeOffset> _lastSent = new();
    readonly Dictionary<string, DateTimeOffset> _unhealthySince = new();
    AlertRules.Snapshot? _previous;

    public DiscordAlerts(IHttpClientFactory http, SettingsStore settings, CredentialStore store, RelayEngine relay, QuotaMeter quota, RelayLog log, ILogger<DiscordAlerts> logger)
    {
        _http = http;
        _settings = settings;
        _store = store;
        _relay = relay;
        _quota = quota;
        _log = log;
        _logger = logger;
    }

    public static bool LooksLikeWebhook(string? url) => !string.IsNullOrWhiteSpace(url) && WebhookUrl().IsMatch(url.Trim());

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _relay.SessionEnded += summary => _ = OnSessionEndedAsync(summary, ct);
        while (!ct.IsCancellationRequested)
        {
            try { await TickAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug("Alert tick failed: {Message}", ex.Message); }
            try { await Task.Delay(Poll, ct); } catch (OperationCanceledException) { return; }
        }
    }

    async Task TickAsync(CancellationToken ct)
    {
        var state = _relay.GetState();
        var q = _quota.Current();
        var settings = _settings.Get();
        var now = new AlertRules.Snapshot(state.Running, settings.ShadowMode, state.Twitch, state.YouTube, q.Mode, q.Remaining, DateTimeOffset.UtcNow);
        var alerts = AlertRules.Evaluate(_previous, now, settings.Alerts, _unhealthySince);
        _previous = now;
        if (!LooksLikeWebhook(_store.Get().DiscordWebhookUrl)) return;
        foreach (var a in alerts)
        {
            if (_lastSent.TryGetValue(a.Key, out var last) && DateTimeOffset.UtcNow - last < Cooldown && !a.Key.EndsWith("-ok")) continue;
            _lastSent[a.Key] = DateTimeOffset.UtcNow;
            await SendAsync(a, ct);
        }
    }

    async Task OnSessionEndedAsync(SessionStats.Summary s, CancellationToken ct)
    {
        try
        {
            if (!_settings.Get().Alerts.Summary || !LooksLikeWebhook(_store.Get().DiscordWebhookUrl)) return;
            if (s.TotalIn == 0 && s.Minutes < 2) return; // a quick start/stop while testing is not a stream
            var text =
                $"**{s.Minutes:0} min** · {s.TotalIn} messages in (Twitch {s.TwitchIn}, YouTube {s.YouTubeIn})\n" +
                (s.ShadowMode ? $"Shadow mode: {s.Shadowed} would have been relayed\n" : $"Relayed: {s.RelayedToYouTube} to YouTube, {s.RelayedToTwitch} to Twitch\n") +
                $"Dropped: {s.Dropped}" + (s.DropReasons.Count > 0 ? " (" + string.Join(", ", s.DropReasons.OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"{kv.Key} {kv.Value}")) + ")" : "") + "\n" +
                $"YouTube quota spent: {s.QuotaUnitsUsed} units · {s.UniqueChatters} chatters" +
                (s.Events.Count > 0 ? "\nEvents: " + string.Join(", ", s.Events.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Value} {kv.Key}")) : "") +
                (s.TopChatters.Count > 0 ? "\nTop chatters: " + string.Join(", ", s.TopChatters.Take(5).Select(c => $"{c.Name} ({c.Messages})")) : "");
            await SendAsync(new Alert("summary", "Stream summary", text, AlertLevel.Info), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { _logger.LogDebug("Summary post failed: {Message}", ex.Message); }
    }

    /// <summary>Used by the Test button. Throws with a readable message when Discord refuses.</summary>
    public Task SendTestAsync(CancellationToken ct) =>
        SendAsync(new Alert("test", "Crosstalk is connected", "Alerts from this Crosstalk will show up here.", AlertLevel.Good), ct, throwOnError: true);

    async Task SendAsync(Alert alert, CancellationToken ct, bool throwOnError = false)
    {
        var url = _store.Get().DiscordWebhookUrl;
        if (!LooksLikeWebhook(url)) { if (throwOnError) throw new InvalidOperationException("No Discord webhook URL is saved."); return; }
        var color = alert.Level switch { AlertLevel.Bad => 0xff6b6b, AlertLevel.Warn => 0xffb547, AlertLevel.Good => 0x5ad17a, _ => 0x7c5cff };
        try
        {
            using var res = await _http.CreateClient().PostAsJsonAsync(url!.Trim(), new
            {
                username = "Crosstalk",
                embeds = new[] { new { title = alert.Title, description = alert.Text, color, timestamp = DateTimeOffset.UtcNow } },
            }, ct);
            if (!res.IsSuccessStatusCode)
            {
                var body = await res.Content.ReadAsStringAsync(ct);
                var msg = (int)res.StatusCode switch
                {
                    401 or 404 => "Discord does not recognise that webhook URL. It may have been deleted; create a new one in the channel's Integrations settings.",
                    429 => "Discord is rate limiting the webhook; try again in a minute.",
                    _ => $"Discord returned HTTP {(int)res.StatusCode}: {body}",
                };
                _log.Add("error", null, null, "Discord alert failed", msg);
                if (throwOnError) throw new InvalidOperationException(msg);
                return;
            }
            _log.Add("system", null, null, $"Discord: {alert.Title}");
        }
        catch (HttpRequestException ex)
        {
            _log.Add("error", null, null, "Discord alert failed", ex.Message);
            if (throwOnError) throw new InvalidOperationException("Could not reach Discord: " + ex.Message);
        }
    }

    [GeneratedRegex(@"^https://(?:ptb\.|canary\.)?discord(?:app)?\.com/api/webhooks/\d+/[A-Za-z0-9_\-]+/?$", RegexOptions.IgnoreCase)]
    private static partial Regex WebhookUrl();
}
