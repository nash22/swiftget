<#
.SYNOPSIS
  Builds SwiftGet 3 from its source and puts it where you need it. One script for everything.

.DESCRIPTION
  "Build SwiftGet.cmd"  builds, updates your portable test folder, then makes the setup.exe and the portable zip in dist\.
  "Apply patch.cmd"     (in patches) builds and only updates the portable folder.

  .\Build-SwiftGet.ps1 -PatchOnly              only update the portable folder
  .\Build-SwiftGet.ps1 -Portable C:\SwiftGet   which portable folder (otherwise: the one this is in, the last one, or it asks)
  .\Build-SwiftGet.ps1 -Portable none          only make the setup.exe and the zip
  .\Build-SwiftGet.ps1 -Arch arm64 -Test -NoVideoTools

  Settings, the download list and the video tools in the portable folder stay. Nothing there changes if the build fails.
  Needs the .NET 10 SDK, and NSIS for the setup.exe; it offers to install them with winget. Works in Windows PowerShell 5.1.
  Everything the build prints is also in build-log.txt next to this script.
#>
[CmdletBinding()]
param(
    [string] $Portable,
    [switch] $PatchOnly,
    [ValidateSet('x64', 'arm64')] [string] $Arch,
    [switch] $Test,
    [switch] $NoVideoTools,
    [string] $Version = '3.0.0'
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # downloads are many times faster without the progress bar
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$here = $PSScriptRoot
$log = Join-Path $here 'build-log.txt'
$remember = Join-Path $env:LOCALAPPDATA 'SwiftGet-test-folder.txt'
$cache = Join-Path $env:LOCALAPPDATA 'SwiftGet-build-tools'

function Say($text, $color = 'Gray') { Write-Host $text -ForegroundColor $color; Add-Content $log $text -Encoding UTF8 }
function Step($text) { Say ''; Say "== $text" 'Cyan' }
function Test-Portable($d) { $d -and (Test-Path (Join-Path $d 'SwiftGet.exe')) -and (Test-Path (Join-Path $d 'portable')) }

function Run-Dotnet($what, [string[]] $arguments) {
    $out = New-Object System.Collections.Generic.List[string]
    & dotnet @arguments | ForEach-Object { $out.Add("$_"); Write-Host $_ }
    $code = $LASTEXITCODE
    Add-Content $log $out -Encoding UTF8
    if ($code -ne 0) {
        Say ''
        Say "$what failed. The errors:" 'Red'
        $out | Where-Object { $_ -match '\berror\b' } | ForEach-Object { $_.Trim() } | Select-Object -Unique -First 15 | ForEach-Object { Say "  $_" 'Red' }
        throw "$what failed. Nothing was changed. Send the red lines or build-log.txt."
    }
}

function Install-WithWinget($id, $what) {
    if (-not (Get-Command winget -ErrorAction SilentlyContinue)) { throw "$what is missing. Install it, then run this again." }
    if ((Read-Host "$what is not installed. Install it now? (Y/n)") -match '^[Nn]') { throw "$what is needed." }
    winget install --id $id --exact --silent --accept-package-agreements --accept-source-agreements | Out-Host
    $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
}

function Find-Portable {
    if ($Portable -eq 'none') { return $null }
    if ($Portable) {
        $d = $Portable.Trim('"', ' ')
        if (-not (Test-Portable $d)) { throw "that is not a portable SwiftGet folder: $d" }
        return (Resolve-Path $d).ProviderPath
    }
    $d = $here
    for ($i = 0; $i -lt 3 -and $d; $i++) {
        if (Test-Portable $d) { return (Resolve-Path $d).ProviderPath }
        $d = Split-Path $d -Parent
    }
    if (Test-Path $remember) {
        $last = (Get-Content $remember -Raw -Encoding UTF8).Trim()
        if (Test-Portable $last) { return $last }
    }
    while ($true) {
        $d = Read-Host 'Paste your portable SwiftGet folder, the one with SwiftGet.exe (or press Enter for none)'
        if (-not $d) { return $null }
        $d = $d.Trim('"', ' ')
        if (Test-Portable $d) { return (Resolve-Path $d).ProviderPath }
        Write-Host "That is not a portable SwiftGet folder: $d" -ForegroundColor Yellow
    }
}

# yt-dlp and ffmpeg: from an earlier build, from the portable folder, or downloaded once
function Get-VideoTools($target, $portableDir) {
    New-Item -ItemType Directory -Force $target, $cache | Out-Null
    foreach ($name in 'yt-dlp.exe', 'ffmpeg.exe') {
        $kept = Join-Path $cache "$Arch-$name"
        if (-not (Test-Path $kept) -and $portableDir) {
            $have = Join-Path (Join-Path $portableDir 'Tools') $name
            if (Test-Path $have) { Copy-Item $have $kept }
        }
        if (-not (Test-Path $kept)) {
            Say "  downloading $name"
            $part = "$kept.part"
            if ($name -eq 'yt-dlp.exe') {
                Invoke-WebRequest -UseBasicParsing 'https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe' -OutFile $part
            } else {
                $tmp = Join-Path $env:TEMP "swiftget-ffmpeg-$([guid]::NewGuid().ToString('N'))"
                New-Item -ItemType Directory $tmp | Out-Null
                $kind = if ($Arch -eq 'arm64') { 'winarm64' } else { 'win64' }
                Invoke-WebRequest -UseBasicParsing "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-$kind-lgpl.zip" -OutFile "$tmp\f.zip"
                Expand-Archive "$tmp\f.zip" $tmp
                Copy-Item (Get-ChildItem $tmp -Recurse -Filter ffmpeg.exe | Select-Object -First 1).FullName $part
                Remove-Item $tmp -Recurse -Force
            }
            Move-Item $part $kept -Force
        }
        Copy-Item $kept (Join-Path $target $name) -Force
    }
}

function Close-SwiftGet($dir) {
    function Running { @(Get-Process SwiftGet, swiftget-cli -ErrorAction SilentlyContinue | Where-Object { $_.Path -and (Split-Path $_.Path -Parent) -eq $dir }) }
    if ((Running).Count -eq 0) { return }
    Say 'Closing SwiftGet so it saves its list...'
    $cli = Join-Path $dir 'swiftget-cli.exe'
    if (Test-Path $cli) { try { & $cli quit | Out-Null } catch { } }
    for ($i = 0; $i -lt 30 -and (Running).Count -gt 0; $i++) { Start-Sleep -Milliseconds 500 }
    while ((Running).Count -gt 0) {
        Read-Host 'SwiftGet is still open. Right-click its tray icon, choose Exit, then press Enter here' | Out-Null
        Start-Sleep 1
    }
}

function Get-Parent($rel) { $i = $rel.LastIndexOf('\'); if ($i -ge 0) { $rel.Substring(0, $i) } else { '' } }

function Get-InstallLines($stage, $files) {
    $current = $null
    foreach ($rel in $files) {
        $d = Get-Parent $rel
        if ($d -ne $current) {
            if ($d) { "  SetOutPath `"`$INSTDIR\$d`"" } else { '  SetOutPath "$INSTDIR"' }
            $current = $d
        }
        "  File `"$stage\$rel`""
    }
}

# The uninstaller removes exactly the files listed here, so a folder the user picked keeps its other files.
function New-Installer($makensis, $script, $stage, $setup) {
    $all = Get-ChildItem $stage -Recurse -File | ForEach-Object { $_.FullName.Substring($stage.Length + 1) -replace '/', '\' } |
           Where-Object { $_ -notin @('portable', 'Uninstall.exe') -and $_ -notlike 'data\*' } | Sort-Object
    $tools = @($all | Where-Object { $_ -like 'Tools\*' })
    $main = @($all | Where-Object { $_ -notlike 'Tools\*' })
    $folders = @{}
    $remove = @(foreach ($rel in $main + $tools) {
        "  Delete `"`$INSTDIR\$rel`""
        $d = Get-Parent $rel
        while ($d) { $folders[$d] = $true; $d = Get-Parent $d }
    })
    $remove += @($folders.Keys | Sort-Object @{ Expression = { ($_ -split '\\').Count }; Descending = $true }, @{ Expression = { $_ } } |
                 ForEach-Object { "  RMDir `"`$INSTDIR\$_`"" })
    $toolLines = @(Get-InstallLines $stage $tools)
    if ($toolLines.Count -eq 0) { $toolLines = @('  DetailPrint "No video tools in this build."') }
    $lists = Join-Path $env:TEMP "swiftget-nsis-$([guid]::NewGuid().ToString('N'))"
    New-Item -ItemType Directory $lists | Out-Null
    $utf8 = New-Object System.Text.UTF8Encoding($true)   # NSIS reads UTF-8 with a BOM as Unicode
    [IO.File]::WriteAllLines((Join-Path $lists 'main_install.nsh'), [string[]]@(Get-InstallLines $stage $main), $utf8)
    [IO.File]::WriteAllLines((Join-Path $lists 'tools_install.nsh'), [string[]]$toolLines, $utf8)
    [IO.File]::WriteAllLines((Join-Path $lists 'uninstall.nsh'), [string[]]$remove, $utf8)
    & $makensis -V2 -INPUTCHARSET UTF8 "-DVERSION=$Version" "-DARCH=$Arch" "-DSTAGE=$stage" "-DOUTFILE=$setup" "-DLISTS=$lists" $script | Out-Host
    $code = $LASTEXITCODE
    Remove-Item $lists -Recurse -Force
    if ($code -ne 0) { throw "NSIS could not make the setup.exe (exit code $code)." }
}

try {
    Set-Content $log "SwiftGet build, $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')" -Encoding UTF8
    if (-not $Arch) { $Arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') { 'arm64' } else { 'x64' } }
    $rid = "win-$Arch"
    $platform = if ($Arch -eq 'arm64') { 'ARM64' } else { 'x64' }

    $dir = Find-Portable
    if ($dir) { Say "Portable folder: $dir"; Set-Content $remember $dir -Encoding UTF8 }
    elseif ($PatchOnly) { throw 'a portable folder is needed.' }

    if (-not ((Get-Command dotnet -ErrorAction SilentlyContinue) -and (dotnet --list-sdks | Where-Object { $_ -match '^10\.' }))) {
        Install-WithWinget 'Microsoft.DotNet.SDK.10' 'The .NET 10 SDK'
        if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'the .NET SDK is installed but not found yet. Close this window and start again.' }
    }

    # ---- the source, in a short path: some Windows build tools fail on very long ones
    Step 'Preparing the source'
    $work = Join-Path $env:LOCALAPPDATA 'SwiftGet-build'
    if (Test-Path $work) { Remove-Item $work -Recurse -Force }
    $zip = Join-Path $here 'source.zip'
    if (Test-Path $zip) {
        Expand-Archive $zip $work
    } else {
        New-Item -ItemType Directory $work | Out-Null
        foreach ($name in 'src', 'extension', 'installer', 'tools', 'tests', 'Directory.Build.props', 'NuGet.config', 'THIRD-PARTY-NOTICES.md') {
            Copy-Item (Join-Path $here $name) $work -Recurse
        }
        Get-ChildItem $work -Recurse -Directory | Where-Object { $_.Name -in 'bin', 'obj' } | Sort-Object { $_.FullName.Length } -Descending |
            ForEach-Object { if (Test-Path $_.FullName) { Remove-Item $_.FullName -Recurse -Force } }
    }
    Get-ChildItem $work -Recurse -File | Unblock-File
    Set-Location $work
    if (-not $NoVideoTools -and -not $PatchOnly) { Get-VideoTools (Join-Path $work 'tools-bin') $dir }

    if ($Test) {
        Step 'Running the tests'
        Run-Dotnet 'A test' @('run', '-c', 'Release', '--project', 'tests\SwiftGet.Tests')
    }

    Step "Building SwiftGet $Version for $platform (a few minutes)"
    $stage = Join-Path $work "out\SwiftGet-$Arch"
    Run-Dotnet 'Building SwiftGet' @('publish', 'src\SwiftGet.App\SwiftGet.App.csproj', '-c', 'Release', '-r', $rid, "-p:Platform=$platform", '-o', $stage)
    Run-Dotnet 'Building the console tool' @('publish', 'src\SwiftGet.Cli\SwiftGet.Cli.csproj', '-c', 'Release', '-r', $rid, '--self-contained', '-o', $stage)
    Copy-Item THIRD-PARTY-NOTICES.md $stage
    foreach ($f in 'SwiftGet.exe', 'SwiftGet.dll', 'swiftget-cli.exe', 'Assets/SwiftGet.ico') {
        if (-not (Test-Path (Join-Path $stage $f))) { throw "$f is missing from the build." }
    }
    if (-not (Test-Path (Join-Path $stage 'SwiftGet.pri')) -and -not (Test-Path (Join-Path $stage 'resources.pri'))) {
        throw 'the compiled windows (SwiftGet.pri) are missing from the build, so SwiftGet would not start.'
    }

    if ($dir) {
        Step 'Updating the portable folder'
        Close-SwiftGet $dir
        Copy-Item (Join-Path $stage '*') $dir -Recurse -Force   # deletes nothing: data and Tools stay
        Copy-Item (Join-Path (Join-Path (Join-Path $work 'tools') 'portable') '*') $dir -Force   # the troubleshooter
        foreach ($n in 'SwiftGet.dll', 'SwiftGet.Core.dll', 'SwiftGet.Presentation.dll') {
            if ((Get-FileHash (Join-Path $stage $n)).Hash -ne (Get-FileHash (Join-Path $dir $n)).Hash) { throw "$n was not updated. Exit SwiftGet and run this again." }
        }
        Say 'Updated. Starting SwiftGet.' 'Green'
        Start-Process (Join-Path $dir 'SwiftGet.exe') -WorkingDirectory $dir
    }

    if (-not $PatchOnly) {
        $dist = Join-Path $here 'dist'
        New-Item -ItemType Directory -Force $dist | Out-Null

        Step 'Making the portable zip'
        $zipOut = Join-Path $dist "SwiftGet-$Version-$Arch-portable.zip"
        if (Test-Path $zipOut) { Remove-Item $zipOut }
        New-Item -ItemType File (Join-Path $stage 'portable') | Out-Null
        $helpers = @(Get-ChildItem (Join-Path $work 'tools\portable') -File | ForEach-Object { Copy-Item $_.FullName $stage -PassThru })
        Compress-Archive (Join-Path $stage '*') $zipOut
        $helpers | Remove-Item
        Remove-Item (Join-Path $stage 'portable')
        Say "  $zipOut" 'Green'

        Step 'Making the setup.exe'
        function Find-Nsis {
            $c = Get-Command makensis -ErrorAction SilentlyContinue
            if ($c) { return $c.Source }
            foreach ($p in "${env:ProgramFiles(x86)}\NSIS\makensis.exe", "$env:ProgramFiles\NSIS\makensis.exe") { if (Test-Path $p) { return $p } }
        }
        $makensis = Find-Nsis
        if (-not $makensis) { Install-WithWinget 'NSIS.NSIS' 'NSIS (makes the setup.exe)'; $makensis = Find-Nsis }
        if (-not $makensis) { throw 'makensis.exe was not found after installing NSIS.' }
        $setup = Join-Path $dist "SwiftGet-$Version-$Arch-setup.exe"
        New-Installer $makensis (Join-Path $work 'installer\SwiftGet.nsi') $stage $setup
        Say "  $setup" 'Green'
        if (-not $dir) { Start-Process explorer.exe "/select,`"$setup`"" }
    }
    Say ''
    Say 'All done.' 'Green'
    exit 0
} catch {
    Say ''
    Say "Stopped: $($_.Exception.Message)" 'Red'
    exit 1
} finally {
    Set-Location $here
}
