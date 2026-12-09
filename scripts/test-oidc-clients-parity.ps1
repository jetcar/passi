param([switch]$ReferenceOnly,[ValidateSet('Default','Configured','Whitespace','EmptyList')][string]$Policy='Default',[string]$PostgresImage='postgres:15.5',[string]$CategoryFilter='TestCategory=OidcClientsHttp&TestCategory!=OidcClientsDeleteHttp')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
if($CategoryFilter -match 'TestCategory\s*(?:=|~)\s*OidcClientsDeleteHttp'){
    throw 'Deletion cases require the dedicated test-oidc-clients-delete-parity.ps1 runner.'
}
$CategoryFilter="($CategoryFilter)&TestCategory!=OidcClientsDeleteHttp"
$repository=Split-Path -Parent $PSScriptRoot
$run=[Guid]::NewGuid().ToString('N')
$container="passi-identity-contract-$run"
$database="passi_identity_contract_$run"
$saved=@{}
foreach($key in @('PASSI_OIDC_POSTGRES_URL','PASSI_OIDC_CLIENT_MANAGEMENT_CLIENT_IDS','PASSI_CONTRACT_IDENTITY_RUN_ID')){$saved[$key]=[Environment]::GetEnvironmentVariable($key)}
$started=$false
Push-Location $repository
try {
    $password=[Guid]::NewGuid().ToString('N')
    & rtk docker run -d --name $container --label passi.purpose=rust-identity-contract-tests -p '127.0.0.1::5432' -e POSTGRES_USER=passi_contract -e "POSTGRES_PASSWORD=$password" -e "POSTGRES_DB=$database" $PostgresImage
    if($LASTEXITCODE -ne 0){throw 'Identity PostgreSQL container failed to start'}
    $started=$true
    $binding=(& rtk docker port $container 5432/tcp|Out-String).Trim()
    if($LASTEXITCODE -ne 0 -or $binding -notmatch '^127\.0\.0\.1:(\d+)$'){throw 'Cannot determine isolated Identity port'}
    $port=$Matches[1]
    $ready=$false
    for($i=0;$i -lt 60;$i++){
        & rtk docker exec $container pg_isready -U passi_contract -d $database 2>$null|Out-Null
        if($LASTEXITCODE -eq 0){$ready=$true;break}; Start-Sleep -Milliseconds 500
    }
    if(!$ready){throw 'Identity PostgreSQL did not become ready'}
    $env:PASSI_OIDC_POSTGRES_URL="postgresql://passi_contract:${password}@127.0.0.1:$port/$database"
    $env:PASSI_CONTRACT_IDENTITY_RUN_ID=$run
    $env:PASSI_OIDC_CLIENT_MANAGEMENT_CLIENT_IDS=switch($Policy){'Default'{''};'Configured'{" ContractWeb, , ContractMobile ,ContractWeb "};'Whitespace'{" `t "};'EmptyList'{',,,'}}
    $record=Join-Path $repository ".codex-remote-attachments/identity-contract-$run.json"
    New-Item -ItemType Directory -Path (Split-Path -Parent $record) -Force | Out-Null
    @{container=$container;run=$run;url=$env:PASSI_OIDC_POSTGRES_URL;policy=$Policy;allowlist=$env:PASSI_OIDC_CLIENT_MANAGEMENT_CLIENT_IDS}|ConvertTo-Json|Set-Content -LiteralPath $record
    & (Join-Path $PSScriptRoot 'test-oidc-http-parity.ps1') -IdentityApi -ReferenceOnly:$ReferenceOnly -CategoryFilter $CategoryFilter
} finally {
    try {if($started){& rtk docker stop $container;Write-Output "Retained Identity container: $container"}}
    finally {foreach($key in $saved.Keys){[Environment]::SetEnvironmentVariable($key,$saved[$key])};Pop-Location}
}
