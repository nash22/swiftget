# SwiftGet 3 patch that changes SwiftGet.exe itself: builds the new version from source.zip and updates the portable
# folder this patch was unzipped into. Settings, the download list and the video tools stay as they are.
param([string] $Folder)
$ErrorActionPreference = 'Stop'

try {
    # ---- the portable folder: this one or up to two levels above
    $dir = $null
    $d = if ($Folder) { $Folder } else { $PSScriptRoot }
    for ($i = 0; $i -lt 3 -and $d; $i++) {
        if (Test-Path (Join-Path $d 'SwiftGet.exe')) { $dir = $d; break }
        $d = Split-Path $d -Parent
    }
    while (-not $dir) {
        $answer = Read-Host 'Paste the folder that has SwiftGet.exe (or press Enter to quit)'
        if (-not $answer) { exit 1 }
        $answer = $answer.Trim('"', ' ')
        if (Test-Path (Join-Path $answer 'SwiftGet.exe')) { $dir = $answer } else { Write-Host "No SwiftGet.exe in $answer" -ForegroundColor Yellow }
    }
    $dir = (Resolve-Path $dir).ProviderPath
    Write-Host "SwiftGet folder: $dir"
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'the .NET SDK was not found. Run "Build installer.cmd" from the source zip once; it installs it.' }

    # ---- build in a short path: some Windows build tools fail on very long ones
    $build = Join-Path $env:LOCALAPPDATA 'SwiftGet-build'
    if (Test-Path $build) { Remove-Item $build -Recurse -Force }
    Expand-Archive (Join-Path $PSScriptRoot 'source.zip') $build
    Get-ChildItem $build -Recurse -File | Unblock-File
    & (Join-Path $build 'Update-Portable.ps1') -Folder $dir
    if ($LASTEXITCODE -ne 0) { throw 'your portable folder still has the previous version.' }

    # ---- what is needed to compile SwiftGet.exe's code elsewhere, so later patches need no build on this PC
    try {
        $stage = (Get-ChildItem (Join-Path $build 'out') -Directory -Filter 'SwiftGet-*' | Select-Object -First 1).FullName
        $kit = Join-Path $build 'kit'
        New-Item -ItemType Directory (Join-Path $kit 'refs'), (Join-Path $kit 'generated') | Out-Null
        Get-ChildItem $stage -File | Where-Object { $_.Name -match '^(Microsoft\.WinUI|Microsoft\.Windows\.SDK\.NET|WinRT\.|Microsoft\..*Projection|Microsoft\.Web\.WebView2\.Core|MonoTorrent|Mono\.Nat|ReusableTasks|SwiftGet).*\.dll$' } |
            Copy-Item -Destination (Join-Path $kit 'refs')
        $obj = Join-Path $build 'src\SwiftGet.App\obj'
        foreach ($f in Get-ChildItem $obj -Recurse -File -Filter '*.cs') {
            $name = $f.FullName.Substring($obj.Length).TrimStart('\', '/') -replace '[\\/]', '__'
            Copy-Item $f.FullName (Join-Path (Join-Path $kit 'generated') $name)
        }
        $nuget = Join-Path $env:USERPROFILE '.nuget\packages'
        $packs = Join-Path (Split-Path (Get-Command dotnet).Source -Parent) 'packs'
        Get-ChildItem $nuget, $packs -Recurse -File -Filter 'WinRT.SourceGenerator*.dll' -ErrorAction SilentlyContinue |
            Sort-Object LastWriteTime | ForEach-Object { Copy-Item $_.FullName $kit -Force }
        Compress-Archive (Join-Path $kit '*') (Join-Path $dir 'SwiftGet-build-kit.zip') -Force
        Write-Host ''
        Write-Host "Also made: $(Join-Path $dir 'SwiftGet-build-kit.zip')"
    } catch {
        Write-Host "The patch is applied. Only the build kit could not be made: $($_.Exception.Message)" -ForegroundColor Yellow
    }
    Write-Host 'Patch applied.' -ForegroundColor Green
    exit 0
} catch {
    Write-Host "The patch did not finish: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
