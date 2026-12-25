<#
.SYNOPSIS
  Builds the SwiftGet 3 installer (setup.exe) and a portable zip on this Windows PC, in one go.

.DESCRIPTION
  Double-click "Build installer.cmd", or run in PowerShell:
      .\Build-Installer.ps1                 # for this PC's kind of processor (x64 or ARM64)
      .\Build-Installer.ps1 -Arch arm64     # for ARM64 PCs
      .\Build-Installer.ps1 -Test           # also run the tests first
      .\Build-Installer.ps1 -NoVideoTools   # without yt-dlp and ffmpeg (smaller; video pages will not work)

  What it needs, and installs with winget when missing (it asks first): the .NET 10 SDK and NSIS 3.
  Visual Studio is not needed. The first build downloads the Windows App SDK and MonoTorrent from nuget.org.
  Result: dist\SwiftGet-<version>-<arch>-setup.exe and dist\SwiftGet-<version>-<arch>-portable.zip.
  Works in Windows PowerShell 5.1 and PowerShell 7.
#>
[CmdletBinding()]
param(
    [ValidateSet('x64', 'arm64')] [string] $Arch,
    [switch] $Test,
    [switch] $NoVideoTools,
    [string] $Version = '3.0.0'
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # Invoke-WebRequest is many times faster without the progress bar
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$root = $PSScriptRoot
Set-Location $root

function Step($text) { Write-Host ''; Write-Host "== $text" -ForegroundColor Cyan }
function Fail($text) { Write-Host ''; Write-Host $text -ForegroundColor Red; exit 1 }

function Refresh-Path {
    $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
}

function Install-WithWinget($id, $what) {
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) {
        Fail "$what is missing and winget is not available. Install $what yourself, then run this script again."
    }
    $answer = Read-Host "$what is not installed. Install it now with winget? (Y/n)"
    if ($answer -and $answer -notmatch '^[Yy]') { Fail "$what is needed to build the installer." }
    winget install --id $id --exact --silent --accept-package-agreements --accept-source-agreements
    if ($LASTEXITCODE -ne 0) { Fail "winget could not install $what (exit code $LASTEXITCODE)." }
    Refresh-Path
}

# ------------------------------------------------------------------ what to build for
if (-not $Arch) {
    $Arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') { 'arm64' } else { 'x64' }
}
$rid = "win-$Arch"
$platform = if ($Arch -eq 'arm64') { 'ARM64' } else { 'x64' }
Write-Host "Building SwiftGet $Version for $platform" -ForegroundColor Green

# ------------------------------------------------------------------ tools
Step 'Checking the .NET 10 SDK'
$hasSdk = $false
if (Get-Command dotnet -ErrorAction SilentlyContinue) {
    $hasSdk = [bool](dotnet --list-sdks | Where-Object { $_ -match '^10\.' })
}
if (-not $hasSdk) {
    Install-WithWinget 'Microsoft.DotNet.SDK.10' '.NET 10 SDK'
    if (-not (dotnet --list-sdks | Where-Object { $_ -match '^10\.' })) {
        Fail 'The .NET 10 SDK is installed but not found yet. Close this window, open a new one and run the script again.'
    }
}
dotnet --version

Step 'Checking NSIS (makes the setup.exe)'
function Find-MakeNsis {
    $cmd = Get-Command makensis -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($p in @("${env:ProgramFiles(x86)}\NSIS\makensis.exe", "$env:ProgramFiles\NSIS\makensis.exe")) {
        if ($p -and (Test-Path $p)) { return $p }
    }
    return $null
}
$makensis = Find-MakeNsis
if (-not $makensis) {
    Install-WithWinget 'NSIS.NSIS' 'NSIS'
    $makensis = Find-MakeNsis
    if (-not $makensis) { Fail 'NSIS was installed but makensis.exe was not found.' }
}
Write-Host $makensis

# ------------------------------------------------------------------ yt-dlp and ffmpeg (shipped in the Tools folder)
$toolsBin = Join-Path $root 'tools-bin'
New-Item -ItemType Directory -Force $toolsBin | Out-Null
if ($NoVideoTools) {
    Step 'Leaving out yt-dlp and ffmpeg (-NoVideoTools)'
    Remove-Item "$toolsBin\*.exe" -ErrorAction SilentlyContinue
} else {
    Step 'Getting yt-dlp and ffmpeg for video pages'
    $ytdlp = Join-Path $toolsBin 'yt-dlp.exe'
    if (-not (Test-Path $ytdlp)) {
        Invoke-WebRequest -UseBasicParsing 'https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe' -OutFile $ytdlp
    }
    $ffmpeg = Join-Path $toolsBin 'ffmpeg.exe'
    if (-not (Test-Path $ffmpeg)) {
        $tmp = Join-Path $env:TEMP "swiftget-ffmpeg-$([guid]::NewGuid().ToString('N'))"
        New-Item -ItemType Directory -Force $tmp | Out-Null
        $zip = Join-Path $tmp 'ffmpeg.zip'
        $flavour = if ($Arch -eq 'arm64') { 'winarm64' } else { 'win64' }
        try {
            Invoke-WebRequest -UseBasicParsing "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-$flavour-lgpl.zip" -OutFile $zip
        } catch {
            # ARM64 Windows runs the x64 build too.
            Invoke-WebRequest -UseBasicParsing 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-lgpl.zip' -OutFile $zip
        }
        Expand-Archive $zip -DestinationPath $tmp -Force
        Copy-Item (Get-ChildItem $tmp -Recurse -Filter ffmpeg.exe | Select-Object -First 1).FullName $ffmpeg
        Remove-Item -Recurse -Force $tmp
    }
    Get-ChildItem $toolsBin -Filter *.exe | ForEach-Object { '{0}  {1:N1} MB' -f $_.Name, ($_.Length / 1MB) }
}

# ------------------------------------------------------------------ tests (optional)
if ($Test) {
    Step 'Running the tests'
    dotnet run -c Release --project tests\SwiftGet.Tests
    if ($LASTEXITCODE -ne 0) { Fail 'Some tests failed; no installer was made.' }
}

# ------------------------------------------------------------------ build
$stage = Join-Path $root "out\SwiftGet-$Arch"
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }

Step 'Building SwiftGet.exe (WinUI 3, self-contained; the first time takes a few minutes)'
dotnet publish src\SwiftGet.App\SwiftGet.App.csproj -c Release -r $rid -p:Platform=$platform -o $stage
if ($LASTEXITCODE -ne 0) { Fail 'Building the app failed (see the errors above).' }

Step 'Building swiftget-cli.exe (console tool and MCP server)'
dotnet publish src\SwiftGet.Cli\SwiftGet.Cli.csproj -c Release -r $rid --self-contained -o $stage
if ($LASTEXITCODE -ne 0) { Fail 'Building the console tool failed (see the errors above).' }
Copy-Item THIRD-PARTY-NOTICES.md $stage

foreach ($f in 'SwiftGet.exe', 'swiftget-cli.exe', 'Assets\SwiftGet.ico') {
    if (-not (Test-Path (Join-Path $stage $f))) { Fail "$f is missing from the build output." }
}

if (-not (Test-Path "$stage\SwiftGet.pri") -and -not (Test-Path "$stage\resources.pri")) {
    Fail 'SwiftGet.pri (the compiled windows) is missing from the build output, so SwiftGet would not start.'
}

# ------------------------------------------------------------------ installer
Step 'Making the installer'
# File lists: the uninstaller removes exactly the files that were installed (the folder may hold other files).
$lists = Join-Path $env:TEMP "swiftget-nsis-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory -Force $lists | Out-Null
$all = Get-ChildItem $stage -Recurse -File | ForEach-Object { $_.FullName.Substring($stage.Length + 1) -replace '/', '\' } |
       Where-Object { $_ -notin @('portable', 'portable.txt', 'Uninstall.exe') -and $_ -notlike 'data\*' } | Sort-Object
$tools = @($all | Where-Object { $_ -like 'Tools\*' })
$main = @($all | Where-Object { $_ -notlike 'Tools\*' })

function Parent-Of($rel) {
    $i = $rel.LastIndexOf('\')
    if ($i -ge 0) { return $rel.Substring(0, $i) } else { return '' }
}

function Install-Lines($files) {
    $lines = New-Object System.Collections.Generic.List[string]
    $current = $null
    foreach ($rel in $files) {
        $dir = Parent-Of $rel
        if ($dir -ne $current) {
            if ($dir) { $lines.Add("  SetOutPath `"`$INSTDIR\$dir`"") } else { $lines.Add('  SetOutPath "$INSTDIR"') }
            $current = $dir
        }
        $lines.Add("  File `"$stage\$rel`"")
    }
    return $lines
}

$toolLines = Install-Lines $tools
if ($toolLines.Count -eq 0) { $toolLines = @('  DetailPrint "No video tools in this build."') }
$unLines = New-Object System.Collections.Generic.List[string]
$folders = @{}
foreach ($rel in ($main + $tools)) {
    $unLines.Add("  Delete `"`$INSTDIR\$rel`"")
    $d = Parent-Of $rel
    while ($d) { $folders[$d] = $true; $d = Parent-Of $d }
}
# Deepest folders first; RMDir without /r only removes empty ones.
foreach ($d in ($folders.Keys | Sort-Object @{ Expression = { ($_ -split '\\').Count }; Descending = $true }, @{ Expression = { $_ } })) {
    $unLines.Add("  RMDir `"`$INSTDIR\$d`"")
}
$utf8 = New-Object System.Text.UTF8Encoding($true)   # NSIS reads UTF-8 with a BOM as Unicode
[IO.File]::WriteAllLines((Join-Path $lists 'main_install.nsh'), [string[]](Install-Lines $main), $utf8)
[IO.File]::WriteAllLines((Join-Path $lists 'tools_install.nsh'), [string[]]$toolLines, $utf8)
[IO.File]::WriteAllLines((Join-Path $lists 'uninstall.nsh'), [string[]]$unLines, $utf8)

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
$setup = Join-Path $dist "SwiftGet-$Version-$Arch-setup.exe"
& $makensis -V2 -INPUTCHARSET UTF8 "-DVERSION=$Version" "-DARCH=$Arch" "-DSTAGE=$stage" "-DOUTFILE=$setup" "-DLISTS=$lists" (Join-Path $root 'installer\SwiftGet.nsi')
$nsisExit = $LASTEXITCODE
Remove-Item -Recurse -Force $lists
if ($nsisExit -ne 0) { Fail "makensis failed (exit code $nsisExit)." }

Step 'Making the portable zip'
$zipPath = Join-Path $dist "SwiftGet-$Version-$Arch-portable.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath }
New-Item -ItemType File -Force (Join-Path $stage 'portable') | Out-Null
$helpers = @(Get-ChildItem (Join-Path $root 'tools\portable') -File | ForEach-Object { Copy-Item $_.FullName $stage -PassThru })
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zipPath
Remove-Item (Join-Path $stage 'portable')
$helpers | Remove-Item

Write-Host ''
Write-Host 'Done:' -ForegroundColor Green
Get-ChildItem $dist -Filter "SwiftGet-$Version-$Arch-*" | ForEach-Object { '  {0}  ({1:N0} MB)' -f $_.FullName, ($_.Length / 1MB) }
Write-Host ''
Write-Host "Install: run $(Split-Path $setup -Leaf). Silent install: add /S."
if ($Host.Name -eq 'ConsoleHost' -and -not $env:CI) { Start-Process explorer.exe "/select,`"$setup`"" }
