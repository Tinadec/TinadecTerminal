<#
.SYNOPSIS
    Layered build & publish script for TinadecTerminal (`tinadec`).
.DESCRIPTION
    Builds or publishes the unified .NET 11 TinadecTerminal project under either:
      - Profile 'hand' (Layer 0: minimal Hand/Bridge node, zero LLM key, excludes TUI/Core)
      - Profile 'full' (Layer 1: additive Full profile with interactive TUI, headless Core & ProviderProxy)
.EXAMPLE
    pwsh -File scripts/build-layered.ps1 -Profile hand
    pwsh -File scripts/build-layered.ps1 -Profile full -Publish -Runtime win-x64 -SelfContained
#>
[CmdletBinding()]
param(
    [ValidateSet('hand', 'full')]
    [string]$Profile = 'full',

    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [string]$Runtime = '',
    [switch]$Publish,
    [switch]$SelfContained,
    [switch]$PublishAot,
    [string]$OutputDir = ''
)

$ErrorActionPreference = 'Stop'

# Sanitize machine environment variables known to break child dotnet builds on Windows
foreach ($name in @('Version', 'Ice-Version')) {
    if (Test-Path -LiteralPath "Env:$name") {
        Remove-Item -LiteralPath "Env:$name"
    }
}

$RepoRoot = Split-Path -Parent $PSScriptRoot
$ProjectPath = Join-Path $RepoRoot 'src\TinadecTerminal\TinadecTerminal.csproj'

if (-not $OutputDir) {
    $OutputDir = Join-Path $RepoRoot "artifacts\tinadec-$Profile"
}

Write-Host "[TinadecTerminal] Profile=$Profile Configuration=$Configuration Publish=$($Publish.IsPresent)" -ForegroundColor Cyan

$dotnetArgs = @()
if ($Publish) {
    $dotnetArgs += 'publish', $ProjectPath, '-c', $Configuration, "-p:TinadecProfile=$Profile", '-o', $OutputDir
    if ($Runtime) {
        $dotnetArgs += '-r', $Runtime
    }
    if ($SelfContained) {
        $dotnetArgs += '--self-contained', 'true', '-p:PublishSingleFile=true'
    } else {
        $dotnetArgs += '--self-contained', 'false'
    }
    if ($PublishAot) {
        $dotnetArgs += '-p:PublishAot=true'
    }
} else {
    $dotnetArgs += 'build', $ProjectPath, '-c', $Configuration, "-p:TinadecProfile=$Profile"
}

Write-Host "[TinadecTerminal] Running: dotnet $($dotnetArgs -join ' ')" -ForegroundColor Gray
& dotnet @dotnetArgs
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

Write-Host "[TinadecTerminal] Layered build ($Profile) succeeded." -ForegroundColor Green
if ($Publish) {
    Write-Host "[TinadecTerminal] Artifacts written to: $OutputDir" -ForegroundColor Green
}
