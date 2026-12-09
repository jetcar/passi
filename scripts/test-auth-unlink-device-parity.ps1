# NONCOMPILED candidate live basis SHA256 ACD68F078ADD529B99E1C4F50B218D736191C2EEC6F92F9048795E184010E26F
# Guarded shared HTTP runner; reference and paired evidence are recorded in tasks/rust-backend.md.
param([switch]$ReferenceOnly,[switch]$AllowFixtureOwnedDeletion,[ValidateSet('Unlink','Device','Both','Cached','Concurrency')][string]$Batch='Both',[string]$PostgresImage='postgres:15.5',[string]$RedisImage='redis:7-alpine')
function Set-ContractEnvironment([string]$Name,$Value){
    if($null -eq $Value){[Environment]::SetEnvironmentVariable($Name,[System.Management.Automation.Language.NullString]::Value)}
    else{[Environment]::SetEnvironmentVariable($Name,[string]$Value)}
}
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
if(!$AllowFixtureOwnedDeletion){throw 'Explicit fresh fixture-owned unlink consumption scope required'}
$generic=Join-Path $PSScriptRoot 'test-http-parity.ps1'
if(!(Get-Command $generic).Parameters.ContainsKey('OwnedAuthDeletionApi')){throw 'Integrate generic OwnedAuthDeletionApi scope/coverage guard first; no resources started'}
$category=switch($Batch){'Concurrency'{'TestCategory=AuthDeleteDeviceConcurrencyHttp'};'Cached'{'TestCategory=AuthUnlinkCachedGrantHttp'};'Unlink'{'TestCategory=AuthUnlinkDeviceHttp'};'Device'{'TestCategory=AuthDeleteDeviceHttp'};'Both'{'TestCategory=AuthUnlinkDeviceHttp|TestCategory=AuthDeleteDeviceHttp'}}
if($Batch -ceq 'Concurrency' -and !(Get-Content -LiteralPath $generic -Raw).Contains("'TestCategory=AuthDeleteDeviceConcurrencyHttp'")){throw 'Integrate Concurrency exact-filter capability first; no resources started'}
if($Batch -ceq 'Cached' -and !(Get-Content -LiteralPath $generic -Raw).Contains("'TestCategory=AuthUnlinkCachedGrantHttp'")){throw 'Integrate Cached exact-filter capability first; no resources started'}
$repository=Split-Path -Parent $PSScriptRoot
$run=[Guid]::NewGuid().ToString('N');$pgContainer="passi-unlink-postgres-$run";$redisContainer="passi-unlink-redis-$run";$database="passi_contract_$run"
$results=Join-Path $repository "BackendContractTests/TestResults/unlink-resources-$run"
$names=@('PASSI_CONTRACT_RUN_ID','PASSI_CONTRACT_PHASE','PASSI_CONTRACT_REDIS_URL','PASSI_CONTRACT_POSTGRES_URL','PASSI_CONTRACT_HTTP_BASE_URL','PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION','PASSI_CONTRACT_AUTH_DELETION_RESOURCE_RECORD')
$names+=@(Get-ChildItem Env: | Where-Object Name -Like 'PASSI_*' | Select-Object -ExpandProperty Name);$names=@($names|Sort-Object -Unique)
$saved=@{};foreach($name in $names){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$pgStarted=$false;$redisStarted=$false
function Checked([string[]]$Arguments){& rtk @Arguments;if($LASTEXITCODE -ne 0){throw "Command failed: $($Arguments[0])"}}
function Port([string]$Container,[string]$Port){$raw=(& rtk bypass docker port $Container $Port|Out-String).Trim();if($LASTEXITCODE -ne 0 -or $raw -notmatch '^127\.0\.0\.1:(\d+)$'){throw 'Invalid isolated binding'};$value=[int]$Matches[1];if($value -le 1024 -or $value -in @(5432,6379)){throw 'Invalid host port'};return $value}
Push-Location $repository
try{
 foreach($name in $names){Set-ContractEnvironment $name $null}
 New-Item -ItemType Directory -Path $results -Force|Out-Null
 $password=[Guid]::NewGuid().ToString('N')
 Checked @('docker','run','-d','--name',$pgContainer,'--label','passi.purpose=owned-unlink-contract','-p','127.0.0.1::5432','-e','POSTGRES_USER=passi_contract','-e',"POSTGRES_PASSWORD=$password",'-e',"POSTGRES_DB=$database",$PostgresImage);$pgStarted=$true
 $pgPort=Port $pgContainer '5432/tcp';$ready=$false
 for($i=0;$i -lt 60;$i++){& rtk docker exec $pgContainer pg_isready -U passi_contract -d $database 2>$null|Out-Null;if($LASTEXITCODE -eq 0){$ready=$true;break};Start-Sleep -Milliseconds 500};if(!$ready){throw 'Postgres not ready'}
 # This Redis is created for the selected Unlink/Device batch ONLY. No session/short-TTL interop preparation may run here.
 Checked @('docker','run','-d','--name',$redisContainer,'--label','passi.purpose=owned-unlink-contract','-p','127.0.0.1::6379',$RedisImage,'redis-server','--save','','--appendonly','no');$redisStarted=$true
 $redisPort=Port $redisContainer '6379/tcp';$ready=$false
 for($i=0;$i -lt 40;$i++){$reply=(& rtk bypass docker exec $redisContainer redis-cli ping|Out-String).Trim();if($LASTEXITCODE -eq 0 -and $reply -ceq 'PONG'){$ready=$true;break};Start-Sleep -Milliseconds 200};if(!$ready){throw 'Redis not ready'}
 $size=(& rtk bypass docker exec $redisContainer redis-cli DBSIZE|Out-String).Trim();if($LASTEXITCODE -ne 0 -or $size -cne '0'){throw 'Fresh unlink Redis must be empty'}
 $env:PASSI_CONTRACT_RUN_ID=$run;$env:PASSI_CONTRACT_POSTGRES_URL="postgresql://passi_contract:${password}@127.0.0.1:$pgPort/$database";$env:PASSI_CONTRACT_REDIS_URL="redis://127.0.0.1:$redisPort/0"
 $record=Join-Path $results 'resources.json'
 @{run=$run;postgresContainer=$pgContainer;redisContainer=$redisContainer;postgresUrl=$env:PASSI_CONTRACT_POSTGRES_URL;redisUrl=$env:PASSI_CONTRACT_REDIS_URL;scope='fresh-owned-auth-device-deletion-only';batch=$Batch;initialRedisDbSize=0}|ConvertTo-Json|Set-Content -LiteralPath $record
 $env:PASSI_CONTRACT_AUTH_DELETION_RESOURCE_RECORD=$record
 # Actual existing schema/migration preparation only; no RedisLocal/SessionWorkflow/SeedDotnet.
 Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--filter','TestCategory=PostgresLocal','--results-directory',"$results/prepare",'--logger','trx;LogFileName=prepare.trx')
 [xml]$trx=Get-Content "$results/prepare/prepare.trx";$c=$trx.TestRun.ResultSummary.Counters
 if([int]$c.executed -lt 1 -or [int]$c.total -ne [int]$c.executed -or [int]$c.passed -ne [int]$c.executed){throw 'PostgreSQL preparation failed/skipped'}
 $size=(& rtk bypass docker exec $redisContainer redis-cli DBSIZE|Out-String).Trim();if($LASTEXITCODE -ne 0 -or $size -cne '0'){throw 'Preparation unexpectedly contaminated Redis'}
 $env:PASSI_CONTRACT_PHASE='AuthSessionHttp';$env:PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION='fixture-owned-only'
 & $generic -SessionApi -OwnedAuthDeletionApi -ReferenceOnly:$ReferenceOnly -CategoryFilter $category
}finally{
 try{if($redisStarted){& rtk docker stop $redisContainer};if($pgStarted){& rtk docker stop $pgContainer};Write-Output "Retained unlink containers/evidence: $pgContainer $redisContainer $results"}
 finally{foreach($name in $names){Set-ContractEnvironment $name $saved[$name]};Pop-Location}
}


