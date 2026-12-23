using System.Text.Json;
using System.Text.Json.Serialization;
using SwiftGet.Core.Models;

namespace SwiftGet.Core.Storage;

public sealed class DownloadList
{
    public int Version { get; set; } = 1;
    public List<DownloadItem> Items { get; set; } = new();
    public List<DownloadQueue> Queues { get; set; } = new();
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DownloadList))]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class StoreJson : JsonSerializerContext;

/// <summary>downloads.json and settings.json in the data folder. A file that cannot be read is kept as *.bad and replaced.</summary>
public sealed class Store(string dataDir)
{
    public string DataDir { get; } = dataDir;
    public string DownloadsPath => Path.Combine(DataDir, "downloads.json");
    public string SettingsPath => Path.Combine(DataDir, "settings.json");

    public DownloadList LoadDownloads() => Load(DownloadsPath, StoreJson.Default.DownloadList) ?? new DownloadList();

    public void SaveDownloads(DownloadList list)
        => AtomicFile.WriteAllBytes(DownloadsPath, JsonSerializer.SerializeToUtf8Bytes(list, StoreJson.Default.DownloadList));

    public AppSettings LoadSettings()
    {
        var s = Load(SettingsPath, StoreJson.Default.AppSettings) ?? new AppSettings();
        if (string.IsNullOrWhiteSpace(s.DownloadRoot)) s.DownloadRoot = AppPaths.DefaultDownloadRoot();
        return s;
    }

    public void SaveSettings(AppSettings settings)
        => AtomicFile.WriteAllBytes(SettingsPath, JsonSerializer.SerializeToUtf8Bytes(settings, StoreJson.Default.AppSettings));

    private static T? Load<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) where T : class
    {
        if (!File.Exists(path)) return null;
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllBytes(path), info);
        }
        catch (Exception e) when (e is JsonException or NotSupportedException)
        {
            try { File.Copy(path, path + ".bad", overwrite: true); } catch (IOException) { }
            return null;
        }
    }
}
