# Third-party software shipped with SwiftGet

| Component | Used for | License |
|---|---|---|
| [Windows App SDK / WinUI 3](https://github.com/microsoft/WindowsAppSDK) | the window | MIT |
| [.NET](https://github.com/dotnet/runtime) | runtime | MIT |
| [MonoTorrent](https://github.com/alanmcgovern/monotorrent) | torrents and magnet links | MIT |
| [yt-dlp](https://github.com/yt-dlp/yt-dlp) (`Tools\yt-dlp.exe`) | video pages | Unlicense (public domain) |
| [FFmpeg](https://ffmpeg.org) (`Tools\ffmpeg.exe`, LGPL build from [BtbN/FFmpeg-Builds](https://github.com/BtbN/FFmpeg-Builds)) | joining video and audio | LGPL 2.1 or later; source at https://ffmpeg.org/download.html |

yt-dlp and ffmpeg are separate programs that SwiftGet runs; they can be replaced with newer versions by putting
new copies in the `Tools` folder.
