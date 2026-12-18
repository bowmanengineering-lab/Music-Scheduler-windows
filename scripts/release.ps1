# Release: bump the version, build the installer, commit the bump and push master.
# Every push to master goes through this script so each push has a matching, newer installer.
#   .\scripts\release.ps1            -> patch bump (1.0.0 -> 1.0.1)
#   .\scripts\release.ps1 -Minor     -> 1.0.3 -> 1.1.0
#   .\scripts\release.ps1 -Major     -> 1.4.2 -> 2.0.0
#   .\scripts\release.ps1 -NoPush    -> build only, leave the push to you
param([switch]$Minor, [switch]$Major, [switch]$NoPush)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
Set-Location $root
if (git status --porcelain) { throw "Working tree has uncommitted changes; commit them first." }
$branch = (git rev-parse --abbrev-ref HEAD).Trim()
if ($branch -ne "master") { throw "Release from master (current: $branch)." }

$csproj = Join-Path $root "src\MusicDirector.App\MusicDirector.App.csproj"
$xml = Get-Content $csproj -Raw
if ($xml -notmatch "<Version>(\d+)\.(\d+)\.(\d+)</Version>") { throw "No <Version>x.y.z</Version> in the csproj" }
$maj = [int]$Matches[1]; $min = [int]$Matches[2]; $pat = [int]$Matches[3]
if ($Major) { $maj++; $min = 0; $pat = 0 } elseif ($Minor) { $min++; $pat = 0 } else { $pat++ }
$version = "$maj.$min.$pat"
$xml = $xml -replace "<Version>\d+\.\d+\.\d+</Version>", "<Version>$version</Version>"
[IO.File]::WriteAllText($csproj, $xml)

& (Join-Path $PSScriptRoot "build-installer.ps1") -Version $version
if ($LASTEXITCODE -ne 0) { throw "installer build failed" }
$setup = Join-Path $root "dist\MusicDirector-Setup-$version.exe"
if (-not (Test-Path $setup)) { throw "installer missing: $setup" }

git add $csproj
git -c core.autocrlf=false commit -q -m "Version $version"
if (-not $NoPush) { git push -q origin master }
"Released $version -> $setup"
