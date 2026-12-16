# Native Windows build & test script for SqueezeBar.
[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    [ValidateSet("x64", "arm64")]
    [string]$Arch = $(if ($env:PROCESSOR_ARCHITECTURE -eq "ARM64") { "arm64" } else { "x64" }),
    [switch]$SkipTests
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
Write-Host "Using dotnet: $dotnet"

Push-Location $winRoot
try {
    if (-not $SkipTests) {
        Write-Host "`n=== Running SqueezeBar.Core.Tests ==="
        & $dotnet test SqueezeBar.Core.Tests -c $Configuration
        if ($LASTEXITCODE -ne 0) { throw "SqueezeBar.Core.Tests failed (exit $LASTEXITCODE)" }

        Write-Host "`n=== Running SqueezeBar.Media.Tests ==="
        & $dotnet test SqueezeBar.Media.Tests -c $Configuration
        if ($LASTEXITCODE -ne 0) { throw "SqueezeBar.Media.Tests failed (exit $LASTEXITCODE)" }
    }

    Write-Host "`n=== Building SqueezeBar ($Configuration, win-$Arch) ==="
    & $dotnet build SqueezeBar -c $Configuration -r "win-$Arch" --self-contained
    if ($LASTEXITCODE -ne 0) { throw "SqueezeBar build failed (exit $LASTEXITCODE)" }

    Write-Host "`n=== Building SqueezeBar.Launcher ($Configuration, win-$Arch) ==="
    & $dotnet build SqueezeBar.Launcher -c $Configuration -r "win-$Arch"
    if ($LASTEXITCODE -ne 0) { throw "SqueezeBar.Launcher build failed (exit $LASTEXITCODE)" }

    Write-Host "`nBuild succeeded."
} finally {
    Pop-Location
}
