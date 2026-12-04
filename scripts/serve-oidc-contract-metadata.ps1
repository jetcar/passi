param([Parameter(Mandatory)][string]$Config)
$ErrorActionPreference = 'Stop'
$fixture = Get-Content -LiteralPath $Config -Raw | ConvertFrom-Json
$uri = [Uri]$fixture.issuer
if ($uri.Scheme -ne 'http' -or $uri.Host -ne '127.0.0.1' -or $uri.Port -le 1024) { throw 'Synthetic metadata must bind isolated loopback.' }
$listener = [Net.HttpListener]::new()
$listener.Prefixes.Add("http://127.0.0.1:$($uri.Port)/")
$listener.Start()
try {
    while ($listener.IsListening) {
        $context = $listener.GetContext()
        $body = switch ($context.Request.Url.AbsolutePath) {
            '/openidc/.well-known/openid-configuration' { [ordered]@{ issuer=$fixture.issuer; jwks_uri=$fixture.jwksUri; id_token_signing_alg_values_supported=@('RS256','RS384','RS512','PS256','PS384','PS512'); response_types_supported=@('code'); subject_types_supported=@('public'); authorization_endpoint="$($fixture.issuer)/connect/authorize"; token_endpoint="$($fixture.issuer)/connect/token" } | ConvertTo-Json -Compress }
            '/openidc/jwks' { Get-Content -LiteralPath $fixture.jwksPath -Raw }
            default { $context.Response.StatusCode=404; '{}' }
        }
        $bytes = [Text.Encoding]::UTF8.GetBytes($body)
        $context.Response.ContentType='application/json'
        $context.Response.ContentLength64=$bytes.Length
        $context.Response.OutputStream.Write($bytes,0,$bytes.Length)
        $context.Response.Close()
    }
} finally { $listener.Stop(); $listener.Close() }
