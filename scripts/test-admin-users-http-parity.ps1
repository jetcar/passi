# Shared Admin reads/logout; historical coverage reports remain retained.
param([switch]$ReferenceOnly,[switch]$LogoutOnly,[string]$PostgresImage='postgres:15.5')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$repository=Split-Path -Parent $PSScriptRoot
$run=[Guid]::NewGuid().ToString('N')
$container="passi-admin-contract-$run"
$database="passi_admin_contract_$run"
$label=if($LogoutOnly){'admin-logout'}else{'admin-users'}
$category=if($LogoutOnly){'TestCategory=AdminLogoutHttp'}else{'TestCategory=AdminUsersHttp&TestCategory!=AdminLogoutHttp'}
$coverageSettings='backend-contracts/core-runtime-api-coverage.runsettings'
$results=Join-Path $repository "BackendContractTests/TestResults/$label-http-parity-$run"
$names=@('PASSI_CONTRACT_ADMIN_CONFIG','PASSI_CONTRACT_HTTP_BASE_URL','PASSI_RUST_LISTEN','PASSI_POSTGRES_URL','PASSI_REDIS_URL','PASSI_OIDC_POSTGRES_URL','PASSI_OIDC_ISSUER','PASSI_OIDC_JWKS_PATH','PASSI_CONTRACT_NOTIFICATION_DIR','PASSI_DO_NOT_SEND_MAIL')
$names+=@(Get-ChildItem Env: | Where-Object Name -Like 'PASSI_*' | Select-Object -ExpandProperty Name)
$names+=@('openIdcUrl','PassiUrl','ClientId','ClientSecret','IdentityUrlBase','PublicUrlBase','SmartHomeApiBaseUrl');$names=@($names|Sort-Object -Unique)
$saved=@{};foreach($name in $names){$saved[$name]=[Environment]::GetEnvironmentVariable($name)}
$started=$false;$rust=$null
function Invoke-Checked([string[]]$Arguments){ & rtk @Arguments;if($LASTEXITCODE -ne 0){throw "Command failed ($LASTEXITCODE): $($Arguments -join ' ')"} }
function Counters([string]$target){
    [xml]$trx=Get-Content -LiteralPath "$results/$target/$target.trx"
    $count=$trx.TestRun.ResultSummary.Counters
    if([int]$count.executed -eq 0 -or [int]$count.total -ne [int]$count.executed -or [int]$count.passed -ne [int]$count.executed){throw "$target admin suite failed or skipped cases"}
    Write-Output "$target AdminUsers HTTP cases: $($count.passed) passed" | Out-Host
    return @($trx.TestRun.Results.UnitTestResult|ForEach-Object {$_.testName}|Sort-Object)
}
Push-Location $repository
try {
    New-Item -ItemType Directory -Path $results -Force|Out-Null
    foreach($name in $names){[Environment]::SetEnvironmentVariable($name,[System.Management.Automation.Language.NullString]::Value)}
    $password=[Guid]::NewGuid().ToString('N')
    Invoke-Checked @('docker','run','-d','--name',$container,'--label','passi.purpose=admin-users-contract-tests','-p','127.0.0.1::5432','-e','POSTGRES_USER=passi_contract','-e',"POSTGRES_PASSWORD=$password",'-e',"POSTGRES_DB=$database",$PostgresImage)
    $started=$true
    $binding=(& rtk bypass docker port $container 5432/tcp|Out-String).Trim()
    if($LASTEXITCODE -ne 0 -or $binding -notmatch '^127\.0\.0\.1:(\d+)$'){throw 'Cannot determine isolated admin PostgreSQL port'}
    $port=[int]$Matches[1]
    if($port -le 1024 -or $port -eq 5432){throw 'Unsafe admin PostgreSQL port'}
    $ready=$false
    for($i=0;$i -lt 60;$i++){
        & rtk docker exec $container pg_isready -U passi_contract -d $database 2>$null|Out-Null
        if($LASTEXITCODE -eq 0){$ready=$true;break};Start-Sleep -Milliseconds 500
    }
    if(!$ready){throw 'Admin PostgreSQL did not become ready'}
    $config=Join-Path $results 'synthetic-admin.json'
    [ordered]@{run=$run;postgresUrl="postgresql://passi_contract:${password}@127.0.0.1:$port/$database";keySource='database';applicationName='PassiApp';scheme='Cookies';cookieName='.AspNetCore.Cookies';container=$container}|ConvertTo-Json|Set-Content -LiteralPath $config
    $env:PASSI_CONTRACT_ADMIN_CONFIG=$config
    # Create/migrate/seed before instrumentation so migration bodies are not
    # mistaken for HTTP endpoint coverage. The measured pass reuses these rows.
    Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--filter','TestCategory=AdminUsersHttp&Name=FirstMatchingIdentifierWinsEvenWhenSecondIsNotAdmin','--results-directory',"$results/prepare",'--logger','trx;LogFileName=prepare.trx')
    $null=Counters 'prepare'
    $configHash=(Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
    Invoke-Checked @('dotnet','test','BackendContractTests/BackendContractTests.csproj','--filter',$category,'--collect','XPlat Code Coverage','--settings',$coverageSettings,'--results-directory',"$results/dotnet",'--logger','trx;LogFileName=dotnet.trx')
    $referenceNames=Counters 'dotnet'
    if($LogoutOnly -and $referenceNames.Count -ne 14){throw 'Expected all 14 AdminLogout cases'}
    if((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -cne $configHash){throw 'Measured reference altered prepared configuration'}
    $coverageFiles=@(Get-ChildItem -LiteralPath "$results/dotnet" -Filter 'coverage.cobertura.xml' -Recurse|Group-Object {(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash}|ForEach-Object {$_.Group[0]})
    if($coverageFiles.Count -ne 1){throw "Expected one reference coverage report, found $($coverageFiles.Count)"}
    $baseline=Join-Path $repository 'backend-contracts/core-runtime-coverage-baseline.v2.json'
    if(!(Test-Path -LiteralPath $baseline)){throw 'Missing runtime baseline v2'}
    Invoke-Checked @('pwsh','-NoProfile','-File','scripts/write-backend-coverage-baseline.ps1','-Report',$coverageFiles[0].FullName,'-Output',$baseline,'-CoverageSettings',$coverageSettings,'-Verify')
    [xml]$coverage=Get-Content -LiteralPath $coverageFiles[0].FullName
    [ordered]@{scope='Eleven core runtime assemblies; not entire backend';report=$coverageFiles[0].FullName;linesCovered=[int]$coverage.coverage.'lines-covered';linesValid=[int]$coverage.coverage.'lines-valid';branchesCovered=[int]$coverage.coverage.'branches-covered';branchesValid=[int]$coverage.coverage.'branches-valid'}|ConvertTo-Json|Set-Content -LiteralPath "$results/measured-coverage.json"
    $issued=Get-Content -LiteralPath $config -Raw|ConvertFrom-Json
    if($issued.run -cne $run -or $issued.keySource -cne 'database' -or !$issued.cookies.admin -or !$issued.snapshot){throw 'Reference did not emit real cookie/database-key/snapshot evidence'}
    if($issued.PSObject.Properties.Name -contains 'keys'){throw 'Separate key export is forbidden in database-backed contract configuration'}
    $configHash=(Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash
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
        if(@(Compare-Object $referenceNames $rustNames).Count -ne 0){throw 'Case names differ between runtimes'}
        if((Get-FileHash -LiteralPath $config -Algorithm SHA256).Hash -cne $configHash){throw 'Shared synthetic admin config was modified between runtimes'}
    }
    Write-Output "Retained AdminUsers parity evidence: $results"
} finally {
    try {if($rust -and !$rust.HasExited){$rust.Kill($true);$rust.WaitForExit()}}
    finally {
        try {if($started){& rtk docker stop $container;Write-Output "Retained AdminUsers container: $container"}}
        finally {foreach($name in $names){[Environment]::SetEnvironmentVariable($name,$saved[$name])};Pop-Location}
    }
}
