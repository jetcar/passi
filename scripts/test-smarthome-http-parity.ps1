#Requires -Version 7.0
param([switch]$ReferenceOnly,[string]$PostgresImage='postgres:15.5',[ValidateSet('SmartHomeHttp','SmartHomeCreateHttp','SmartHomeEnrollHttp','SmartHomeOwnerLifecycleHttp','SmartHomePowerHttp','SmartHomeAgentHttp','SmartHomeAgentWebSocket','SmartHomeAgentExchange','SmartHomeAgentCommands')][string]$Suite='SmartHomeHttp')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repository=Split-Path -Parent $PSScriptRoot
$run=[Guid]::NewGuid().ToString('N')
$container="passi-smarthome-contract-$run"
$database="passi_smarthome_contract_$run"
$results=Join-Path $repository "BackendContractTests/TestResults/smarthome-http-parity-$run"
$names=@('PASSI_CONTRACT_SMARTHOME_CONFIG','PASSI_CONTRACT_HTTP_BASE_URL','PASSI_RUST_LISTEN','PASSI_CONTRACT_ADMIN_CONFIG','PASSI_POSTGRES_URL','PASSI_REDIS_URL','PASSI_OIDC_POSTGRES_URL','PASSI_OIDC_ISSUER','PASSI_OIDC_JWKS_PATH','PASSI_CONTRACT_NOTIFICATION_DIR')
$saved=@{};foreach($name in $names){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$started=$false;$cloneStarted=$false;$rust=$null
$cloneContainer="passi-smarthome-clone-$run"
function Invoke-Checked([string[]]$Arguments){
    & rtk @Arguments
    if($LASTEXITCODE -ne 0){throw "SmartHome reference command failed ($LASTEXITCODE)"}
}
function Counters([string]$target){
    [xml]$trx=Get-Content -LiteralPath "$results/$target/$target.trx"
    $count=$trx.TestRun.ResultSummary.Counters
    if([int]$count.executed -eq 0 -or [int]$count.total -ne [int]$count.executed -or [int]$count.passed -ne [int]$count.executed){throw "$target SmartHome suite failed or skipped cases"}
    Write-Output "$target SmartHome HTTP cases: $($count.passed) passed" | Out-Host
    return @($trx.TestRun.Results.UnitTestResult|ForEach-Object {$_.testName}|Sort-Object)
}
Push-Location $repository
try {
    New-Item -ItemType Directory -Path $results -Force|Out-Null
    foreach($name in $names){[Environment]::SetEnvironmentVariable($name,[System.Management.Automation.Language.NullString]::Value)}
    $password=[Guid]::NewGuid().ToString('N')
    Invoke-Checked @('docker','run','-d','--name',$container,'--label','passi.purpose=smarthome-contract-tests','-p','127.0.0.1::5432','-e','POSTGRES_USER=passi_contract','-e',"POSTGRES_PASSWORD=$password",'-e',"POSTGRES_DB=$database",$PostgresImage)
    $started=$true
    $binding=(& rtk docker port $container 5432/tcp|Out-String).Trim()
    if($LASTEXITCODE -ne 0 -or $binding -notmatch '^127\.0\.0\.1:(\d+)$'){throw 'Cannot determine isolated SmartHome PostgreSQL port'}
    $port=[int]$Matches[1]
    if($port -le 1024 -or $port -eq 5432){throw 'Unsafe SmartHome PostgreSQL port'}
    $ready=$false
    for($i=0;$i -lt 60;$i++){
        & rtk docker exec $container psql -U passi_contract -d $database -c 'select 1' 2>$null|Out-Null
        if($LASTEXITCODE -eq 0){$ready=$true;break};Start-Sleep -Milliseconds 500
    }
    if(!$ready){throw 'SmartHome PostgreSQL did not become ready'}
    $metadataListener=[System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback,0)
    try {$metadataListener.Start();$metadataPort=$metadataListener.LocalEndpoint.Port} finally {$metadataListener.Stop()}
    if($metadataPort -le 1024){throw 'Unsafe metadata port'}
    $config=Join-Path $results 'synthetic-smarthome.json'
    [ordered]@{run=$run;postgresUrl="postgresql://passi_contract:${password}@127.0.0.1:$port/$database";container=$container;issuerBaseUrl="https://127.0.0.1:$metadataPort";audience='PassiSmartHomeContract'}|ConvertTo-Json|Set-Content -LiteralPath $config
    $env:PASSI_CONTRACT_SMARTHOME_CONFIG=$config
    # Migrations, certificate/key generation and baseline seed are not endpoint coverage.
    Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--filter','TestCategory=SmartHomePrepare','--results-directory',"$results/prepare",'--logger','trx;LogFileName=prepare.trx')
    $null=Counters 'prepare'
    $configHash=(Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
    # Clone before the first measured HTTP mutation. Preserve binary data and containers.
    $baselineHash=(Get-Content -LiteralPath $config -Raw|ConvertFrom-Json).baselineSnapshot
    Invoke-Checked @('docker','exec',$container,'pg_dump','-U','passi_contract','-d',$database,'-Fc','-f','/tmp/smarthome-baseline.dump')
    Invoke-Checked @('docker','cp',"${container}:/tmp/smarthome-baseline.dump","$results/baseline.dump")
    Invoke-Checked @('docker','run','-d','--name',$cloneContainer,'--label','passi.purpose=smarthome-contract-tests','-p','127.0.0.1::5432','-e','POSTGRES_USER=passi_contract','-e',"POSTGRES_PASSWORD=$password",'-e',"POSTGRES_DB=$database",$PostgresImage)
    $cloneStarted=$true
    $cloneBinding=(& rtk docker port $cloneContainer 5432/tcp|Out-String).Trim()
    if($LASTEXITCODE -ne 0 -or $cloneBinding -notmatch '^127\.0\.0\.1:(\d+)$'){throw 'Cannot determine isolated clone PostgreSQL port'}
    $clonePort=[int]$Matches[1]
    if($clonePort -le 1024 -or $clonePort -eq 5432 -or $clonePort -eq $port){throw 'Unsafe clone PostgreSQL port'}
    $cloneReady=$false
    for($i=0;$i -lt 60;$i++){
        & rtk docker exec $cloneContainer psql -U passi_contract -d $database -c 'select 1' 2>$null|Out-Null
        if($LASTEXITCODE -eq 0){$cloneReady=$true;break};Start-Sleep -Milliseconds 500
    }
    if(!$cloneReady){throw 'Clone PostgreSQL did not become ready'}
    Invoke-Checked @('docker','cp',"$results/baseline.dump","${cloneContainer}:/tmp/smarthome-baseline.dump")
    Invoke-Checked @('docker','exec',$cloneContainer,'pg_restore','-U','passi_contract','-d',$database,'--no-owner','--no-acl','/tmp/smarthome-baseline.dump')
    [ordered]@{baselineSnapshot=$baselineHash;dumpSha256=(Get-FileHash -LiteralPath "$results/baseline.dump" -Algorithm SHA256).Hash;referenceContainer=$container;cloneContainer=$cloneContainer}|ConvertTo-Json|Set-Content -LiteralPath "$results/baseline-evidence.json"
    Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--no-build','--filter',"TestCategory=$Suite",'--collect','XPlat Code Coverage','--settings','backend-contracts/api-coverage.runsettings','--results-directory',"$results/dotnet",'--logger','trx;LogFileName=dotnet.trx')
    $referenceNames=Counters 'dotnet'
    if((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -cne $configHash){throw 'Measured suite modified the prepared fixture configuration'}
    $coverageFiles=@(Get-ChildItem -LiteralPath "$results/dotnet" -Filter 'coverage.cobertura.xml' -Recurse|Group-Object {(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash}|ForEach-Object {$_.Group[0]})
    if($coverageFiles.Count -ne 1){throw "Expected one reference coverage report, found $($coverageFiles.Count)"}
    [xml]$coverage=Get-Content -LiteralPath $coverageFiles[0].FullName
    [ordered]@{suite=$Suite;scope='passiwebapi, Services, Repos, RedisClient, OpenIDC; includes measured fixture execution; initial migrations/key preparation excluded; paired behavioral evidence recorded separately';report=$coverageFiles[0].FullName;linesCovered=[int]$coverage.coverage.'lines-covered';linesValid=[int]$coverage.coverage.'lines-valid';branchesCovered=[int]$coverage.coverage.'branches-covered';branchesValid=[int]$coverage.coverage.'branches-valid'}|ConvertTo-Json|Set-Content -LiteralPath "$results/measured-coverage.json"
    if(!$ReferenceOnly){
        $baselineConfig=Get-Content -LiteralPath $config -Raw|ConvertFrom-Json
        $cloneConfig=Get-Content -LiteralPath $config -Raw|ConvertFrom-Json
        $cloneConfig.postgresUrl="postgresql://passi_contract:${password}@127.0.0.1:$clonePort/$database"
        $cloneConfig.container=$cloneContainer
        $before=$baselineConfig|Select-Object -Property * -ExcludeProperty postgresUrl,container|ConvertTo-Json -Depth 20 -Compress
        $after=$cloneConfig|Select-Object -Property * -ExcludeProperty postgresUrl,container|ConvertTo-Json -Depth 20 -Compress
        if($before -cne $after){throw 'Clone altered shared fixture configuration'}
        $clonePath=Join-Path $results 'synthetic-smarthome-rust.json'
        $cloneConfig|ConvertTo-Json -Depth 20|Set-Content -LiteralPath $clonePath
        $env:PASSI_CONTRACT_SMARTHOME_CONFIG=$clonePath
        $cloneHash=(Get-FileHash -LiteralPath $clonePath -Algorithm SHA256).Hash
        Invoke-Checked @('cargo','build','--manifest-path','backend-rust/Cargo.toml','--locked','--target-dir','backend-rust/target')
        $env:PASSI_RUST_LISTEN='127.0.0.1:0'
        $rust=Start-Process -FilePath 'rtk' -ArgumentList @('bypass',(Join-Path $repository 'backend-rust/target/debug/passi-backend.exe')) -WindowStyle Hidden -PassThru -RedirectStandardOutput "$results/rust.stdout.log" -RedirectStandardError "$results/rust.stderr.log"
        $address=$null
        for($i=0;$i -lt 100;$i++){
            if($rust.HasExited){throw "Rust exited: $(Get-Content "$results/rust.stderr.log" -Raw)"}
            $log=Get-Content "$results/rust.stderr.log" -Raw -ErrorAction SilentlyContinue
            if($log -match 'SmartHome TLS listening on (127\.0\.0\.1:\d+)'){$address=$Matches[1];break}
            Start-Sleep -Milliseconds 100
        }
        if(!$address){throw 'Rust did not announce loopback TLS address'}
        $env:PASSI_CONTRACT_HTTP_BASE_URL="https://$address/"
        Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--no-build','--filter',"TestCategory=$Suite",'--results-directory',"$results/rust",'--logger','trx;LogFileName=rust.trx')
        $rustNames=Counters 'rust'
        if(@(Compare-Object $referenceNames $rustNames).Count -ne 0){throw 'SmartHome case names differ'}
        if((Get-FileHash -LiteralPath $clonePath -Algorithm SHA256).Hash -cne $cloneHash){throw 'Rust suite changed fixture configuration'}
    }
    Write-Output "Retained SmartHome parity evidence: $results"
} finally {
    try {if($rust -and !$rust.HasExited){$rust.Kill($true);$rust.WaitForExit()}}
    finally {
        try {if($cloneStarted){& rtk docker stop $cloneContainer};if($started){& rtk docker stop $container};Write-Output "Retained SmartHome containers: $container $cloneContainer"}
        finally {foreach($name in $names){[Environment]::SetEnvironmentVariable($name,$(if($null -eq $saved[$name]){[System.Management.Automation.Language.NullString]::Value}else{$saved[$name]}))};Pop-Location}
    }
}
