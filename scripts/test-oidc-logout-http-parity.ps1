param([switch]$ReferenceOnly,[switch]$ResidualOnly,[switch]$InboundMappingOnly,[string]$RedisImage='redis:7.2.3',[string]$PostgresImage='postgres:15.5')
function Set-ContractEnvironment([string]$Name,$Value){
    if($null -eq $Value){[Environment]::SetEnvironmentVariable($Name,[System.Management.Automation.Language.NullString]::Value)}
    else{[Environment]::SetEnvironmentVariable($Name,[string]$Value)}
}
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if($ResidualOnly -and $InboundMappingOnly){throw 'ResidualOnly and InboundMappingOnly are mutually exclusive.'}
$repository=Split-Path -Parent $PSScriptRoot
$run=[Guid]::NewGuid().ToString('N')
$container="passi-logout-contract-$run"
$saved=@{}
foreach($name in @('PASSI_CONTRACT_LOGOUT_REDIS_URL','PASSI_CONTRACT_LOGOUT_RUN_ID')){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$started=$false
$postgresStarted=$false
$postgresContainer="passi-logout-identity-contract-$run"
$savedPg=@{}
foreach($name in @('PASSI_OIDC_POSTGRES_URL','PASSI_CONTRACT_IDENTITY_RUN_ID')){$savedPg[$name]=[Environment]::GetEnvironmentVariable($name)}
Push-Location $repository
try {
    $password=[Guid]::NewGuid().ToString('N')
    & rtk docker run -d --name $container --label passi.purpose=rust-logout-contract-tests -p '127.0.0.1::6379' $RedisImage redis-server --requirepass $password
    if($LASTEXITCODE -ne 0){throw 'Isolated Logout Redis failed to start'}
    $started=$true
    $binding=(& rtk docker port $container 6379/tcp|Out-String).Trim()
    if($LASTEXITCODE -ne 0 -or $binding -notmatch '^127\.0\.0\.1:(\d+)$'){throw 'Cannot determine isolated Logout Redis port'}
    $port=$Matches[1]
    $ready=$false
    for($i=0;$i -lt 60;$i++){
        $pong=(& rtk docker exec -e "REDISCLI_AUTH=$password" $container redis-cli ping|Out-String).Trim()
        if($LASTEXITCODE -eq 0 -and $pong -eq 'PONG'){$ready=$true;break}; Start-Sleep -Milliseconds 500
    }
    if(!$ready){throw 'Isolated Logout Redis did not become ready'}

        $database="passi_identity_contract_$run"; $pgPassword=[Guid]::NewGuid().ToString('N')
        & rtk docker run -d --name $postgresContainer --label passi.purpose=logout-registered-client-contract-tests -p '127.0.0.1::5432' -e POSTGRES_USER=passi_contract -e "POSTGRES_PASSWORD=$pgPassword" -e "POSTGRES_DB=$database" $PostgresImage
        if($LASTEXITCODE -ne 0){throw 'Isolated Logout PostgreSQL failed to start'}; $postgresStarted=$true
        $pgBinding=(& rtk docker port $postgresContainer 5432/tcp|Out-String).Trim()
        if($LASTEXITCODE -ne 0 -or $pgBinding -notmatch '^127\.0\.0\.1:(\d+)$'){throw 'Cannot determine isolated Logout PostgreSQL port'}
        $pgPort=[int]$Matches[1]; if($pgPort -le 1024 -or $pgPort -eq 5432){throw 'Logout PostgreSQL requires nonstandard high port'}
        $pgReady=$false; for($i=0;$i -lt 60;$i++){& rtk docker exec $postgresContainer pg_isready -U passi_contract -d $database 2>$null|Out-Null;if($LASTEXITCODE -eq 0){$pgReady=$true;break};Start-Sleep -Milliseconds 500}
        if(!$pgReady){throw 'Isolated Logout PostgreSQL did not become ready'}
        $env:PASSI_OIDC_POSTGRES_URL="postgresql://passi_contract:${pgPassword}@127.0.0.1:$pgPort/$database"; $env:PASSI_CONTRACT_IDENTITY_RUN_ID=$run
    $env:PASSI_CONTRACT_LOGOUT_REDIS_URL="redis://${password}@127.0.0.1:$port/0"
    $env:PASSI_CONTRACT_LOGOUT_RUN_ID=$run
    $record=Join-Path $repository ".codex-remote-attachments/logout-contract-$run.json"
    New-Item -ItemType Directory -Path (Split-Path -Parent $record) -Force|Out-Null
    @{container=$container;run=$run;redisUrl=$env:PASSI_CONTRACT_LOGOUT_REDIS_URL;postgresUrl=$env:PASSI_OIDC_POSTGRES_URL;postgresContainer=$postgresContainer}|ConvertTo-Json|Set-Content -LiteralPath $record
    # Both targets receive identical isolated dependencies; only the API base URL changes.
    $category = if($InboundMappingOnly){'TestCategory=OidcInboundMappingHttp'}elseif($ResidualOnly){'TestCategory=OidcLogoutResidualHttp'}else{'TestCategory=OidcLogoutHttp|TestCategory=OidcLogoutRegisteredHttp'}
    & (Join-Path $PSScriptRoot 'test-oidc-http-parity.ps1') -LogoutApi -LogoutRegisteredClientApi -LogoutResidualApi:$ResidualOnly -InboundMappingApi:$InboundMappingOnly -ReferenceOnly:$ReferenceOnly -CategoryFilter $category
} finally {
    try {if($started){& rtk docker stop $container;Write-Output "Retained Logout container: $container"}}
    finally {try {if($postgresStarted){& rtk docker stop $postgresContainer;Write-Output "Retained Logout PostgreSQL: $postgresContainer"}}
    finally {foreach($name in $saved.Keys){Set-ContractEnvironment $name $saved[$name]};foreach($name in $savedPg.Keys){Set-ContractEnvironment $name $savedPg[$name]};Pop-Location}}
}





