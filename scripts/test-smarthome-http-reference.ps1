#Requires -Version 7.0
param([string]$PostgresImage='postgres:15.5',[ValidateSet('SmartHomeHttp','SmartHomeCreateHttp','SmartHomeEnrollHttp','SmartHomeOwnerLifecycleHttp','SmartHomePowerHttp','SmartHomeAgentHttp','SmartHomeAgentWebSocket','SmartHomeAgentExchange','SmartHomeAgentCommands')][string]$Suite='SmartHomeHttp')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repository=Split-Path -Parent $PSScriptRoot
$run=[Guid]::NewGuid().ToString('N')
$container="passi-smarthome-contract-$run"
$database="passi_smarthome_contract_$run"
$results=Join-Path $repository "BackendContractTests/TestResults/smarthome-http-reference-$run"
$names=@('PASSI_CONTRACT_SMARTHOME_CONFIG','PASSI_CONTRACT_HTTP_BASE_URL')
$saved=@{};foreach($name in $names){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$started=$false
function Invoke-Checked([string[]]$Arguments){
    & rtk @Arguments
    if($LASTEXITCODE -ne 0){throw "SmartHome reference command failed ($LASTEXITCODE)"}
}
function Counters([string]$target){
    [xml]$trx=Get-Content -LiteralPath "$results/$target/$target.trx"
    $count=$trx.TestRun.ResultSummary.Counters
    if([int]$count.executed -eq 0 -or [int]$count.total -ne [int]$count.executed -or [int]$count.passed -ne [int]$count.executed){throw "$target SmartHome suite failed or skipped cases"}
    Write-Output "$target SmartHome HTTP cases: $($count.passed) passed"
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
        & rtk docker exec $container pg_isready -U passi_contract -d $database 2>$null|Out-Null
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
    Counters 'prepare'
    $configHash=(Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
    Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--no-build','--filter',"TestCategory=$Suite",'--collect','XPlat Code Coverage','--settings','backend-contracts/api-coverage.runsettings','--results-directory',"$results/dotnet",'--logger','trx;LogFileName=dotnet.trx')
    Counters 'dotnet'
    if((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -cne $configHash){throw 'Measured suite modified the prepared fixture configuration'}
    $coverageFiles=@(Get-ChildItem -LiteralPath "$results/dotnet" -Filter 'coverage.cobertura.xml' -Recurse|Group-Object {(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash}|ForEach-Object {$_.Group[0]})
    if($coverageFiles.Count -ne 1){throw "Expected one reference coverage report, found $($coverageFiles.Count)"}
    [xml]$coverage=Get-Content -LiteralPath $coverageFiles[0].FullName
    [ordered]@{suite=$Suite;scope='passiwebapi, Services, Repos, RedisClient, OpenIDC; includes measured fixture execution; initial migrations/key preparation excluded; reference only, no Rust parity';report=$coverageFiles[0].FullName;linesCovered=[int]$coverage.coverage.'lines-covered';linesValid=[int]$coverage.coverage.'lines-valid';branchesCovered=[int]$coverage.coverage.'branches-covered';branchesValid=[int]$coverage.coverage.'branches-valid'}|ConvertTo-Json|Set-Content -LiteralPath "$results/measured-coverage.json"
    Write-Output "Retained SmartHome reference evidence: $results"
} finally {
    try {if($started){& rtk docker stop $container;Write-Output "Retained SmartHome container: $container"}}
    finally {foreach($name in $names){[Environment]::SetEnvironmentVariable($name,$(if($null -eq $saved[$name]){[System.Management.Automation.Language.NullString]::Value}else{$saved[$name]}))};Pop-Location}
}
