namespace SwiftGet.Core.Storage;

/// <summary>Writes a file so a crash or power cut leaves either the old or the new version, never half of one.</summary>
public static class AtomicFile
{
    public static void WriteAllBytes(string path, ReadOnlySpan<byte> data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(data);
            fs.Flush(flushToDisk: true);
        }
        Retry(() => File.Move(tmp, path, overwrite: true));
    }

    /// <summary>
    /// Runs a file operation, trying again for about two seconds when it fails because another program
    /// (often antivirus or the search indexer on Windows) briefly holds the file open.
    /// </summary>
    public static void Retry(Action action, int attempts = 10, int delayMs = 200)
    {
        for (int i = 1; ; i++)
        {
            try { action(); return; }
            catch (Exception e) when (i < attempts && e is IOException or UnauthorizedAccessException
                                      && e is not FileNotFoundException and not DirectoryNotFoundException
                                      && !IsDiskFull(e))
            {
                Thread.Sleep(delayMs);
            }
        }
    }

    public static bool IsDiskFull(Exception e)
    {
        // ERROR_DISK_FULL (112) and ERROR_HANDLE_DISK_FULL (39) on Windows; ENOSPC (28) elsewhere.
        var code = e.HResult & 0xFFFF;
        return e is IOException && (code == 112 || code == 39 || (!OperatingSystem.IsWindows() && code == 28));
    }
}
