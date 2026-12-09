param([switch]$ReferenceOnly, [switch]$IdentityApi, [switch]$OwnedClientDeletionApi, [switch]$LoginApi, [switch]$CheckApi, [switch]$CheckRegisteredClientApi, [switch]$MetadataApi, [switch]$LogoutApi, [switch]$LogoutRegisteredClientApi, [switch]$LogoutResidualApi, [switch]$InboundMappingApi, [switch]$TokenReferenceApi, [switch]$TokenApi, [switch]$TokenRegisteredClientApi, [string]$CategoryFilter = 'TestCategory=OidcUserLoggedInHttp')
function Set-ContractEnvironment([string]$Name,$Value){
    if($null -eq $Value){[Environment]::SetEnvironmentVariable($Name,[System.Management.Automation.Language.NullString]::Value)}
    else{[Environment]::SetEnvironmentVariable($Name,[string]$Value)}
}
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repository=Split-Path -Parent $PSScriptRoot
$results=Join-Path $repository ('BackendContractTests/TestResults/oidc-http-parity-'+[Guid]::NewGuid().ToString('N'))
$names=@('PASSI_CONTRACT_HTTP_BASE_URL','PASSI_CONTRACT_OIDC_CONFIG','PASSI_OIDC_ISSUER','PASSI_OIDC_JWKS_PATH','PASSI_RUST_LISTEN','PASSI_POSTGRES_URL','PASSI_REDIS_URL','PASSI_SESSION_TIMEOUT_SECONDS','PASSI_CONTRACT_NOTIFICATION_DIR','PASSI_DO_NOT_SEND_MAIL','PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION')
$saved=@{}; foreach($name in $names){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$identityNames=@('PASSI_OIDC_POSTGRES_URL','PASSI_OIDC_CLIENT_MANAGEMENT_CLIENT_IDS','PASSI_CONTRACT_IDENTITY_RUN_ID')
foreach($name in $identityNames){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$names += $identityNames
$loginNames=@('PASSI_OIDC_LOGIN_BACKEND_URL','PASSI_CONTRACT_LOGIN_BACKEND_URL')
foreach($name in $loginNames){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$names += $loginNames
$checkNames=@('PASSI_OIDC_CHECK_REDIS_URL','PASSI_OIDC_CHECK_BACKEND_URL','PASSI_CONTRACT_CHECK_REDIS_URL','PASSI_CONTRACT_CHECK_BACKEND_URL','PASSI_CONTRACT_CHECK_RUN_ID')
foreach($name in $checkNames){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$names += $checkNames
$metadataNames=@('PASSI_OIDC_METADATA_KEY_ID','PASSI_CONTRACT_METADATA_RUN_ID')
foreach($name in $metadataNames){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$names += $metadataNames
$logoutName='PASSI_CONTRACT_LOGOUT_RUN_ID'
$saved[$logoutName]=[Environment]::GetEnvironmentVariable($logoutName)
$names += $logoutName
$saved['PASSI_CONTRACT_LOGOUT_REDIS_URL']=[Environment]::GetEnvironmentVariable('PASSI_CONTRACT_LOGOUT_REDIS_URL')
$names += 'PASSI_CONTRACT_LOGOUT_REDIS_URL'
$tokenNames=@('PASSI_CONTRACT_TOKEN_CONSUMPTION_AUTHORIZATION','PASSI_CONTRACT_TOKEN_RUN_ID','PASSI_CONTRACT_TOKEN_REDIS_URL','PASSI_OIDC_TOKEN_REDIS_URL','PASSI_OIDC_TOKEN_SIGNING_KEY_PATH','PASSI_OIDC_TOKEN_KEY_ID')
foreach($name in $tokenNames){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$names += $tokenNames
$metadata=$null; $rust=$null
function Invoke-Checked([string[]]$Arguments){ & rtk @Arguments; if($LASTEXITCODE -ne 0){throw "Command failed ($LASTEXITCODE): $($Arguments -join ' ')"} }
function Counters([string]$target){
    [xml]$trx=Get-Content -LiteralPath "$results/$target/$target.trx"
    $count=$trx.TestRun.ResultSummary.Counters
    if([int]$count.executed -eq 0 -or [int]$count.total -ne [int]$count.executed -or [int]$count.passed -ne [int]$count.executed){throw "$target suite failed or skipped cases"}
    if($LogoutResidualApi -and [int]$count.passed -ne 30){throw "$target residual suite must execute exactly30 cases"}
    if($InboundMappingApi -and [int]$count.passed -ne 298){throw "$target inbound mapping suite must execute exactly298 cases"}
    Write-Host "$target OIDC API cases: $($count.passed) passed"
    return @($trx.TestRun.Results.UnitTestResult | ForEach-Object {$_.testName} | Sort-Object)
}
Push-Location $repository
try {
    if($InboundMappingApi){
        if(!$LogoutApi -or !$LogoutRegisteredClientApi -or $LogoutResidualApi -or $IdentityApi -or $OwnedClientDeletionApi -or $LoginApi -or $CheckApi -or $CheckRegisteredClientApi -or $MetadataApi -or $TokenReferenceApi -or $TokenApi -or $TokenRegisteredClientApi -or $CategoryFilter -cne 'TestCategory=OidcInboundMappingHttp'){
            throw 'InboundMappingApi requires only both logout modes and the exact inbound mapping category.'
        }
    }elseif($CategoryFilter -match 'TestCategory\s*(?:=|~)\s*OidcInboundMappingHttp'){
        throw 'Inbound mapping category selection requires InboundMappingApi.'
    }
    if($LogoutResidualApi){
        if(!$LogoutApi -or !$LogoutRegisteredClientApi -or $IdentityApi -or $OwnedClientDeletionApi -or $LoginApi -or $CheckApi -or $CheckRegisteredClientApi -or $MetadataApi -or $TokenReferenceApi -or $TokenApi -or $TokenRegisteredClientApi -or $CategoryFilter -cne 'TestCategory=OidcLogoutResidualHttp'){
            throw 'LogoutResidualApi requires only both logout modes and the exact residual category.'
        }
    }elseif($CategoryFilter -match 'TestCategory\s*(?:=|~)\s*OidcLogoutResidualHttp'){
        throw 'Residual category selection requires LogoutResidualApi.'
    }
    if($CategoryFilter -match 'TestCategory\s*(?:=|~)\s*OidcClaimSortReference'){
        throw 'Algorithm characterization is .NET-only; use its dedicated supplemental runner.'
    }
    if($OwnedClientDeletionApi){
        if(!$IdentityApi -or $LoginApi -or $CheckApi -or $CheckRegisteredClientApi -or $MetadataApi -or $LogoutApi -or $LogoutRegisteredClientApi -or $TokenReferenceApi -or $TokenApi -or $TokenRegisteredClientApi -or $CategoryFilter -cne 'TestCategory=OidcClientsDeleteHttp'){
            throw 'OwnedClientDeletionApi requires only IdentityApi and the exact standalone deletion category.'
        }
        $deletePg=$null
        if($env:PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION -cne 'fixture-owned-only' -or
            $env:PASSI_CONTRACT_IDENTITY_RUN_ID -cnotmatch '^[a-f0-9]{32}$' -or
            ![Uri]::TryCreate($env:PASSI_OIDC_POSTGRES_URL,[UriKind]::Absolute,[ref]$deletePg) -or
            $deletePg.Scheme -ne 'postgresql' -or $deletePg.Host -ne '127.0.0.1' -or $deletePg.Port -le 1024 -or $deletePg.Port -eq 5432 -or
            $deletePg.UserInfo -cnotmatch '^passi_contract:[a-f0-9]{32}$' -or
            $deletePg.AbsolutePath -cne "/passi_identity_contract_$($env:PASSI_CONTRACT_IDENTITY_RUN_ID)" -or $deletePg.Query -ne '' -or $deletePg.Fragment -ne ''){
            throw 'Owned deletion requires explicit scope and a matching isolated Identity database.'
        }
        $deleteRecord=Join-Path $repository ".codex-remote-attachments/identity-contract-$($env:PASSI_CONTRACT_IDENTITY_RUN_ID).json"
        if(!(Test-Path -LiteralPath $deleteRecord)){throw 'Owned deletion requires the fresh dedicated wrapper resource record.'}
        $deleteEvidence=Get-Content -LiteralPath $deleteRecord -Raw|ConvertFrom-Json
        if($deleteEvidence.run -cne $env:PASSI_CONTRACT_IDENTITY_RUN_ID -or $deleteEvidence.url -cne $env:PASSI_OIDC_POSTGRES_URL -or
            $deleteEvidence.container -cne "passi-identity-contract-$($env:PASSI_CONTRACT_IDENTITY_RUN_ID)" -or
            $deleteEvidence.scope -cne 'new-fixture-owned-registered-client-rows-only'){
            throw 'Owned deletion resource record does not match the dedicated wrapper.'
        }
    }else{
        Set-ContractEnvironment 'PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION' $null
        if($CategoryFilter -match 'TestCategory\s*(?:=|~)\s*OidcClientsDeleteHttp'){
            throw 'Deletion category selection requires OwnedClientDeletionApi.'
        }
    }
    if(!$LogoutRegisteredClientApi){Set-ContractEnvironment $logoutName $null;Set-ContractEnvironment 'PASSI_CONTRACT_LOGOUT_REDIS_URL' $null}
    if($LogoutRegisteredClientApi -and !$LogoutApi){throw 'Registered logout requires LogoutApi'}
    $logoutCategory=if($InboundMappingApi){'TestCategory=OidcInboundMappingHttp'}elseif($LogoutResidualApi){'TestCategory=OidcLogoutResidualHttp'}elseif($LogoutRegisteredClientApi){'TestCategory=OidcLogoutHttp|TestCategory=OidcLogoutRegisteredHttp'}else{'TestCategory=OidcLogoutHttp'}
    if($LogoutRegisteredClientApi){
        $logoutRedis=$null; $logoutPg=$null
        if($env:PASSI_CONTRACT_LOGOUT_RUN_ID -cnotmatch '^[a-f0-9]{32}$' -or
            $env:PASSI_CONTRACT_IDENTITY_RUN_ID -cne $env:PASSI_CONTRACT_LOGOUT_RUN_ID -or
            ![Uri]::TryCreate($env:PASSI_CONTRACT_LOGOUT_REDIS_URL,[UriKind]::Absolute,[ref]$logoutRedis) -or
            $logoutRedis.Scheme -ne 'redis' -or $logoutRedis.Host -ne '127.0.0.1' -or $logoutRedis.Port -le 1024 -or $logoutRedis.Port -eq 6379 -or
            $logoutRedis.UserInfo -cnotmatch '^[a-f0-9]{32}$' -or $logoutRedis.AbsolutePath -ne '/0' -or $logoutRedis.Query -ne '' -or $logoutRedis.Fragment -ne '' -or
            ![Uri]::TryCreate($env:PASSI_OIDC_POSTGRES_URL,[UriKind]::Absolute,[ref]$logoutPg) -or
            $logoutPg.Scheme -ne 'postgresql' -or $logoutPg.Host -ne '127.0.0.1' -or $logoutPg.Port -le 1024 -or $logoutPg.Port -eq 5432 -or
            $logoutPg.UserInfo -cnotmatch '^passi_contract:[a-f0-9]{32}$' -or $logoutPg.AbsolutePath -cne "/passi_identity_contract_$($env:PASSI_CONTRACT_LOGOUT_RUN_ID)" -or $logoutPg.Query -ne '' -or $logoutPg.Fragment -ne ''){
            throw 'Registered logout requires matching isolated loopback Redis and PostgreSQL.'
        }
        $logoutRecord=Join-Path $repository ".codex-remote-attachments/logout-contract-$($env:PASSI_CONTRACT_LOGOUT_RUN_ID).json"
        if(!(Test-Path -LiteralPath $logoutRecord)){throw 'Registered logout requires the fresh wrapper resource record.'}
        $logoutEvidence=Get-Content -LiteralPath $logoutRecord -Raw|ConvertFrom-Json
        if($logoutEvidence.run -cne $env:PASSI_CONTRACT_LOGOUT_RUN_ID -or
            $logoutEvidence.redisUrl -cne $env:PASSI_CONTRACT_LOGOUT_REDIS_URL -or
            $logoutEvidence.postgresUrl -cne $env:PASSI_OIDC_POSTGRES_URL -or
            $logoutEvidence.container -cne "passi-logout-contract-$($env:PASSI_CONTRACT_LOGOUT_RUN_ID)" -or
            $logoutEvidence.postgresContainer -cne "passi-logout-identity-contract-$($env:PASSI_CONTRACT_LOGOUT_RUN_ID)"){
            throw 'Registered logout fixture resource record mismatch.'
        }
        Set-ContractEnvironment 'PASSI_OIDC_CLIENT_MANAGEMENT_CLIENT_IDS' $null
    }
    if($LogoutApi -and ($IdentityApi -or $LoginApi -or $CheckApi -or $MetadataApi -or $TokenApi -or $TokenReferenceApi -or $CategoryFilter -cne $logoutCategory)){
        throw 'LogoutApi requires its standalone anonymous logout fixture.'
    }
    if($TokenRegisteredClientApi -and !$TokenApi -and !$TokenReferenceApi){throw 'Registered token clients require an explicit token mode.'}
    if(!$TokenReferenceApi -and !$TokenApi){foreach($name in $tokenNames){Set-ContractEnvironment $name $null}}
    else {
        $tokenRedis=$null
        $tokenCategory=if($TokenRegisteredClientApi){'TestCategory=OidcTokenRegisteredClientHttp'}else{@('TestCategory=OidcTokenExchangeHttp','TestCategory=OidcTokenClaimCollisionHttp')}
        if(($TokenReferenceApi -and (!$ReferenceOnly -or $TokenApi)) -or $IdentityApi -or $LoginApi -or $CheckApi -or $MetadataApi -or $CategoryFilter -cnotin $tokenCategory){
            throw 'Token API modes require the standalone token category; TokenReferenceApi requires ReferenceOnly and excludes TokenApi.'
        }
        if($env:PASSI_CONTRACT_TOKEN_CONSUMPTION_AUTHORIZATION -cne 'fixture-owned-only' -or
            $env:PASSI_CONTRACT_TOKEN_RUN_ID -cnotmatch '^[a-f0-9]{32}$' -or
            ![Uri]::TryCreate($env:PASSI_CONTRACT_TOKEN_REDIS_URL,[UriKind]::Absolute,[ref]$tokenRedis) -or
            $tokenRedis.Scheme -ne 'redis' -or $tokenRedis.Host -ne '127.0.0.1' -or $tokenRedis.Port -le 1024 -or $tokenRedis.Port -eq 6379 -or
            $tokenRedis.UserInfo -cnotmatch '^[a-f0-9]{32}$' -or $tokenRedis.AbsolutePath -ne '/0' -or $tokenRedis.Query -ne '' -or $tokenRedis.Fragment -ne ''){
            throw 'TokenReferenceApi requires explicit fixture-owned consumption permission and isolated Redis configuration.'
        }
        $tokenRecord=Join-Path $repository ".codex-remote-attachments/token-contract-$($env:PASSI_CONTRACT_TOKEN_RUN_ID).json"
        if(!(Test-Path -LiteralPath $tokenRecord)){throw 'TokenReferenceApi requires the fresh wrapper resource record.'}
        $tokenEvidence=Get-Content -LiteralPath $tokenRecord -Raw|ConvertFrom-Json
        if($tokenEvidence.run -cne $env:PASSI_CONTRACT_TOKEN_RUN_ID -or $tokenEvidence.redisUrl -cne $env:PASSI_CONTRACT_TOKEN_REDIS_URL -or
            $tokenEvidence.container -cne "passi-token-contract-$($env:PASSI_CONTRACT_TOKEN_RUN_ID)"){
            throw 'TokenReferenceApi fixture resource record mismatch.'
        }
        if($TokenRegisteredClientApi){
            $tokenPg=$null
            if($env:PASSI_CONTRACT_IDENTITY_RUN_ID -cne $env:PASSI_CONTRACT_TOKEN_RUN_ID -or
                ![Uri]::TryCreate($env:PASSI_OIDC_POSTGRES_URL,[UriKind]::Absolute,[ref]$tokenPg) -or
                $tokenPg.Scheme -ne 'postgresql' -or $tokenPg.Host -ne '127.0.0.1' -or $tokenPg.Port -le 1024 -or $tokenPg.Port -eq 5432 -or
                $tokenPg.UserInfo -cnotmatch '^passi_contract:[a-f0-9]{32}$' -or $tokenPg.AbsolutePath -cne "/passi_identity_contract_$($env:PASSI_CONTRACT_TOKEN_RUN_ID)" -or
                $tokenPg.Query -ne '' -or $tokenPg.Fragment -ne '' -or
                $tokenEvidence.postgresUrl -cne $env:PASSI_OIDC_POSTGRES_URL -or
                $tokenEvidence.postgresContainer -cne "passi-token-identity-contract-$($env:PASSI_CONTRACT_TOKEN_RUN_ID)"){
                throw 'Registered token clients require matching freshly isolated PostgreSQL configuration.'
            }
            Set-ContractEnvironment 'PASSI_OIDC_CLIENT_MANAGEMENT_CLIENT_IDS' $null
        }
        # Never inherit a signing key or runtime Redis endpoint from the caller.
        foreach($name in @('PASSI_OIDC_TOKEN_REDIS_URL','PASSI_OIDC_TOKEN_SIGNING_KEY_PATH','PASSI_OIDC_TOKEN_KEY_ID')){Set-ContractEnvironment $name $null}
    }
    foreach($name in $metadataNames){Set-ContractEnvironment $name $null}
    if($MetadataApi -and ($IdentityApi -or $LoginApi -or $CheckApi -or $CategoryFilter -cne 'TestCategory=OidcMetadataHttp')){
        throw 'MetadataApi is restricted to the standalone OidcMetadataHttp fixture.'
    }
    if(!$CheckApi){foreach($name in $checkNames){Set-ContractEnvironment $name $null}}
    else {
        $checkRedis=$null; $checkBackend=$null
        if($env:PASSI_CONTRACT_CHECK_RUN_ID -cnotmatch '^[a-f0-9]{32}$' -or
            ![Uri]::TryCreate($env:PASSI_OIDC_CHECK_REDIS_URL,[UriKind]::Absolute,[ref]$checkRedis) -or
            $checkRedis.Scheme -ne 'redis' -or $checkRedis.Host -ne '127.0.0.1' -or $checkRedis.Port -le 1024 -or $checkRedis.Port -eq 6379 -or
            $checkRedis.UserInfo -cnotmatch '^[a-f0-9]{32}$' -or $checkRedis.AbsolutePath -ne '/0' -or $checkRedis.Query -ne '' -or $checkRedis.Fragment -ne '' -or
            $env:PASSI_OIDC_CHECK_REDIS_URL -cne $env:PASSI_CONTRACT_CHECK_REDIS_URL -or
            ![Uri]::TryCreate($env:PASSI_OIDC_CHECK_BACKEND_URL,[UriKind]::Absolute,[ref]$checkBackend) -or
            $checkBackend.Scheme -ne 'http' -or $checkBackend.Host -ne '127.0.0.1' -or $checkBackend.Port -le 1024 -or
            $checkBackend.AbsolutePath -ne '/' -or $checkBackend.UserInfo -ne '' -or $checkBackend.Query -ne '' -or $checkBackend.Fragment -ne '' -or
            $env:PASSI_OIDC_CHECK_BACKEND_URL -cne $env:PASSI_CONTRACT_CHECK_BACKEND_URL){
            throw 'CheckApi requires matching isolated loopback Redis and HTTP fixture configuration.'
        }
        if($CheckRegisteredClientApi){
            $checkPg=$null
            if($env:PASSI_CONTRACT_IDENTITY_RUN_ID -cne $env:PASSI_CONTRACT_CHECK_RUN_ID -or
                ![Uri]::TryCreate($env:PASSI_OIDC_POSTGRES_URL,[UriKind]::Absolute,[ref]$checkPg) -or
                $checkPg.Scheme -ne 'postgresql' -or $checkPg.Host -ne '127.0.0.1' -or $checkPg.Port -le 1024 -or $checkPg.Port -eq 5432 -or
                $checkPg.UserInfo -notmatch '^passi_contract:[a-f0-9]{32}$' -or $checkPg.AbsolutePath -cne "/passi_identity_contract_$($env:PASSI_CONTRACT_CHECK_RUN_ID)" -or
                $checkPg.Query -ne '' -or $checkPg.Fragment -ne ''){ throw 'Check registered-client mode requires matching isolated PostgreSQL configuration.' }
        }
    }
    if(!$IdentityApi -and !$TokenRegisteredClientApi -and !$CheckRegisteredClientApi -and !$LogoutRegisteredClientApi){Set-ContractEnvironment 'PASSI_OIDC_POSTGRES_URL' $null;Set-ContractEnvironment 'PASSI_OIDC_CLIENT_MANAGEMENT_CLIENT_IDS' $null;Set-ContractEnvironment 'PASSI_CONTRACT_IDENTITY_RUN_ID' $null}
    if(!$LoginApi){foreach($name in $loginNames){Set-ContractEnvironment $name $null}}
    else {
        $dependency=$null
        if(![Uri]::TryCreate($env:PASSI_OIDC_LOGIN_BACKEND_URL,[UriKind]::Absolute,[ref]$dependency) -or
            $dependency.Scheme -ne 'http' -or $dependency.Host -ne '127.0.0.1' -or $dependency.Port -le 1024 -or
            $dependency.AbsolutePath -ne '/' -or $dependency.UserInfo -ne '' -or $dependency.Query -ne '' -or $dependency.Fragment -ne '' -or
            $env:PASSI_OIDC_LOGIN_BACKEND_URL -cne $env:PASSI_CONTRACT_LOGIN_BACKEND_URL){
            throw 'LoginApi requires identical explicit synthetic loopback dependency URLs.'
        }
    }
    if(!$OwnedClientDeletionApi){$CategoryFilter="($CategoryFilter)&TestCategory!=OidcClientsDeleteHttp"}
    if(!$LogoutResidualApi){$CategoryFilter="($CategoryFilter)&TestCategory!=OidcLogoutResidualHttp"}
    if(!$InboundMappingApi){$CategoryFilter="($CategoryFilter)&TestCategory!=OidcInboundMappingHttp"}
    $CategoryFilter="($CategoryFilter)&TestCategory!=OidcClaimSortReference"
    # New measurements use one fixed runtime scope; historical reports remain intact.
    $runtimeCoverage=$true
    $coverageSettings=if($runtimeCoverage){'backend-contracts/core-runtime-api-coverage.runsettings'}else{'backend-contracts/api-coverage.runsettings'}
    New-Item -ItemType Directory -Path $results -Force | Out-Null
    $socket=[Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback,0);$socket.Start();$port=$socket.LocalEndpoint.Port;$socket.Stop()
    $rsa=[Security.Cryptography.RSA]::Create(2048)
    try {
        $public=$rsa.ExportParameters($false)
        $kid=[Guid]::NewGuid().ToString('N')
        $n=[Convert]::ToBase64String($public.Modulus).TrimEnd('=').Replace('+','-').Replace('/','_')
        $e=[Convert]::ToBase64String($public.Exponent).TrimEnd('=').Replace('+','-').Replace('/','_')
        $issuer="http://127.0.0.1:$port/openidc"
        $jwks=Join-Path $results 'jwks.json'
        $keys=@(@{kty='RSA';kid=$kid;n=$n;e=$e;use='sig'})
        $extraKeys=@{}
        foreach($size in @(512,2048)){
            $extra=[Security.Cryptography.RSA]::Create($size)
            try {
                $parameters=$extra.ExportParameters($false)
                $extraKid=[Guid]::NewGuid().ToString('N')
                $keys+=@{kty='RSA';kid=$extraKid;n=[Convert]::ToBase64String($parameters.Modulus).TrimEnd('=').Replace('+','-').Replace('/','_');e=[Convert]::ToBase64String($parameters.Exponent).TrimEnd('=').Replace('+','-').Replace('/','_');use='sig'}
                $extraKeys["rsa$size"]=@{keyId=$extraKid;privateKeyPem=$extra.ExportPkcs8PrivateKeyPem()}
            } finally {$extra.Dispose()}
        }
        @{keys=$keys}|ConvertTo-Json -Depth 5|Set-Content -LiteralPath $jwks
        $config=Join-Path $results 'synthetic-oidc.json'
        @{issuer=$issuer;keyId=$kid;privateKeyPem=$rsa.ExportPkcs8PrivateKeyPem();extraKeys=$extraKeys;jwksUri="$issuer/jwks";jwksPath=$jwks}|ConvertTo-Json -Depth 5|Set-Content -LiteralPath $config
        if($TokenApi){
            $signingKey=Join-Path $results 'synthetic-token-signing.pem'
            $rsa.ExportPkcs8PrivateKeyPem()|Set-Content -LiteralPath $signingKey
            $env:PASSI_OIDC_TOKEN_SIGNING_KEY_PATH=$signingKey
            $env:PASSI_OIDC_TOKEN_KEY_ID=$kid
            $env:PASSI_OIDC_TOKEN_REDIS_URL=$env:PASSI_CONTRACT_TOKEN_REDIS_URL
        }
    } finally {$rsa.Dispose()}
    $residualHashes=if($LogoutResidualApi -or $InboundMappingApi){@((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash,(Get-FileHash -LiteralPath $jwks -Algorithm SHA256).Hash)}else{@()}
    $env:PASSI_CONTRACT_OIDC_CONFIG=$config;$env:PASSI_OIDC_ISSUER=$issuer;$env:PASSI_OIDC_JWKS_PATH=$jwks
    if($LogoutApi -and !$LogoutRegisteredClientApi){$env:PASSI_CONTRACT_LOGOUT_RUN_ID=[Guid]::NewGuid().ToString('N')}
    if($MetadataApi){
        # Publish only the freshly generated designated signing key, never every
        # validation key in the trust file or an inherited caller-provided key ID.
        $env:PASSI_OIDC_METADATA_KEY_ID=$kid
        $env:PASSI_CONTRACT_METADATA_RUN_ID=[Guid]::NewGuid().ToString('N')
    }
    Set-ContractEnvironment 'PASSI_CONTRACT_HTTP_BASE_URL' $null;Set-ContractEnvironment 'PASSI_POSTGRES_URL' $null;Set-ContractEnvironment 'PASSI_REDIS_URL' $null
    Set-ContractEnvironment 'PASSI_SESSION_TIMEOUT_SECONDS' $null;Set-ContractEnvironment 'PASSI_CONTRACT_NOTIFICATION_DIR' $null;Set-ContractEnvironment 'PASSI_DO_NOT_SEND_MAIL' $null
    $metadata=Start-Process -FilePath 'pwsh' -ArgumentList @('-NoProfile','-File',('"'+(Join-Path $PSScriptRoot 'serve-oidc-contract-metadata.ps1')+'"'),'-Config',('"'+$config+'"')) -WindowStyle Hidden -PassThru -RedirectStandardOutput "$results/metadata.stdout.log" -RedirectStandardError "$results/metadata.stderr.log"
    $ready=$false
    for($i=0;$i -lt 50;$i++){
        if($metadata.HasExited){throw "Metadata helper exited: $(Get-Content "$results/metadata.stderr.log" -Raw)"}
        try {$null=Invoke-RestMethod "$issuer/.well-known/openid-configuration" -TimeoutSec 1;$ready=$true;break}catch{Start-Sleep -Milliseconds 100}
    }
    if(!$ready){throw 'Metadata helper failed readiness'}
    Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--filter',$CategoryFilter,'--collect','XPlat Code Coverage','--settings',$coverageSettings,'--results-directory',"$results/dotnet",'--logger','trx;LogFileName=dotnet.trx')
    $referenceNames=Counters 'dotnet'
    if($LogoutResidualApi -or $InboundMappingApi){
        $currentHashes=@((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash,(Get-FileHash -LiteralPath $jwks -Algorithm SHA256).Hash)
        if(@(Compare-Object $residualHashes $currentHashes -SyncWindow 0).Count -ne 0){throw 'Residual signing/trust configuration changed during target execution'}
    }
    $coverageFiles=@(Get-ChildItem -LiteralPath "$results/dotnet" -Filter 'coverage.cobertura.xml' -Recurse | Group-Object { (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash } | ForEach-Object { $_.Group[0] })
    if($coverageFiles.Count -ne 1){throw "Expected one reference coverage report, found $($coverageFiles.Count)"}
    if($runtimeCoverage){
        $baseline=Join-Path $repository 'backend-contracts/core-runtime-coverage-baseline.v2.json'
        if(!(Test-Path -LiteralPath $baseline)){throw 'Missing core-runtime coverage baseline v2'}
        Invoke-Checked @('pwsh','-NoProfile','-File','scripts/write-backend-coverage-baseline.ps1','-Report',$coverageFiles[0].FullName,'-Output',$baseline,'-CoverageSettings',$coverageSettings,'-Verify')
    }
    [xml]$coverage=Get-Content -LiteralPath $coverageFiles[0].FullName
    $measurement=[ordered]@{
        scope='Eleven core runtime assemblies; includes measured fixture execution; framework excluded; not entire backend'
        report=$coverageFiles[0].FullName
        linesCovered=[int]$coverage.coverage.'lines-covered'
        linesValid=[int]$coverage.coverage.'lines-valid'
        branchesCovered=[int]$coverage.coverage.'branches-covered'
        branchesValid=[int]$coverage.coverage.'branches-valid'
    }
    $measurement | ConvertTo-Json | Set-Content -LiteralPath "$results/measured-coverage.json"
    Write-Output ".NET measured assembly scope: $($measurement.linesCovered)/$($measurement.linesValid) lines; $($measurement.branchesCovered)/$($measurement.branchesValid) branches. This is not whole-backend coverage."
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
        Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--no-build','--filter',$CategoryFilter,'--results-directory',"$results/rust",'--logger','trx;LogFileName=rust.trx')
        $rustNames=Counters 'rust'
    if($LogoutResidualApi -or $InboundMappingApi){
        $currentHashes=@((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash,(Get-FileHash -LiteralPath $jwks -Algorithm SHA256).Hash)
        if(@(Compare-Object $residualHashes $currentHashes -SyncWindow 0).Count -ne 0){throw 'Residual signing/trust configuration changed during target execution'}
    }
        if(@(Compare-Object $referenceNames $rustNames).Count -ne 0){throw 'Case names differ between runtimes'}
    }
    Write-Output "Retained OIDC parity evidence: $results"
} finally {
    try { foreach($process in @($rust,$metadata)){if($process -and !$process.HasExited){$process.Kill($true);$process.WaitForExit()}} }
    finally { foreach($name in $names){Set-ContractEnvironment $name $saved[$name]}; Pop-Location }
}







