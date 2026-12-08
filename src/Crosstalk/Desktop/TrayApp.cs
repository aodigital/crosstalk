using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;
using Crosstalk.Config;
using Crosstalk.Relay;

namespace Crosstalk.Desktop;

/// <summary>
/// The notification-area icon. Runs its own STA message loop on a background thread so the web host
/// stays on the main thread. Menu: open dashboard, start/stop relay, start with Windows, exit.
/// </summary>
public sealed class TrayApp : IDisposable
{
    readonly AppOptions _options;
    readonly RelayEngine _relay;
    readonly IHostApplicationLifetime _lifetime;
    readonly ILogger<TrayApp> _logger;
    readonly bool _announce;
    readonly Thread _thread;
    readonly ManualResetEventSlim _ready = new();

    Control? _marshal;
    NotifyIcon? _icon;
    ToolStripMenuItem? _toggleRelay;
    ToolStripMenuItem? _startup;
    System.Windows.Forms.Timer? _refresh;
    Icon? _idleIcon, _liveIcon;

    public TrayApp(AppOptions options, RelayEngine relay, IHostApplicationLifetime lifetime, ILogger<TrayApp> logger, bool announce)
    {
        _options = options;
        _relay = relay;
        _lifetime = lifetime;
        _logger = logger;
        _announce = announce;
        _thread = new Thread(Run) { Name = "Crosstalk tray", IsBackground = true };
        _thread.SetApartmentState(ApartmentState.STA);
    }

    public void Start()
    {
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
        _lifetime.ApplicationStopping.Register(Dispose);
    }

    void Run()
    {
        try
        {
            Application.EnableVisualStyles();
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            _marshal = new Control();
            _marshal.CreateControl();
            _ = _marshal.Handle;

            _idleIcon = DrawIcon(live: false);
            _liveIcon = DrawIcon(live: true);

            var menu = new ContextMenuStrip();
            var open = new ToolStripMenuItem("Open dashboard", null, (_, _) => SingleInstance.OpenBrowser(_options.BaseUrl + "/")) { Font = new Font(menu.Font, FontStyle.Bold) };
            _toggleRelay = new ToolStripMenuItem("Start relay", null, (_, _) => ToggleRelay());
            var overlay = new ToolStripMenuItem("Copy overlay URL", null, (_, _) => { try { Clipboard.SetText(_options.BaseUrl + "/overlay.html"); } catch { } });
            _startup = new ToolStripMenuItem("Start with Windows", null, (_, _) => ToggleStartup()) { CheckOnClick = false, Enabled = StartupRegistration.IsSupported };
            var exit = new ToolStripMenuItem("Exit Crosstalk", null, (_, _) => _lifetime.StopApplication());
            menu.Items.AddRange([open, _toggleRelay, overlay, new ToolStripSeparator(), _startup, new ToolStripSeparator(), exit]);
            menu.Opening += (_, _) => Refresh();

            _icon = new NotifyIcon { Icon = _idleIcon, Text = "Crosstalk", ContextMenuStrip = menu, Visible = true };
            _icon.DoubleClick += (_, _) => SingleInstance.OpenBrowser(_options.BaseUrl + "/");

            _refresh = new System.Windows.Forms.Timer { Interval = 2000 };
            _refresh.Tick += (_, _) => Refresh();
            _refresh.Start();
            Refresh();

            if (_announce)
                _icon.ShowBalloonTip(4000, "Crosstalk is running", "Double-click the tray icon to open the dashboard.", ToolTipIcon.None);

            _ready.Set();
            Application.Run();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Tray icon unavailable; Crosstalk keeps running without it");
            _ready.Set();
        }
    }

    void ToggleRelay()
    {
        if (_relay.GetState().Running) _ = _relay.StopRelayAsync();
        else _relay.StartRelay();
        Refresh();
    }

    void ToggleStartup()
    {
        try { StartupRegistration.Set(!StartupRegistration.IsEnabled()); }
        catch (Exception ex) { _logger.LogWarning("Could not change the startup entry: {Message}", ex.Message); }
        Refresh();
    }

    void Refresh()
    {
        if (_icon is null) return;
        var state = _relay.GetState();
        _toggleRelay!.Text = state.Running ? "Stop relay" : "Start relay";
        _startup!.Checked = StartupRegistration.IsEnabled();
        _icon.Icon = state.Running ? _liveIcon : _idleIcon;
        var text = state.Running
            ? $"Crosstalk – relaying ({state.Relayed + state.Shadowed} msgs)"
            : "Crosstalk – relay stopped";
        _icon.Text = text.Length > 120 ? text[..120] : text;
    }

    /// <summary>Two overlapping speech bubbles: Twitch purple behind, YouTube red in front; grey when idle.</summary>
    static Icon DrawIcon(bool live)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);
        var back = live ? Color.FromArgb(145, 70, 255) : Color.FromArgb(120, 120, 130);
        var front = live ? Color.FromArgb(255, 0, 0) : Color.FromArgb(170, 170, 180);
        using (var b = new SolidBrush(back)) g.FillPath(b, Bubble(2, 3, 20, 15, tailLeft: true));
        using (var b = new SolidBrush(front)) g.FillPath(b, Bubble(10, 12, 20, 15, tailLeft: false));
        return Icon.FromHandle(bmp.GetHicon());
    }

    static GraphicsPath Bubble(int x, int y, int w, int h, bool tailLeft)
    {
        var p = new GraphicsPath();
        const int r = 6;
        p.AddArc(x, y, r, r, 180, 90);
        p.AddArc(x + w - r, y, r, r, 270, 90);
        p.AddArc(x + w - r, y + h - r, r, r, 0, 90);
        if (tailLeft) { p.AddLine(x + 8, y + h, x + 3, y + h + 4); p.AddLine(x + 3, y + h + 4, x + 4, y + h); }
        else { p.AddLine(x + w - 4, y + h, x + w - 3, y + h + 4); p.AddLine(x + w - 3, y + h + 4, x + w - 8, y + h); }
        p.AddArc(x, y + h - r, r, r, 90, 90);
        p.CloseFigure();
        return p;
    }

    public void Dispose()
    {
        var m = _marshal;
        if (m is null || m.IsDisposed) return;
        try
        {
            m.Invoke(() =>
            {
                _refresh?.Stop();
                if (_icon is not null) { _icon.Visible = false; _icon.Dispose(); }
                Application.ExitThread();
            });
        }
        catch (Exception) { /* message loop already gone */ }
    }
}
