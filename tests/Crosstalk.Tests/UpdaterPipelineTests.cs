using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Crosstalk.Updates;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Crosstalk.Tests;

/// <summary>
/// Runs the real download → checksum → stage pipeline against a zip served from a local HTTP listener.
/// The staged file lands next to the test host exe and is removed again by Cancel().
/// </summary>
public class UpdaterPipelineTests
{
    sealed class Factory : IHttpClientFactory { public HttpClient CreateClient(string name) => new(); }
    sealed class Lifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public bool Stopped;
        public void StopApplication() => Stopped = true;
    }

    static async Task<UpdaterState> RunPipeline(string zipPath, string checksumText, string version)
    {
        var port = 47000 + Random.Shared.Next(1000);
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();
        var serve = Task.Run(async () =>
        {
            while (listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); } catch { return; }
                var path = ctx.Request.Url!.AbsolutePath;
                if (path.EndsWith(".sha256"))
                {
                    var b = System.Text.Encoding.ASCII.GetBytes(checksumText);
                    ctx.Response.ContentLength64 = b.Length;
                    await ctx.Response.OutputStream.WriteAsync(b);
                }
                else
                {
                    var bytes = await File.ReadAllBytesAsync(zipPath);
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                }
                ctx.Response.Close();
            }
        });

        var updater = new SelfUpdater(new Factory(), new Lifetime(), NullLogger<SelfUpdater>.Instance);
        var update = new UpdateState(AppVersion.Current, version, "u", "n", Available: true, DateTimeOffset.UtcNow, null,
            ZipUrl: $"http://127.0.0.1:{port}/Crosstalk-v{version}-win-x64.zip",
            ChecksumUrl: $"http://127.0.0.1:{port}/Crosstalk-v{version}-win-x64.zip.sha256",
            ZipSize: new FileInfo(zipPath).Length);
        var state = updater.BeginDownload(update);
        Assert.Equal("Downloading", state.Phase);
        var deadline = DateTime.UtcNow.AddMinutes(2);
        while (state.Phase is "Downloading" or "Verifying" && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
            state = updater.State;
        }
        var staged = Environment.ProcessPath + ".new";
        try
        {
            if (state.Phase == "Ready") Assert.True(File.Exists(staged), "staged exe missing");
            return state;
        }
        finally
        {
            updater.Cancel();
            Assert.False(File.Exists(staged), "Cancel should remove the staged exe");
            listener.Stop();
            await serve;
        }
    }

    static string Sha256(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    static string MakeFakeZip(string dir)
    {
        var zip = Path.Combine(dir, "fake.zip");
        using (var z = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using (var w = new StreamWriter(z.CreateEntry("Crosstalk.exe").Open())) w.Write(new string('x', 200_000));
            z.CreateEntry("README.md").Open().Dispose();
        }
        return zip;
    }

    [Fact]
    public async Task Good_zip_is_downloaded_verified_and_staged()
    {
        var dir = Directory.CreateTempSubdirectory("crosstalk-upd-").FullName;
        try
        {
            var zip = MakeFakeZip(dir);
            var state = await RunPipeline(zip, Sha256(zip) + "  fake.zip\n", "9.9.9");
            Assert.Equal("Ready", state.Phase);
            Assert.Equal("9.9.9", state.StagedVersion);
            Assert.Equal(100, state.Percent);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public async Task Wrong_checksum_is_rejected()
    {
        var dir = Directory.CreateTempSubdirectory("crosstalk-upd-").FullName;
        try
        {
            var zip = MakeFakeZip(dir);
            var state = await RunPipeline(zip, new string('0', 64) + "  fake.zip\n", "9.9.8");
            Assert.Equal("Failed", state.Phase);
            Assert.Contains("checksum", state.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally { Directory.Delete(dir, true); }
    }

    /// <summary>Opt-in: set CROSSTALK_LIVE_ZIP to a real release zip to run the pipeline against it.</summary>
    [Fact]
    public async Task Real_release_zip_when_provided()
    {
        var zip = Environment.GetEnvironmentVariable("CROSSTALK_LIVE_ZIP");
        if (string.IsNullOrEmpty(zip) || !File.Exists(zip)) return;
        var state = await RunPipeline(zip, Sha256(zip), "99.0.0");
        Assert.Equal("Ready", state.Phase);
    }
}
