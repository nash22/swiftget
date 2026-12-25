# SwiftGet 3 for Windows (C# / WinUI 3)

A rewrite of SwiftGet in C# with a native Windows 11 interface (WinUI 3, Windows App SDK 2.7), in the
classic download-manager layout: menu bar, big toolbar, Categories tree, and a list with
File Name · Q · Size · Status · Time left · Transfer rate · Last Try Date · Description.

Done: **step 1** (download engine and main window), **step 2** (tray icon, clipboard monitoring,
browser extension, command line, notifications), **step 3** (FTP/FTPS, open directories, video pages, torrents),
**step 4** (local API, `swiftget-cli` console tool, MCP server for AI assistants) and **step 5** (installer,
Start with Windows, .torrent and magnet links, dark mode).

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
  Torrent and Video, and a search box (Ctrl+F) for the name, address and description.
- Categories: All Downloads, Unfinished and Finished, each with Compressed, Documents, Music, Programs and Video; and Queues.
- Add URL takes the address from the clipboard, then shows **Download File Info**: category, Save As,
  "Remember this path for … category", description, queue, file size and whether it can resume. Start Download or Download Later.
- Progress window per download: Download status, Speed limiter and Options on completion tabs, the
  "start positions and progress by connections" bar and the connections table. It turns into the
  **Download complete** window (Open, Open folder, Close).
- Every dialog is a window of its own: it can be moved anywhere, and several File Info windows can be open at once.
- Right-click a column header to choose the columns and move them left or right.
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
"Download with SwiftGet" in the right-click menu starts SwiftGet first. "Download all links with SwiftGet" in the page's right-click menu
lists every link of the page to pick from.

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

## Step 3: FTP, open directories, video pages, torrents

**FTP and FTPS.** `ftp://[user[:password]@]host/path` (anonymous without a user) and `ftps://…` (encrypted:
explicit TLS on port 21, implicit on 990). Same engine as HTTP: several connections per file (up to 4 — FTP servers
limit them), resume, retries; a changed file on the server starts over. Wrong passwords and missing files are not retried.

**Open directories** (Tasks → Download a folder, or paste a folder address into Add URL). Reads "Index of /…" folder
listings (Apache, nginx, IIS, lighttpd, Caddy…) and FTP folders, with sub-folders to the depth you choose. Tick files,
filter by type, extension or name, and download them into a folder, keeping the folder structure. They go into a queue,
so they download a few at a time.

**Video pages** (Video button, Tasks → Download video, or the extension's "Download video" button on the page).
yt-dlp reads the page and SwiftGet offers Best quality, each resolution, and Audio only, with the expected size;
ffmpeg joins video and audio. Stop and Resume continue where they were. yt-dlp and ffmpeg ship in the `Tools` folder
next to SwiftGet.exe (replace them there to update).

**Torrents** (Torrent button, Tasks → Add torrent, magnet links pasted into Add URL or opened from the browser,
`.torrent` files on the command line). Choose the files, the folder and the seed ratio; DHT, port forwarding and
resume data are on. Finished torrents show "Seeding" with the upload speed until the ratio is reached; Stop ends
seeding. Built on MonoTorrent.

The tree has Torrents and Videos nodes; Options has the seed ratio, a torrent upload limit and the video-button switch.

## Step 4: local API, console tool, MCP server

SwiftGet 3 keeps SwiftGet 2's local API exactly, so scripts written for SwiftGet 2 keep working:
`http://127.0.0.1:<port>/v1/...` with the token from `%LOCALAPPDATA%\SwiftGet\api.json` in the
`X-SwiftGet-Token` header. Only this PC can connect, and only with the token, so web pages cannot use it.

| Call | What it does |
|---|---|
| `GET /v1/status` | app, version, counts per status, total speed |
| `GET /v1/downloads`, `GET /v1/downloads/{id}` | the list, or one download (id, its first 4+ characters, or the file name) |
| `POST /v1/downloads` | add: `url`, `filename`, `folder`, `start`, `queue`, `kind` (file/video/torrent), `quality`, `checksum`, `referer`, `cookies`, `description`, `interactive` (opens the Add dialog) |
| `POST /v1/downloads/{id}/pause\|resume\|redownload`, `DELETE /v1/downloads/{id}?delete_file=1` | control one download |
| `POST /v1/all/pause\|resume` | everything |
| `GET /v1/queues`, `POST /v1/queues/{name}/start\|stop` | queues by name or id |
| `GET\|PUT /v1/speed-limit` | `{"enabled": true, "kbps": 500}` |
| `GET /v1/capture-rules`, `POST /v1/app/quit` | browser rules; close SwiftGet |

**swiftget-cli.exe** (next to SwiftGet.exe) uses it from a console or a script. `add` starts SwiftGet in the tray
if it is not running. Exit codes: 0 done, 1 failed, 2 wrong usage, 3 SwiftGet is not running.

```powershell
swiftget-cli add https://example.com/big.iso --queue "Main queue"
swiftget-cli add "https://video.site/watch?v=..." --kind video --quality 720
swiftget-cli add "magnet:?xt=urn:btih:..." --paused
swiftget-cli list                  # or: list --status downloading --json
swiftget-cli wait big.iso          # exit 0 when finished, 1 when it failed
swiftget-cli pause all ; swiftget-cli resume 3f2a
swiftget-cli limit 2M ; swiftget-cli limit off
swiftget-cli get https://example.com/file.zip -o D:\Downloads -c 8   # downloads here and now, no app needed
```

**MCP server** for AI assistants (Claude Desktop, Claude Code, VS Code…): `swiftget-cli mcp` speaks MCP over
stdio with the same tools as SwiftGet 2 (`list_downloads`, `get_download`, `add_download`, `pause_download`,
`resume_download`, `remove_download`, `list_queues`, `start_queue`, `stop_queue`) plus `set_speed_limit`.
For Claude Desktop, add to `claude_desktop_config.json`:

```json
{ "mcpServers": { "swiftget": { "command": "C:\\Users\\<you>\\AppData\\Local\\Programs\\SwiftGet\\swiftget-cli.exe", "args": ["mcp"] } } }
```

## Step 5: installer, Start with Windows, file types, dark mode

- **SwiftGet-3.1.1-x64-setup.exe** (and ARM64): installs for the current user, no administrator rights, into
  `%LOCALAPPDATA%\Programs\SwiftGet`, the same place as SwiftGet 2, which it replaces (settings of SwiftGet 2 stay in
  `%APPDATA%\SwiftGet`; SwiftGet 3 starts with its own list). Parts: the app and swiftget-cli, the video tools
  (yt-dlp and ffmpeg), a desktop shortcut, .torrent files and magnet links, Start with Windows. A running SwiftGet
  is closed first (`swiftget-cli quit`). The uninstaller removes only the files it installed, undoes the file types
  and the browsers' native-host entries, and asks whether to delete the settings and list too. Silent: `/S`.
- A **portable zip** of the same build is next to the installer (it has the `portable` file: data stays beside the program).
- **Options › General**: Start SwiftGet when I sign in to Windows; Open .torrent files and magnet links with
  SwiftGet (the same registry entries as the installer, so either place can change them); **Look**: Same as Windows,
  Light or Dark. The dark theme covers the main window, dialogs, the progress window and its title bars; it applies
  the next time SwiftGet starts.

## 3.1: more of what classic download managers do

- **Downloads while File Info is open**: the file is already arriving while you choose its name and folder; Cancel deletes it
  again. Options › Downloads turns this off.
- **Properties** (Alt+Enter): status, size, address, web page, login, description. A fresh address continues an expired
  download; a new Save As moves or renames the file.
- **Batch download** (Tasks): an address with `*` for a range of numbers (with leading zeros) or letters, up to 10,000 files.
- **Links**: "Download all links" of a page from the browser, or every link in the text on the clipboard, in one list.
- **Logins** for sites that ask for one (HTTP Basic and FTP): per download in Add URL or Properties, or per site in
  Options › Site logins. Passwords are encrypted for the Windows account (DPAPI) and sent only to the site they are for.
- **When a queue is done** (Scheduler): open a file or program, exit SwiftGet, sleep, hibernate or shut down, after a
  60-second countdown that can be cancelled.

## Build it (one step, on Windows)

- **`Build SwiftGet.cmd`** builds SwiftGet, updates your portable test folder, and makes
  `dist\SwiftGet-3.1.1-x64-portable.zip` and `dist\SwiftGet-3.1.1-x64-setup.exe`.
- **`Apply patch.cmd`** builds SwiftGet and only updates the portable folder.

Both run `Build-SwiftGet.ps1` (its options are at the top of the file). It finds the portable folder by itself when it is
inside one, otherwise it asks once and remembers. Settings, the download list and the video tools stay, and nothing changes
when the build fails. It offers to install the .NET 10 SDK and NSIS when they are missing; Visual Studio is not needed.
What it prints is also in `build-log.txt`.

`python tools/check_xaml.py` checks the windows' XAML against the code on any system.

## Test every window

Double-click **`Window test\Test all windows.cmd`** in the portable folder. SwiftGet opens each of its windows and menus with
made-up downloads, light and dark, saves a picture of each, and reports errors, crashes, controls that cover each other
or stick out, and windows that do not fit on the screen. `Report.html` shows everything; `Window test result.zip` has it in one
file. It has its own temporary data and uses no network, so the list, settings and a running SwiftGet are left alone.

## If SwiftGet does not start

Double-click **`Troubleshoot SwiftGet.cmd`** in the portable folder (it is also in `tools/portable`; put its two files next
to `SwiftGet.exe`). It closes any SwiftGet left running, starts this one, waits 20 seconds and writes
`troubleshoot-report.txt` with the exit code, the new lines of `errors.log` and any crash Windows recorded.

## Build

Requirements: Windows 10 1809 or later, the [.NET 10 SDK](https://dotnet.microsoft.com/download), and Visual Studio 2022/2026 with
"WinUI application development" if you want the designer (not needed to build). The FTP and video tests also need
Python with `pip install pyftpdlib pyopenssl yt-dlp` and ffmpeg on PATH; without them those tests are skipped.

```powershell
# tests (also run on Linux and macOS: they need no Windows parts)
dotnet run -c Release --project tests/SwiftGet.Tests

# the app, as a folder you can run or zip (no .NET or Windows App SDK install needed on the target PC)
dotnet publish src/SwiftGet.App/SwiftGet.App.csproj -c Release -r win-x64 -p:Platform=x64 -o out/SwiftGet
out\SwiftGet\SwiftGet.exe
```

For ARM64 PCs use `-r win-arm64 -p:Platform=ARM64`. The console tool goes into the same folder:
`dotnet publish src/SwiftGet.Cli -c Release -r win-x64 --self-contained -o out/SwiftGet`.

The installer needs NSIS 3 (`winget install NSIS.NSIS` or `choco install nsis`):

```powershell
python tools/build_installer.py --stage out/SwiftGet --version 3.1.1 --arch x64 --out dist/SwiftGet-3.1.1-x64-setup.exe
```

The GitHub workflow in `.github/workflows/windows.yml` runs the tests on Windows and Linux, builds x64 and ARM64
with yt-dlp and ffmpeg, starts the x64 build once, builds both installers and portable zips, then installs the x64
one, drives the installed app with swiftget-cli and its MCP server, uninstalls it, and uploads everything.

## Layout

```
src/SwiftGet.Core           the engine: no Windows UI code, no NuGet packages
  Engine/SegmentedDownloader  parts, connections, resume for any IRangeSource (HttpSource, FtpSource)
  Engine/Probe.cs             first request: size, name, resume support
  Engine/SpeedLimiter.cs      token bucket shared by all connections
  Engine/Ftp.cs               FTP/FTPS client; Engine/DirectoryScanner.cs open directories; Engine/Video.cs yt-dlp
  Integration/                browser rules, native messaging host, app pipe, command line, host registration,
                              local API (Api.cs), MCP server (Mcp.cs), console tool (ConsoleTool.cs), WindowsShell.cs
  DownloadManager.cs          the list: queues, schedules, retries, speeds, saving
src/SwiftGet.Presentation   view models for every window and dialog (plain .NET, tested)
src/SwiftGet.App            the WinUI 3 app: XAML, controls, dialogs, Windows services
src/SwiftGet.Cli            swiftget-cli.exe: the console tool and MCP server
src/SwiftGet.Torrents       torrents on MonoTorrent (behind the core's ITorrentEngine)
tests/SwiftGet.Tests        96 tests against real local web and FTP servers, yt-dlp and the console tool as a process
installer/, tools/          the NSIS installer script and its builder
extension/                  the browser extension (Chromium and Firefox), shipped next to SwiftGet.exe
```

Everything the window does is in the view models, so it is covered by the tests; the XAML only displays it.

## Still to come

- The Windows 11 styled variant of the layout (from the design canvas), as a View option.
- Importing SwiftGet 2's download list and settings on first start.
- Signing the installer and the program (needs a code-signing certificate).
