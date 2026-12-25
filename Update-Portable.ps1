# Builds this version and updates a portable SwiftGet folder in place. Its data folder (settings, download list) stays.
# Double-click "Update portable.cmd". It asks for the portable folder once and remembers it.
param([string] $Folder, [ValidateSet('x64', 'arm64')] [string] $Arch)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$remember = Join-Path $env:LOCALAPPDATA 'SwiftGet-test-folder.txt'

try {
    if (-not $Arch) {
        $Arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') { 'arm64' } else { 'x64' }
    }
    function Test-SwiftGet($d) { $d -and (Test-Path (Join-Path $d 'SwiftGet.exe')) -and (Test-Path (Join-Path $d 'portable')) }

    # ---- which folder
    $dir = $Folder
    if (-not $dir -and (Test-Path $remember)) {
        $last = (Get-Content $remember -Raw -Encoding UTF8).Trim()
        if (Test-SwiftGet $last) {
            $answer = Read-Host "Update this folder: $last  (Enter = yes, or paste another folder)"
            $dir = if ($answer) { $answer } else { $last }
        }
    }
    while ($true) {
        if ($dir) { $dir = $dir.Trim('"', ' ') }
        if (Test-SwiftGet $dir) { break }
        if ($dir) { Write-Host "That is not a portable SwiftGet folder: $dir" -ForegroundColor Yellow }
        $dir = Read-Host 'Paste your portable folder, the one with SwiftGet.exe in it (or press Enter to quit)'
        if (-not $dir) { exit 1 }
    }
    $dir = (Resolve-Path $dir).ProviderPath
    Set-Content $remember $dir -Encoding UTF8

    # ---- build first; the portable folder is not touched unless this works
    $stage = Join-Path $PSScriptRoot "out\SwiftGet-$Arch"
    $platform = if ($Arch -eq 'arm64') { 'ARM64' } else { 'x64' }
    if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
    Write-Host 'Building SwiftGet (a few minutes)...' -ForegroundColor Cyan
    dotnet publish src\SwiftGet.App\SwiftGet.App.csproj -c Release -r "win-$Arch" "-p:Platform=$platform" -o $stage
    if ($LASTEXITCODE -ne 0) { throw 'the build failed (see the red lines above). Your portable folder was not changed.' }
    dotnet publish src\SwiftGet.Cli\SwiftGet.Cli.csproj -c Release -r "win-$Arch" --self-contained -o $stage
    if ($LASTEXITCODE -ne 0) { throw 'building the console tool failed. Your portable folder was not changed.' }

    # ---- close this SwiftGet the normal way, so it saves its list
    function Get-Running { @(Get-Process SwiftGet, swiftget-cli -ErrorAction SilentlyContinue | Where-Object { $_.Path -and (Split-Path $_.Path -Parent) -eq $dir }) }
    if ((Get-Running).Count -gt 0) {
        Write-Host 'Closing SwiftGet...'
        $cli = Join-Path $dir 'swiftget-cli.exe'
        if (Test-Path $cli) { try { & $cli quit | Out-Null } catch { } }
        for ($i = 0; $i -lt 30 -and (Get-Running).Count -gt 0; $i++) { Start-Sleep -Milliseconds 500 }
        while ((Get-Running).Count -gt 0) {
            Read-Host 'SwiftGet is still open. Right-click its tray icon, choose Exit, then press Enter here' | Out-Null
            Start-Sleep 1
        }
    }

    # ---- copy over it; nothing is deleted, so data and the video tools stay
    Write-Host 'Updating the portable folder...'
    Copy-Item (Join-Path $stage '*') $dir -Recurse -Force
    foreach ($n in 'SwiftGet.dll', 'SwiftGet.Core.dll', 'SwiftGet.Presentation.dll') {
        if ((Get-FileHash (Join-Path $stage $n)).Hash -ne (Get-FileHash (Join-Path $dir $n)).Hash) { throw "$n was not updated." }
    }
    Write-Host 'Updated. Starting SwiftGet...' -ForegroundColor Green
    Start-Process (Join-Path $dir 'SwiftGet.exe') -WorkingDirectory $dir
    exit 0
} catch {
    Write-Host "Stopped: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
