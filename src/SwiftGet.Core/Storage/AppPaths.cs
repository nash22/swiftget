namespace SwiftGet.Core.Storage;

public static class AppPaths
{
    /// <summary>
    /// Portable mode: a file named "portable" (any extension) next to the program keeps all data in a "data"
    /// folder beside it, so the app can run from a USB stick.
    /// </summary>
    public static bool IsPortable(string? appDir = null)
    {
        appDir ??= AppContext.BaseDirectory;
        return File.Exists(Path.Combine(appDir, "portable")) || File.Exists(Path.Combine(appDir, "portable.txt"));
    }

    public static string DataDirectory(string? appDir = null)
    {
        appDir ??= AppContext.BaseDirectory;
        var dir = IsPortable(appDir)
            ? Path.Combine(appDir, "data")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SwiftGet");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string DefaultDownloadRoot()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, "Downloads");
    }
}
