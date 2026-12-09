# STAGED ONLY. Intended scripts/test-admin-logout-http-parity.ps1.
param([switch]$ReferenceOnly,[string]$PostgresImage='postgres:15.5')
$ErrorActionPreference='Stop';Set-StrictMode -Version Latest
$runner=Join-Path $PSScriptRoot 'test-admin-users-http-parity.ps1'
if(!(Get-Command $runner).Parameters.ContainsKey('LogoutOnly')){throw 'Integrate scoped LogoutOnly mode first; no resources started'}
& $runner -LogoutOnly -ReferenceOnly:$ReferenceOnly -PostgresImage $PostgresImage
