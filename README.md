<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/header-dark.svg">
    <img src="docs/header-light.svg" alt="SwiftGet, download manager for Windows" width="620">
  </picture>
</p>

<p align="center">
  <img src="https://img.shields.io/badge/version-3.1.1-4F46E5?style=for-the-badge" alt="Version 3.1.1">
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4?style=for-the-badge" alt="Windows 10 and 11">
  <img src="https://img.shields.io/badge/.NET-10-512BD4?style=for-the-badge&logo=dotnet&logoColor=white" alt=".NET 10">
  <img src="https://img.shields.io/badge/WinUI-3-1E7BD6?style=for-the-badge" alt="WinUI 3">
  <img src="https://img.shields.io/badge/tests-96-1F9D3A?style=for-the-badge" alt="96 tests">
</p>

<p align="center">
  <b><a href="#-features">Features</a></b> &nbsp;·&nbsp;
  <b><a href="#-get-it">Get it</a></b> &nbsp;·&nbsp;
  <b><a href="#-catch-downloads-from-your-browser">Browser</a></b> &nbsp;·&nbsp;
  <b><a href="#-drive-it-from-a-script">Scripts</a></b> &nbsp;·&nbsp;
  <b><a href="#-under-the-hood">Under the hood</a></b> &nbsp;·&nbsp;
  <b><a href="docs/GUIDE.md">Full guide</a></b>
</p>

<br>

SwiftGet splits each file over **up to 32 connections** and keeps them busy to the end. It has the classic
download-manager window you already know how to use, rebuilt as a native Windows app: no ads, no account, no trial.

<!-- screenshots:start -->
<!-- screenshots:end -->

## ⚡ Features

<table>
<tr>
<td width="33%" valign="top">
<img src="docs/icons/speed.svg" width="40" alt=""><br>
<b>Fast to the end</b><br>
When a connection finishes its part, it takes over half of the biggest part left.
</td>
<td width="33%" valign="top">
<img src="docs/icons/browser.svg" width="40" alt=""><br>
<b>Browser integration</b><br>
Takes over downloads in Chrome, Edge, Brave, Vivaldi, Opera and Firefox.
</td>
<td width="33%" valign="top">
<img src="docs/icons/video.svg" width="40" alt=""><br>
<b>Videos</b><br>
Pick a quality or audio only. Powered by yt-dlp and ffmpeg.
</td>
</tr>
<tr>
<td valign="top">
<img src="docs/icons/torrent.svg" width="40" alt=""><br>
<b>Torrents and magnet links</b><br>
Choose the files, the folder and how long to seed.
</td>
<td valign="top">
<img src="docs/icons/folder.svg" width="40" alt=""><br>
<b>Whole folders and pages</b><br>
Open directories, FTP folders, every link on a page, or numbered files in a batch.
</td>
<td valign="top">
<img src="docs/icons/queue.svg" width="40" alt=""><br>
<b>Queues and schedules</b><br>
Download at night, then sleep, hibernate or shut down when the queue is done.
</td>
</tr>
<tr>
<td valign="top">
<img src="docs/icons/login.svg" width="40" alt=""><br>
<b>Resume and logins</b><br>
Continues after a crash or an expired link. Saved passwords are encrypted.
</td>
<td valign="top">
<img src="docs/icons/terminal.svg" width="40" alt=""><br>
<b>Made for scripts</b><br>
A console tool, a local API and an MCP server for AI assistants.
</td>
<td valign="top">
<img src="docs/icons/window.svg" width="40" alt=""><br>
<b>Light, dark, portable</b><br>
Follows the Windows theme. Runs installed or from a folder on a USB stick.
</td>
</tr>
</table>

<details>
<summary><b>And the small things</b></summary>
<br>

- Speed limits for everything or for one file, with **Ctrl+L** to switch
- The download starts while you are still choosing the folder
- A category and folder for each type of file, picked for you
- Checksum check (MD5, SHA-1, SHA-2) when you have one
- Retries by itself after network errors, and never overwrites a file you have
- Watches the clipboard for links to files
- Live view of every connection in the progress window
- Search, sort, and choose and reorder the columns

</details>

## 📦 Get it

There is no ready-made download yet, but one double-click builds everything:

```powershell
git clone https://github.com/nash22/swiftget
cd swiftget
& ".\Build SwiftGet.cmd"
```

You get `SwiftGet-3.1.1-x64-setup.exe` and a portable zip in the `dist` folder. The script offers to install the .NET 10 SDK
and NSIS if they are missing. Visual Studio is not needed.

## 🌐 Catch downloads from your browser

1. In SwiftGet, open **Options › Browser** and choose **Show the extension folder**.
2. **Chrome, Edge, Brave, Vivaldi, Opera:** open the Extensions page, turn on *Developer mode*, choose *Load unpacked*, and pick `Extension\Chromium`.<br>
   **Firefox:** open `about:debugging`, choose *This Firefox*, then *Load Temporary Add-on*, and pick `Extension\Firefox\manifest.json`.
3. Click a download. SwiftGet takes it from there.

## 🤖 Drive it from a script

```powershell
swiftget-cli add https://example.com/big.iso --queue "Main queue"
swiftget-cli add "https://video.site/watch?v=..." --kind video --quality 720
swiftget-cli limit 2M
swiftget-cli wait big.iso      # exit code 0 when it is finished
```

`swiftget-cli mcp` lets an AI assistant add and manage downloads. The local API listens on `127.0.0.1` only and needs a token.
[Commands, API and MCP in the guide ›](docs/GUIDE.md#local-api-console-tool-mcp-server)

## 🔧 Under the hood

```mermaid
flowchart LR
    B["🌐 Browser extension"] --> A
    C["⌨️ swiftget-cli · API · MCP"] --> A
    A["🪟 SwiftGet window<br>WinUI 3"] --> E["⚡ Engine<br>plain .NET, no packages"]
    E --> H["HTTP · HTTPS"]
    E --> F["FTP · FTPS"]
    E --> V["Video<br>yt-dlp + ffmpeg"]
    E --> T["Torrents<br>MonoTorrent"]
```

| Folder | What is in it |
|---|---|
| [`src/SwiftGet.Core`](src/SwiftGet.Core) | The engine: connections, resume, queues, FTP, API. No Windows UI code |
| [`src/SwiftGet.Presentation`](src/SwiftGet.Presentation) | What every window does, tested without a window |
| [`src/SwiftGet.App`](src/SwiftGet.App) | The WinUI 3 app |
| [`src/SwiftGet.Cli`](src/SwiftGet.Cli) | `swiftget-cli` and the MCP server |
| [`extension`](extension) | The browser extension |
| [`tests`](tests/SwiftGet.Tests) | 96 tests against real local web and FTP servers |

```powershell
dotnet run -c Release --project tests/SwiftGet.Tests
```

---

<p align="center">
  Built on <a href="https://github.com/yt-dlp/yt-dlp">yt-dlp</a>, <a href="https://ffmpeg.org">ffmpeg</a> and
  <a href="https://github.com/alanmcgovern/monotorrent">MonoTorrent</a> · <a href="THIRD-PARTY-NOTICES.md">Third-party notices</a><br>
  <sub>Please download only what you have the right to.</sub>
</p>
