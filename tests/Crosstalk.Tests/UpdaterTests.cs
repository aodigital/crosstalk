using System.Diagnostics;
using System.Text.Json;
using Crosstalk.Updates;

namespace Crosstalk.Tests;

public class UpdaterTests
{
    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  Crosstalk-v1.zip\n", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    [InlineData("ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789ABCDEF0123456789", "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789")]
    [InlineData("not a hash", null)]
    [InlineData("", null)]
    public void Checksum_file_parsing(string text, string? expected)
    {
        Assert.Equal(expected, SelfUpdater.ParseChecksum(text));
    }

    [Fact]
    public void Release_json_yields_zip_and_checksum_urls()
    {
        const string json = """
        {"tag_name":"v9.9.9","html_url":"https://github.com/aodigital/crosstalk/releases/tag/v9.9.9","name":"Crosstalk v9.9.9",
         "assets":[
           {"name":"Crosstalk-v9.9.9-win-x64.zip.sha256","browser_download_url":"https://x/zip.sha256","size":90},
           {"name":"Crosstalk-v9.9.9-win-x64.zip","browser_download_url":"https://x/zip","size":12345}
         ]}
        """;
        using var doc = JsonDocument.Parse(json);
        var s = UpdateChecker.ParseRelease(doc.RootElement);
        Assert.Equal("9.9.9", s.LatestVersion);
        Assert.True(s.Available);
        Assert.Equal("https://x/zip", s.ZipUrl);
        Assert.Equal("https://x/zip.sha256", s.ChecksumUrl);
        Assert.Equal(12345, s.ZipSize);
    }

    [Fact]
    public void Release_without_assets_has_no_download()
    {
        using var doc = JsonDocument.Parse("""{"tag_name":"v0.0.1","html_url":"u","name":"n"}""");
        var s = UpdateChecker.ParseRelease(doc.RootElement);
        Assert.Null(s.ZipUrl);
        Assert.Null(s.ChecksumUrl);
        Assert.False(s.Available);
    }

    [Fact]
    public void Swap_script_names_the_files_and_restarts_with_the_same_arguments()
    {
        var script = SelfUpdater.BuildSwapScript(@"C:\Apps\Crosstalk.exe", @"C:\Apps\Crosstalk.exe.new", @"C:\Apps\Crosstalk.exe.old", 4242, ["--port", "4777", "--no-browser"]);
        Assert.Contains(@"set ""EXE=C:\Apps\Crosstalk.exe""", script);
        Assert.Contains(@"set ""NEW=C:\Apps\Crosstalk.exe.new""", script);
        Assert.Contains("Wait-Process -Id 4242", script);
        Assert.Contains("start \"\" \"%EXE%\" --port 4777 --no-browser", script);
        Assert.DoesNotContain("--autostart", script);
    }

    [Fact]
    public void Swap_script_really_swaps_once_the_process_has_exited()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Path.Combine(Path.GetTempPath(), "crosstalk-swap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Fake "exe": a cmd file that records that it was started and exits (start runs batch files with
            // cmd /K, so without the exit its window would stay open). The swap script only moves and starts files.
            var exe = Path.Combine(dir, "Crosstalk.cmd");
            var incoming = exe + ".new";
            File.WriteAllText(exe, "@echo old > \"%~dp0started-old.txt\"\r\nexit\r\n");
            File.WriteAllText(incoming, "@echo new > \"%~dp0started-new.txt\"\r\nexit\r\n");

            // A stand-in for the running app: lives for ~2 seconds, then exits.
            using var running = Process.Start(new ProcessStartInfo("cmd.exe", "/c ping -n 3 127.0.0.1 >NUL") { CreateNoWindow = true, UseShellExecute = false })!;
            var script = Path.Combine(dir, "apply.cmd");
            File.WriteAllText(script, SelfUpdater.BuildSwapScript(exe, incoming, exe + ".old", running.Id, []));

            using var runner = Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{script}\"") { CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = dir })!;
            Assert.True(runner.WaitForExit(60_000), "swap script did not finish");
            Assert.True(running.HasExited);

            Assert.Equal(0, runner.ExitCode);
            Assert.Contains("new", File.ReadAllText(exe));
            Assert.Contains("old", File.ReadAllText(exe + ".old"));
            Assert.False(File.Exists(incoming));
            // the restarted "app" ran
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!File.Exists(Path.Combine(dir, "started-new.txt")) && DateTime.UtcNow < deadline) Thread.Sleep(100);
            Assert.True(File.Exists(Path.Combine(dir, "started-new.txt")), "new version was not started");
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
