param([switch]$AllowFixtureOwnedConsumption, [switch]$RegisteredClients, [switch]$ClaimCollisions, [string]$RedisImage='redis:7.2.3', [string]$PostgresImage='postgres:15.5')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
& (Join-Path $PSScriptRoot 'test-oidc-token-exchange-reference.ps1') -AllowFixtureOwnedConsumption:$AllowFixtureOwnedConsumption -AgainstRust -RegisteredClients:$RegisteredClients -ClaimCollisions:$ClaimCollisions -RedisImage $RedisImage -PostgresImage $PostgresImage
