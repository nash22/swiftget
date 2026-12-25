<#
.SYNOPSIS
  Starts the SwiftGet you built and collects what went wrong into troubleshoot-report.txt (opened in Notepad).
  Double-click "Troubleshoot.cmd". Builds the app first if it has not been built yet.
#>
[CmdletBinding()]
param([ValidateSet('x64', 'arm64')] [string] $Arch)

$ErrorActionPreference = 'Continue'
$root = $PSScriptRoot
Set-Location $root
if (-not $Arch) {
    $Arch = if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64' -or $env:PROCESSOR_ARCHITEW6432 -eq 'ARM64') { 'arm64' } else { 'x64' }
}
$exe = Join-Path $root "out\SwiftGet-$Arch\SwiftGet.exe"
$report = Join-Path $root 'troubleshoot-report.txt'
$lines = New-Object System.Collections.Generic.List[string]
function Say($text) { Write-Host $text; $lines.Add([string]$text) }

Say "SwiftGet troubleshooting report, $(Get-Date -Format 'yyyy-MM-dd HH:mm:ss')"
Say "Windows: $([Environment]::OSVersion.VersionString), $env:PROCESSOR_ARCHITECTURE"
Say ''

# ---- 1. build if needed
$stage = Split-Path $exe
if (-not (Test-Path $exe) -or (-not (Test-Path "$stage\SwiftGet.pri") -and -not (Test-Path "$stage\resources.pri"))) {
    Say "== Building the app (out\SwiftGet-$Arch is missing or incomplete)"
    $platform = if ($Arch -eq 'arm64') { 'ARM64' } else { 'x64' }
    $build = dotnet publish src\SwiftGet.App\SwiftGet.App.csproj -c Release -r "win-$Arch" -p:Platform=$platform -o "out\SwiftGet-$Arch" 2>&1
    $build | Where-Object { $_ -match 'error|warning WMC|WMC\d' } | ForEach-Object { Say "  $_" }
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $exe)) {
        Say 'The build failed. Its last lines:'
        $build | Select-Object -Last 25 | ForEach-Object { Say "  $_" }
        $lines | Set-Content $report -Encoding UTF8
        notepad $report
        exit 1
    }
}
Say "Program: $exe ($((Get-Item $exe).LastWriteTime))"

# ---- 2. close every SwiftGet, visible or hidden
Say ''
Say '== SwiftGet processes running before the test'
$running = @(Get-Process SwiftGet, swiftget-cli -ErrorAction SilentlyContinue)
if ($running.Count -eq 0) { Say '  none' }
foreach ($p in $running) { Say "  $($p.Id)  $($p.Path)  started $($p.StartTime)" }
$running | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep 2

# ---- 3. start it and watch
Say ''
Say '== Starting SwiftGet and waiting 20 seconds'
$logs = @("$env:LOCALAPPDATA\SwiftGet\errors.log", (Join-Path (Split-Path $exe) 'data\errors.log'))
$sizes = @{}
foreach ($l in $logs) { $sizes[$l] = if (Test-Path $l) { (Get-Item $l).Length } else { 0 } }
$started = Get-Date
$env:SWIFTGET_DIAGNOSE = '1'
$p = Start-Process $exe -PassThru
Start-Sleep 20
$p.Refresh()
if ($p.HasExited) {
    Say ("  It exited. Exit code: {0} (0x{0:X8})" -f $p.ExitCode)
} else {
    Say "  Still running. Window title: '$($p.MainWindowTitle)' (empty title = no visible window)"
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
        $text -split "`r?`n" | Select-Object -First 150 | ForEach-Object { Say $_ }
    }
}
if (-not $any) { Say '  nothing new' }

# ---- 5. crashes Windows recorded
Say ''
Say '== Windows event log (crashes since the start)'
$events = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; StartTime = $started.AddSeconds(-5) } -ErrorAction SilentlyContinue |
          Where-Object { $_.Message -like '*SwiftGet*' } | Select-Object -First 4
if (-not $events) { Say '  none' }
foreach ($e in $events) { Say "  [$($e.TimeCreated)] $($e.ProviderName)"; ($e.Message -split "`r?`n" | Select-Object -First 25) | ForEach-Object { Say "    $_" } }

# ---- 6. leave nothing hidden behind
if (-not $p.HasExited -and -not $p.MainWindowTitle) {
    Say ''
    Say '== It was running without a window; closed it so the next start is clean.'
    Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
}

$lines | Set-Content $report -Encoding UTF8
Write-Host ''
Write-Host "Report saved: $report  (copy everything in it into the chat)" -ForegroundColor Green
notepad $report
