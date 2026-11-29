# SPDX-License-Identifier: GPL-3.0-or-later
param(
    [string]$DkgHome = ""
)

$ErrorActionPreference = "Stop"

if ($DkgHome) {
    $env:AXIOM_DKG_HOME = $DkgHome
}

$env:AXIOM_DKG_LIVE_TEST = "1"
$dotnet = if (Get-Command dotnet -ErrorAction SilentlyContinue) { "dotnet" } else { "C:\Users\llm\.dotnet\dotnet.exe" }

& $dotnet test "tests/Axiom.Presentation.Tests/Axiom.Presentation.Tests.csproj" `
    -c Release -p:RestoreLockedMode=true `
    --filter "FullyQualifiedName~DkgMemoryLiveIntegrationTests"
