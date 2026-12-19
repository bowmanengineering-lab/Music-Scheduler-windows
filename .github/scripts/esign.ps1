# Code-signs files with the SSL.com eSigner certificate (the Bowman Engineering certificate StreamInDemon and LoginMyPC use), through
# SSL.com's CodeSignTool, then verifies each signature with signtool.
#   esign.ps1 <file> [<file> ...]
# Credentials come from the ESIGNER_USERNAME, ESIGNER_PASSWORD, ESIGNER_CREDENTIAL_ID and
# ESIGNER_TOTP_SECRET environment variables (repository secrets). Without them the files are left
# unsigned with a warning, so builds keep working; with them, any failure fails the build. Each
# file signed uses one signing from the eSigner plan.
param([Parameter(Mandatory, ValueFromRemainingArguments)] [string[]] $Files)

$ErrorActionPreference = 'Stop'
$names = 'ESIGNER_USERNAME', 'ESIGNER_PASSWORD', 'ESIGNER_CREDENTIAL_ID', 'ESIGNER_TOTP_SECRET'
$missing = $names | Where-Object { -not [Environment]::GetEnvironmentVariable($_) }
if ($missing) {
  Write-Host "::warning::Not code-signing ($($missing -join ', ') not set): $($Files -join ', ')"
  exit 0
}

# Pinned, and checked against the file this pipeline first used (SSL.com publishes no checksum):
# the tool receives the signing credentials. Bump both together when SSL.com publishes a release.
$version = 'v1.3.2'
$sha256 = '4afc32e8b7f79bbe1de7e4e7049aaad4e0f754357613b9bbec0e3052f06fd36b'
# Always a fresh folder: never a copy something else in the job may have left behind.
$dir = Join-Path $env:RUNNER_TEMP ('codesigntool-' + [guid]::NewGuid())
$zip = "$dir.zip"
Invoke-WebRequest "https://github.com/SSLcom/CodeSignTool/releases/download/$version/CodeSignTool-$version-windows.zip" -OutFile $zip
$got = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
if ($got -ne $sha256) { throw "CodeSignTool $version checksum mismatch: $got" }
Expand-Archive $zip -DestinationPath $dir -Force
$bat = Get-ChildItem $dir -Recurse -Filter CodeSignTool.bat | Select-Object -First 1
if (-not $bat) { throw 'CodeSignTool.bat not found' }
$signtool = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin\*\x64\signtool.exe' |
  Sort-Object FullName -Descending | Select-Object -First 1

foreach ($file in $Files) {
  $path = (Resolve-Path $file).Path
  Write-Host "Signing $path"
  # CodeSignTool.bat finds its jar by relative path, so it runs from its own folder.
  Push-Location $bat.Directory.FullName
  try {
    & .\CodeSignTool.bat sign "-username=$env:ESIGNER_USERNAME" "-password=$env:ESIGNER_PASSWORD" `
      "-credential_id=$env:ESIGNER_CREDENTIAL_ID" "-totp_secret=$env:ESIGNER_TOTP_SECRET" `
      "-input_file_path=$path" -override
    $rc = $LASTEXITCODE
  } finally { Pop-Location }
  if ($rc -ne 0) { throw "CodeSignTool failed on $path (exit $rc)" }
  & $signtool.FullName verify /pa $path
  if ($LASTEXITCODE -ne 0) { throw "Signature verification failed on $path" }
}
Write-Host "Signed and verified: $($Files -join ', ')"
