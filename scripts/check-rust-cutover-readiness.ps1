# Local cutover readiness checker. Read-only: never changes routes or containers.
param(
    [string[]]$EnvFiles = @(
        '../passi_config/rust.env',
        '../passi_config/oidc-rust.env',
        '../passi_config/webapp-rust.env',
        '../passi_config/mailler-rust.env'
    ),
    [string]$Image = 'jetcar/passi-rust:latest'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = Split-Path -Parent $PSScriptRoot
Push-Location $repository
$failures = [System.Collections.Generic.List[string]]::new()
function Check([string]$Name, [bool]$Ok, [string]$Detail) {
    if ($Ok) { Write-Output "PASS $Name" }
    else { Write-Output "FAIL $Name :: $Detail"; $failures.Add($Name) }
}

try {
    $docker = Get-Command docker -ErrorAction SilentlyContinue
    Check 'docker-cli' ($null -ne $docker) 'docker not on PATH'
    if ($null -ne $docker) {
        docker image inspect $Image *> $null
        Check 'rust-image' ($LASTEXITCODE -eq 0) "image $Image not found"
    }

    $seen = 0
    foreach ($relative in $EnvFiles) {
        $path = [IO.Path]::GetFullPath((Join-Path $repository $relative))
        if (-not (Test-Path -LiteralPath $path)) {
            Check "env:$relative" $false 'missing env file'
            continue
        }
        $seen++
        $lines = Get-Content -LiteralPath $path
        $values = @{}
        foreach ($line in $lines) {
            $trimmed = $line.Trim()
            if ($trimmed.Length -eq 0 -or $trimmed.StartsWith('#')) { continue }
            $pair = $trimmed.Split('=', 2)
            if ($pair.Count -eq 2) { $values[$pair[0]] = $pair[1] }
        }
        $contract = @($values.Keys | Where-Object { $_.ToUpperInvariant().StartsWith('PASSI_CONTRACT_') })
        Check "env:${relative}:no-contract" ($contract.Count -eq 0) ($contract -join ',')
        Check "env:${relative}:production" ($values['PASSI_PRODUCTION'] -match '^(1|true)$') 'PASSI_PRODUCTION=1 required'
        Check "env:${relative}:listen" (-not [string]::IsNullOrWhiteSpace($values['PASSI_RUST_LISTEN'])) 'PASSI_RUST_LISTEN required'
        foreach ($key in @(
            'PASSI_ADMIN_CONFIG', 'PASSI_MAILLER_CONFIG', 'PASSI_NEWS_CONFIG',
            'PASSI_SMARTHOME_CONFIG', 'PASSI_MCP_CONFIG',
            'PASSI_OIDC_JWKS_PATH', 'PASSI_OIDC_LOGOUT_SECRET_PATH',
            'PASSI_OIDC_TOKEN_SIGNING_KEY_PATH'
        )) {
            if ($values.ContainsKey($key) -and -not [string]::IsNullOrWhiteSpace($values[$key])) {
                Write-Output "INFO env:${relative}:${key}=$($values[$key]) (container path; verify the mount)"
            }
        }
    }
    Check 'env-files-present' ($seen -gt 0) 'no service env files found'

    $compose = Join-Path $repository 'docker-compose.rust-cutover.example.yml'
    $haproxy = Join-Path $repository 'configs/haproxy/rust-cutover.example.cfg'
    Check 'compose-example' (Test-Path -LiteralPath $compose) 'missing cutover compose example'
    Check 'haproxy-example' (Test-Path -LiteralPath $haproxy) 'missing cutover HAProxy example'
} finally {
    Pop-Location
}
Write-Output "FAILURES=$($failures.Count)"
if ($failures.Count -gt 0) { exit 1 }
