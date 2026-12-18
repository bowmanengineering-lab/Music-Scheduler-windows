# Render every page of the desktop app against a COPY of a database, save PNGs and a report,
# and generate one far-future day with the scheduler. Exit code 0 = pass.
#   .\scripts\smoke.ps1 -Db C:\path\to\musicdirector.db [-Out C:\temp\md-smoke]
param(
    [Parameter(Mandatory = $true)][string]$Db,
    [string]$Out = (Join-Path $env:TEMP "md-smoke")
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
dotnet build (Join-Path $root "src\MusicDirector.App\MusicDirector.App.csproj") -v q --nologo | Out-Null
New-Item -ItemType Directory -Force $Out | Out-Null
$copy = Join-Path $Out "smoke.db"
Copy-Item $Db $copy -Force
$exe = Join-Path $root "src\MusicDirector.App\bin\Debug\net10.0\MusicDirector.exe"
$p = Start-Process -FilePath $exe -ArgumentList @("--smoke", $copy, (Join-Path $Out "shots")) -PassThru -Wait
Get-Content (Join-Path $Out "shots\report.txt")
exit $p.ExitCode
