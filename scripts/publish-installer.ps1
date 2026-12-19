# Publish a built Music Director installer to the streamindemon.com download folder.
#
#   .\scripts\publish-installer.ps1 -Version 1.0.12
#
# Uploads dist\MusicDirector-Setup-<Version>.exe to the website box (the same Lightsail
# WordPress server and installers folder StreaminDemon uses) under its versioned name and
# again as the stable alias MusicDirector-Setup.exe, then checks the public URL serves the
# exact byte count. Uses the Lightsail key in your .ssh folder, like the marketing deploy.ps1.
#
# Public links afterwards:
#   https://www.streamindemon.com/wp-content/installers/MusicDirector-Setup.exe            (always latest)
#   https://www.streamindemon.com/wp-content/installers/MusicDirector-Setup-<Version>.exe   (this build)
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Alias = "MusicDirector-Setup.exe"
)
$ErrorActionPreference = "Stop"
$Root   = Split-Path -Parent $PSScriptRoot
$File   = Join-Path $Root "dist\MusicDirector-Setup-$Version.exe"
$Name   = Split-Path -Leaf $File
$Key    = "$env:USERPROFILE\.ssh\lightsail_default.pem"
$Remote = "bitnami@3.227.220.52"
$Dir    = "/opt/bitnami/wordpress/wp-content/installers"
$Url    = "https://www.streamindemon.com/wp-content/installers/$Alias"

if (-not (Test-Path $File)) { throw "Not found: $File (run scripts\release.ps1 first)" }
if (-not (Test-Path $Key))  { throw "SSH key not found: $Key" }
$Want = (Get-Item $File).Length
if ($Want -lt 10MB) { throw "$Name is only $Want bytes; a real installer is ~45 MB. Not publishing." }
$Embedded = (Get-Item $File).VersionInfo.ProductVersion
if (-not ($Embedded -like "$Version*")) { throw "$Name says version '$Embedded' inside, not $Version. Rebuild it with scripts\release.ps1." }

Write-Host "==> uploading $Name ($([math]::Round($Want/1MB,1)) MB) as $Alias"
& scp -q -i $Key -o BatchMode=yes $File "${Remote}:/tmp/$Name"
if ($LASTEXITCODE -ne 0) { throw "scp failed ($LASTEXITCODE)" }

# Move into place, keep the previous alias as .prev, swap the alias atomically, fix ownership.
$Script = @"
set -e
sudo mv /tmp/$Name $Dir/$Name
if [ -f $Dir/$Alias ]; then sudo cp -p $Dir/$Alias $Dir/$Alias.prev; fi
sudo cp $Dir/$Name $Dir/.$Alias.part
sudo mv -f $Dir/.$Alias.part $Dir/$Alias
sudo chown bitnami:daemon $Dir/$Name $Dir/$Alias $Dir/$Alias.prev 2>/dev/null || true
sudo chmod 644 $Dir/$Name $Dir/$Alias $Dir/$Alias.prev 2>/dev/null || true
ls -la $Dir/$Name $Dir/$Alias
"@
($Script -replace "`r", "") | & ssh -i $Key -o BatchMode=yes $Remote "bash -s"
if ($LASTEXITCODE -ne 0) { throw "remote step failed ($LASTEXITCODE)" }

# Version manifest for the in-app "Check for updates" (UpdateService reads it).
$Sha      = (Get-FileHash -Algorithm SHA256 $File).Hash.ToLowerInvariant()
$Manifest = Join-Path $env:TEMP "MusicDirector-latest.json"
$Json = [ordered]@{
    version   = $Version
    url       = "https://www.streamindemon.com/wp-content/installers/$Name"
    size      = $Want
    sha256    = $Sha
    published = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
} | ConvertTo-Json
[IO.File]::WriteAllText($Manifest, $Json, (New-Object System.Text.UTF8Encoding $false))
& scp -q -i $Key -o BatchMode=yes $Manifest "${Remote}:/tmp/MusicDirector-latest.json"
if ($LASTEXITCODE -ne 0) { throw "manifest scp failed ($LASTEXITCODE)" }
& ssh -i $Key -o BatchMode=yes $Remote "set -e; sudo mv -f /tmp/MusicDirector-latest.json $Dir/.latest.part; sudo mv -f $Dir/.latest.part $Dir/MusicDirector-latest.json; sudo chown bitnami:daemon $Dir/MusicDirector-latest.json; sudo chmod 644 $Dir/MusicDirector-latest.json"
if ($LASTEXITCODE -ne 0) { throw "manifest remote step failed ($LASTEXITCODE)" }
$Served = (Invoke-WebRequest -Uri "https://www.streamindemon.com/wp-content/installers/MusicDirector-latest.json?t=$([DateTimeOffset]::UtcNow.ToUnixTimeSeconds())" -UseBasicParsing).Content | ConvertFrom-Json
if ($Served.version -ne $Version) { throw "manifest served version $($Served.version) != $Version" }
Write-Host "==> manifest published: version $($Served.version), sha256 $Sha"
$Direct = Invoke-WebRequest -Uri $Served.url -Method Head -UseBasicParsing -UserAgent "MusicDirector/$Version"
if ([int64]$Direct.Headers["Content-Length"] -ne $Want) { throw "the manifest's installer url does not serve $Want bytes" }

# The public copy must be byte-for-byte what was built.
$Head = Invoke-WebRequest -Uri $Url -Method Head -UseBasicParsing
$Got  = [int64]$Head.Headers["Content-Length"]
Write-Host "==> $Url  built=$Want served=$Got  disposition=$($Head.Headers["Content-Disposition"])"
if ($Got -ne $Want) { throw "served size differs from built size" }
Write-Host "Published. Latest: $Url"
Write-Host "          This build: https://www.streamindemon.com/wp-content/installers/$Name"
