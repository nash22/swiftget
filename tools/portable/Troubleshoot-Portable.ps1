<#
.SYNOPSIS
  Troubleshooter for a portable (or installed) SwiftGet 3: put this file and "Troubleshoot SwiftGet.cmd" next to
  SwiftGet.exe, double-click the .cmd, and copy troubleshoot-report.txt into the chat.
  No source code or build needed. Changes nothing except closing SwiftGet processes that are already running.
#>
[CmdletBinding()]
param([string] $Folder)

$ErrorActionPreference = 'Continue'

# ---- find SwiftGet.exe: the given folder, this script's folder, the current folder, then the usual install place
$candidates = @($Folder, $PSScriptRoot, (Get-Location).Path, "$env:LOCALAPPDATA\Programs\SwiftGet") | Where-Object { $_ }
$dir = $candidates | Where-Object { Test-Path (Join-Path $_ 'SwiftGet.exe') } | Select-Object -First 1
while (-not $dir) {
    $answer = Read-Host 'SwiftGet.exe was not found next to this script. Paste the folder that has SwiftGet.exe (or press Enter to quit)'
    if (-not $answer) { exit 1 }
    $answer = $answer.Trim('"', ' ')
    if (Test-Path (Join-Path $answer 'SwiftGet.exe')) { $dir = $answer } else { Write-Host "No SwiftGet.exe in $answer" -ForegroundColor Yellow }
}
$exe = Join-Path $dir 'SwiftGet.exe'
$portable = Test-Path (Join-Path $dir 'portable')
$dataDir = if ($portable) { Join-Path $dir 'data' } else { "$env:LOCALAPPDATA\SwiftGet" }
$report = Join-Path $(if (Test-Path $PSScriptRoot) { $PSScriptRoot } else { $dir }) 'troubleshoot-report.txt'

$lines = New-Object System.Collections.Generic.List[string]
function Say($text) { Write-Host $text; $lines.Add([string]$text) }

Say "SwiftGet troubleshooting report, $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
Say "Windows: $([Environment]::OSVersion.VersionString), $env:PROCESSOR_ARCHITECTURE"
Say "Program: $exe"
Say "Version: $((Get-Item $exe).VersionInfo.FileVersion), built $((Get-Item $exe).LastWriteTime)"
Say "Mode: $(if ($portable) { 'portable (data folder next to SwiftGet.exe)' } else { 'installed (data in %LOCALAPPDATA%\SwiftGet)' })"
Say "Data folder: $dataDir"

# ---- 1. are the app's parts there?
Say ''
Say '== Files the window needs'
$files = Get-ChildItem $dir -File -ErrorAction SilentlyContinue
Say "  $($files.Count) files in the folder"
if ((Test-Path (Join-Path $dir 'SwiftGet.pri')) -or (Test-Path (Join-Path $dir 'resources.pri'))) {
    Say '  OK: SwiftGet''s compiled windows (SwiftGet.pri or resources.pri) are here'
} else {
    Say '  MISSING: SwiftGet.pri or resources.pri. This build is incomplete and cannot open its window.'
}
foreach ($pattern in '*.pri', 'Microsoft.WindowsAppRuntime*.dll', 'Microsoft.ui.xaml.dll', 'Microsoft.UI.Xaml.Controls.dll', 'SwiftGet*.dll', 'swiftget-cli.exe') {
    $found = @(Get-ChildItem $dir -Recurse -File -Filter $pattern -ErrorAction SilentlyContinue)
    if ($found.Count -eq 0) { Say "  MISSING  $pattern" }
    foreach ($f in $found | Select-Object -First 6) {
        Say ("  {0,-50} {1,10:N0} bytes  {2}" -f $f.FullName.Substring($dir.Length).TrimStart('\'), $f.Length, $f.VersionInfo.FileVersion)
    }
}

# ---- 2. close every SwiftGet, visible or hidden
Say ''
Say '== SwiftGet processes running before the test'
$running = @(Get-Process SwiftGet, swiftget-cli -ErrorAction SilentlyContinue)
if ($running.Count -eq 0) { Say '  none' }
foreach ($p in $running) { Say "  $($p.Id)  $($p.Path)  started $($p.StartTime)  window: '$($p.MainWindowTitle)'" }
$running | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep 2

# ---- 3. start it and watch
Say ''
Say '== Starting SwiftGet and waiting 20 seconds (leave any error box open)'
$logs = @((Join-Path $dir 'data\errors.log'), "$env:LOCALAPPDATA\SwiftGet\errors.log", (Join-Path $dir 'errors.log')) | Select-Object -Unique
$sizes = @{}
foreach ($l in $logs) { $sizes[$l] = if (Test-Path $l) { (Get-Item $l).Length } else { 0 } }
$started = Get-Date
$env:SWIFTGET_DIAGNOSE = '1'
try {
    $p = Start-Process $exe -WorkingDirectory $dir -PassThru
} catch {
    Say "  Windows refused to start it: $($_.Exception.Message)"
    $p = $null
}
if ($p) {
    Start-Sleep 20
    $p.Refresh()
    if ($p.HasExited) {
        Say ("  It exited. Exit code: {0} (0x{1:X8})" -f $p.ExitCode, $p.ExitCode)
    } else {
        Say "  Still running. Window title: '$($p.MainWindowTitle)' (empty = no visible window; 'SwiftGet' alone may be the error box)"
    }
}

# ---- 4. what it logged
Say ''
Say '== New lines in errors.log'
$any = $false
foreach ($l in $logs) {
    if ((Test-Path $l) -and (Get-Item $l).Length -gt $sizes[$l]) {
        $any = $true
        Say "  ($l)"
        $s = [IO.File]::Open($l, 'Open', 'Read', 'ReadWrite')
        $s.Position = $sizes[$l]
        $text = (New-Object IO.StreamReader $s).ReadToEnd()
        $s.Close()
        $text -split "`r?`n" | Select-Object -First 200 | ForEach-Object { Say $_ }
    }
}
if (-not $any) {
    Say '  nothing new'
    foreach ($l in $logs) {
        if (Test-Path $l) {
            Say "  Last lines of $l (from earlier runs):"
            Get-Content $l -Tail 40 | ForEach-Object { Say "    $_" }
            break
        }
    }
}

# ---- 5. crashes Windows recorded
Say ''
Say '== Windows event log (since the start)'
$events = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $started.AddSeconds(-5) } -ErrorAction SilentlyContinue |
          Where-Object { $_.Message -like '*SwiftGet*' -or $_.Message -like '*WindowsAppRuntime*' } | Select-Object -First 4
if (-not $events) { Say '  none' }
foreach ($e in $events) {
    Say "  [$($e.TimeCreated)] $($e.ProviderName) (event $($e.Id))"
    ($e.Message -split "`r?`n" | Select-Object -First 25) | ForEach-Object { Say "    $_" }
}

# ---- 6. leave nothing hidden behind
if ($p -and -not $p.HasExited -and -not $p.MainWindowTitle) {
    Say ''
    Say '== It was running without a window; closed it so the next start is clean.'
    Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
}

$lines | Set-Content $report -Encoding UTF8
Write-Host ''
Write-Host "Report saved: $report" -ForegroundColor Green
Write-Host 'Copy everything in it into the chat.' -ForegroundColor Green
notepad $report
