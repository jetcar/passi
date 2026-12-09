# Shared scalar inbound-claim mapping gate. Establish reference before pairing.
param([switch]$ReferenceOnly,[string]$RedisImage='redis:7.2.3',[string]$PostgresImage='postgres:15.5')
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
& (Join-Path $PSScriptRoot 'test-oidc-logout-http-parity.ps1') -InboundMappingOnly -ReferenceOnly:$ReferenceOnly -RedisImage $RedisImage -PostgresImage $PostgresImage
