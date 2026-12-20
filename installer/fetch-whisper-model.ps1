# Run by the installer: puts the Whisper speech model (used for intro detection) in the app's model folder.
#  - first install: downloads it
#  - later installs: asks Hugging Face for the published SHA-256 of the file; if the file here has the same one, nothing is downloaded;
#    a different one (a newer model) or a damaged file is downloaded again
#  - offline, or the site not answering: whatever is there stays; the program also downloads the model the first time it needs it
# Never fails the install: errors only end this script (exit 1).
param(
    [Parameter(Mandatory = $true)][string]$Dir,
    [string]$Name = "ggml-base.bin"
)
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"
try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $url = "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/$Name"
    New-Item -ItemType Directory -Force -Path $Dir | Out-Null
    $target = Join-Path $Dir $Name
    $part = "$target.part"

    # the published hash of the file: Hugging Face sends it on the first answer, before the redirect to the download server
    $remote = $null
    try {
        $req = [Net.HttpWebRequest]::Create($url)
        $req.Method = "HEAD"; $req.AllowAutoRedirect = $false; $req.Timeout = 15000
        $resp = $req.GetResponse()
        $tag = $resp.Headers["X-Linked-ETag"]
        if ($tag) { $remote = $tag.Trim('"').ToLowerInvariant() }
        $resp.Close()
    } catch { }

    if (Test-Path $target) {
        if (-not $remote) { exit 0 }                                   # cannot ask: keep what is there
        $local = (Get-FileHash -Algorithm SHA256 -Path $target).Hash.ToLowerInvariant()
        if ($local -eq $remote) { exit 0 }                             # already the current model
    }

    if (Test-Path $part) { Remove-Item -Force $part }
    $wc = New-Object Net.WebClient
    $wc.DownloadFile($url, $part)
    $got = (Get-FileHash -Algorithm SHA256 -Path $part).Hash.ToLowerInvariant()
    if ($remote -and $got -ne $remote) { Remove-Item -Force $part; exit 1 }   # damaged download: never installed
    Move-Item -Force -Path $part -Destination $target
    exit 0
} catch {
    if ($part -and (Test-Path $part)) { Remove-Item -Force $part -ErrorAction SilentlyContinue }
    exit 1
}
