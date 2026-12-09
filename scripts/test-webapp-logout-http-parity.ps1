# Shared real-cookie logout24 runner; measured reference and Rust pair retained.
#Requires -Version 7.0
param([switch]$ReferenceOnly,[string]$PostgresImage='postgres:15.5',
 [Parameter(Mandatory)][string]$CacheDiagnosticTrx,
 [Parameter(Mandatory)][string]$CacheDiagnosticSha256,
 [Parameter(Mandatory)][ValidateSet('ObservedStartupMemoryDistributedCache')][string]$CacheRegistrationDecision)
$PublicBaseMode='configured'
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repository=Split-Path -Parent $PSScriptRoot
$run=[Guid]::NewGuid().ToString('N')
$container="passi-news-contract-$run"
$database="passi_news_contract_$run"
$results=Join-Path $repository "BackendContractTests/TestResults/webapp-logout-parity-$run"
$names=@('PASSI_CONTRACT_NEWS_CONFIG','PASSI_CONTRACT_NEWS_RUN_ID','PASSI_CONTRACT_NEWS_POSTGRES_URL','PASSI_CONTRACT_HTTP_BASE_URL','PASSI_RUST_LISTEN','PASSI_CONTRACT_ADMIN_CONFIG','PASSI_CONTRACT_SMARTHOME_CONFIG','PASSI_POSTGRES_URL','PASSI_REDIS_URL','PASSI_OIDC_POSTGRES_URL','PASSI_OIDC_ISSUER','PASSI_OIDC_JWKS_PATH','PASSI_CONTRACT_NOTIFICATION_DIR')
$names+=@(Get-ChildItem Env: | Where-Object {$_.Name -like 'PASSI_*' -or $_.Name -like 'AppSetting__*' -or $_.Name -like 'ConnectionStrings__*'} | Select-Object -ExpandProperty Name)
$names+=@('openIdcUrl','PassiUrl','ClientId','ClientSecret','IdentityUrlBase','PublicUrlBase','SmartHomeApiBaseUrl','projectId','AppSetting__projectId','ASPNETCORE_URLS','DOTNET_URLS','ASPNETCORE_ENVIRONMENT','DOTNET_ENVIRONMENT','GOOGLE_APPLICATION_CREDENTIALS','GOOGLE_CLOUD_PROJECT','GCLOUD_PROJECT');$names=@($names|Sort-Object -Unique)
$saved=@{};foreach($name in $names){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$started=$false;$rust=$null
$category='TestCategory=WebLogoutHttp'
function Invoke-Checked([string[]]$Arguments){& rtk @Arguments;if($LASTEXITCODE -ne 0){throw "News command failed ($LASTEXITCODE)"}}
function Counters([string]$target){
 [xml]$trx=Get-Content -LiteralPath "$results/$target/$target.trx"
 $count=$trx.TestRun.ResultSummary.Counters
 if([int]$count.executed -eq 0 -or [int]$count.total -ne [int]$count.executed -or [int]$count.passed -ne [int]$count.executed){throw "$target news suite failed or skipped cases"}
 Write-Host "$target News HTTP cases: $($count.passed) passed"
 return @($trx.TestRun.Results.UnitTestResult|ForEach-Object {$_.testName}|Sort-Object)
}
# Evidence gate before any resources. This records a conditional adapter decision;
# it does not register a provider or activate an invented runtime setting.
$CacheDiagnosticTrx=(Resolve-Path -LiteralPath $CacheDiagnosticTrx).Path
if((Get-FileHash -LiteralPath $CacheDiagnosticTrx -Algorithm SHA256).Hash -cne $CacheDiagnosticSha256){throw 'Cache diagnostic evidence hash mismatch'}
[xml]$diagnostic=Get-Content -LiteralPath $CacheDiagnosticTrx
$dc=$diagnostic.TestRun.ResultSummary.Counters
if([int]$dc.total -ne 1 -or [int]$dc.executed -ne 1 -or [int]$dc.passed -ne 1 -or $diagnostic.TestRun.Results.UnitTestResult.testName -cne 'ObserveActualStartupDistributedCacheRegistration'){throw 'Requires actual successful single cache diagnostic'}
# Main must implement the selected host partial after reviewing diagnostic output.
# Actual Startup observed MemoryDistributedCache; use corrected successful diagnostic.
Push-Location $repository
try {
 New-Item -ItemType Directory -Path $results -Force|Out-Null
 [ordered]@{diagnostic=$CacheDiagnosticTrx;sha256=$CacheDiagnosticSha256;selectedHostCache=$CacheRegistrationDecision;scope='Observed Startup memory provider; selected HTTP host, not full Startup parity'}|ConvertTo-Json|Set-Content "$results/cache-prerequisite.json"
 foreach($name in $names){[Environment]::SetEnvironmentVariable($name,[System.Management.Automation.Language.NullString]::Value)}
 $password=[Guid]::NewGuid().ToString('N')
 Invoke-Checked @('docker','run','-d','--name',$container,'--label','passi.purpose=news-contract-tests','-p','127.0.0.1::5432','-e','POSTGRES_USER=passi_contract','-e',"POSTGRES_PASSWORD=$password",'-e',"POSTGRES_DB=$database",$PostgresImage)
 $started=$true
 $binding=(& rtk bypass docker port $container 5432/tcp|Out-String).Trim()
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
 $configHash=(Get-FileHash $config -Algorithm SHA256).Hash
 Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--no-build','--filter',$category,'--collect','XPlat Code Coverage','--settings','backend-contracts/core-runtime-api-coverage.runsettings','--results-directory',"$results/dotnet",'--logger','trx;LogFileName=dotnet.trx')
 $referenceNames=Counters 'dotnet'
 if($referenceNames.Count -ne 24){throw 'Expected all 24 WebLogout cases'}
 if((Get-FileHash $config -Algorithm SHA256).Hash -cne $configHash){throw 'Measured fixture changed configuration'}
 $reports=@(Get-ChildItem "$results/dotnet" -Filter coverage.cobertura.xml -Recurse|Group-Object {(Get-FileHash $_.FullName -Algorithm SHA256).Hash}|ForEach-Object {$_.Group[0]})
 if($reports.Count -ne 1){throw 'Expected one coverage report'}
 $baseline=Join-Path $repository 'backend-contracts/core-runtime-coverage-baseline.v2.json'
 if(!(Test-Path -LiteralPath $baseline)){throw 'Missing runtime baseline v2'}
 Invoke-Checked @('pwsh','-NoProfile','-File','scripts/write-backend-coverage-baseline.ps1','-Report',$reports[0].FullName,'-Output',$baseline,'-CoverageSettings','backend-contracts/core-runtime-api-coverage.runsettings','-Verify')
 [xml]$coverage=Get-Content $reports[0].FullName
 [ordered]@{scope='Eleven explicitly selected core assemblies; preparation and framework excluded; not entire backend';report=$reports[0].FullName;linesCovered=[int]$coverage.coverage.'lines-covered';linesValid=[int]$coverage.coverage.'lines-valid';branchesCovered=[int]$coverage.coverage.'branches-covered';branchesValid=[int]$coverage.coverage.'branches-valid'}|ConvertTo-Json|Set-Content "$results/measured-coverage.json"
 if(!$ReferenceOnly){
  Invoke-Checked @('cargo','build','--manifest-path','backend-rust/Cargo.toml','--locked','--target-dir','backend-rust/target')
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
 Write-Output "Retained WebApp logout parity evidence: $results"
} finally {
 try {if($rust -and !$rust.HasExited){$rust.Kill($true);$rust.WaitForExit()}}
 finally {try {if($started){& rtk docker stop $container};Write-Output "Retained News container: $container"}
 finally {foreach($name in $names){[Environment]::SetEnvironmentVariable($name,$(if($null -eq $saved[$name]){[System.Management.Automation.Language.NullString]::Value}else{$saved[$name]}))};Pop-Location}}
}








