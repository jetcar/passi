#Requires -Version 7.0
# Shared Mailler contract runner; real schema setup is restricted to freshly owned empty databases.
# Defaults to .NET reference; pairing requires an explicit reviewed Rust binary.
param(
 [ValidateSet('Read','Mutations','Messages','Auth','Send','ImportSuccess','ImportControl')][string]$Gate='Read',
 [switch]$Pair,
 [string]$TestProject='MaillerContractTests/MaillerContractTests.csproj',
 [string]$CoverageSettings='backend-contracts/mailler-api-coverage.runsettings',
 [string]$RustBinary,
 [string]$PostgresImage='postgres:15.5'
)
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
$repository=Split-Path -Parent $PSScriptRoot
if(!(Test-Path -LiteralPath (Join-Path $repository 'AGENTS.md'))){throw 'Integrate candidate under canonical workspace scripts first'}
foreach($file in @($TestProject,$CoverageSettings)){if(!(Test-Path -LiteralPath (Join-Path $repository $file))){throw "Required reviewed integration file absent: $file"}}
if($Pair -and (!$RustBinary -or !(Test-Path -LiteralPath $RustBinary))){throw 'Pair requires an explicit reviewed Rust mail-capable binary'}
$run=[Guid]::NewGuid().ToString('N');$database="passi_mailler_contract_$run";$container="passi-mailler-contract-$run";$clone="$container-rust"
$results=Join-Path $repository "MaillerContractTests/TestResults/mailler-$($Gate.ToLowerInvariant())-parity-$run"
if(Test-Path -LiteralPath $results){throw 'Never reuse prior evidence directory'}
$declared=@('PASSI_CONTRACT_MAILLER_RUN_ID','PASSI_CONTRACT_MAILLER_POSTGRES_URL','PASSI_CONTRACT_MAILLER_CONFIG','PASSI_CONTRACT_MAILLER_CONFIG_SHA256','PASSI_CONTRACT_MAILLER_SOURCE_ROOT','PASSI_CONTRACT_MAILLER_RESOURCE_RECORD','PASSI_CONTRACT_MAILLER_MUTATION_CONFIG','PASSI_CONTRACT_MAILLER_MUTATION_CONFIG_SHA256','PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION','PASSI_CONTRACT_HTTP_BASE_URL','PASSI_RUST_LISTEN','TZ')
$ambient=@(Get-ChildItem Env: | Where-Object Name -Match '^(PASSI_|MAIL|SMTP|IMAP|OIDC|DATABASE|ConnectionStrings__|ASPNETCORE_|DOTNET_)' | Select-Object -ExpandProperty Name)
$declared+=@('PASSI_CONTRACT_MAILLER_MESSAGES_CONFIG','PASSI_CONTRACT_MAILLER_MESSAGES_CONFIG_SHA256')
$declared+=@('PASSI_CONTRACT_MAILLER_SEND_CONFIG','PASSI_CONTRACT_MAILLER_SEND_CONFIG_SHA256','PASSI_CONTRACT_MAILLER_SMTP_PORT')
$declared+=@('PASSI_CONTRACT_MAILLER_IMPORT_SUCCESS_CONFIG','PASSI_CONTRACT_MAILLER_IMPORT_SUCCESS_CONFIG_SHA256','PASSI_CONTRACT_MAILLER_IMAP_PORT')
$declared+=@('PASSI_CONTRACT_MAILLER_IMPORT_CONFIG','PASSI_CONTRACT_MAILLER_IMPORT_CONFIG_SHA256')
$names=@($declared+$ambient|Sort-Object -Unique);$saved=@{};foreach($name in $names){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$owned=[System.Collections.Generic.List[string]]::new();$rust=$null;$frozen=@{}
function Checked([string[]]$Arguments){& rtk @Arguments;if($LASTEXITCODE -ne 0){throw "Mailler command failed ($LASTEXITCODE)"}}
function Raw([string[]]$Arguments){$result=& rtk bypass @Arguments;if($LASTEXITCODE -ne 0){throw 'Mailler raw command failed'};return ($result|Out-String).Trim()}
function Results([string]$Target,[int]$Expected){
 [xml]$trx=Get-Content -LiteralPath "$results/$Target/$Target.trx";$c=$trx.TestRun.ResultSummary.Counters
 if([int]$c.total -ne $Expected -or [int]$c.executed -ne $Expected -or [int]$c.passed -ne $Expected){throw "$Target failed/skipped or unexpected case count"}
 return @($trx.TestRun.Results.UnitTestResult|ForEach-Object {$_.testName}|Sort-Object)
}
function Freeze([string]$Path,[string]$Variable){$hash=(Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash;$frozen[$Path]=$hash;[Environment]::SetEnvironmentVariable($Variable,$hash)}
function Assert-Frozen {foreach($file in $frozen.Keys){if((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -cne $frozen[$file]){throw 'Frozen fixture bytes changed'}}}
function New-OwnedDatabase([string]$Name){
 $id=Raw @('docker','run','-d','--name',$Name,'--label','passi.purpose=fresh-mailler-contract','--label',"passi.run=$run",'-p','127.0.0.1::5432','-e','POSTGRES_USER=passi_contract','-e',"POSTGRES_PASSWORD=$password",'-e',"POSTGRES_DB=$database",'-e','TZ=UTC',$PostgresImage)
 if($id -notmatch '^[a-f0-9]{64}$'){throw 'Invalid created container identity'};$owned.Add($id)
 $record=@((Raw @('docker','inspect',$id)|ConvertFrom-Json))[0]
 if($record.Id -cne $id -or $record.Name -cne "/$Name" -or $record.Config.Labels.'passi.purpose' -cne 'fresh-mailler-contract' -or $record.Config.Labels.'passi.run' -cne $run -or !$record.State.Running){throw 'Owned-container identity mismatch'}
 $created=[DateTimeOffset]::Parse($record.Created);$observedNow=[DateTimeOffset]::UtcNow;if($created -lt $observedNow.AddMinutes(-10) -or $created -gt $observedNow){throw "Container not fresh: created=$($created.ToString('O')); observed=$($observedNow.ToString('O'))"}
 $ports=@($record.NetworkSettings.Ports.'5432/tcp');if($ports.Count -ne 1 -or $ports[0].HostIp -cne '127.0.0.1'){throw 'Nonlocal database binding'}
 $port=[int]$ports[0].HostPort;if($port -le 1024 -or $port -eq 5432){throw 'Unsafe database port'}
 $ready=$false;for($i=0;$i -lt 60;$i++){& rtk docker exec $id psql -U passi_contract -d $database -c 'select 1' 2>$null|Out-Null;if($LASTEXITCODE -eq 0){$ready=$true;break};Start-Sleep -Milliseconds 500};if(!$ready){throw 'Database readiness timeout'}
 $empty=Raw @('docker','exec',$id,'psql','-U','passi_contract','-d',$database,'-Atc',"SELECT count(*) FROM pg_tables WHERE schemaname='public'");if($empty -cne '0'){throw 'New database is not empty'}
 return @{id=$id;name=$Name;created=$created;port=$port;url="postgresql://passi_contract:${password}@127.0.0.1:$port/$database"}
}
function Suite([string]$Category,[string]$Target,[int]$Expected,[bool]$Collect=$false,[bool]$Build=$false){
 $arguments=@('dotnet','test',$TestProject,'--filter',"TestCategory=$Category",'--results-directory',"$results/$Target",'--logger',"trx;LogFileName=$Target.trx")
 if(!$Build){$arguments+='--no-build'};if($Collect){$arguments+=@('--collect','XPlat Code Coverage','--settings',$CoverageSettings)}
 Checked $arguments | Out-Host;return Results $Target $Expected
}
Push-Location $repository
try {
 New-Item -ItemType Directory -Path $results|Out-Null
 foreach($name in $names){[Environment]::SetEnvironmentVariable($name,[System.Management.Automation.Language.NullString]::Value)}
 $env:TZ='UTC';$env:PASSI_CONTRACT_MAILLER_RUN_ID=$run
 $password=[Guid]::NewGuid().ToString('N')
 # Do not silently pull/install images or run production entry points.
 $null=Raw @('docker','image','inspect',$PostgresImage)
 $reference=New-OwnedDatabase $container
 $env:PASSI_CONTRACT_MAILLER_POSTGRES_URL=$reference.url
 $env:PASSI_CONTRACT_MAILLER_SOURCE_ROOT=Join-Path $repository 'Mailler/backend-dotnet/Mailler.Api'
 $env:PASSI_CONTRACT_MAILLER_CONFIG=Join-Path $results 'synthetic-mail-read.json'
 $env:PASSI_CONTRACT_MAILLER_RESOURCE_RECORD=Join-Path $results 'mailler-resource.json'
 @{run=$run;postgresUrl=$reference.url;containerName=$container;containerId=$reference.id;purpose='fresh-mailler-contract';freshlyCreated=$true;createdUtc=$reference.created.ToString('O')}|ConvertTo-Json|Set-Content -LiteralPath $env:PASSI_CONTRACT_MAILLER_RESOURCE_RECORD
 # Actual initializer runs only here, after fresh-empty/resource/source guards, never under collector.
 $null=Suite 'MaillerReadPreparation' 'prepare' 1 $false $true
 Freeze $env:PASSI_CONTRACT_MAILLER_CONFIG 'PASSI_CONTRACT_MAILLER_CONFIG_SHA256'
 if($Gate -eq 'Mutations'){
  $env:PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION='fixture-owned-only'
  $env:PASSI_CONTRACT_MAILLER_MUTATION_CONFIG=Join-Path $results 'synthetic-mail-mutations.json'
  $null=Suite 'MaillerAccountMutationPreparation' 'mutation-prepare' 1
  Freeze $env:PASSI_CONTRACT_MAILLER_MUTATION_CONFIG 'PASSI_CONTRACT_MAILLER_MUTATION_CONFIG_SHA256'
 }
 elseif($Gate -eq 'Messages'){
  $env:PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION='fixture-owned-only'
  $env:PASSI_CONTRACT_MAILLER_MESSAGES_CONFIG=Join-Path $results 'synthetic-mail-messages.json'
  $null=Suite 'MaillerMessagesPreparation' 'messages-prepare' 1
  Freeze $env:PASSI_CONTRACT_MAILLER_MESSAGES_CONFIG 'PASSI_CONTRACT_MAILLER_MESSAGES_CONFIG_SHA256'
 }
 elseif($Gate -eq 'Send'){
  $reservation=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
  try {$reservation.Start();$env:PASSI_CONTRACT_MAILLER_SMTP_PORT=([Net.IPEndPoint]$reservation.LocalEndpoint).Port.ToString()} finally {$reservation.Stop()}
  $env:PASSI_CONTRACT_MAILLER_SEND_CONFIG=Join-Path $results 'synthetic-mail-send.json'
  $null=Suite 'MaillerSendPreparation' 'send-prepare' 1
  Freeze $env:PASSI_CONTRACT_MAILLER_SEND_CONFIG 'PASSI_CONTRACT_MAILLER_SEND_CONFIG_SHA256'
 }
 elseif($Gate -eq 'ImportSuccess'){
  $reservation=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
  try {$reservation.Start();$env:PASSI_CONTRACT_MAILLER_IMAP_PORT=([Net.IPEndPoint]$reservation.LocalEndpoint).Port.ToString()} finally {$reservation.Stop()}
  $env:PASSI_CONTRACT_MAILLER_IMPORT_SUCCESS_CONFIG=Join-Path $results 'synthetic-mail-import-success.json'
  $null=Suite 'MaillerImportSuccessPreparation' 'import-success-prepare' 1
  Freeze $env:PASSI_CONTRACT_MAILLER_IMPORT_SUCCESS_CONFIG 'PASSI_CONTRACT_MAILLER_IMPORT_SUCCESS_CONFIG_SHA256'
 }
 elseif($Gate -eq 'ImportControl'){
  $reservation=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0)
  try {$reservation.Start();$env:PASSI_CONTRACT_MAILLER_IMAP_PORT=([Net.IPEndPoint]$reservation.LocalEndpoint).Port.ToString()} finally {$reservation.Stop()}
  $env:PASSI_CONTRACT_MAILLER_IMPORT_CONFIG=Join-Path $results 'synthetic-mail-import-control.json'
  $null=Suite 'MaillerImportControlPreparation' 'import-control-prepare' 1
  Freeze $env:PASSI_CONTRACT_MAILLER_IMPORT_CONFIG 'PASSI_CONTRACT_MAILLER_IMPORT_CONFIG_SHA256'
 }
 Assert-Frozen
 # Before either target writes, binary clone into a second NEW EMPTY store; never --clean/reset.
 if($Pair){
  Checked @('docker','exec',$reference.id,'pg_dump','-U','passi_contract','-d',$database,'-Fc','-f','/tmp/mailler-baseline.dump')
  Checked @('docker','cp',"$($reference.id):/tmp/mailler-baseline.dump","$results/mailler-baseline.dump")
  $copy=New-OwnedDatabase $clone
  Checked @('docker','cp',"$results/mailler-baseline.dump","$($copy.id):/tmp/mailler-baseline.dump")
  Checked @('docker','exec',$copy.id,'pg_restore','-U','passi_contract','-d',$database,'--no-owner','--no-acl','/tmp/mailler-baseline.dump')
  @{reference=$reference.id;clone=$copy.id;clonePort=$copy.port;baselineSHA256=(Get-FileHash "$results/mailler-baseline.dump" -Algorithm SHA256).Hash}|ConvertTo-Json|Set-Content "$results/clone-record.json"
 }
 switch($Gate){
  'Read' {$category='MaillerReadHttp';$expected=15}
  'Mutations' {$category='MaillerAccountMutationHttp';$expected=1}
  'Messages' {$category='MaillerMessagesHttp';$expected=1}
  'Auth' {$category='MaillerAuthBoundaryHttp';$expected=14}
  'Send' {$category='MaillerSendHttp';$expected=1}
  'ImportSuccess' {$category='MaillerImportSuccessHttp';$expected=1}
  'ImportControl' {$category='MaillerImportControlHttp';$expected=1}
  default {throw 'Unsupported Mailler gate'}
 }
 $referenceNames=Suite $category 'dotnet' $expected $true;Assert-Frozen
 $reports=@(Get-ChildItem "$results/dotnet" -Filter coverage.cobertura.xml -Recurse|Group-Object {(Get-FileHash $_.FullName -Algorithm SHA256).Hash}|ForEach-Object {$_.Group[0]})
 if($reports.Count -ne 1){throw 'Expected one Mailler-only coverage report'}
 [xml]$coverage=Get-Content -LiteralPath $reports[0].FullName
 if(@($coverage.coverage.packages.package|Where-Object {$_.name -ne 'Mailler.Api'}).Count -ne 0){throw 'Coverage contains non-Mailler assembly'}
 if([int]$coverage.coverage.'lines-valid' -le 0){throw 'Empty coverage denominator'}
 $baseline=Join-Path $repository 'backend-contracts/mailler-runtime-coverage-baseline.v1.json'
 if(Test-Path -LiteralPath $baseline){& "$PSScriptRoot/write-backend-coverage-baseline.ps1" -Report $reports[0].FullName -Output $baseline -CoverageSettings $CoverageSettings -SourceRoot 'Mailler/backend-dotnet/Mailler.Api' -Verify}
 @{scope='Mailler.Api runtime only; initializer/migrations/preparation/framework/test assembly excluded; separate from eleven-core denominator';report=$reports[0].FullName;linesCovered=[int]$coverage.coverage.'lines-covered';linesValid=[int]$coverage.coverage.'lines-valid';branchesCovered=[int]$coverage.coverage.'branches-covered';branchesValid=[int]$coverage.coverage.'branches-valid';settingsSHA256=(Get-FileHash $CoverageSettings -Algorithm SHA256).Hash}|ConvertTo-Json|Set-Content "$results/measured-coverage.json"
 if($Pair){
  # Frozen cookies/JSON/ids unchanged; physical store port is the sole fixture relocation.
  $env:PASSI_CONTRACT_MAILLER_POSTGRES_URL=$copy.url;$env:PASSI_RUST_LISTEN='127.0.0.1:0'
  $rust=Start-Process -FilePath 'rtk' -ArgumentList @('bypass',$RustBinary) -WindowStyle Hidden -PassThru -RedirectStandardOutput "$results/rust.stdout.log" -RedirectStandardError "$results/rust.stderr.log"
  $address=$null;for($i=0;$i -lt 100;$i++){
   if($rust.HasExited){throw 'Owned Rust process exited; inspect retained private logs'}
   $log=Get-Content "$results/rust.stderr.log" -Raw -ErrorAction SilentlyContinue
   if($log -match 'listening on (127\.0\.0\.1:(\d+))'){$address=$Matches[1];if([int]$Matches[2] -le 1024){throw 'Unsafe HTTP listener'};break};Start-Sleep -Milliseconds 100
  };if(!$address){throw 'Rust did not announce loopback address'}
  $env:PASSI_CONTRACT_HTTP_BASE_URL="http://$address/"
  $rustNames=Suite $category 'rust' $expected
  if(@(Compare-Object $referenceNames $rustNames).Count -ne 0){throw 'Different shared test names'};Assert-Frozen
 }
 Write-Output "Retained Mailler $Gate evidence: $results"
} finally {
 try {if($rust -and !$rust.HasExited){$rust.Kill($true);$rust.WaitForExit()}}
 finally {
  try {foreach($id in $owned){$record=@((Raw @('docker','inspect',$id)|ConvertFrom-Json))[0];if($record.Id -cne $id -or $record.Config.Labels.'passi.run' -cne $run){throw 'Refuse to stop nonowned container'};& rtk docker stop $id|Out-Null}}
  finally {foreach($name in $names){[Environment]::SetEnvironmentVariable($name,$(if($null -eq $saved[$name]){[System.Management.Automation.Language.NullString]::Value}else{$saved[$name]}))};Pop-Location}
 }
}

