#requires -Version 7
<#
.SYNOPSIS
  End-to-end staging canary for the Rust OIDC + .NET PassiAPI signup/session flow.

.DESCRIPTION
  Creates a disposable self-signed device certificate, signs up a user through the
  .NET PassiAPI (which is still the production account-creation/push backend),
  approves the login session, exchanges the Rust OIDC authorization code, reads
  userinfo, and (when -ClientSecret is supplied) rotates the refresh token.

  This assumes the staging Caddy routes from deploy/staging/Caddyfile:
    /passiapi/api/SignUp/*          -> .NET PassiAPI
    /passiapi/api/Auth/Start*       -> .NET PassiAPI
    /passiapi/*                     -> passi-rust
    /openidc/*                      -> openidc-rust (login UI assets from .NET)

  The user and certificate stay in the staging database; there is no cleanup.

.PARAMETER BaseUrl
  Public staging origin, for example https://136.116.90.181.sslip.io

.PARAMETER ClientSecret
  Optional SampleApp client secret. The .NET Worker-seeded SampleApp is not
  marked IsPublicClient, so the Rust refresh endpoint requires the secret even
  though the authorization-code flow uses PKCE.
#>
param(
    [Parameter(Mandatory = $true)][string]$BaseUrl,
    [string]$ClientId = 'SampleApp',
    [string]$ClientSecret,
    [string]$Email,
    [string]$DeviceId,
    [string]$RedirectPath = '/callback/login/local'
)

$ErrorActionPreference = 'Stop'
$base = $BaseUrl.TrimEnd('/')
$stamp = [Guid]::NewGuid().ToString('N').Substring(0, 8)
if ([string]::IsNullOrWhiteSpace($Email)) { $Email = "staging$stamp@example.com" }
if ([string]::IsNullOrWhiteSpace($DeviceId)) { $DeviceId = "staging-device-$stamp" }
$accountGuid = [Guid]::NewGuid()
$cn = $Email.Replace('@', '')
$redirectUri = "$base$RedirectPath"
Write-Host "Base=$base Email=$Email DeviceId=$DeviceId Guid=$accountGuid CN=$cn"

function Call([string]$method, [string]$url, $body) {
    $params = @{ Uri = $url; Method = $method; SkipHttpErrorCheck = $true; TimeoutSec = 60 }
    if ($null -ne $body) {
        $params.Body = ($body | ConvertTo-Json -Depth 10 -Compress)
        $params.ContentType = 'application/json'
    }
    $r = Invoke-WebRequest @params
    $preview = if ($r.Content) { $r.Content.Substring(0, [Math]::Min(600, $r.Content.Length)) } else { '' }
    Write-Host ("{0} {1} -> {2} {3}" -f $method, $url, $r.StatusCode, $preview)
    return $r
}

# Self-signed device certificate. The legacy validator only checks CN == email without '@'
# and that the certificate is a current RSA certificate; it does not require a trusted chain.
$rsa = [System.Security.Cryptography.RSA]::Create(2048)
$request = [System.Security.Cryptography.X509Certificates.CertificateRequest]::new(
    "CN=$cn", $rsa,
    [System.Security.Cryptography.HashAlgorithmName]::SHA256,
    [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
$request.CertificateExtensions.Add(
    [System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($false, $false, 0, $false))
$cert = $request.CreateSelfSigned(
    [DateTimeOffset]::UtcNow.AddDays(-1),
    [DateTimeOffset]::UtcNow.AddYears(1))
$publicCert = [Convert]::ToBase64String($cert.RawData)
$thumbprint = $cert.Thumbprint
Write-Host "Thumbprint=$thumbprint"

$signupBody = @{ Email = $Email; DeviceId = $DeviceId; UserGuid = $accountGuid.ToString() }
$r = Call 'POST' "$base/passiapi/api/SignUp/signup" $signupBody
if ($r.StatusCode -ne 200) { throw "signup failed" }

$r = Call 'POST' "$base/passiapi/api/SignUp/Code" $signupBody
if ($r.StatusCode -ne 200) { throw "code failed" }
$code = ($r.Content | ConvertFrom-Json).ToString().Trim('"')
Write-Host "Code=$code"

$confirmBody = @{
    Email = $Email
    Code = $code
    PublicCert = $publicCert
    Guid = $accountGuid.ToString()
    DeviceId = $DeviceId
}
$r = Call 'POST' "$base/passiapi/api/SignUp/confirm" $confirmBody
if ($r.StatusCode -ne 200) { throw "confirm failed" }
$confirm = $r.Content | ConvertFrom-Json
Write-Host "Confirmed account=$($confirm.accountGuid)"

$random = [Guid]::NewGuid().ToString()
$startBody = @{
    Username = $Email
    ClientId = $ClientId
    CheckColor = 0
    CheckNumber = 42
    RandomString = $random
    ReturnUrl = $redirectUri
}
$r = Call 'POST' "$base/passiapi/api/Auth/Start" $startBody
if ($r.StatusCode -ne 200) { throw "start failed" }
$start = $r.Content | ConvertFrom-Json
$sessionId = $start.sessionId
Write-Host "SessionId=$sessionId devices=$($start.registeredDevices -join ',')"

$sha = [System.Security.Cryptography.SHA512]::Create()
$hash = $sha.ComputeHash([Text.Encoding]::ASCII.GetBytes($random))
$signature = [Convert]::ToBase64String($rsa.SignHash(
    $hash,
    [System.Security.Cryptography.HashAlgorithmName]::SHA512,
    [System.Security.Cryptography.RSASignaturePadding]::Pkcs1))
$authorizeBody = @{
    SessionId = $sessionId
    SignedHash = $signature
    PublicCertThumbprint = $thumbprint
}
$r = Call 'POST' "$base/passiapi/api/Auth/Authorize" $authorizeBody
if ($r.StatusCode -ne 200) { throw "authorize failed" }

$r = Call 'GET' "$base/passiapi/api/Auth/check?sessionId=$sessionId" $null
if ($r.StatusCode -ne 200) { throw "session check failed" }

$verifier = 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789-._~abc'
$sha256 = [System.Security.Cryptography.SHA256]::Create()
$challenge = [Convert]::ToBase64String(
    $sha256.ComputeHash([Text.Encoding]::ASCII.GetBytes($verifier)))
$challenge = $challenge.TrimEnd('=').Replace('+', '-').Replace('/', '_')
$state = "staging-state-$stamp"
$nonce = "staging-nonce-$stamp"
$query = @(
    "client_id=$ClientId",
    "redirect_uri=$([uri]::EscapeDataString($redirectUri))",
    "response_type=code",
    "scope=$([uri]::EscapeDataString('openid profile email'))",
    "state=$state",
    "code_challenge=$challenge",
    "code_challenge_method=S256",
    "nonce=$nonce",
    "sessionId=$sessionId"
) -join '&'
$r = Call 'GET' "$base/openidc/api/check?$query" $null
if ($r.StatusCode -ne 200) { throw "oidc check failed" }
$check = $r.Content | ConvertFrom-Json
$redirect = $check.redirect_url
Write-Host "OIDC redirect=$redirect"
if (-not $redirect) { throw "no redirect_url" }

$authCode = $null
$parsed = [uri]$redirect
foreach ($part in $parsed.Query.TrimStart('?').Split('&')) {
    $kv = $part.Split('=', 2)
    if ($kv[0] -eq 'code') { $authCode = [uri]::UnescapeDataString($kv[1]) }
    if ($kv[0] -eq 'state' -and [uri]::UnescapeDataString($kv[1]) -ne $state) {
        throw "state mismatch"
    }
}
Write-Host "AuthCode=$authCode"
if (-not $authCode) { throw "no code" }

$tokenBody = @{
    grant_type = 'authorization_code'
    client_id = $ClientId
    code = $authCode
    redirect_uri = $redirectUri
    code_verifier = $verifier
}
if (-not [string]::IsNullOrWhiteSpace($ClientSecret)) { $tokenBody.client_secret = $ClientSecret }
$r = Invoke-WebRequest -Uri "$base/openidc/connect/token" -Method Post -Body $tokenBody -SkipHttpErrorCheck -TimeoutSec 60
$preview = if ($r.Content) { $r.Content.Substring(0, [Math]::Min(600, $r.Content.Length)) } else { '' }
Write-Host "POST token -> $($r.StatusCode) $preview"
if ($r.StatusCode -ne 200) { throw "token failed" }
$token = $r.Content | ConvertFrom-Json
Write-Host "TokenType=$($token.token_type) expires=$($token.expires_in) hasRefresh=$([bool]$token.refresh_token)"
if (-not $token.access_token -or -not $token.id_token) { throw "missing token" }

$r = Invoke-WebRequest -Uri "$base/openidc/connect/userinfo" `
    -Headers @{ Authorization = "Bearer $($token.access_token)" } `
    -SkipHttpErrorCheck -TimeoutSec 60
Write-Host "UserInfo -> $($r.StatusCode) $($r.Content)"
if ($r.StatusCode -ne 200) { throw "userinfo failed" }

if ([string]::IsNullOrWhiteSpace($ClientSecret)) {
    Write-Host "REFRESH_SKIPPED (pass -ClientSecret for the non-public SampleApp registration)"
}
else {
    $refreshBody = @{
        grant_type = 'refresh_token'
        client_id = $ClientId
        client_secret = $ClientSecret
        refresh_token = $token.refresh_token
    }
    $r = Invoke-WebRequest -Uri "$base/openidc/connect/token" -Method Post -Body $refreshBody -SkipHttpErrorCheck -TimeoutSec 60
    $preview = if ($r.Content) { $r.Content.Substring(0, [Math]::Min(600, $r.Content.Length)) } else { '' }
    Write-Host "POST refresh -> $($r.StatusCode) $preview"
    if ($r.StatusCode -ne 200) { throw "refresh failed" }
    $refreshed = $r.Content | ConvertFrom-Json
    Write-Host "RefreshTokenType=$($refreshed.token_type) expires=$($refreshed.expires_in) hasAccess=$([bool]$refreshed.access_token)"
    if (-not $refreshed.access_token) { throw "refresh missing access_token" }
}

Write-Output "STAGING_E2E_OK"
