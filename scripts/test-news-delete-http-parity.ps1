#Requires -Version 7.0
param([switch]$ReferenceOnly,[string]$PostgresImage='postgres:15.5')
$PublicBaseMode='configured'
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repository=Split-Path -Parent $PSScriptRoot
$run=[Guid]::NewGuid().ToString('N')
$container="passi-news-contract-$run"
$database="passi_news_contract_$run"
$results=Join-Path $repository "BackendContractTests/TestResults/news-delete-parity-$run"
$names=@('PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION','PASSI_CONTRACT_NEWS_CONFIG','PASSI_CONTRACT_NEWS_RUN_ID','PASSI_CONTRACT_NEWS_POSTGRES_URL','PASSI_CONTRACT_HTTP_BASE_URL','PASSI_RUST_LISTEN','PASSI_CONTRACT_ADMIN_CONFIG','PASSI_CONTRACT_SMARTHOME_CONFIG','PASSI_POSTGRES_URL','PASSI_REDIS_URL','PASSI_OIDC_POSTGRES_URL','PASSI_OIDC_ISSUER','PASSI_OIDC_JWKS_PATH','PASSI_CONTRACT_NOTIFICATION_DIR')
$saved=@{};foreach($name in $names){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$started=$false;$cloneStarted=$false;$rust=$null;$cloneContainer="$container-rust"
$category='TestCategory=NewsDeleteHttp'
function Invoke-Checked([string[]]$Arguments){& rtk @Arguments;if($LASTEXITCODE -ne 0){throw "News command failed ($LASTEXITCODE)"}}
function Counters([string]$target){
 [xml]$trx=Get-Content -LiteralPath "$results/$target/$target.trx"
 $count=$trx.TestRun.ResultSummary.Counters
 if([int]$count.executed -eq 0 -or [int]$count.total -ne [int]$count.executed -or [int]$count.passed -ne [int]$count.executed){throw "$target news suite failed or skipped cases"}
 Write-Host "$target News HTTP cases: $($count.passed) passed"
 return @($trx.TestRun.Results.UnitTestResult|ForEach-Object {$_.testName}|Sort-Object)
}
Push-Location $repository
try {
 New-Item -ItemType Directory -Path $results -Force|Out-Null
 foreach($name in $names){[Environment]::SetEnvironmentVariable($name,[System.Management.Automation.Language.NullString]::Value)}
 $password=[Guid]::NewGuid().ToString('N')
 Invoke-Checked @('docker','run','-d','--name',$container,'--label','passi.purpose=news-contract-tests','-p','127.0.0.1::5432','-e','POSTGRES_USER=passi_contract','-e',"POSTGRES_PASSWORD=$password",'-e',"POSTGRES_DB=$database",$PostgresImage)
 $started=$true
 $binding=(& rtk docker port $container 5432/tcp|Out-String).Trim()
 if($LASTEXITCODE -ne 0 -or $binding -notmatch '^127\.0\.0\.1:(\d+)$'){throw 'Cannot determine isolated news PostgreSQL port'}
 $port=[int]$Matches[1]
 if($port -le 1024 -or $port -eq 5432){throw 'Unsafe news PostgreSQL port'}
 $ready=$false
 for($i=0;$i -lt 60;$i++){
  & rtk docker exec $container pg_isready -U passi_contract -d $database 2>$null|Out-Null
  if($LASTEXITCODE -eq 0){$ready=$true;break};Start-Sleep -Milliseconds 500
 }
 if(!$ready){throw 'News PostgreSQL did not become ready'}
 $config=Join-Path $results 'synthetic-news.json'
 $url="postgresql://passi_contract:${password}@127.0.0.1:$port/$database"
 $publicBase=switch($PublicBaseMode){'configured'{'https://news.example.test///'} 'empty'{''} default{$null}}
 $identityBase=switch($PublicBaseMode){'fallback'{'https://identity.example.test///'} 'missing'{$null} default{'https://identity.example.test'}}
 [ordered]@{run=$run;postgresUrl=$url;container=$container;publicBaseMode=$PublicBaseMode;publicUrlBase=$publicBase;identityUrlBase=$identityBase}|ConvertTo-Json|Set-Content $config
 $env:PASSI_CONTRACT_NEWS_CONFIG=$config
 $env:PASSI_CONTRACT_NEWS_RUN_ID=$run
 $env:PASSI_CONTRACT_NEWS_POSTGRES_URL=$url
 # Fresh model schema and seed are outside endpoint coverage. No historical destructive migrations.
 Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--filter','TestCategory=NewsPreparation','--results-directory',"$results/prepare",'--logger','trx;LogFileName=prepare.trx')
 $null=Counters 'prepare'
 Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--no-build','--filter','TestCategory=NewsContextPreparation','--results-directory',"$results/context-prepare",'--logger','trx;LogFileName=context-prepare.trx')
 $null=Counters 'context-prepare'
 # Preserve a binary baseline before either target writes; restore only into a new empty isolated server.
 if(!$ReferenceOnly){
  Invoke-Checked @('docker','exec',$container,'pg_dump','-U','passi_contract','-d',$database,'-Fc','-f','/tmp/news-baseline.dump')
  Invoke-Checked @('docker','cp',"${container}:/tmp/news-baseline.dump","$results/news-baseline.dump")
  Invoke-Checked @('docker','run','-d','--name',$cloneContainer,'--label','passi.purpose=news-contract-tests','-p','127.0.0.1::5432','-e','POSTGRES_USER=passi_contract','-e',"POSTGRES_PASSWORD=$password",'-e',"POSTGRES_DB=$database",$PostgresImage)
  $cloneStarted=$true
  $cloneBinding=(& rtk docker port $cloneContainer 5432/tcp|Out-String).Trim()
  if($cloneBinding -notmatch '^127\.0\.0\.1:(\d+)$'){throw 'Invalid clone port'}
  $clonePort=[int]$Matches[1];if($clonePort -le 1024 -or $clonePort -eq 5432){throw 'Unsafe clone port'}
  $ready=$false
  for($i=0;$i -lt 60;$i++){& rtk docker exec $cloneContainer pg_isready -U passi_contract -d $database 2>$null|Out-Null;if($LASTEXITCODE -eq 0){$ready=$true;break};Start-Sleep -Milliseconds 500}
  if(!$ready){throw 'Clone PostgreSQL did not become ready'}
  Invoke-Checked @('docker','cp',"$results/news-baseline.dump","${cloneContainer}:/tmp/news-baseline.dump")
  Invoke-Checked @('docker','exec',$cloneContainer,'pg_restore','-U','passi_contract','-d',$database,'--no-owner','--no-acl','/tmp/news-baseline.dump')
 }
 $env:PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION='fixture-owned-only'
 $configHash=(Get-FileHash $config -Algorithm SHA256).Hash
 Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--no-build','--filter',$category,'--collect','XPlat Code Coverage','--settings','backend-contracts/core-runtime-api-coverage.runsettings','--results-directory',"$results/dotnet",'--logger','trx;LogFileName=dotnet.trx')
 $referenceNames=Counters 'dotnet'
 if((Get-FileHash $config -Algorithm SHA256).Hash -cne $configHash){throw 'Measured fixture changed configuration'}
 $reports=@(Get-ChildItem "$results/dotnet" -Filter coverage.cobertura.xml -Recurse|Group-Object {(Get-FileHash $_.FullName -Algorithm SHA256).Hash}|ForEach-Object {$_.Group[0]})
 if($reports.Count -ne 1){throw 'Expected one coverage report'}
 $baseline=Join-Path $repository 'backend-contracts/core-runtime-coverage-baseline.v2.json'
 if(Test-Path -LiteralPath $baseline){Invoke-Checked @('pwsh','-NoProfile','-File','scripts/write-backend-coverage-baseline.ps1','-Report',$reports[0].FullName,'-Output',$baseline,'-CoverageSettings','backend-contracts/core-runtime-api-coverage.runsettings','-Verify')}
 [xml]$coverage=Get-Content $reports[0].FullName
 [ordered]@{scope='Eleven explicitly selected core assemblies; preparation and framework excluded; not entire backend';report=$reports[0].FullName;linesCovered=[int]$coverage.coverage.'lines-covered';linesValid=[int]$coverage.coverage.'lines-valid';branchesCovered=[int]$coverage.coverage.'branches-covered';branchesValid=[int]$coverage.coverage.'branches-valid'}|ConvertTo-Json|Set-Content "$results/measured-coverage.json"
 if(!$ReferenceOnly){
  Copy-Item -LiteralPath $config -Destination "$results/synthetic-news-reference.json"
  $referenceConfig=Get-Content $config -Raw|ConvertFrom-Json
  $cloneConfig=Get-Content $config -Raw|ConvertFrom-Json
  $cloneUrl="postgresql://passi_contract:${password}@127.0.0.1:$clonePort/$database"
  $cloneConfig.postgresUrl=$cloneUrl
  # container identifies the retained baseline run; clone physical container is recorded separately.
  $cloneConfig|ConvertTo-Json -Depth 20|Set-Content $config
  $check=Get-Content $config -Raw|ConvertFrom-Json;$check.postgresUrl=$referenceConfig.postgresUrl
  if(($check|ConvertTo-Json -Depth 20 -Compress) -cne ($referenceConfig|ConvertTo-Json -Depth 20 -Compress)){throw 'Clone config differs beyond isolated port'}
  $env:PASSI_CONTRACT_NEWS_POSTGRES_URL=$cloneUrl
  $configHash=(Get-FileHash $config -Algorithm SHA256).Hash
  Invoke-Checked @('cargo','build','--manifest-path','backend-rust/Cargo.toml','--locked')
  $env:PASSI_RUST_LISTEN='127.0.0.1:0'
  $rust=Start-Process -FilePath 'rtk' -ArgumentList @('bypass',(Join-Path $repository 'backend-rust/target/debug/passi-backend.exe')) -WindowStyle Hidden -PassThru -RedirectStandardOutput "$results/rust.stdout.log" -RedirectStandardError "$results/rust.stderr.log"
  $address=$null
  for($i=0;$i -lt 100;$i++){
   if($rust.HasExited){throw "Rust exited: $(Get-Content "$results/rust.stderr.log" -Raw)"}
   $log=Get-Content "$results/rust.stderr.log" -Raw -ErrorAction SilentlyContinue
   if($log -match 'listening on (127\.0\.0\.1:\d+)'){$address=$Matches[1];break}
   Start-Sleep -Milliseconds 100
  }
  if(!$address){throw 'Rust did not announce loopback address'}
  $env:PASSI_CONTRACT_HTTP_BASE_URL="http://$address/"
  Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--no-build','--filter',$category,'--results-directory',"$results/rust",'--logger','trx;LogFileName=rust.trx')
  $rustNames=Counters 'rust'
  if(@(Compare-Object $referenceNames $rustNames).Count -ne 0){throw 'News case names differ'}
  if((Get-FileHash $config -Algorithm SHA256).Hash -cne $configHash){throw 'Rust suite changed fixture configuration'}
 }
 Write-Output "Retained fixture-owned News deletion parity evidence: $results"
} finally {
 try {if($rust -and !$rust.HasExited){$rust.Kill($true);$rust.WaitForExit()}}
 finally {try {if($cloneStarted){& rtk docker stop $cloneContainer};if($started){& rtk docker stop $container};Write-Output "Retained News container: $container"}
 finally {foreach($name in $names){[Environment]::SetEnvironmentVariable($name,$(if($null -eq $saved[$name]){[System.Management.Automation.Language.NullString]::Value}else{$saved[$name]}))};Pop-Location}}
}



