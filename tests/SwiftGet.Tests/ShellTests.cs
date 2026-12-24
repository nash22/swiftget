using SwiftGet.Core.Integration;
using SwiftGet.Presentation;

namespace SwiftGet.Tests;

public static class ShellTests
{
    private const string Exe = @"C:\Users\Ana\AppData\Local\Programs\SwiftGet\SwiftGet.exe";

    [Test]
    public static void StartWithWindowsAndTorrentFiles()
    {
        var reg = new MemoryRegistry();
        int notified = 0;
        var shell = new WindowsShell(reg, Exe) { Changed = () => notified++ };
        Assert.False(shell.StartWithWindows, "off at first");
        shell.StartWithWindows = true;
        Assert.Equal($"\"{Exe}\" --minimized", reg.Get(WindowsShell.RunKey, "SwiftGet"));
        Assert.True(shell.StartWithWindows, "on");
        Assert.False(new WindowsShell(reg, @"D:\Portable\SwiftGet.exe").StartWithWindows, "another copy's entry counts as off");
        shell.StartWithWindows = false;
        Assert.True(reg.Get(WindowsShell.RunKey, "SwiftGet") is null, "entry removed");

        shell.OpensTorrents = true;
        Assert.True(shell.OpensTorrents, "torrents on");
        Assert.Equal($"\"{Exe}\" \"%1\"", reg.Get(@"Software\Classes\magnet\shell\open\command"));
        Assert.Equal("", reg.Get(@"Software\Classes\magnet", "URL Protocol"), "magnet: is a URL protocol");
        Assert.Equal(1, notified, "Explorer told");

        // Another app took magnet links: switching off leaves them alone.
        reg.Set(@"Software\Classes\magnet\shell\open\command", "", "\"C:\\qBittorrent\\qbittorrent.exe\" \"%1\"");
        Assert.False(shell.OpensTorrents, "not all ours any more");
        shell.OpensTorrents = false;
        Assert.True(reg.Get(@"Software\Classes\magnet\shell\open\command")!.Contains("qbittorrent"), "other app's magnet kept");
        Assert.True(reg.Get(@"Software\Classes\.torrent") is null, ".torrent default removed");
        Assert.True(reg.Get(@"Software\Classes\SwiftGet.torrent") is null, "our file type removed");

        Assert.Equal(@"C:\a b\x.exe", WindowsShell.ExeOf("\"C:\\a b\\x.exe\" --minimized"));
        Assert.Equal(@"C:\x.exe", WindowsShell.ExeOf(@"C:\x.exe /x"));
        Assert.True(WindowsShell.UseDark("Dark", () => false), "dark");
        Assert.False(WindowsShell.UseDark("light", () => true), "light");
        Assert.True(WindowsShell.UseDark("System", () => true), "follows Windows");
        reg.Set(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", "0");
        Assert.True(WindowsShell.AppsUseDarkMode(reg), "reads Windows' dark mode");
    }

    [Test]
    public static async Task OptionsChangeOnlyWhatChanged()
    {
        var (mgr, dir) = EngineTests.NewManager();
        using var _ = dir;
        await using var __ = mgr;
        var env = new { Mgr = mgr };
        var reg = new MemoryRegistry();
        var shell = new WindowsShell(reg, Exe);
        shell.OpensTorrents = true;
        // The user removed SwiftGet's .torrent entry by hand while Options was open: saving without touching the box keeps it so.
        var o = new OptionsViewModel(env.Mgr, shell);
        Assert.True(o.HasWindowsShell && o.OpensTorrents && !o.StartWithWindows, "read from the registry");
        reg.DeleteTree(@"Software\Classes\SwiftGet.torrent");
        o.StartWithWindows = true;
        o.ThemeIndex = 2;
        o.Save();
        Assert.True(shell.StartWithWindows, "start with Windows on");
        Assert.True(reg.Get(@"Software\Classes\SwiftGet.torrent\shell\open\command") is null, "unchanged box not rewritten");
        Assert.Equal("Dark", env.Mgr.Settings.Theme);
        Assert.True(o.ThemeChanged, "theme change reported");
        Assert.False(new OptionsViewModel(env.Mgr).HasWindowsShell, "no shell, no Windows options");
        Assert.Equal(2, new OptionsViewModel(env.Mgr).ThemeIndex, "theme read back");
    }
}
