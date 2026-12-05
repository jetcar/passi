param([switch]$ReferenceOnly)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
# The shared runner generates the principal key and explicit publication capability
# internally, saves/restores inherited values, and uses no persistent store.
& (Join-Path $PSScriptRoot 'test-oidc-http-parity.ps1') -MetadataApi -ReferenceOnly:$ReferenceOnly -CategoryFilter 'TestCategory=OidcMetadataHttp'
