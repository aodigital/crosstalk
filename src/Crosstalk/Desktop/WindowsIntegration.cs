using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Crosstalk.Desktop;

/// <summary>Start-with-Windows via the per-user Run key. No admin rights, no installer, removable by the user in Task Manager > Startup.</summary>
public static class StartupRegistration
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string ValueName = "Crosstalk";

    public static bool IsSupported => OperatingSystem.IsWindows() && ExePath() is not null;

    public static bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows()) return false;
        using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
        return key?.GetValue(ValueName) is string s && s.Length > 0;
    }

    public static void Set(bool enabled)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
        if (enabled)
        {
            var exe = ExePath() ?? throw new InvalidOperationException("Could not work out where Crosstalk.exe is.");
            // Autostart goes straight to the tray: no browser tab at login.
            key.SetValue(ValueName, $"\"{exe}\" --autostart --no-browser");
        }
        else
        {
            key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    static string? ExePath()
    {
        var path = Environment.ProcessPath;
        if (path is null) return null;
        // `dotnet run` launches dotnet.exe, which is useless as a startup entry.
        return Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase) ? null : path;
    }
}

/// <summary>Crosstalk is a windowless app; `--console` attaches a console for development and support.</summary>
public static class ConsoleWindow
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool AllocConsole();

    public static void Show()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (!AllocConsole()) return;
        Console.SetOut(new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true });
        Console.SetError(new StreamWriter(Console.OpenStandardError()) { AutoFlush = true });
    }
}

/// <summary>Only one Crosstalk per port. A second launch just opens the dashboard of the running one.</summary>
public sealed class SingleInstance : IDisposable
{
    readonly Mutex _mutex;
    public bool IsFirst { get; }

    public SingleInstance(int port)
    {
        _mutex = new Mutex(initiallyOwned: true, $"Local\\Crosstalk.{port}", out var created);
        IsFirst = created;
    }

    public static void OpenBrowser(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { /* nothing sensible to do without a browser */ }
    }

    public void Dispose()
    {
        if (IsFirst)
        {
            try { _mutex.ReleaseMutex(); } catch (ApplicationException) { }
        }
        _mutex.Dispose();
    }
}
