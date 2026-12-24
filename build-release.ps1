param(
    [string]$Version = "1.2.0",
    [switch]$SelfContained
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

Write-Host "==> 1. Building Release..." -ForegroundColor Cyan
dotnet build SnapCraft.csproj -c Release

Write-Host "==> 2. Running automated self-test..." -ForegroundColor Cyan
$report = Join-Path $env:TEMP "snapcraft_selftest.txt"
$p = Start-Process -FilePath ".\bin\Release\net8.0-windows10.0.19041.0\SnapCraft.exe" -ArgumentList "--self-test", $report -Wait -PassThru
Get-Content $report
if ($p.ExitCode -ne 0) {
    throw "Self-test failed with exit code $($p.ExitCode)."
}

Write-Host "==> 3. Publishing single-file portable executable (SelfContained=$($SelfContained.IsPresent))..." -ForegroundColor Cyan
$scFlag = if ($SelfContained) { "true" } else { "false" }
if (Test-Path ".\publish") { Remove-Item -Recurse -Force ".\publish" }
New-Item -ItemType Directory -Force -Path ".\dist" | Out-Null

dotnet publish SnapCraft.csproj -c Release -r win-x64 `
    --self-contained $scFlag `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:Version=$Version `
    -o ".\publish"

$portableSuffix = if ($SelfContained) { "Standalone" } else { "Portable" }
$portableOut = ".\dist\SnapCraft-$portableSuffix-x64-$Version.exe"
Copy-Item ".\publish\SnapCraft.exe" $portableOut -Force
Write-Host "Portable EXE created: $portableOut" -ForegroundColor Green

Write-Host "==> 4. Building Inno Setup installer (if ISCC.exe is installed)..." -ForegroundColor Cyan
$isccCandidates = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles}\Inno Setup 6\ISCC.exe",
    "${env:LocalAppData}\Programs\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if ($iscc) {
    & $iscc "/DMyAppVersion=$Version" "/DPublishDir=..\publish" ".\installer\SnapCraft.iss"
    Write-Host "Installer created in .\dist\" -ForegroundColor Green
} else {
    Write-Host "Inno Setup 6 (ISCC.exe) not found. Install Inno Setup 6 to compile installer\SnapCraft.iss." -ForegroundColor Yellow
}
