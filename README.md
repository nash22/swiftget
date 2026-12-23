# SwiftGet 3 for Windows (C# / WinUI 3)

A rewrite of SwiftGet in C# with a native Windows 11 interface (WinUI 3, Windows App SDK 2.7), in the
classic download-manager layout: menu bar, big toolbar, Categories tree, and a list with
File Name · Q · Size · Status · Time left · Transfer rate · Last Try Date · Description.

This is **step 1 of the rewrite**: the download engine and the main window. Torrents, video pages, browser
integration, the command line and the local API from SwiftGet 2 come in later steps (see the end of this file).

## What works in this step

**Downloads**
- HTTP and HTTPS, split over up to 32 connections. When a connection finishes its part, it takes over half of
  the biggest part still running, so all connections stay busy to the end.
- Resume after Stop, after closing the app, or after a crash. If the file changed on the server, the download starts over
  instead of mixing old and new bytes.
- Network errors: each connection retries by itself; if the whole download fails, it is retried after
  5 s, 15 s, 30 s, 1 min, then every 2 min (Options → retries). 404, access denied and similar errors are not retried.
- Servers without resume support and files of unknown size are downloaded over one connection.
- Speed limiter for all downloads (Ctrl+L, or Downloads menu) and for one file (progress window → Speed limiter).
- Checksum check (MD5, SHA-1, SHA-256, SHA-384, SHA-512) when one is given.
- Free disk space checked before starting; files saved as `name.ext.sgpart` and renamed when complete;
  never overwrites an existing file (`name (2).ext`).
- The list is saved to `%LOCALAPPDATA%\SwiftGet\downloads.json` (or a `data` folder next to the program in portable mode).

**Window**
- Toolbar: Add URL, Resume, Stop, Stop all, Delete, Delete done, Options, Scheduler, Start queue, Stop queue
  (Torrent and Video are shown but switched off until those steps).
- Categories: All Downloads, Unfinished and Finished, each with Compressed, Documents, Music, Programs and Video; and Queues.
- Add URL takes the address from the clipboard, then shows **Download File Info**: category, Save As,
  "Remember this path for … category", description, queue, file size and whether it can resume. Start Download or Download Later.
- Progress window per download: Download status, Speed limiter and Options on completion tabs, the
  "start positions and progress by connections" bar and the connections table. It turns into the
  **Download complete** window (Open, Open folder, Close).
- Sort by any column (click the header; again to reverse), resize columns (drag the header edge; double-click resets),
  resize or hide the Categories pane. Widths and sorting are remembered.
- Right-click menu: Open, Open folder, Show progress, Resume, Stop, Redownload, Move to queue, Copy address, Edit description, Delete.
- Scheduler: queues with a start time, an optional stop time, days of the week, and how many files run at once.
- Options: connections per file, files at the same time, retries, total speed limit, download folder and a folder per
  category, which windows to show, user agent.
- Only one SwiftGet runs at a time: starting it again brings the open window to the front.
- Portable mode: put an empty file named `portable` next to `SwiftGet.exe`.

## Build

Requirements: Windows 10 1809 or later, the [.NET 10 SDK](https://dotnet.microsoft.com/download), and Visual Studio 2022/2026 with
"WinUI application development" if you want the designer (not needed to build).

```powershell
# tests (also run on Linux and macOS: they need no Windows parts)
dotnet run -c Release --project tests/SwiftGet.Tests

# the app, as a folder you can run or zip (no .NET or Windows App SDK install needed on the target PC)
dotnet publish src/SwiftGet.App/SwiftGet.App.csproj -c Release -r win-x64 -p:Platform=x64 -o out/SwiftGet
out\SwiftGet\SwiftGet.exe
```

For ARM64 PCs use `-r win-arm64 -p:Platform=ARM64`.

The GitHub workflow in `.github/workflows/windows.yml` runs the tests on Windows and Linux, builds x64 and ARM64,
starts the x64 build once to check it runs, and uploads both folders as artifacts.

## Layout

```
src/SwiftGet.Core           the engine: no Windows or UI code, no NuGet packages
  Engine/HttpDownloader.cs    segmented download with work stealing, resume, per-connection retries
  Engine/Probe.cs             first request: size, name, resume support
  Engine/SpeedLimiter.cs      token bucket shared by all connections
  DownloadManager.cs          the list: queues, schedules, retries, speeds, saving
src/SwiftGet.Presentation   view models for every window and dialog (plain .NET, tested)
src/SwiftGet.App            the WinUI 3 app: XAML, controls, dialogs, Windows services
tests/SwiftGet.Tests        36 tests against a real local web server (no test framework needed)
```

Everything the window does is in the view models, so it is covered by the tests; the XAML only displays it.

## Next steps of the rewrite

1. Tray icon and "minimize to tray", clipboard monitoring, download-complete notifications.
2. Browser integration: the SwiftGet 2 browser extension talks to the new app (native messaging host).
3. Command line with IDM-style switches, local API and MCP server.
4. FTP/FTPS, torrents (MonoTorrent), video pages (yt-dlp).
5. Installer (MSIX and a classic setup.exe), Dark mode and the Windows 11 styled variant of the layout.
