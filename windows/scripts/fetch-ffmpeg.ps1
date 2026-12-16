# Download stock FFmpeg binaries as the fallback engine (not kept in git).
# Releases can bundle a trimmed build from build-ffmpeg.sh; this is the native Windows alternative.
# Source: BtbN/FFmpeg-Builds (GPL build with x264, x265), pinned to a dated release with SHA-256 verification.
[CmdletBinding()]
param(
    [ValidateSet("x64", "arm64", "all")]
    [string]$Arch = "x64"
)

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.IO.Compression.FileSystem

$winRoot = Split-Path -Parent $PSScriptRoot
$tag = "autobuild-2026-09-30-13-08"
$build = "ffmpeg-n8.1.3-9-g29e619e767"

$entries = @(
    @{ Arch = "x64";   Platform = "win64";    Sha = "7b801cdd3a1a0bb54ae6f572187e68b4ed54f52086cfee133fab2180bfb429fa" }
    @{ Arch = "arm64"; Platform = "winarm64"; Sha = "061a770557c30bbf8e0b6ca3810288a60f72b85088378b84be03277746f34f17" }
)

if ($Arch -ne "all") {
    $entries = $entries | Where-Object { $_.Arch -eq $Arch }
}

foreach ($entry in $entries) {
    $targetDir = Join-Path $winRoot ("vendor\ffmpeg\" + $entry.Arch)
    $ffmpegPath = Join-Path $targetDir "ffmpeg.exe"
    $licensePath = Join-Path $targetDir "LICENSE.txt"

    if ((Test-Path $ffmpegPath) -and (Test-Path $licensePath)) {
        Write-Host "$($entry.Arch): already present at $ffmpegPath"
        continue
    }

    New-Item -ItemType Directory -Force -Path $targetDir | Out-Null
    $name = "$build-$($entry.Platform)-gpl-8.1"
    $url = "https://github.com/BtbN/FFmpeg-Builds/releases/download/$tag/$name.zip"
    $tmpZip = Join-Path ([System.IO.Path]::GetTempPath()) ("squeezebar-ffmpeg-" + [System.Guid]::NewGuid().ToString("N") + ".zip")

    try {
        Write-Host "Downloading $name.zip..."
        $prevProgress = $ProgressPreference
        $ProgressPreference = "SilentlyContinue"
        try {
            Invoke-WebRequest -Uri $url -OutFile $tmpZip -UseBasicParsing
        } finally {
            $ProgressPreference = $prevProgress
        }

        $actualSha = (Get-FileHash -Path $tmpZip -Algorithm SHA256).Hash.ToLowerInvariant()
        if ($actualSha -ne $entry.Sha) {
            throw "Checksum mismatch for $name.zip. Expected $($entry.Sha), got $actualSha"
        }

        $zip = [System.IO.Compression.ZipFile]::OpenRead($tmpZip)
        try {
            $wanted = @{
                "$name/bin/ffmpeg.exe" = $ffmpegPath
                "$name/LICENSE.txt"    = $licensePath
            }
            foreach ($kv in $wanted.GetEnumerator()) {
                $zipEntry = $zip.GetEntry($kv.Key)
                if ($null -eq $zipEntry) {
                    throw "Expected entry '$($kv.Key)' not found in $name.zip"
                }
                [System.IO.Compression.ZipFileExtensions]::ExtractToFile($zipEntry, $kv.Value, $true)
            }
        } finally {
            $zip.Dispose()
        }

        Get-Item $ffmpegPath, $licensePath | Select-Object Name, Length, FullName
    } finally {
        if (Test-Path $tmpZip) {
            Remove-Item $tmpZip -Force -ErrorAction SilentlyContinue
        }
    }
}
