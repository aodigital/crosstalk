namespace Crosstalk.Config;

/// <summary>Where Crosstalk keeps its local state. Everything lives under the current user's profile.</summary>
public static class AppPaths
{
    public static string DataDir { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Crosstalk");

    public static string CredentialsFile => Path.Combine(DataDir, "credentials.dat");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string QuotaFile => Path.Combine(DataDir, "quota.json");
    public static string LogDir => Path.Combine(DataDir, "logs");
    public static string ModerationFile => Path.Combine(DataDir, "moderation.json");
    public static string SessionsDir => Path.Combine(DataDir, "sessions");
    public static string IdentitiesFile => Path.Combine(DataDir, "identities.json");
    public static string UpdatesDir => Path.Combine(DataDir, "updates");

    public static void EnsureDirs() => Directory.CreateDirectory(DataDir);
}
