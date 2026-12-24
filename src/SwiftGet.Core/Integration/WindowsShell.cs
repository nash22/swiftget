using System.Runtime.Versioning;
using Microsoft.Win32;

namespace SwiftGet.Core.Integration;

/// <summary>The part of HKEY_CURRENT_USER that SwiftGet writes to (a dictionary in tests).</summary>
public interface IUserRegistry
{
    string? Get(string key, string name = "");
    void Set(string key, string name, string value);
    void DeleteValue(string key, string name);
    void DeleteTree(string key);
}

[SupportedOSPlatform("windows")]
public sealed class WindowsUserRegistry : IUserRegistry
{
    public string? Get(string key, string name = "")
    {
        using var k = Registry.CurrentUser.OpenSubKey(key);
        return k?.GetValue(name) as string;
    }

    public void Set(string key, string name, string value)
    {
        using var k = Registry.CurrentUser.CreateSubKey(key);
        k.SetValue(name, value);
    }

    public void DeleteValue(string key, string name)
    {
        using var k = Registry.CurrentUser.OpenSubKey(key, writable: true);
        k?.DeleteValue(name, throwOnMissingValue: false);
    }

    public void DeleteTree(string key) => Registry.CurrentUser.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
}

/// <summary>
/// Start with Windows, and opening .torrent files and magnet links, for the current user only. The installer writes
/// the same keys, so either place can switch them and both see the truth.
/// </summary>
public sealed class WindowsShell(IUserRegistry reg, string exePath)
{
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunValue = "SwiftGet";
    public const string TorrentProgId = "SwiftGet.torrent";
    private const string Classes = @"Software\Classes\";

    public string AutoStartCommand => $"\"{exePath}\" --minimized";
    public string OpenCommand => $"\"{exePath}\" \"%1\"";

    /// <summary>On when the Run entry starts this SwiftGet.exe (an entry for another copy counts as off).</summary>
    public bool StartWithWindows
    {
        get => reg.Get(RunKey, RunValue) is { } v && SameExe(v);
        set
        {
            if (value) reg.Set(RunKey, RunValue, AutoStartCommand);
            else if (reg.Get(RunKey, RunValue) is not null) reg.DeleteValue(RunKey, RunValue);
        }
    }

    /// <summary>On when both .torrent files and magnet links open with this SwiftGet.exe.</summary>
    public bool OpensTorrents
    {
        get => reg.Get(Classes + ".torrent") == TorrentProgId
               && reg.Get(Classes + TorrentProgId + @"\shell\open\command") is { } t && SameExe(t)
               && reg.Get(Classes + @"magnet\shell\open\command") is { } m && SameExe(m);
        set
        {
            if (value)
            {
                reg.Set(Classes + ".torrent", "", TorrentProgId);
                reg.Set(Classes + ".torrent", "Content Type", "application/x-bittorrent");
                reg.Set(Classes + ".torrent\\OpenWithProgids", TorrentProgId, "");
                reg.Set(Classes + TorrentProgId, "", "Torrent file");
                reg.Set(Classes + TorrentProgId + @"\DefaultIcon", "", $"\"{exePath}\",0");
                reg.Set(Classes + TorrentProgId + @"\shell\open\command", "", OpenCommand);
                reg.Set(Classes + "magnet", "", "URL:Magnet link");
                reg.Set(Classes + "magnet", "URL Protocol", "");
                reg.Set(Classes + @"magnet\DefaultIcon", "", $"\"{exePath}\",0");
                reg.Set(Classes + @"magnet\shell\open\command", "", OpenCommand);
            }
            else
            {
                // Only undo what is SwiftGet's: another torrent app may own .torrent or magnet: by now.
                if (reg.Get(Classes + ".torrent") == TorrentProgId) reg.DeleteValue(Classes + ".torrent", "");
                reg.DeleteValue(Classes + ".torrent\\OpenWithProgids", TorrentProgId);
                reg.DeleteTree(Classes + TorrentProgId);
                if (reg.Get(Classes + @"magnet\shell\open\command") is { } m && IsSwiftGet(m)) reg.DeleteTree(Classes + "magnet");
            }
            Changed?.Invoke();
        }
    }

    /// <summary>Called after file types change (the app tells Explorer through SHChangeNotify).</summary>
    public Action? Changed { get; set; }

    private bool SameExe(string command) => string.Equals(ExeOf(command), exePath, StringComparison.OrdinalIgnoreCase);
    private static bool IsSwiftGet(string command) => Path.GetFileName(ExeOf(command)).Equals("SwiftGet.exe", StringComparison.OrdinalIgnoreCase);

    /// <summary>The program of a command line: the quoted first part, or everything up to the first space.</summary>
    public static string ExeOf(string command)
    {
        var c = command.Trim();
        if (c.StartsWith('"'))
        {
            var end = c.IndexOf('"', 1);
            return end > 0 ? c[1..end] : c[1..];
        }
        var space = c.IndexOf(' ');
        return space > 0 ? c[..space] : c;
    }

    /// <summary>Whether Windows is set to dark mode for apps (Settings › Personalization › Colors).</summary>
    public static bool AppsUseDarkMode(IUserRegistry reg)
    {
        // AppsUseLightTheme is a DWORD: read as a string it is null, so read it through the raw API on Windows.
        if (reg is WindowsUserRegistry && OperatingSystem.IsWindows())
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        return reg.Get(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme") == "0";
    }

    /// <summary>The theme to use: "Light", "Dark", or "System" (follow Windows).</summary>
    public static bool UseDark(string? setting, Func<bool> systemIsDark) => setting?.Trim().ToLowerInvariant() switch
    {
        "dark" => true,
        "light" => false,
        _ => systemIsDark(),
    };
}

/// <summary>A registry in memory, for tests and for systems without one.</summary>
public sealed class MemoryRegistry : IUserRegistry
{
    public Dictionary<string, Dictionary<string, string>> Keys { get; } = new(StringComparer.OrdinalIgnoreCase);

    public string? Get(string key, string name = "") => Keys.TryGetValue(key, out var k) && k.TryGetValue(name, out var v) ? v : null;

    public void Set(string key, string name, string value)
    {
        if (!Keys.TryGetValue(key, out var k)) Keys[key] = k = new(StringComparer.OrdinalIgnoreCase);
        k[name] = value;
    }

    public void DeleteValue(string key, string name) { if (Keys.TryGetValue(key, out var k)) k.Remove(name); }

    public void DeleteTree(string key)
    {
        foreach (var k in Keys.Keys.Where(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)
                                                || k.StartsWith(key + "\\", StringComparison.OrdinalIgnoreCase)).ToList())
            Keys.Remove(k);
    }
}
