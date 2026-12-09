# NONCOMPILED candidate; intended scripts/ location. No coverage or HTTP.
#Requires -Version 7.0
param()
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repository=Split-Path -Parent $PSScriptRoot
$run=[Guid]::NewGuid().ToString('N')
$results=Join-Path $repository "BackendContractTests/TestResults/web-startup-cache-diagnostic-$run"
$names=@('projectId','AppSetting__projectId','AppSetting:projectId','openIdcUrl','PassiUrl','ClientId','ClientSecret','IdentityUrlBase','PublicUrlBase','SmartHomeApiBaseUrl','NewsMcpClientIds','NewsAdminEmails','ASPNETCORE_URLS','DOTNET_URLS','ASPNETCORE_ENVIRONMENT','DOTNET_ENVIRONMENT','GOOGLE_APPLICATION_CREDENTIALS','GOOGLE_CLOUD_PROJECT','GCLOUD_PROJECT')
$names+=@(Get-ChildItem Env:|Where-Object {$_.Name -like 'PASSI_*' -or $_.Name -like 'AppSetting__*' -or $_.Name -like 'ConnectionStrings__*'}|Select-Object -ExpandProperty Name)
$names=@($names|Sort-Object -Unique)
$saved=@{};foreach($name in $names){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
Push-Location $repository
try {
 foreach($name in $names){[Environment]::SetEnvironmentVariable($name,[System.Management.Automation.Language.NullString]::Value)}
 New-Item -ItemType Directory -Path $results -Force|Out-Null
 # Register descriptors only: no collector, container, web host, Rust, or HTTP.
 & rtk dotnet test BackendContractTests/BackendContractTests.csproj --filter 'TestCategory=WebStartupCacheDiagnostic' --results-directory $results --logger 'trx;LogFileName=diagnostic.trx'
 $exit=$LASTEXITCODE
 if($exit -ne 0){throw "Diagnostic failed ($exit); inspect retained exception, do not infer missing cache from an unrelated failure: $results"}
 [xml]$trx=Get-Content -LiteralPath "$results/diagnostic.trx"
 $c=$trx.TestRun.ResultSummary.Counters
 if([int]$c.total -ne 1 -or [int]$c.executed -ne 1 -or [int]$c.passed -ne 1){throw 'Expected exactly one completed diagnostic'}
 if($trx.TestRun.Results.UnitTestResult.testName -cne 'ObserveActualStartupDistributedCacheRegistration'){throw 'Unexpected diagnostic selected'}
 [ordered]@{scope='Actual Startup descriptor/resolution observation; not HTTP parity or coverage';trx="$results/diagnostic.trx";sha256=(Get-FileHash "$results/diagnostic.trx" -Algorithm SHA256).Hash}|ConvertTo-Json|Set-Content "$results/diagnostic-evidence.json"
 Write-Output "Retained cache prerequisite evidence: $results"
} finally {
 foreach($name in $names){[Environment]::SetEnvironmentVariable($name,$(if($null -eq $saved[$name]){[System.Management.Automation.Language.NullString]::Value}else{$saved[$name]}))}
 Pop-Location
}
