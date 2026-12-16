param(
    [string]$Configuration = "Release",
    [string]$Version = "1.0.0"
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $repoRoot "src\LastEvilOptimizer\LastEvilOptimizer.csproj"
$binDir = Join-Path $repoRoot "src\LastEvilOptimizer\bin\$Configuration"
$distRoot = Join-Path $repoRoot "dist"
$workshopRoot = Join-Path $distRoot "workshop"
$modFolder = Join-Path $workshopRoot "LastEvilOptimizer"
$zipPath = Join-Path $distRoot "LastEvilOptimizer-v$Version.zip"

Write-Host "Building $proj ($Configuration)..."
dotnet build $proj -c $Configuration -v minimal
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed." }

Write-Host "Running Harmony & metadata verification..."
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "verify-mod.ps1") -ModDll (Join-Path $binDir "LastEvilOptimizer.dll")
if ($LASTEXITCODE -ne 0) { throw "Verification failed." }

if (Test-Path $workshopRoot) { Remove-Item -Recurse -Force $workshopRoot }
New-Item -ItemType Directory -Force -Path $modFolder | Out-Null

Copy-Item (Join-Path $binDir "LastEvilOptimizer.dll") $modFolder
Copy-Item (Join-Path $repoRoot "src\LastEvilOptimizer\Info.json") $modFolder

if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
Compress-Archive -Path $modFolder -DestinationPath $zipPath -CompressionLevel Optimal

Write-Host ""
Write-Host "Packaging complete:"
Write-Host "  Steam Workshop contentfolder: $workshopRoot"
Write-Host "  UMM mod folder:               $modFolder"
Write-Host "  GitHub Release / UMM zip:     $zipPath"
