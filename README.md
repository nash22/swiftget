# SwiftGet 3 for Windows (C# / WinUI 3)

A rewrite of SwiftGet in C# with a native Windows 11 interface (WinUI 3, Windows App SDK 2.7), in the
classic download-manager layout: menu bar, big toolbar, Categories tree, and a list with
File Name · Q · Size · Status · Time left · Transfer rate · Last Try Date · Description.

Done so far: **step 1** (download engine and main window) and **step 2** (tray icon, clipboard monitoring,
browser extension, command line, notifications). Torrents, video pages, FTP, the local API and MCP server come
in later steps (see the end of this file).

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

## Step 2: tray, clipboard, browsers, command line

**Notification area (tray).** Closing the window keeps SwiftGet running with its icon in the notification area;
downloads go on. Click the icon to open SwiftGet; right-click for Add URL, Start queue, Stop all downloads,
Speed limiter, clipboard watching and Exit. The tooltip shows what is downloading. Turn this off in
Options → General to make the X quit.

**Clipboard.** Copy a link to a file (a type from Options → Browser integration, e.g. .zip .exe .iso .mp4)
in any program and the Download File Info dialog opens. Links already in the list, web pages and SwiftGet's own
"Copy address" are ignored.

**Browser extension.** The SwiftGet 2 extension works unchanged with SwiftGet 3 (same messages, same host
name `com.swiftget.host`, same extension id). SwiftGet registers itself with Chrome, Edge, Chromium, Brave,
Vivaldi, Opera and Firefox every time it starts (per user, no administrator rights). Add the extension once:

- Chrome, Edge, Brave, Vivaldi, Opera: Extensions page → Developer mode → Load unpacked → the
  `Extension\Chromium` folder next to SwiftGet.exe (Options → Browser integration → Show the extension folder).
- Firefox: about:debugging → This Firefox → Load Temporary Add-on → `Extension\Firefox\manifest.json`.

Downloads of the chosen file types go to SwiftGet with the page's address and cookies (so links that need a
login work) and the browser's file name. When SwiftGet is not running, the browser keeps the download;
"Download with SwiftGet" in the right-click menu starts SwiftGet first. Video pages answer "not yet" until the
video step, and the page button stays hidden.

**Command line**, IDM-compatible, so existing scripts keep working:

```
SwiftGet.exe https://example.com/file.zip                  opens Download File Info for it
SwiftGet.exe /d URL [/p folder] [/f name] [/n] [/a]        /n = no dialog, start now; /a = add to the queue only
SwiftGet.exe /s                                            start the main queue
SwiftGet.exe --minimized                                   start in the notification area
```

When SwiftGet is already running, a new launch hands its command line to it and exits.

**Notifications.** Windows notifications for finished downloads (when the Download complete window is not
shown, e.g. queue downloads), failed downloads and finished queues, with Open and Open folder buttons.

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
  Integration/                browser rules, native messaging host, app pipe, command line, host registration
tests/SwiftGet.Tests        47 tests against a real local web server (no test framework needed)
extension/                  the browser extension (Chromium and Firefox), shipped next to SwiftGet.exe
```

Everything the window does is in the view models, so it is covered by the tests; the XAML only displays it.

## Next steps of the rewrite

3. FTP/FTPS, torrents (MonoTorrent), video pages (yt-dlp) — then the extension's video button comes back.
4. Local API and MCP server, a console command-line tool.
5. Installer (MSIX and a classic setup.exe, start with Windows), Dark mode and the Windows 11 styled variant of the layout.
