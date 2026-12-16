# Native Windows publish script for SqueezeBar.
# Outputs a ready-to-run folder in windows/dist/SqueezeBar-<arch>/ (SqueezeBar.exe launcher + app/)
# and zips it to windows/dist/SqueezeBar-windows-<arch>.zip.
# Uses `dotnet build --self-contained` for the WinUI 3 app because `dotnet publish` drops compiled
# XAML (.xbf/.pri) for unpackaged WinUI apps.
[CmdletBinding()]
param(
    [ValidateSet("x64", "arm64")]
    [string]$Arch = $(if ($env:PROCESSOR_ARCHITECTURE -eq "ARM64") { "arm64" } else { "x64" }),
    [switch]$SkipZip
)

$ErrorActionPreference = "Stop"
$winRoot = Split-Path -Parent $PSScriptRoot

function Resolve-DotNet9 {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"),
        (Join-Path $env:USERPROFILE ".dotnet\dotnet.exe"),
        "dotnet"
    )
    foreach ($candidate in $candidates) {
        if ($candidate -ne "dotnet" -and -not (Test-Path $candidate)) { continue }
        try {
            $sdks = & $candidate --list-sdks 2>$null
            if ($LASTEXITCODE -eq 0 -and ($sdks | Where-Object { $_ -match '^9\.' })) {
                return $candidate
            }
        } catch {}
    }
    throw "No .NET 9 SDK found. Install .NET 9 SDK or run dotnet-install.ps1 -Channel 9.0."
}

$dotnet = Resolve-DotNet9
Write-Host "Using dotnet: $dotnet (arch: win-$Arch)"

Push-Location $winRoot
try {
    $ffmpegPath = Join-Path $winRoot ("vendor\ffmpeg\$Arch\ffmpeg.exe")
    if (-not (Test-Path $ffmpegPath)) {
        Write-Warning "FFmpeg not found at $ffmpegPath. Run .\scripts\fetch-ffmpeg.ps1 -Arch $Arch first to bundle FFmpeg fallback."
    }

    Get-Process SqueezeBar -ErrorAction SilentlyContinue | Stop-Process -Force

    Write-Host "`n=== Building SqueezeBar (Release, win-$Arch, self-contained) ==="
    & $dotnet build SqueezeBar -c Release -r "win-$Arch" --self-contained
    if ($LASTEXITCODE -ne 0) { throw "SqueezeBar build failed (exit $LASTEXITCODE)" }

    Write-Host "`n=== Publishing SqueezeBar.Launcher (Release, win-$Arch) ==="
    & $dotnet publish SqueezeBar.Launcher -c Release -r "win-$Arch"
    if ($LASTEXITCODE -ne 0) { throw "SqueezeBar.Launcher publish failed (exit $LASTEXITCODE)" }

    $distDir = Join-Path $winRoot ("dist\SqueezeBar-$Arch")
    $appDest = Join-Path $distDir "app"
    $appSrc = Join-Path $winRoot (".artifacts-win\bin\SqueezeBar\release_win-$Arch")
    $launcherSrc = Join-Path $winRoot (".artifacts-win\publish\SqueezeBar.Launcher\release_win-$Arch\SqueezeBar.exe")

    if (-not (Test-Path (Join-Path $appSrc "SqueezeBar.exe"))) {
        throw "Built app binary not found at $appSrc\SqueezeBar.exe"
    }
    if (-not (Test-Path $launcherSrc)) {
        throw "Published launcher not found at $launcherSrc"
    }

    if (Test-Path $distDir) {
        Remove-Item $distDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $appDest | Out-Null

    Write-Host "`n=== Mirroring app files (excluding PDB / ONNX / DirectML) ==="
    & robocopy $appSrc $appDest /MIR /XF *.pdb onnxruntime*.dll DirectML.dll /NFL /NDL /NJH /NJS /NP | Out-Null
    if ($LASTEXITCODE -ge 8) {
        throw "robocopy failed with exit code $LASTEXITCODE"
    }

    Copy-Item $launcherSrc (Join-Path $distDir "SqueezeBar.exe") -Force

    if (-not $SkipZip) {
        $zipPath = Join-Path $winRoot ("dist\SqueezeBar-windows-$Arch.zip")
        if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
        Write-Host "`n=== Creating $zipPath ==="
        & tar -a -c -f $zipPath -C $distDir .
        if ($LASTEXITCODE -ne 0) { throw "tar zip creation failed (exit $LASTEXITCODE)" }
        Get-Item $zipPath | Select-Object FullName, Length, LastWriteTime
    }

    Get-Item (Join-Path $distDir "SqueezeBar.exe"), (Join-Path $appDest "SqueezeBar.exe") |
        Select-Object FullName, Length, LastWriteTime
} finally {
    Pop-Location
}
