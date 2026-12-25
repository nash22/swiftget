<#
.SYNOPSIS
  Opens every SwiftGet window and menu one by one, checks it, and saves a picture of it: once light, once dark.
.DESCRIPTION
  Double-click "Test all windows.cmd". Do not use the mouse or keyboard while it runs; an open menu closes when you click elsewhere.
  It uses made-up downloads in a temporary folder and no network. Your list and settings are not touched, and SwiftGet may stay open.

  Results, in this folder:  Report.html (all pictures), Pictures\Light, Pictures\Dark, report.txt, "Window test result.zip"

  .\Test-Windows.ps1 -Theme Dark     only one theme
  .\Test-Windows.ps1 -NoOpen         do not open Report.html at the end
#>
[CmdletBinding()]
param([ValidateSet('Both', 'Light', 'Dark')] [string] $Theme = 'Both', [string] $Folder, [switch] $NoOpen, [int] $Patience = 45)

$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
if (-not $Folder) { $Folder = Split-Path $here -Parent }
$exe = Join-Path $Folder 'SwiftGet.exe'
if (-not (Test-Path $exe)) { Write-Host "SwiftGet.exe was not found in $Folder" -ForegroundColor Red; exit 1 }
$core = Join-Path $Folder 'SwiftGet.Presentation.dll'
if (-not (Test-Path $core) -or -not ([Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($core)).Contains('WindowTestRequest'))) {
    Write-Host 'This SwiftGet is older than the window test. Apply the newest patch first.' -ForegroundColor Red; exit 1
}
$pictures = Join-Path $here 'Pictures'
if (Test-Path $pictures) { Remove-Item $pictures -Recurse -Force }

$results = New-Object System.Collections.Generic.List[object]
function Add-Result($theme, $what, $step, $name, $picture, $text) {
    $results.Add([pscustomobject]@{ Theme = $theme; Ok = ($what -eq 'OK'); Step = $step; Name = $name; Picture = $picture; Text = $text })
    if ($what -eq 'OK') { Write-Host ("  ok       {0}" -f $name) } else { Write-Host ("  PROBLEM  {0}: {1}" -f $name, $text) -ForegroundColor Yellow }
}

function Test-Theme($name) {
    $out = Join-Path $pictures $name
    New-Item -ItemType Directory -Force $out | Out-Null
    $steps = Join-Path $out 'steps.txt'
    $first = 1
    while ($true) {
        # SwiftGet does the work; it is started again after the window that crashed or hung it.
        if (Test-Path $steps) { Remove-Item $steps }
        $p = Start-Process $exe -ArgumentList "--window-test `"$out`" $($name.ToLowerInvariant()) $first" -WorkingDirectory $Folder -PassThru
        $null = $p.Handle   # otherwise the exit code is lost
        $read = 0; $done = $false; $current = $null; $hung = $false; $fatal = $null
        $lastNews = Get-Date
        while ($true) {
            $ended = $p.HasExited
            $lines = @()
            if (Test-Path $steps) {
                try {
                    $s = [IO.File]::Open($steps, 'Open', 'Read', 'ReadWrite, Delete')
                    try { $all = (New-Object IO.StreamReader($s, [Text.Encoding]::UTF8)).ReadToEnd() } finally { $s.Close() }
                    $lines = @($all.Substring(0, $all.LastIndexOf("`n") + 1) -split "`n" | Where-Object { $_ })
                } catch [IO.IOException] { }
            }
            for (; $read -lt $lines.Count; $read++) {
                $lastNews = Get-Date
                $f = $lines[$read] -split "`t"
                switch ($f[0]) {
                    'START' { $current = $f }
                    'DONE' { $done = $true }
                    'FATAL' { $fatal = "$($f[2]): $($f[4])" }
                    default { Add-Result $name $f[0] ([int]$f[1]) $f[2] $f[3] $f[4]; $current = $null }
                }
            }
            if ($ended) { break }
            if (((Get-Date) - $lastNews).TotalSeconds -gt $Patience) {
                $hung = -not $done
                Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
                break
            }
            Start-Sleep -Milliseconds 200
        }
        if ($done) { break }
        $why = if ($fatal) { $fatal } elseif ($hung) { "SwiftGet did not answer for $Patience seconds" } else { 'SwiftGet crashed (exit code 0x{0:X8})' -f $p.ExitCode }
        if (-not $current) {
            Add-Result $name 'PROBLEM' $first 'Starting SwiftGet' '' $why
            break
        }
        Add-Result $name 'PROBLEM' ([int]$current[1]) $current[2] '' $why
        $first = [int]$current[1] + 1
    }
    if (Test-Path $steps) { Remove-Item $steps }
}

Write-Host 'Testing every SwiftGet window. This takes about two minutes; please leave the mouse and keyboard alone.' -ForegroundColor Cyan
foreach ($t in $(if ($Theme -eq 'Both') { 'Light', 'Dark' } else { $Theme })) {
    Write-Host ''
    Write-Host "== $t"
    Test-Theme $t
}

# ---- the report
$bad = @($results | Where-Object { -not $_.Ok })
$version = (Get-Item $exe).VersionInfo.FileVersion
$summary = "$($results.Count) windows and menus tested, $($bad.Count) with problems"
$text = @("SwiftGet $version window test, $(Get-Date -Format 'yyyy-MM-dd HH:mm')", "Windows $([Environment]::OSVersion.Version)", $summary, '')
$text += $results | ForEach-Object { "{0,-8} {1,-5} {2:00} {3}{4}" -f $(if ($_.Ok) { 'ok' } else { 'PROBLEM' }), $_.Theme, $_.Step, $_.Name, $(if ($_.Text) { ": $($_.Text)" }) }
foreach ($log in Get-ChildItem $pictures -Recurse -Filter errors.log -ErrorAction SilentlyContinue) {
    $text += '', "== $($log.Directory.Name)\errors.log", (Get-Content $log.FullName -Raw -Encoding UTF8)
}
$report = Join-Path $here 'report.txt'
$text | Set-Content $report -Encoding UTF8

function Html($s) { ([string]$s).Replace('&', '&amp;').Replace('<', '&lt;').Replace('>', '&gt;').Replace('"', '&quot;') }
$cards = foreach ($r in $results) {
    $src = if ($r.Picture) { 'Pictures/{0}/{1}' -f $r.Theme, [uri]::EscapeDataString($r.Picture) }
    '<figure class="{0}"><figcaption><b>{1}</b> <span>{2}</span>{3}</figcaption>{4}</figure>' -f $(if ($r.Ok) { 'ok' } else { 'bad' }), (Html $r.Name), $r.Theme,
        $(if ($r.Text) { "<p>$(Html $r.Text)</p>" }), $(if ($src) { "<a href=`"$src`"><img loading=`"lazy`" src=`"$src`" alt=`"$(Html $r.Name)`"></a>" } else { '<p>No picture</p>' })
}
$html = Join-Path $here 'Report.html'
@"
<!DOCTYPE html><html lang="en"><head><meta charset="utf-8"><title>SwiftGet window test</title><style>
body{font:14px "Segoe UI",sans-serif;margin:24px;background:#eef1f4;color:#1a1a1a}
main{columns:460px;column-gap:16px}figure{break-inside:avoid;margin:0 0 16px;padding:12px;background:#fff;border:1px solid #d5dbe1;border-radius:6px}
figure.bad{border:2px solid #c42b1c}figcaption{margin-bottom:8px}figcaption span{color:#667}figcaption p{margin:4px 0 0;color:#667}.bad figcaption p{color:#c42b1c}
img{max-width:100%;display:block;border:1px solid #d5dbe1}label{display:block;margin:12px 0}
body:has(#only:checked) .ok{display:none}
</style></head><body><h1>SwiftGet $(Html $version) window test</h1><p>$summary</p>
<label><input type="checkbox" id="only"> Show only the ones with problems</label><main>
$($cards -join "`n")
</main></body></html>
"@ | Set-Content $html -Encoding UTF8

$zip = Join-Path $here 'Window test result.zip'
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive @($pictures, $report, $html) $zip

Write-Host ''
Write-Host $summary -ForegroundColor $(if ($bad.Count) { 'Yellow' } else { 'Green' })
Write-Host "Pictures: $pictures"
Write-Host "To send:  $zip"
if (-not $NoOpen) { Start-Process $html }
