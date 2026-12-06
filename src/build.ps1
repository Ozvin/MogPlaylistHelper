$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot

Write-Host ""
Write-Host "=== Mog Playlist Helper - build ===" -ForegroundColor Cyan
Write-Host ""

# ---------------------------------------------------------------
# Locate the project file (this script may live next to it, or in a src\ subfolder).
# ---------------------------------------------------------------
$proj = Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.csproj' -File -ErrorAction SilentlyContinue |
        Select-Object -First 1
if (-not $proj) {
    Write-Host "No .csproj found next to this script." -ForegroundColor Red
    exit 1
}

# Output folder: when this script sits in a src\ folder, the deployable
# files go to the parent folder (which is the plugin folder Dalamud loads).
$parent = Split-Path -Path $PSScriptRoot -Parent
if (((Split-Path -Path $PSScriptRoot -Leaf) -ieq 'src') -and $parent) {
    $outDir = $parent
} else {
    $outDir = Join-Path $PSScriptRoot 'dist'
}

Write-Host ("Project : " + $proj.FullName) -ForegroundColor Gray
Write-Host ("Output  : " + $outDir) -ForegroundColor Gray
Write-Host ""

# ---------------------------------------------------------------
# 1. Locate Dalamud reference assemblies.
#    Supports both XIVLauncherCN (CN) and XIVLauncher (INTL).
#    Override with the DALAMUD_HOOKS environment variable if needed.
# ---------------------------------------------------------------
$roots = @()
if (-not [string]::IsNullOrWhiteSpace($env:DALAMUD_HOOKS)) {
    $roots += $env:DALAMUD_HOOKS
    Write-Host ("Using DALAMUD_HOOKS override: " + $env:DALAMUD_HOOKS) -ForegroundColor DarkYellow
} else {
    $roots += (Join-Path $env:APPDATA 'XIVLauncherCN\addon\Hooks')
    $roots += (Join-Path $env:APPDATA 'XIVLauncher\addon\Hooks')
}

$found = @()
foreach ($r in $roots) {
    if (-not (Test-Path -LiteralPath $r)) { continue }
    Get-ChildItem -LiteralPath $r -Directory -ErrorAction SilentlyContinue | ForEach-Object {
        if (Test-Path -LiteralPath (Join-Path $_.FullName 'Dalamud.dll')) {
            # Normalize folder names like "26-11-13-01" and "15.0.4.1" into a comparable version.
            $norm = ($_.Name -replace '[^0-9]', '.')
            $parts = @($norm.Split('.') | Where-Object { $_ -ne '' })
            while ($parts.Count -lt 4) { $parts += '0' }
            $ver = [version]'0.0.0.0'
            try {
                $ver = [version]("{0}.{1}.{2}.{3}" -f $parts[0], $parts[1], $parts[2], $parts[3])
            } catch { }

            $found += [pscustomobject]@{ Path = $_.FullName; Name = $_.Name; Ver = $ver; Root = $r }
        }
    }
}

if ($found.Count -eq 0) {
    Write-Host "No Dalamud installation found." -ForegroundColor Red
    Write-Host "Install XIVLauncher / XIVLauncherCN and run it at least once." -ForegroundColor Yellow
    Write-Host ""
    Write-Host "Or specify the path manually:" -ForegroundColor Yellow
    Write-Host '  dotnet build -c Release -p:DalamudLibPath="C:\path\to\addon\Hooks\<version>"' -ForegroundColor Gray
    exit 1
}

$pick = $found | Sort-Object -Property Ver -Descending | Select-Object -First 1

Write-Host "Dalamud reference assemblies:" -ForegroundColor Green
Write-Host ("  " + $pick.Path) -ForegroundColor Gray
Write-Host ("  launcher root: " + $pick.Root) -ForegroundColor DarkGray
Write-Host ""

# ---------------------------------------------------------------
# 2. Build
# ---------------------------------------------------------------
Write-Host "Building (Release)..." -ForegroundColor Cyan
& dotnet build $proj.FullName -c Release "-p:DalamudLibPath=$($pick.Path)" --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Host ""
    Write-Host "Build failed." -ForegroundColor Red
    exit $LASTEXITCODE
}

# ---------------------------------------------------------------
# 3. Copy deployable files
# ---------------------------------------------------------------
if (-not (Test-Path -LiteralPath $outDir)) { New-Item -ItemType Directory -Force -Path $outDir | Out-Null }

$bin = Join-Path $PSScriptRoot 'bin\Release\net10.0-windows'
$files = @(
    'MogPlaylistHelper.dll',
    'MogPlaylistHelper.json',
    'MogPlaylistHelper.deps.json',
    'NAudio.Core.dll',
    'NAudio.Vorbis.dll',
    'NAudio.WinMM.dll',
    'NVorbis.dll'
)

foreach ($f in $files) {
    $src = Join-Path $bin $f
    if (Test-Path -LiteralPath $src) {
        Copy-Item -LiteralPath $src -Destination $outDir -Force
    } else {
        Write-Host ("Missing output file: " + $f) -ForegroundColor Yellow
    }
}

Write-Host ""
Write-Host "Done. Deployable files:" -ForegroundColor Green
Write-Host ("  " + $outDir) -ForegroundColor Gray
Get-ChildItem -LiteralPath $outDir -File | Where-Object { $files -contains $_.Name } | Sort-Object Name | ForEach-Object {
    Write-Host ("    {0,-32} {1,9}" -f $_.Name, $_.Length) -ForegroundColor DarkGray
}
Write-Host ""
Write-Host "In Dalamud: Dev Plugins -> Add -> point at MogPlaylistHelper.dll" -ForegroundColor Cyan
Write-Host ""
