#Requires -Version 7.0
# STAGED ONLY. The Rust smartHomeBff config adapter does not exist by virtue of
# this runner. Integrator must implement/review it before acknowledging readiness.
param([switch]$ReferenceOnly, [string]$PostgresImage='postgres:15.5')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
# This file belongs in scripts/ when integrated, not its staging directory.
$repository=Split-Path -Parent $PSScriptRoot
$run=[Guid]::NewGuid().ToString('N')
$container="passi-news-contract-$run"
$database="passi_news_contract_$run"
$results=Join-Path $repository "BackendContractTests/TestResults/smarthome-bff-parity-$run"
$category='TestCategory=SmartHomeBffHttp'
# Snapshot and clear every inherited Passi runtime opt-in, including future ones,
# and the production AppSetting names read by this typed client. Process-local;
# never change machine/user environment or global trust.
$names=@(@('SmartHomeApiBaseUrl','PublicUrlBase','IdentityUrlBase','openIdcUrl','PassiUrl',
 'PASSI_CONTRACT_NEWS_CONFIG','PASSI_CONTRACT_NEWS_RUN_ID','PASSI_CONTRACT_NEWS_POSTGRES_URL',
 'PASSI_CONTRACT_HTTP_BASE_URL','PASSI_RUST_LISTEN') +
 @(Get-ChildItem Env: | Where-Object {$_.Name -like 'PASSI_*'} | ForEach-Object {$_.Name}) | Sort-Object -Unique)
$saved=@{};foreach($name in $names){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$started=$false;$rust=$null
function Invoke-Checked([string[]]$Arguments){& rtk @Arguments;if($LASTEXITCODE -ne 0){throw "SmartHome BFF command failed ($LASTEXITCODE)"}}
function Counters([string]$target){
 [xml]$trx=Get-Content -LiteralPath "$results/$target/$target.trx"
 $count=$trx.TestRun.ResultSummary.Counters
 if([int]$count.executed -eq 0 -or [int]$count.total -ne [int]$count.executed -or [int]$count.passed -ne [int]$count.executed){throw "$target SmartHome BFF suite failed or skipped cases"}
 Write-Host "$target SmartHome BFF cases: $($count.passed) passed"
 return @($trx.TestRun.Results.UnitTestResult|ForEach-Object {$_.testName}|Sort-Object)
}
function Assert-FrozenConfig {
 if((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -cne $configHash){throw 'Measured fixture changed frozen configuration'}
 $current=Get-Content -LiteralPath $config -Raw|ConvertFrom-Json
 if($current.baselineSnapshot -cne $baselineSnapshot){throw 'Measured fixture changed frozen SQL baseline'}
}
function Assert-ReceiptJournal([string[]]$prior){
 $created=@(Get-ChildItem -LiteralPath $results -Filter 'smarthome-bff-receipts-*.jsonl' | Where-Object {$_.FullName -notin $prior})
 if($created.Count -ne 1 -or $created[0].Length -eq 0){throw 'Expected one nonempty append-only SmartHome receipt journal for this target'}
 # Preserve raw journal; parse each line only to catch truncated/invalid evidence.
 foreach($line in Get-Content -LiteralPath $created[0].FullName){$null=$line|ConvertFrom-Json}
}
Push-Location $repository
try {
 foreach($name in $names){[Environment]::SetEnvironmentVariable($name,[System.Management.Automation.Language.NullString]::Value)}
 New-Item -ItemType Directory -Path $results -Force|Out-Null
 $password=[Guid]::NewGuid().ToString('N')
 Invoke-Checked @('docker','run','-d','--name',$container,'--label','passi.purpose=smarthome-bff-contract-tests',
  '-p','127.0.0.1::5432','-e','POSTGRES_USER=passi_contract','-e',"POSTGRES_PASSWORD=$password",'-e',"POSTGRES_DB=$database",$PostgresImage)
 $started=$true
 $binding=(& rtk docker port $container 5432/tcp|Out-String).Trim()
 if($LASTEXITCODE -ne 0 -or $binding -notmatch '^127\.0\.0\.1:(\d+)$'){throw 'Cannot determine isolated News PostgreSQL port'}
 $port=[int]$Matches[1]
 if($port -le 1024 -or $port -eq 5432){throw 'Unsafe News PostgreSQL port'}
 $ready=$false
 for($i=0;$i -lt 60;$i++){
  & rtk docker exec $container pg_isready -U passi_contract -d $database 2>$null|Out-Null
  if($LASTEXITCODE -eq 0){$ready=$true;break};Start-Sleep -Milliseconds 500
 }
 if(!$ready){throw 'News PostgreSQL did not become ready'}
 $config=Join-Path $results 'synthetic-news.json'
 $url="postgresql://passi_contract:${password}@127.0.0.1:$port/$database"
 [ordered]@{run=$run;postgresUrl=$url;container=$container;publicBaseMode='configured';publicUrlBase='https://news.example.test///';identityUrlBase='https://identity.example.test'}|
  ConvertTo-Json|Set-Content -LiteralPath $config
 $env:PASSI_CONTRACT_NEWS_CONFIG=$config
 $env:PASSI_CONTRACT_NEWS_RUN_ID=$run
 $env:PASSI_CONTRACT_NEWS_POSTGRES_URL=$url
 # Real schema/seed, DataProtection key and saved cookies/TLS are prepared outside
 # coverage. No historic destructive migrations; no external Identity service.
 Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--filter','TestCategory=NewsPreparation','--results-directory',"$results/prepare",'--logger','trx;LogFileName=prepare.trx')
 $null=Counters 'prepare'
 Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--no-build','--filter','TestCategory=NewsContextPreparation','--results-directory',"$results/context-prepare",'--logger','trx;LogFileName=context-prepare.trx')
 $null=Counters 'context-prepare'
 Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--no-build','--filter','TestCategory=SmartHomeBffPreparation','--results-directory',"$results/bff-prepare",'--logger','trx;LogFileName=bff-prepare.trx')
 $null=Counters 'bff-prepare'
 $prepared=Get-Content -LiteralPath $config -Raw|ConvertFrom-Json
 $owned=[Uri]$prepared.smartHomeBff.upstreamUrl
 if($owned.Scheme -cne 'https' -or $owned.Host -cne '127.0.0.1' -or $owned.Port -le 1024 -or
  $owned.AbsolutePath -cne '/passiapi///' -or $owned.UserInfo -ne '' -or $owned.Query -ne '' -or $owned.Fragment -ne ''){throw 'Invalid prepared owned HTTPS dependency'}
 $baselineSnapshot=$prepared.baselineSnapshot
 if([string]::IsNullOrWhiteSpace($baselineSnapshot)){throw 'Missing prepared SQL baseline'}
 $configHash=(Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
 [ordered]@{configurationSha256=$configHash;category=$category;run=$run;upstream=$owned.AbsoluteUri;preparationExcluded=$true}|
  ConvertTo-Json|Set-Content -LiteralPath "$results/frozen-inputs.json"
 $journals=@(Get-ChildItem -LiteralPath $results -Filter 'smarthome-bff-receipts-*.jsonl'|ForEach-Object {$_.FullName})
 Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--no-build','--filter',$category,
  '--collect','XPlat Code Coverage','--settings','backend-contracts/core-runtime-api-coverage.runsettings','--results-directory',"$results/dotnet",'--logger','trx;LogFileName=dotnet.trx')
 $referenceNames=Counters 'dotnet'
 Assert-FrozenConfig
 Assert-ReceiptJournal $journals
 $reports=@(Get-ChildItem -LiteralPath "$results/dotnet" -Filter coverage.cobertura.xml -Recurse|Group-Object {(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash}|ForEach-Object {$_.Group[0]})
 if($reports.Count -ne 1){throw 'Expected one distinct reference coverage report'}
 $baseline=Join-Path $repository 'backend-contracts/core-runtime-coverage-baseline.v2.json'
 if(Test-Path -LiteralPath $baseline){Invoke-Checked @('pwsh','-NoProfile','-File','scripts/write-backend-coverage-baseline.ps1','-Report',$reports[0].FullName,'-Output',$baseline,'-CoverageSettings','backend-contracts/core-runtime-api-coverage.runsettings','-Verify')}
 [xml]$coverage=Get-Content -LiteralPath $reports[0].FullName
 [ordered]@{scope='Eleven explicitly selected core assemblies; preparation and framework excluded; not entire backend';report=$reports[0].FullName;linesCovered=[int]$coverage.coverage.'lines-covered';linesValid=[int]$coverage.coverage.'lines-valid';branchesCovered=[int]$coverage.coverage.'branches-covered';branchesValid=[int]$coverage.coverage.'branches-valid'}|
  ConvertTo-Json|Set-Content -LiteralPath "$results/measured-coverage.json"
 if(!$ReferenceOnly){
  # Required integration, not claimed existing functionality: Rust reads the SAME
  # PASSI_CONTRACT_NEWS_CONFIG smartHomeBff subtree, authenticates the real Cookies
  # tickets using the guarded DB keys, and pins its HTTPS client ONLY to this leaf
  # and authority. No separate unimplemented runtime environment flag is invented.
  # No OAuth subtree is present; do not activate its retrying forwarding client.
  Invoke-Checked @('cargo','build','--manifest-path','backend-rust/Cargo.toml','--locked','--target-dir','backend-rust/target')
  $env:PASSI_RUST_LISTEN='127.0.0.1:0'
  $rust=Start-Process -FilePath 'rtk' -ArgumentList @('bypass',(Join-Path $repository 'backend-rust/target/debug/passi-backend.exe')) -WindowStyle Hidden -PassThru -RedirectStandardOutput "$results/rust.stdout.log" -RedirectStandardError "$results/rust.stderr.log"
  $address=$null
  for($i=0;$i -lt 100;$i++){
   if($rust.HasExited){throw "Rust exited: $(Get-Content -LiteralPath "$results/rust.stderr.log" -Raw)"}
   $log=Get-Content -LiteralPath "$results/rust.stderr.log" -Raw -ErrorAction SilentlyContinue
   if($log -match 'listening on (127\.0\.0\.1:\d+)'){$address=$Matches[1];break};Start-Sleep -Milliseconds 100
  }
  if(!$address){throw 'Rust did not announce loopback address'}
  $env:PASSI_CONTRACT_HTTP_BASE_URL="http://$address/"
  $journals=@(Get-ChildItem -LiteralPath $results -Filter 'smarthome-bff-receipts-*.jsonl'|ForEach-Object {$_.FullName})
  Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--no-build','--filter',$category,'--results-directory',"$results/rust",'--logger','trx;LogFileName=rust.trx')
  $rustNames=Counters 'rust'
  if(@(Compare-Object $referenceNames $rustNames).Count -ne 0){throw 'SmartHome BFF case names differ'}
  Assert-FrozenConfig
  Assert-ReceiptJournal $journals
 }
 Write-Output "Retained SmartHome BFF parity evidence: $results"
} finally {
 try {if($rust -and !$rust.HasExited){$rust.Kill($true);$rust.WaitForExit()}}
 finally {try {if($started){& rtk docker stop $container};Write-Output "Retained News container: $container"}
 finally {foreach($name in $names){[Environment]::SetEnvironmentVariable($name,$(if($null -eq $saved[$name]){[System.Management.Automation.Language.NullString]::Value}else{$saved[$name]}))};Pop-Location}}
}
