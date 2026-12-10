using Crosstalk.Alerts;
using Crosstalk.Api;
using Crosstalk.Automation;
using Crosstalk.Config;
using Crosstalk.Credentials;
using Crosstalk.Desktop;
using Crosstalk.Moderation;
using Crosstalk.Platforms.Twitch;
using Crosstalk.Platforms.YouTube;
using Crosstalk.Relay;
using Crosstalk.Updates;
using Microsoft.Extensions.FileProviders;

// Crosstalk runs as a small local web server with a tray icon. The setup wizard,
// dashboard and OBS overlay are pages served from wwwroot (embedded in the exe);
// everything talks to /api/*. Nothing is ever hosted remotely: the streamer's own
// credentials, quota and machine are the only things involved.
//
// Flags:  --port N      listen on another port (default 4777)
//         --no-browser  don't open the dashboard on start
//         --no-tray     no notification-area icon
//         --console     show a console window with live logs (development/support)
//         --autostart   set by the Start-with-Windows entry; shows a tray balloon instead of a browser

bool Has(string flag) => args.Contains(flag, StringComparer.OrdinalIgnoreCase);

if (Has("--console")) ConsoleWindow.Show();

var port = AppOptions.ResolvePort(args);
using var instance = new SingleInstance(port);
if (!instance.IsFirst)
{
    if (!Has("--no-browser")) SingleInstance.OpenBrowser($"http://127.0.0.1:{port}/");
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });

AppPaths.EnsureDirs();
var fileLog = new FileLogSink(AppPaths.LogDir);
builder.Logging.AddProvider(new FileLoggerProvider(fileLog));

// Web files: the source tree's wwwroot while developing, the embedded copy in a published exe.
var physicalWebRoot = Path.Combine(builder.Environment.ContentRootPath, "wwwroot");
builder.Environment.WebRootFileProvider = Directory.Exists(physicalWebRoot)
    ? new PhysicalFileProvider(physicalWebRoot)
    : new ManifestEmbeddedFileProvider(typeof(Program).Assembly, "wwwroot");

builder.Services.AddSingleton(new AppOptions(port));
builder.Services.AddSingleton(fileLog);
builder.Services.AddSingleton<DiagnosticsReport>();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddHttpClient();
builder.Services.AddHttpClient(YouTubeChatSource.HttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);
builder.Services.AddSingleton<CredentialStore>();
builder.Services.AddSingleton<SettingsStore>();
builder.Services.AddSingleton<QuotaMeter>();
builder.Services.AddSingleton<RelayLog>();
builder.Services.AddSingleton<TwitchAuth>();
builder.Services.AddSingleton<TwitchApi>();
builder.Services.AddSingleton<YouTubeAuth>();
builder.Services.AddSingleton<YouTubeApi>();
builder.Services.AddSingleton<ModerationStore>();
builder.Services.AddSingleton<IdentityStore>();
builder.Services.AddSingleton<ModerationActions>();
builder.Services.AddHostedService<BanMirror>();
builder.Services.AddSingleton<SessionStore>();
builder.Services.AddSingleton<TwitchModerationSource>();
builder.Services.AddSingleton<TwitchChatSource>();
builder.Services.AddSingleton<YouTubeChatSource>();
builder.Services.AddSingleton<RelayEngine>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RelayEngine>());
builder.Services.AddSingleton<StreamWatcher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<StreamWatcher>());
builder.Services.AddSingleton<DiscordAlerts>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DiscordAlerts>());
builder.Services.AddSingleton<UpdateChecker>();
builder.Services.AddSingleton<SelfUpdater>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UpdateChecker>());

var app = builder.Build();

app.UseDefaultFiles();
// The UI ships inside the exe and changes with every release: make browsers (and OBS) re-check instead of caching stale pages.
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});
app.MapApi();

var url = $"http://127.0.0.1:{port}/";
app.Lifetime.ApplicationStopped.Register(fileLog.Dispose);
app.Lifetime.ApplicationStarted.Register(() =>
{
    app.Logger.LogInformation("Crosstalk v{Version} starting; logs in {Dir}", AppVersion.Current, AppPaths.LogDir);
    app.Logger.LogInformation("Crosstalk is running at {Url}", url);
    app.Logger.LogInformation("OBS overlay URL: {Url}overlay.html", url);

    if (!Has("--no-tray") && OperatingSystem.IsWindows())
    {
        var tray = new TrayApp(app.Services.GetRequiredService<AppOptions>(), app.Services.GetRequiredService<RelayEngine>(),
            app.Lifetime, app.Services.GetRequiredService<ILogger<TrayApp>>(), announce: Has("--autostart"));
        tray.Start();
    }

    if (!Has("--no-browser")) SingleInstance.OpenBrowser(url);
});

app.Run();
