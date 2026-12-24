using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using SwiftGet.Core.Storage;

namespace SwiftGet.Core.Integration;

/// <summary>
/// Tells the browsers where SwiftGet's native host is: a manifest file per browser family, and on Windows
/// one registry key per browser under HKEY_CURRENT_USER (no administrator rights needed).
/// Brave, Vivaldi and Opera read Chrome's key. Same host name and extension ids as SwiftGet 2.
/// </summary>
public static class HostRegistration
{
    public const string HostName = "com.swiftget.host";
    /// <summary>Fixed by the "key" in extension/chromium/manifest.json.</summary>
    public const string ChromeExtensionId = "ohdibbdblaphekkpciofmpbkhkebkdkk";
    public const string FirefoxExtensionId = "swiftget@swiftget.app";

    private static readonly (string Browser, string Key)[] WindowsKeys =
    [
        ("Chrome", @"Software\Google\Chrome\NativeMessagingHosts"),
        ("Edge", @"Software\Microsoft\Edge\NativeMessagingHosts"),
        ("Chromium", @"Software\Chromium\NativeMessagingHosts"),
        ("Firefox", @"Software\Mozilla\NativeMessagingHosts"),
    ];

    public sealed record Manifests(string Chrome, string Firefox);

    /// <summary>Writes both manifests into <paramref name="folder"/>, pointing at <paramref name="hostExe"/>.</summary>
    public static Manifests WriteManifests(string folder, string hostExe, IEnumerable<string>? extraChromeIds = null)
    {
        Directory.CreateDirectory(folder);
        var ids = new[] { ChromeExtensionId }.Concat(extraChromeIds ?? []).Where(i => i.Length > 0).Distinct();
        JsonObject Base() => new()
        {
            ["name"] = HostName,
            ["description"] = "SwiftGet download manager",
            ["path"] = hostExe,
            ["type"] = "stdio",
        };
        var chrome = Base();
        chrome["allowed_origins"] = new JsonArray(ids.Select(i => (JsonNode)JsonValue.Create($"chrome-extension://{i}/")!).ToArray());
        var firefox = Base();
        firefox["allowed_extensions"] = new JsonArray(JsonValue.Create(FirefoxExtensionId));

        var options = new JsonSerializerOptions { WriteIndented = true };
        var chromePath = Path.Combine(folder, HostName + ".json");
        var firefoxPath = Path.Combine(folder, HostName + ".firefox.json");
        AtomicFile.WriteAllBytes(chromePath, System.Text.Encoding.UTF8.GetBytes(chrome.ToJsonString(options)));
        AtomicFile.WriteAllBytes(firefoxPath, System.Text.Encoding.UTF8.GetBytes(firefox.ToJsonString(options)));
        return new Manifests(chromePath, firefoxPath);
    }

    /// <summary>Registers the host for Chrome, Edge, Chromium (and so Brave, Vivaldi, Opera) and Firefox.</summary>
    [SupportedOSPlatform("windows")]
    public static IReadOnlyList<string> RegisterWindows(Manifests m)
    {
        var done = new List<string>();
        foreach (var (browser, key) in WindowsKeys)
        {
            using var k = Registry.CurrentUser.CreateSubKey(key + "\\" + HostName);
            k.SetValue("", browser == "Firefox" ? m.Firefox : m.Chrome);
            done.Add(browser);
        }
        return done;
    }

    [SupportedOSPlatform("windows")]
    public static void UnregisterWindows()
    {
        foreach (var (_, key) in WindowsKeys)
            Registry.CurrentUser.DeleteSubKeyTree(key + "\\" + HostName, throwOnMissingSubKey: false);
    }

    /// <summary>Whether Chrome's key points at a manifest that exists (to show "connected" in Options).</summary>
    [SupportedOSPlatform("windows")]
    public static bool IsRegistered()
    {
        using var k = Registry.CurrentUser.OpenSubKey(WindowsKeys[0].Key + "\\" + HostName);
        return k?.GetValue("") is string p && File.Exists(p);
    }
}
