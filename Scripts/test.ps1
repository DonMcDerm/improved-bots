#Requires -Version 7.0
param(
    [string]$Filter
)

$ErrorActionPreference = "Stop"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$env:DOTNET_NOLOGO = "1"

Push-Location (Join-Path $PSScriptRoot "..")
try {
    $testArgs = @("test", "Tests\ImprovedBots.Tests.csproj", "--nologo", "-v", "quiet", "--logger", "console;verbosity=minimal")
    if ($Filter) {
        $testArgs += @("--filter", $Filter)
    }

    dotnet @testArgs
    exit $LASTEXITCODE
} finally {
    Pop-Location
}
