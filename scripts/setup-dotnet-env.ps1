# Clears Version / Ice-Version environment variables on Windows before invoking dotnet.
# Usage: pwsh -NoProfile -ExecutionPolicy Bypass -File scripts/setup-dotnet-env.ps1 <dotnet args...>

$ErrorActionPreference = 'Stop'

foreach ($name in @('Version', 'Ice-Version')) {
    $envPath = "Env:$name"
    if (Test-Path -LiteralPath $envPath) {
        Remove-Item -LiteralPath $envPath
    }
}

if (-not $args -or $args.Count -eq 0) {
    Write-Error "No dotnet arguments provided. Usage: setup-dotnet-env.ps1 <dotnet args...>"
    exit 1
}

& dotnet @args
exit $LASTEXITCODE
