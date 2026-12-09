# NONCOMPILED .NET-only source characterization, not an HTTP parity run.
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repository=Split-Path -Parent $PSScriptRoot
$results=Join-Path $repository ('BackendContractTests/TestResults/oidc-claim-sort-reference-'+[Guid]::NewGuid().ToString('N'))
Push-Location $repository
try {
    New-Item -ItemType Directory -Path $results -Force|Out-Null
    & rtk dotnet test BackendContractTests/BackendContractTests.csproj --filter 'TestCategory=OidcClaimSortReference' --results-directory $results --logger 'trx;LogFileName=reference.trx'
    if($LASTEXITCODE -ne 0){throw 'Supplemental claim sort characterization failed'}
    [xml]$trx=Get-Content -LiteralPath "$results/reference.trx"
    $counts=$trx.TestRun.ResultSummary.Counters
    if([int]$counts.total -ne 1 -or [int]$counts.executed -ne 1 -or [int]$counts.passed -ne 1){throw 'Expected exactly one successful .NET-only sort characterization'}
    Write-Output "Retained supplemental .NET-only evidence: $results"
} finally {Pop-Location}
