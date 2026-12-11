# NONCOMPILED candidate live basis SHA256 7B6802E6AD290F8A390A7544B5E8CB28272B025BB9362C52EE16DC16C987D970
# Guarded shared HTTP runner; reference and paired evidence are recorded in tasks/rust-backend.md.
param([switch]$SessionApi, [switch]$ReferenceOnly, [switch]$OwnedAuthDeletionApi,
    [ValidateSet('false', 'true')][string]$DoNotSendMail = 'false',
    [string]$CategoryFilter)
function Set-ContractEnvironment([string]$Name,$Value){
    if($null -eq $Value){[Environment]::SetEnvironmentVariable($Name,[System.Management.Automation.Language.NullString]::Value)}
    else{[Environment]::SetEnvironmentVariable($Name,[string]$Value)}
}
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = Split-Path -Parent $PSScriptRoot
$rustTargetDir = if ([string]::IsNullOrWhiteSpace($env:PASSI_RUST_TARGET_DIR)) {
    Join-Path $repository 'backend-rust/target'
} else {
    [IO.Path]::GetFullPath($env:PASSI_RUST_TARGET_DIR)
}
$run = [Guid]::NewGuid().ToString('N')
$results = Join-Path $repository "BackendContractTests/TestResults/http-parity-$run"
$savedBase = $env:PASSI_CONTRACT_HTTP_BASE_URL
$savedListen = $env:PASSI_RUST_LISTEN
$savedPostgres = $env:PASSI_POSTGRES_URL
$savedRedis = $env:PASSI_REDIS_URL
$savedTimeout = $env:PASSI_SESSION_TIMEOUT_SECONDS
$savedNotificationDirectory = $env:PASSI_CONTRACT_NOTIFICATION_DIR
$savedDoNotSendMail = $env:PASSI_CONTRACT_DO_NOT_SEND_MAIL
$savedRustDoNotSendMail = $env:PASSI_DO_NOT_SEND_MAIL
$savedAuthDeletion = @{}
foreach($key in @('PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION','PASSI_CONTRACT_AUTH_DELETION_RESOURCE_RECORD')){
    $savedAuthDeletion[$key]=[Environment]::GetEnvironmentVariable($key)
}
$savedOidc = @{}
foreach ($key in @('PASSI_CONTRACT_TOKEN_CONSUMPTION_AUTHORIZATION','PASSI_CONTRACT_TOKEN_RUN_ID','PASSI_CONTRACT_TOKEN_REDIS_URL','PASSI_OIDC_TOKEN_REDIS_URL','PASSI_OIDC_TOKEN_SIGNING_KEY_PATH','PASSI_OIDC_TOKEN_KEY_ID')) {
    $savedOidc[$key] = [Environment]::GetEnvironmentVariable($key)
}
foreach ($key in @('PASSI_OIDC_ISSUER', 'PASSI_OIDC_JWKS_PATH', 'PASSI_OIDC_POSTGRES_URL', 'PASSI_OIDC_CLIENT_MANAGEMENT_CLIENT_IDS', 'PASSI_OIDC_LOGIN_BACKEND_URL', 'PASSI_CONTRACT_LOGIN_BACKEND_URL', 'PASSI_OIDC_CHECK_REDIS_URL', 'PASSI_OIDC_CHECK_BACKEND_URL', 'PASSI_CONTRACT_CHECK_REDIS_URL', 'PASSI_CONTRACT_CHECK_BACKEND_URL', 'PASSI_CONTRACT_CHECK_RUN_ID', 'PASSI_OIDC_METADATA_KEY_ID', 'PASSI_CONTRACT_METADATA_RUN_ID')) {
    $savedOidc[$key] = [Environment]::GetEnvironmentVariable($key)
}
$filter = if ($SessionApi) { 'TestCategory=PublicHttpBlackBox|TestCategory=AuthSessionHttp' } else { 'TestCategory=PublicHttpBlackBox' }
if ($CategoryFilter) { $filter = $CategoryFilter }
$rustProcess = $null
function Invoke-ParityCommand {
    param([string[]]$Arguments)
    & rtk @Arguments
    if ($LASTEXITCODE -ne 0) { throw "Parity command failed ($LASTEXITCODE): $($Arguments -join ' ')" }
}
Push-Location $repository
try {
    $accountFilter='TestCategory=AuthAccountDeleteHttp|TestCategory=SignupDeleteHttp|TestCategory=SignupDeleteConfirmationHttp|TestCategory=SignupDeleteWorkflowHttp'
    $accountBatch=$OwnedAuthDeletionApi -and $CategoryFilter -ceq $accountFilter
    $resourcePrefix=if($accountBatch){'account'}else{'unlink'}
    $resourceScope=if($accountBatch){'fresh-owned-account-deletion-only'}else{'fresh-owned-auth-device-deletion-only'}
    if($OwnedAuthDeletionApi){
        $allowedFilters=@('TestCategory=AuthDeleteDeviceConcurrencyHttp','TestCategory=AuthUnlinkCachedGrantHttp','TestCategory=AuthUnlinkDeviceHttp','TestCategory=AuthDeleteDeviceHttp','TestCategory=AuthUnlinkDeviceHttp|TestCategory=AuthDeleteDeviceHttp',$accountFilter)
        if(!$SessionApi -or $CategoryFilter -cnotin $allowedFilters -or $DoNotSendMail -cne 'false'){
            throw 'OwnedAuthDeletionApi requires SessionApi, exactly Unlink/Device/Both/Cached/Concurrency or Account43, and unchanged mail configuration.'
        }
        $pg=$null;$redis=$null
        if($env:PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION -cne 'fixture-owned-only' -or
            $env:PASSI_CONTRACT_PHASE -cne 'AuthSessionHttp' -or $env:PASSI_CONTRACT_RUN_ID -cnotmatch '^[a-f0-9]{32}$' -or
            ![Uri]::TryCreate($env:PASSI_CONTRACT_POSTGRES_URL,[UriKind]::Absolute,[ref]$pg) -or
            $pg.Scheme -cne 'postgresql' -or $pg.Host -cne '127.0.0.1' -or $pg.Port -le 1024 -or $pg.Port -eq 5432 -or
            $pg.UserInfo -cnotmatch '^passi_contract:[a-f0-9]{32}$' -or $pg.AbsolutePath -cne "/passi_contract_$($env:PASSI_CONTRACT_RUN_ID)" -or $pg.Query -ne '' -or $pg.Fragment -ne '' -or
            ![Uri]::TryCreate($env:PASSI_CONTRACT_REDIS_URL,[UriKind]::Absolute,[ref]$redis) -or
            $redis.Scheme -cne 'redis' -or $redis.Host -cne '127.0.0.1' -or $redis.Port -le 1024 -or $redis.Port -eq 6379 -or
            $redis.UserInfo -ne '' -or $redis.AbsolutePath -cne '/0' -or $redis.Query -ne '' -or $redis.Fragment -ne ''){
            throw 'Owned Auth deletion requires fresh guarded loopback stores, run and explicit scope.'
        }
        $record=$env:PASSI_CONTRACT_AUTH_DELETION_RESOURCE_RECORD
        if([string]::IsNullOrWhiteSpace($record) -or ![IO.Path]::IsPathFullyQualified($record) -or !(Test-Path -LiteralPath $record)){
            throw 'Owned Auth deletion requires the fresh dedicated resource record.'
        }
        $recordExpected=Join-Path $repository "BackendContractTests/TestResults/$resourcePrefix-resources-$($env:PASSI_CONTRACT_RUN_ID)/resources.json"
        if([IO.Path]::GetFullPath($record) -ine [IO.Path]::GetFullPath($recordExpected)){throw 'Resource record is outside the expected retained run directory'}
        $evidence=Get-Content -LiteralPath $record -Raw|ConvertFrom-Json
        $selected=if($accountBatch){'Account43'}else{ switch($CategoryFilter){'TestCategory=AuthDeleteDeviceConcurrencyHttp'{'Concurrency'};'TestCategory=AuthUnlinkCachedGrantHttp'{'Cached'};'TestCategory=AuthUnlinkDeviceHttp'{'Unlink'};'TestCategory=AuthDeleteDeviceHttp'{'Device'};default{'Both'}} }
        if($evidence.run -cne $env:PASSI_CONTRACT_RUN_ID -or $evidence.postgresUrl -cne $env:PASSI_CONTRACT_POSTGRES_URL -or
            $evidence.redisUrl -cne $env:PASSI_CONTRACT_REDIS_URL -or
            $evidence.postgresContainer -cne "passi-$resourcePrefix-postgres-$($env:PASSI_CONTRACT_RUN_ID)" -or
            $evidence.redisContainer -cne "passi-$resourcePrefix-redis-$($env:PASSI_CONTRACT_RUN_ID)" -or
            $evidence.scope -cne $resourceScope -or $evidence.batch -cne $selected -or
            [int]$evidence.initialRedisDbSize -ne 0){throw 'Owned Auth deletion resource record mismatch'}
        if($accountBatch -and $evidence.recorder -cne 'local-deletion-email-only'){throw 'Account workflow requires guarded local deletion recorder'}
        $resourceHash=(Get-FileHash -LiteralPath $record -Algorithm SHA256).Hash
        $coverageSettings='backend-contracts/core-runtime-api-coverage.runsettings'
    }else{
        foreach($key in $savedAuthDeletion.Keys){Set-ContractEnvironment $key $null}
        if($filter -match 'TestCategory\s*(?:=|~)\s*(AuthDeleteDeviceConcurrencyHttp|AuthUnlinkCachedGrantHttp|AuthUnlinkDeviceHttp|AuthDeleteDeviceHttp|AuthAccountDeleteHttp|SignupDeleteHttp|SignupDeleteConfirmationHttp|SignupDeleteWorkflowHttp)'){
            throw 'Destructive Auth category selection requires OwnedAuthDeletionApi.'
        }
        $filter="($filter)&TestCategory!=AuthDeleteDeviceConcurrencyHttp&TestCategory!=AuthUnlinkCachedGrantHttp&TestCategory!=AuthUnlinkDeviceHttp&TestCategory!=AuthDeleteDeviceHttp&TestCategory!=AuthAccountDeleteHttp&TestCategory!=SignupDeleteHttp&TestCategory!=SignupDeleteConfirmationHttp&TestCategory!=SignupDeleteWorkflowHttp"
        $coverageSettings=if($SessionApi){'backend-contracts/core-runtime-api-coverage.runsettings'}else{'backend-contracts/api-coverage.runsettings'}
    }
    # This harness exercises Passi API only; inherited OIDC settings must not open another database.
    foreach ($key in $savedOidc.Keys) { Set-ContractEnvironment $key $null }
    $env:PASSI_CONTRACT_DO_NOT_SEND_MAIL = $DoNotSendMail
    $env:PASSI_DO_NOT_SEND_MAIL = $DoNotSendMail
    New-Item -ItemType Directory -Path $results -Force | Out-Null
    [ordered]@{ DoNotSendMail = $DoNotSendMail; Filter = $filter; ReferenceOnly = [bool]$ReferenceOnly } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $results 'configuration.json')
    if ($SessionApi) {
        $env:PASSI_CONTRACT_NOTIFICATION_DIR = Join-Path $results 'notifications'
        New-Item -ItemType Directory -Path $env:PASSI_CONTRACT_NOTIFICATION_DIR -Force | Out-Null
    } else {
        Set-ContractEnvironment 'PASSI_CONTRACT_NOTIFICATION_DIR' $null
    }
    Set-ContractEnvironment 'PASSI_CONTRACT_HTTP_BASE_URL' $null
    Set-ContractEnvironment 'PASSI_POSTGRES_URL' $null
    Set-ContractEnvironment 'PASSI_REDIS_URL' $null
    Set-ContractEnvironment 'PASSI_SESSION_TIMEOUT_SECONDS' $null
    Invoke-ParityCommand @('dotnet', 'test', 'BackendContractTests/BackendContractTests.csproj',
        '--filter', $filter, '--collect', 'XPlat Code Coverage',
        '--settings', $coverageSettings,
        '--results-directory', "$results/dotnet", '--logger', 'trx;LogFileName=dotnet.trx')
    [xml]$referenceResults = Get-Content "$results/dotnet/dotnet.trx"
    $referenceCounters = $referenceResults.TestRun.ResultSummary.Counters
    if ([int]$referenceCounters.executed -eq 0 -or [int]$referenceCounters.total -ne [int]$referenceCounters.passed) {
        throw 'Reference API tests failed or skipped; Rust verification cannot proceed.'
    }
    if($accountBatch -and [int]$referenceCounters.passed -ne 43){throw 'Account43 reference did not execute all staged cases'}
    if($CategoryFilter -ceq 'TestCategory=AuthDeleteDeviceConcurrencyHttp' -and [int]$referenceCounters.passed -ne 1){throw 'Concurrency reference must execute exactly one case'}
    if($SessionApi){
        if($OwnedAuthDeletionApi -and (Get-FileHash -LiteralPath $record -Algorithm SHA256).Hash -cne $resourceHash){throw 'Measured fixture altered resource evidence'}
        $reports=@(Get-ChildItem "$results/dotnet" -Filter coverage.cobertura.xml -Recurse|Group-Object {(Get-FileHash $_.FullName -Algorithm SHA256).Hash}|ForEach-Object {$_.Group[0]})
        if($reports.Count -ne 1){throw 'Expected one distinct Auth runtime reference coverage report'}
        $baseline=Join-Path $repository 'backend-contracts/core-runtime-coverage-baseline.v2.json'
        if(!(Test-Path -LiteralPath $baseline)){throw 'Missing core-runtime baseline v2'}
        Invoke-ParityCommand @('pwsh','-NoProfile','-File','scripts/write-backend-coverage-baseline.ps1','-Report',$reports[0].FullName,'-Output',$baseline,'-CoverageSettings',$coverageSettings,'-Verify')
        [xml]$ownedCoverage=Get-Content -LiteralPath $reports[0].FullName
        [ordered]@{scope='Eleven selected core runtime assemblies; not entire backend';report=$reports[0].FullName;linesCovered=[int]$ownedCoverage.coverage.'lines-covered';linesValid=[int]$ownedCoverage.coverage.'lines-valid';branchesCovered=[int]$ownedCoverage.coverage.'branches-covered';branchesValid=[int]$ownedCoverage.coverage.'branches-valid'}|ConvertTo-Json|Set-Content -LiteralPath "$results/measured-coverage.json"
    }
    if ($ReferenceOnly) {
        Write-Output "Reference API tests: $($referenceCounters.passed) passed; DoNotSendMail=$DoNotSendMail. Evidence: $results"
        return
    }
    Invoke-ParityCommand @('cargo', 'build', '--manifest-path', 'backend-rust/Cargo.toml', '--locked', '--target-dir', $rustTargetDir)
    $env:PASSI_RUST_LISTEN = '127.0.0.1:0'
    if ($SessionApi) {
        # Reference setup has already validated dedicated synthetic loopback stores.
        $env:PASSI_POSTGRES_URL = $env:PASSI_CONTRACT_POSTGRES_URL
        $env:PASSI_REDIS_URL = $env:PASSI_CONTRACT_REDIS_URL
        $env:PASSI_SESSION_TIMEOUT_SECONDS = '120'
    }
    $stdout = Join-Path $results 'rust.stdout.log'
    $stderr = Join-Path $results 'rust.stderr.log'
    $rustProcess = Start-Process -FilePath 'rtk' -ArgumentList @('bypass', (Join-Path $rustTargetDir 'debug/passi-backend.exe')) -PassThru -WindowStyle Hidden -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    $address = $null
    for ($attempt = 0; $attempt -lt 100; $attempt++) {
        if ($rustProcess.HasExited) { throw "Rust server exited: $(Get-Content $stderr -Raw)" }
        $log = Get-Content $stderr -Raw -ErrorAction SilentlyContinue
        if ($log -match 'listening on (127\.0\.0\.1:\d+)') { $address = $Matches[1]; break }
        Start-Sleep -Milliseconds 100
    }
    if (!$address) { throw 'Rust server did not announce its isolated loopback address.' }
    $env:PASSI_CONTRACT_HTTP_BASE_URL = "http://$address/"
    Invoke-ParityCommand @('dotnet', 'test', 'BackendContractTests/BackendContractTests.csproj',
        '--no-build', '--filter', $filter,
        '--results-directory', "$results/rust", '--logger', 'trx;LogFileName=rust.trx')
    if($OwnedAuthDeletionApi -and (Get-FileHash -LiteralPath $record -Algorithm SHA256).Hash -cne $resourceHash){throw 'Measured fixture altered resource evidence'}
    foreach ($target in @('dotnet', 'rust')) {
        [xml]$trx = Get-Content "$results/$target/$target.trx"
        $counters = $trx.TestRun.ResultSummary.Counters
        if ([int]$counters.executed -eq 0 -or [int]$counters.total -ne [int]$counters.executed -or [int]$counters.passed -ne [int]$counters.executed) {
            throw "$target parity run did not execute a fully passing suite."
        }
        if($CategoryFilter -ceq 'TestCategory=AuthDeleteDeviceConcurrencyHttp' -and [int]$counters.passed -ne 1){throw 'Concurrency target must execute exactly one case'}
        Write-Output "$target shared API tests: $($counters.passed) passed"
    }
    [xml]$rustResults = Get-Content "$results/rust/rust.trx"
    $referenceNames = @($referenceResults.TestRun.Results.UnitTestResult | ForEach-Object { $_.testName } | Sort-Object)
    $rustNames = @($rustResults.TestRun.Results.UnitTestResult | ForEach-Object { $_.testName } | Sort-Object)
    if (@(Compare-Object $referenceNames $rustNames).Count -ne 0) { throw 'The two servers did not run the identical test cases.' }
    $coverage = @(Get-ChildItem "$results/dotnet" -Filter coverage.cobertura.xml -Recurse)
    # VSTest also copies the collector attachment into the TRX result directory.
    $coverageHashes = @($coverage | ForEach-Object { (Get-FileHash $_.FullName).Hash } | Sort-Object -Unique)
    if ($coverageHashes.Count -ne 1) { throw 'Expected one distinct .NET coverage report (attachment copies are allowed).' }
    [xml]$report = Get-Content $coverage[0].FullName
    Write-Output ".NET measured assembly scope: $($report.coverage.'lines-covered')/$($report.coverage.'lines-valid') lines; $($report.coverage.'branches-covered')/$($report.coverage.'branches-valid') branches. This is not whole-backend coverage."
    Write-Output "Retained parity evidence: $results"
}
finally {
    try {
        if ($rustProcess -and !$rustProcess.HasExited) {
            # Kill only the process tree started by this run; preserve all result files.
            $rustProcess.Kill($true)
            $rustProcess.WaitForExit()
        }
    }
    finally {
        Set-ContractEnvironment 'PASSI_CONTRACT_HTTP_BASE_URL' $savedBase
        Set-ContractEnvironment 'PASSI_RUST_LISTEN' $savedListen
        Set-ContractEnvironment 'PASSI_POSTGRES_URL' $savedPostgres
        Set-ContractEnvironment 'PASSI_REDIS_URL' $savedRedis
        Set-ContractEnvironment 'PASSI_SESSION_TIMEOUT_SECONDS' $savedTimeout
        Set-ContractEnvironment 'PASSI_CONTRACT_NOTIFICATION_DIR' $savedNotificationDirectory
        Set-ContractEnvironment 'PASSI_CONTRACT_DO_NOT_SEND_MAIL' $savedDoNotSendMail
        Set-ContractEnvironment 'PASSI_DO_NOT_SEND_MAIL' $savedRustDoNotSendMail
        foreach ($key in $savedAuthDeletion.Keys) { Set-ContractEnvironment $key $savedAuthDeletion[$key] }
        foreach ($key in $savedOidc.Keys) { Set-ContractEnvironment $key $savedOidc[$key] }
        Pop-Location
    }
}


