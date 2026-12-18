# Publish the app self-contained for 64-bit Windows and build the Inno Setup installer.
#   .\scripts\build-installer.ps1 [-Version 1.0.0]
# Output: dist\MusicDirector-Setup-<version>.exe
param([string]$Version = "1.0.0")
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$publish = Join-Path $root "dist\publish"
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
dotnet publish (Join-Path $root "src\MusicDirector.App\MusicDirector.App.csproj") -c Release -r win-x64 --self-contained true `
    -p:Version=$Version -p:PublishReadyToRun=false -p:DebugType=none -o $publish --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "publish failed" }
$iscc = @(
    (Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe"),
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "Inno Setup 6 (ISCC.exe) not found" }
& $iscc "/DMyAppVersion=$Version" (Join-Path $root "installer\installer.iss")
if ($LASTEXITCODE -ne 0) { throw "ISCC failed" }
Get-ChildItem (Join-Path $root "dist\MusicDirector-Setup-$Version.exe") | Select-Object FullName, Length
