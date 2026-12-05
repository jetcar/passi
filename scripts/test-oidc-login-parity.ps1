param([switch]$ReferenceOnly)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$names = @('PASSI_CONTRACT_LOGIN_BACKEND_URL', 'PASSI_OIDC_LOGIN_BACKEND_URL')
$saved = @{}
foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
try {
    # Reserve the address contract; each target's fixture owns the listener while
    # its HTTP cases run. No external backend or production sender is reachable.
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try { $port = $listener.LocalEndpoint.Port } finally { $listener.Stop() }
    $env:PASSI_CONTRACT_LOGIN_BACKEND_URL = "http://127.0.0.1:$port/"
    $env:PASSI_OIDC_LOGIN_BACKEND_URL = $env:PASSI_CONTRACT_LOGIN_BACKEND_URL
    & (Join-Path $PSScriptRoot 'test-oidc-http-parity.ps1') -LoginApi -ReferenceOnly:$ReferenceOnly -CategoryFilter 'TestCategory=OidcLoginHttp'
} finally {
    foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name, $saved[$name]) }
}
