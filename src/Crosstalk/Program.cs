using System.Diagnostics;
using Crosstalk.Api;
using Crosstalk.Config;
using Crosstalk.Credentials;
using Crosstalk.Platforms.Twitch;
using Crosstalk.Platforms.YouTube;
using Crosstalk.Relay;

// Crosstalk runs as a small local web server. The setup wizard, dashboard and
// OBS overlay are pages served from wwwroot; everything talks to /api/*.
// Nothing is ever hosted remotely: the streamer's own credentials, quota and
// machine are the only things involved.

var builder = WebApplication.CreateBuilder(args);

var port = AppOptions.ResolvePort(args);
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "HH:mm:ss "; });

AppPaths.EnsureDirs();
var fileLog = new FileLogSink(AppPaths.LogDir);
builder.Logging.AddProvider(new FileLoggerProvider(fileLog));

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
builder.Services.AddSingleton<TwitchChatSource>();
builder.Services.AddSingleton<YouTubeChatSource>();
builder.Services.AddSingleton<RelayEngine>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<RelayEngine>());

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();
app.MapApi();

var url = $"http://127.0.0.1:{port}/";
app.Lifetime.ApplicationStopped.Register(fileLog.Dispose);
app.Lifetime.ApplicationStarted.Register(() =>
{
    app.Logger.LogInformation("Crosstalk v{Version} starting; logs in {Dir}", typeof(Program).Assembly.GetName().Version?.ToString(3), AppPaths.LogDir);
    app.Logger.LogInformation("Crosstalk is running at {Url}", url);
    app.Logger.LogInformation("OBS overlay URL: {Url}overlay.html", url);
    if (!args.Contains("--no-browser", StringComparer.OrdinalIgnoreCase))
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { app.Logger.LogWarning("Could not open a browser automatically: {Message}", ex.Message); }
    }
});

app.Run();
