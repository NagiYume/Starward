using Starward.Core.HoYoPlay;

namespace Starward.Core.SilverPalace;

public static class SilverPalaceGame
{
    public const string LauncherId = "silverpalace";
    public const string ExeName = "SilverPalaceClient.exe";
    public const string ProcessName = "SilverPalaceClient-Win64-Shipping";
    public const string StagingDirectory = ".starward-silver-palace";
    public const string RuntimeVersionPath = "SilverPalace/Saved/Version/Version.txt";
    public const string IncompleteMarker = "incomplete";
    public const string InstallationDirectory = "Silver Palace";
    public const string OfficialWebsite = "https://silverpalace.leyuansu.com/zh-cn";
    public const string Icon = "ms-appx:///Assets/Image/silver-palace-icon.png";
    public const string Background = "ms-appx:///Assets/Image/silver-palace-background.jpg";

    public static GameInfo CreateGameInfo() => new()
    {
        Id = GameBiz.silverpalace_cn,
        GameBiz = GameBiz.silverpalace_cn,
        DisplayStatus = GameInfoDisplayStatus.LAUNCHER_GAME_DISPLAY_STATUS_AVAILABLE,
        Display = new GameInfoDisplay
        {
            Name = CoreLang.Game_SilverPalace,
            Icon = new GameImage { Url = Icon },
            Background = new GameImage { Url = Background },
            Thumbnail = new GameImage { Url = Background },
            Logo = new GameImage(),
        },
    };

    public static bool IsInstallationIncomplete(string folder) =>
        File.Exists(Path.Combine(folder, StagingDirectory, IncompleteMarker));

    public static async Task<Version?> ReadInstalledVersionAsync(string folder, CancellationToken cancellation)
    {
        string path = Path.Combine(folder, "SilverPalace", "Content", "Paks", "version.txt");
        if (!File.Exists(path))
        {
            return null;
        }
        string version = await File.ReadAllTextAsync(path, cancellation);
        const string prefix = "version:";
        if (version.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            version = version[prefix.Length..];
        }
        return Version.TryParse(version.Trim(), out Version? result) ? result : null;
    }

    public static string? FindInstallPath(string folder)
    {
        if (IsGameFolder(folder))
        {
            return folder;
        }
        string defaultGameFolder = Path.Combine(folder, InstallationDirectory);
        return IsGameFolder(defaultGameFolder) ? defaultGameFolder : null;
    }

    private static bool IsGameFolder(string folder) =>
        File.Exists(Path.Combine(folder, ExeName)) &&
        File.Exists(Path.Combine(folder, "SilverPalace", "Binaries", "Win64", ProcessName + ".exe"));
}
