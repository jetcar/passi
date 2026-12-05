param([switch]$AllowFixtureOwnedConsumption, [switch]$AgainstRust, [switch]$RegisteredClients, [switch]$ClaimCollisions, [string]$RedisImage='redis:7.2.3', [string]$PostgresImage='postgres:15.5')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
# Explicit opt-in; the user authorized fixture-owned code/token consumption on 2026-12-03.
# Refuse before creating files, starting Docker, or invoking any external command.
if(!$AllowFixtureOwnedConsumption){throw 'Explicit permission is required: -AllowFixtureOwnedConsumption consumes only newly fixture-owned synthetic authorization codes.'}
if($ClaimCollisions -and $RegisteredClients){throw 'Select one token contract suite'}
$repository=Split-Path -Parent $PSScriptRoot
$run=[Guid]::NewGuid().ToString('N')
$container="passi-token-contract-$run"
$names=@('PASSI_CONTRACT_TOKEN_CONSUMPTION_AUTHORIZATION','PASSI_CONTRACT_TOKEN_RUN_ID','PASSI_CONTRACT_TOKEN_REDIS_URL','PASSI_OIDC_POSTGRES_URL','PASSI_CONTRACT_IDENTITY_RUN_ID')
$saved=@{}; foreach($name in $names){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$started=$false
$postgresStarted=$false
$postgresContainer="passi-token-identity-contract-$run"
Push-Location $repository
try {
    $password=[Guid]::NewGuid().ToString('N')
    & rtk docker run -d --name $container --label passi.purpose=token-exchange-contract-tests -p '127.0.0.1::6379' $RedisImage redis-server --requirepass $password
    if($LASTEXITCODE -ne 0){throw 'Isolated token Redis failed to start'}
    $started=$true
    $binding=(& rtk docker port $container 6379/tcp|Out-String).Trim()
    if($LASTEXITCODE -ne 0 -or $binding -notmatch '^127\.0\.0\.1:(\d+)$'){throw 'Cannot determine isolated token Redis port'}
    $port=[int]$Matches[1]
    if($port -le 1024 -or $port -eq 6379){throw 'Isolated token Redis requires a nonstandard high port'}
    $ready=$false
    for($i=0;$i -lt 60;$i++){
        $pong=(& rtk docker exec -e "REDISCLI_AUTH=$password" $container redis-cli ping|Out-String).Trim()
        if($LASTEXITCODE -eq 0 -and $pong -eq 'PONG'){$ready=$true;break}; Start-Sleep -Milliseconds 500
    }
    if(!$ready){throw 'Isolated token Redis did not become ready'}
    if($RegisteredClients){
        $database="passi_identity_contract_$run"
        $pgPassword=[Guid]::NewGuid().ToString('N')
        & rtk docker run -d --name $postgresContainer --label passi.purpose=token-registered-client-contract-tests -p '127.0.0.1::5432' -e POSTGRES_USER=passi_contract -e "POSTGRES_PASSWORD=$pgPassword" -e "POSTGRES_DB=$database" $PostgresImage
        if($LASTEXITCODE -ne 0){throw 'Isolated token PostgreSQL failed to start'}
        $postgresStarted=$true
        $pgBinding=(& rtk docker port $postgresContainer 5432/tcp|Out-String).Trim()
        if($LASTEXITCODE -ne 0 -or $pgBinding -notmatch '^127\.0\.0\.1:(\d+)$'){throw 'Cannot determine isolated token PostgreSQL port'}
        $pgPort=[int]$Matches[1]
        if($pgPort -le 1024 -or $pgPort -eq 5432){throw 'Token PostgreSQL requires nonstandard high port'}
        $pgReady=$false
        for($i=0;$i -lt 60;$i++){
            & rtk docker exec $postgresContainer pg_isready -U passi_contract -d $database 2>$null|Out-Null
            if($LASTEXITCODE -eq 0){$pgReady=$true;break}; Start-Sleep -Milliseconds 500
        }
        if(!$pgReady){throw 'Isolated token PostgreSQL did not become ready'}
        $env:PASSI_OIDC_POSTGRES_URL="postgresql://passi_contract:${pgPassword}@127.0.0.1:$pgPort/$database"
        $env:PASSI_CONTRACT_IDENTITY_RUN_ID=$run
    }
    $env:PASSI_CONTRACT_TOKEN_CONSUMPTION_AUTHORIZATION='fixture-owned-only'
    $env:PASSI_CONTRACT_TOKEN_RUN_ID=$run
    $env:PASSI_CONTRACT_TOKEN_REDIS_URL="redis://${password}@127.0.0.1:$port/0"
    $record=Join-Path $repository ".codex-remote-attachments/token-contract-$run.json"
    New-Item -ItemType Directory -Path (Split-Path -Parent $record) -Force|Out-Null
    @{container=$container;run=$run;redisUrl=$env:PASSI_CONTRACT_TOKEN_REDIS_URL;postgresUrl=$(if($RegisteredClients){$env:PASSI_OIDC_POSTGRES_URL}else{''});postgresContainer=$(if($RegisteredClients){$postgresContainer}else{''});consumption='newly fixture-owned authorization codes and refresh tokens only'}|ConvertTo-Json|Set-Content -LiteralPath $record
    $category=if($ClaimCollisions){'TestCategory=OidcTokenClaimCollisionHttp'}elseif($RegisteredClients){'TestCategory=OidcTokenRegisteredClientHttp'}else{'TestCategory=OidcTokenExchangeHttp'}
    if($AgainstRust){
        & (Join-Path $PSScriptRoot 'test-oidc-http-parity.ps1') -TokenApi -TokenRegisteredClientApi:$RegisteredClients -CategoryFilter $category
    } else {
        & (Join-Path $PSScriptRoot 'test-oidc-http-parity.ps1') -TokenReferenceApi -ReferenceOnly -TokenRegisteredClientApi:$RegisteredClients -CategoryFilter $category
    }
} finally {
    try {if($started){& rtk docker stop $container;Write-Output "Retained token container: $container"}}
    finally {try {if($postgresStarted){& rtk docker stop $postgresContainer;Write-Output "Retained token PostgreSQL: $postgresContainer"}}
    finally {foreach($name in $saved.Keys){[Environment]::SetEnvironmentVariable($name,$saved[$name])};Pop-Location}
    }
}
