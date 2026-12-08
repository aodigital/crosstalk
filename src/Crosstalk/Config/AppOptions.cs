namespace Crosstalk.Config;

public sealed record AppOptions(int Port)
{
    public const int DefaultPort = 4777;

    public string BaseUrl => $"http://127.0.0.1:{Port}";

    /// <summary>Google loopback redirect. Desktop OAuth clients accept any loopback port and path.</summary>
    public string YouTubeRedirectUri => $"{BaseUrl}/auth/youtube/callback";

    public static int ResolvePort(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i].Equals("--port", StringComparison.OrdinalIgnoreCase) && int.TryParse(args[i + 1], out var p) && p is > 0 and < 65536)
                return p;
        }
        return DefaultPort;
    }
}
