using Crosstalk.Config;

namespace Crosstalk.Tests;

public class DiagnosticsTests
{
    [Theory]
    [InlineData("hook https://discord.com/api/webhooks/123456789012/AbC-dEf_123 end", "hook https://discord.com/api/webhooks/[redacted] end")]
    [InlineData("secret GOCSPX-abc123_DEF-456 here", "secret GOCSPX-[redacted] here")]
    [InlineData("token ya29.a0AfH6SMBxyz-123_456.abc end", "token ya29.[redacted] end")]
    [InlineData("Authorization: Bearer abcDEF123.456-xyz", "Authorization: Bearer [redacted]")]
    [InlineData("Authorization: OAuth abc123def456abc123def456abc123", "Authorization: OAuth [redacted]")]
    [InlineData("twitch token 1a2b3c4d5e6f7g8h9i0j1k2l3m4n5o", "twitch token [redacted]")]
    [InlineData("refresh 1//0abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789", "refresh [redacted]")]
    public void Redacts_credential_shapes(string input, string expected)
    {
        Assert.Equal(expected, DiagnosticsReport.Redact(input));
    }

    [Theory]
    [InlineData("Relaying to dQw4w9WgXcQ (video id)")]
    [InlineData("Twitch chat connected as Bot (session 5f2a1c9e, keepalive 10s)")]
    [InlineData("12:34:56.789 INF Relay.RelayEngine: Relay started in SHADOW mode")]
    [InlineData("viewer said: hello there everyone, how is it going today")]
    public void Leaves_ordinary_log_lines_alone(string line)
    {
        Assert.Equal(line, DiagnosticsReport.Redact(line));
    }

    [Fact]
    public void File_sink_writes_and_tails()
    {
        var dir = Path.Combine(Path.GetTempPath(), "crosstalk-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var sink = new FileLogSink(dir);
            for (var i = 0; i < 50; i++) sink.Write($"line {i}");
            var tail = sink.Tail(10);
            Assert.Equal(10, tail.Count);
            Assert.Equal("line 40", tail[0]);
            Assert.Equal("line 49", tail[^1]);
            Assert.True(File.Exists(sink.CurrentFile));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
