param(
[switch]$RedisInterop,
[string]$RedisImage = 'redis:7-alpine',
[switch]$PostgresInterop,
[string]$PostgresImage = 'postgres:15.5',
[switch]$SessionInterop,
[switch]$SessionHttpOnly,
[switch]$ReferenceOnly,
[ValidateSet('false', 'true')][string]$DoNotSendMail = 'false',
[string]$CategoryFilter
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($SessionHttpOnly) { $SessionInterop = $true }
if ($SessionInterop) { $RedisInterop = $true; $PostgresInterop = $true }
$repository = Split-Path -Parent $PSScriptRoot
$contractContainer = $null
$postgresContainer = $null
$savedEnvironment = @{}
foreach ($key in @('PASSI_CONTRACT_REDIS_URL', 'PASSI_CONTRACT_POSTGRES_URL', 'PASSI_CONTRACT_RUN_ID', 'PASSI_CONTRACT_PHASE', 'PASSI_CONTRACT_HTTP_BASE_URL')) {
    $savedEnvironment[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
}

function Invoke-Checked {
    param([string[]]$CommandArguments)
    & rtk @CommandArguments
    if ($LASTEXITCODE -ne 0) { throw "Command failed ($LASTEXITCODE): $($CommandArguments -join ' ')" }
}

Push-Location $repository
try {
    # Default run never connects to a store, even if the caller has test variables set.
    $env:PASSI_CONTRACT_REDIS_URL = ''
    $env:PASSI_CONTRACT_POSTGRES_URL = ''
    $env:PASSI_CONTRACT_RUN_ID = ''
    $env:PASSI_CONTRACT_PHASE = ''
    $env:PASSI_CONTRACT_HTTP_BASE_URL = ''
    if ($SessionHttpOnly) {
        Invoke-Checked @('dotnet', 'build', 'BackendContractTests/BackendContractTests.csproj', '--verbosity', 'quiet')
    } else {
        Invoke-Checked @('dotnet', 'test', 'OpenIDCTests/OpenIDCTests.csproj', '--verbosity', 'quiet')
        & (Join-Path $PSScriptRoot 'test-http-parity.ps1')
        & (Join-Path $PSScriptRoot 'test-oidc-http-parity.ps1')
        & (Join-Path $PSScriptRoot 'test-oidc-metadata-parity.ps1')
        & (Join-Path $PSScriptRoot 'test-oidc-login-parity.ps1')
        if ($RedisInterop) {
            & (Join-Path $PSScriptRoot 'test-oidc-check-parity.ps1') -RedisImage $RedisImage
        }
        if ($PostgresInterop) {
            & (Join-Path $PSScriptRoot 'test-oidc-clients-parity.ps1') -ReferenceOnly -CategoryFilter 'TestCategory=OidcClientsReferenceRace' -PostgresImage $PostgresImage
            foreach ($policy in @('Default', 'Configured', 'Whitespace', 'EmptyList')) {
                & (Join-Path $PSScriptRoot 'test-oidc-clients-parity.ps1') -Policy $policy -PostgresImage $PostgresImage
            }
        }
        Invoke-Checked @('dotnet', 'test', 'BackendContractTests/BackendContractTests.csproj', '--verbosity', 'quiet', '--filter', 'TestCategory=PublicMiddlewareInMemory|TestCategory=PostgresSchemaOffline|TestCategory=SessionOffline')
        Invoke-Checked @('cargo', 'test', '--manifest-path', 'backend-rust/Cargo.toml', '--locked')
        Invoke-Checked @('cargo', 'clippy', '--manifest-path', 'backend-rust/Cargo.toml', '--locked', '--all-targets', '--', '-D', 'warnings')
        Invoke-Checked @('cargo', 'fmt', '--manifest-path', 'backend-rust/Cargo.toml', '--', '--check')
    }

    if ($RedisInterop) {
        $run = [Guid]::NewGuid().ToString('N')
        $contractContainer = "passi-rust-contract-$run"
        Invoke-Checked @('docker', 'run', '-d', '--name', $contractContainer,
        '--label', 'passi.purpose=rust-contract-tests', '-p', '127.0.0.1::6379',
        $RedisImage, 'redis-server', '--save', '', '--appendonly', 'no')
        $binding = (& rtk docker port $contractContainer 6379/tcp | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $binding -notmatch '^127\.0\.0\.1:(\d+)$') {
            throw 'Cannot determine isolated Redis loopback port.'
        }
        $redisPort = $Matches[1]
        $ready = $false
        for ($attempt = 0; $attempt -lt 30; $attempt++) {
            $reply = (& rtk docker exec $contractContainer redis-cli ping 2>$null | Out-String).Trim()
            if ($LASTEXITCODE -eq 0 -and $reply -eq 'PONG') { $ready = $true; break }
            Start-Sleep -Milliseconds 200
        }
        if (!$ready) { throw 'Isolated Redis did not become ready.' }
        $env:PASSI_CONTRACT_REDIS_URL = "redis://127.0.0.1:$redisPort/0"
        $env:PASSI_CONTRACT_RUN_ID = $run
        if (!$SessionHttpOnly) {
            Invoke-Checked @('dotnet', 'test', 'BackendContractTests/BackendContractTests.csproj', '--no-build', '--filter', 'TestCategory=RedisLocal')
            $env:PASSI_CONTRACT_PHASE = 'SeedDotnet'
            Invoke-Checked @('dotnet', 'test', 'BackendContractTests/BackendContractTests.csproj', '--no-build', '--filter', 'TestCategory=SeedDotnet')
            Invoke-Checked @('cargo', 'test', '--manifest-path', 'backend-rust/Cargo.toml', '--locked', '--test', 'redis_integration', '--', '--ignored')
            $env:PASSI_CONTRACT_PHASE = 'VerifyRust'
            Invoke-Checked @('dotnet', 'test', 'BackendContractTests/BackendContractTests.csproj', '--no-build', '--filter', 'TestCategory=VerifyRust')
        }
    }
    if ($PostgresInterop) {
        $run = [Guid]::NewGuid().ToString('N')
        $postgresContainer = "passi-rust-postgres-$run"
        $database = "passi_contract_$run"
        $password = [Guid]::NewGuid().ToString('N')
        Invoke-Checked @('docker', 'run', '-d', '--name', $postgresContainer,
        '--label', 'passi.purpose=rust-contract-tests', '-p', '127.0.0.1::5432',
        '-e', 'POSTGRES_USER=passi_contract', '-e', "POSTGRES_PASSWORD=$password",
        '-e', "POSTGRES_DB=$database", $PostgresImage)
        $binding = (& rtk docker port $postgresContainer 5432/tcp | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $binding -notmatch '^127\.0\.0\.1:(\d+)$') {
            throw 'Cannot determine isolated PostgreSQL loopback port.'
        }
        $postgresPort = $Matches[1]
        $ready = $false
        for ($attempt = 0; $attempt -lt 60; $attempt++) {
            & rtk docker exec $postgresContainer pg_isready -U passi_contract -d $database 2>$null | Out-Null
            if ($LASTEXITCODE -eq 0) { $ready = $true; break }
            Start-Sleep -Milliseconds 500
        }
        if (!$ready) { throw 'Isolated PostgreSQL did not become ready.' }
        $env:PASSI_CONTRACT_POSTGRES_URL = "postgresql://passi_contract:${password}@127.0.0.1:$postgresPort/$database"
        $env:PASSI_CONTRACT_RUN_ID = $run
        $env:PASSI_CONTRACT_PHASE = ''
        Invoke-Checked @('dotnet', 'test', 'BackendContractTests/BackendContractTests.csproj', '--no-build', '--filter', 'TestCategory=PostgresLocal')
        if (!$SessionHttpOnly) {
            $env:PASSI_CONTRACT_PHASE = 'PgSeedDotnet'
            Invoke-Checked @('dotnet', 'test', 'BackendContractTests/BackendContractTests.csproj', '--no-build', '--filter', 'TestCategory=PgSeedDotnet')
            $env:PASSI_CONTRACT_PHASE = 'PgRustInterop'
            Invoke-Checked @('cargo', 'test', '--manifest-path', 'backend-rust/Cargo.toml', '--locked', '--test', 'postgres_integration', '--', '--ignored')
            $env:PASSI_CONTRACT_PHASE = 'PgVerifyRust'
            Invoke-Checked @('dotnet', 'test', 'BackendContractTests/BackendContractTests.csproj', '--no-build', '--filter', 'TestCategory=PgVerifyRust')
        }
    }
    if ($SessionInterop) {
        $env:PASSI_CONTRACT_PHASE = 'AuthSessionHttp'
        & (Join-Path $PSScriptRoot 'test-http-parity.ps1') -SessionApi -ReferenceOnly:$ReferenceOnly -DoNotSendMail $DoNotSendMail -CategoryFilter $CategoryFilter
        if (!$SessionHttpOnly) {
            $env:PASSI_CONTRACT_PHASE = 'SessionWorkflowDotnet'
            Invoke-Checked @('dotnet', 'test', 'BackendContractTests/BackendContractTests.csproj', '--no-build', '--filter', 'TestCategory=SessionWorkflowDotnet')
            $env:PASSI_CONTRACT_PHASE = 'SessionSeedDotnet'
            Invoke-Checked @('dotnet', 'test', 'BackendContractTests/BackendContractTests.csproj', '--no-build', '--filter', 'TestCategory=SessionSeedDotnet')
            $env:PASSI_CONTRACT_PHASE = 'SessionRustInterop'
            Invoke-Checked @('cargo', 'test', '--manifest-path', 'backend-rust/Cargo.toml', '--locked', '--test', 'session_integration', '--', '--ignored')
            $env:PASSI_CONTRACT_PHASE = 'SessionVerifyRust'
            Invoke-Checked @('dotnet', 'test', 'BackendContractTests/BackendContractTests.csproj', '--no-build', '--filter', 'TestCategory=SessionVerifyRust')
        }
    }
}
finally {
    if ($postgresContainer) {
        & rtk docker stop $postgresContainer
        if ($LASTEXITCODE -ne 0) { Write-Warning "Could not stop $postgresContainer" }
        Write-Output "Retained test container: $postgresContainer"
    }
    if ($contractContainer) {
        # Retain this task's container; user instructions prohibit resource removal.
        & rtk docker stop $contractContainer
        if ($LASTEXITCODE -ne 0) { Write-Warning "Could not stop $contractContainer" }
        Write-Output "Retained test container: $contractContainer"
    }
    foreach ($key in $savedEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($key, $savedEnvironment[$key], 'Process')
    }
    Pop-Location
}
