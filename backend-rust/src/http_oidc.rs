//! Bounded OIDC identity response using explicitly configured static RSA trust.
use crate::oidc_claims::Object;
use axum::{
    Router,
    body::Body,
    extract::{Request, State},
    http::{HeaderMap, Method, StatusCode, header},
    middleware::{self, Next},
    response::{IntoResponse, Response},
};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use rsa::{
    BoxedUint, Pkcs1v15Sign, Pss, RsaPublicKey,
    sha2::{Digest, Sha256, Sha384, Sha512},
};
use serde::Deserialize;
use std::{
    net::{IpAddr, SocketAddr},
    path::PathBuf,
    sync::Arc,
};

pub struct OidcState {
    issuer: String,
    keys: Vec<TrustKey>,
    clients: Option<crate::oidc_clients::ClientList>,
    login: Option<crate::oidc_login::LoginBackend>,
    check: Option<crate::oidc_check::CheckBackend>,
    metadata: Option<serde_json::Value>,
    token: Option<crate::oidc_token::TokenExchange>,
    logout: Option<crate::oidc_logout::Logout>,
    dynamic: Option<crate::oidc_dynamic::DynamicRegistration>,
    wwwroot: Option<PathBuf>,
}
struct TrustKey {
    id: Option<String>,
    key: RsaPublicKey,
}
#[derive(Deserialize)]
struct Jwks {
    keys: Vec<Jwk>,
}
#[derive(Deserialize)]
struct Jwk {
    kty: String,
    n: String,
    e: String,
    kid: Option<String>,
}

enum AuthFailure {
    Missing,
    Invalid(Option<String>),
}

impl AuthFailure {
    fn invalid() -> Self {
        Self::Invalid(None)
    }
    fn described(message: impl Into<String>) -> Self {
        Self::Invalid(Some(message.into()))
    }
}

impl OidcState {
    pub fn from_environment() -> Result<Option<Self>, &'static str> {
        let issuer = std::env::var("PASSI_OIDC_ISSUER")
            .ok()
            .filter(|s| !s.is_empty());
        let path = std::env::var("PASSI_OIDC_JWKS_PATH")
            .ok()
            .filter(|s| !s.is_empty());
        match (issuer, path) {
            (None, None) => Ok(None),
            (Some(issuer), Some(path)) => {
                let url = url::Url::parse(&issuer).map_err(|_| "Invalid OIDC issuer")?;
                if !matches!(url.scheme(), "http" | "https")
                    || url.host_str().is_none()
                    || !url.username().is_empty()
                    || url.password().is_some()
                    || url.query().is_some()
                    || url.fragment().is_some()
                {
                    return Err("Invalid OIDC issuer");
                }
                if std::fs::metadata(&path)
                    .map_err(|_| "Cannot read OIDC public keys")?
                    .len()
                    > 1_048_576
                {
                    return Err("OIDC public key file too large");
                }
                let bytes = std::fs::read(path).map_err(|_| "Cannot read OIDC public keys")?;
                Self::from_jwks(issuer, &bytes).map(Some)
            }
            _ => Err("PASSI_OIDC_ISSUER and PASSI_OIDC_JWKS_PATH must be supplied together"),
        }
    }

    pub fn from_jwks(issuer: String, bytes: &[u8]) -> Result<Self, &'static str> {
        let jwks: Jwks = serde_json::from_slice(bytes).map_err(|_| "Invalid OIDC public keys")?;
        if jwks.keys.is_empty() || jwks.keys.len() > 32 {
            return Err("Invalid OIDC key count");
        }
        let mut keys = Vec::new();
        for jwk in jwks.keys {
            if jwk.kty != "RSA" {
                return Err("Only RSA OIDC public keys are supported");
            }
            let n = URL_SAFE_NO_PAD
                .decode(jwk.n)
                .map_err(|_| "Invalid OIDC modulus")?;
            let e = URL_SAFE_NO_PAD
                .decode(jwk.e)
                .map_err(|_| "Invalid OIDC exponent")?;
            let key = RsaPublicKey::new(
                BoxedUint::from_be_slice_vartime(&n),
                BoxedUint::from_be_slice_vartime(&e),
            )
            .map_err(|_| "Invalid OIDC RSA key")?;
            keys.push(TrustKey { id: jwk.kid, key });
        }
        Ok(Self {
            issuer,
            keys,
            clients: None,
            login: None,
            check: None,
            metadata: None,
            token: None,
            logout: None,
            dynamic: None,
            wwwroot: None,
        })
    }

    pub fn with_clients(mut self, clients: crate::oidc_clients::ClientList) -> Self {
        self.clients = Some(clients);
        self
    }

    /// Serves the existing OpenIDC Vue login page from an explicit directory.
    pub fn with_wwwroot_environment(mut self) -> Result<Self, &'static str> {
        let Some(value) = std::env::var("PASSI_OIDC_WWWROOT")
            .ok()
            .filter(|value| !value.is_empty())
        else {
            return Ok(self);
        };
        let path = PathBuf::from(value);
        if !path.is_absolute() {
            return Err("OIDC wwwroot requires an absolute directory");
        }
        let path = path
            .canonicalize()
            .map_err(|_| "OIDC wwwroot does not exist")?;
        if !path.is_dir() {
            return Err("OIDC wwwroot is not a directory");
        }
        self.wwwroot = Some(path);
        Ok(self)
    }

    pub async fn with_logout_environment(
        mut self,
        listener: std::net::SocketAddr,
    ) -> Result<Self, &'static str> {
        self.logout = crate::oidc_logout::Logout::from_environment(listener, &self.issuer).await?;
        Ok(self)
    }

    pub fn with_login(mut self, login: crate::oidc_login::LoginBackend) -> Self {
        self.login = Some(login);
        self
    }

    pub fn with_check(mut self, check: crate::oidc_check::CheckBackend) -> Self {
        self.check = Some(check);
        self
    }

    pub async fn with_token_environment(
        mut self,
        listener: std::net::SocketAddr,
    ) -> Result<Self, &'static str> {
        let keys: Vec<_> = self
            .keys
            .iter()
            .map(|key| (key.id.clone(), key.key.clone()))
            .collect();
        self.token =
            crate::oidc_token::TokenExchange::from_environment(listener, &self.issuer, &keys)
                .await?;
        Ok(self)
    }

    pub async fn with_dynamic_registration_environment(mut self) -> Result<Self, &'static str> {
        self.dynamic = crate::oidc_dynamic::DynamicRegistration::from_environment().await?;
        Ok(self)
    }

    /// Explicit synthetic publication only: trust keys are not automatically
    /// signing keys, and advertised production workflows are not complete.
    pub fn with_metadata_environment(
        mut self,
        listener: std::net::SocketAddr,
    ) -> Result<Self, &'static str> {
        let configured = |name| std::env::var(name).ok().filter(|v| !v.is_empty());
        let key = configured("PASSI_OIDC_METADATA_KEY_ID");
        let run = configured("PASSI_CONTRACT_METADATA_RUN_ID");
        match (key, run) {
            (None, None) => {}
            (Some(key), Some(run)) => self.enable_metadata(&key, &run, listener)?,
            (Some(key), None) => self.enable_metadata_production(&key)?,
            _ => return Err("Metadata requires an explicit signing key ID and synthetic run ID"),
        }
        Ok(self)
    }

    fn enable_metadata(
        &mut self,
        key: &str,
        run: &str,
        listener: std::net::SocketAddr,
    ) -> Result<(), &'static str> {
        let issuer = url::Url::parse(&self.issuer).map_err(|_| "Invalid metadata issuer")?;
        if !listener.ip().is_loopback()
            || run.len() != 32
            || !run
                .bytes()
                .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
            || !self.issuer.starts_with("http://127.0.0.1:")
            || issuer.scheme() != "http"
            || issuer.host_str() != Some("127.0.0.1")
            || !issuer.port().is_some_and(|p| p > 1024)
            || issuer.path() != "/openidc"
            || !issuer.username().is_empty()
            || issuer.password().is_some()
            || issuer.query().is_some()
            || issuer.fragment().is_some()
        {
            return Err("Metadata publication requires isolated loopback configuration");
        }
        self.publish_metadata(key)
    }

    fn enable_metadata_production(&mut self, key: &str) -> Result<(), &'static str> {
        let issuer = url::Url::parse(&self.issuer).map_err(|_| "Invalid metadata issuer")?;
        let loopback = issuer.host_str().is_some_and(|host| {
            host.eq_ignore_ascii_case("127.0.0.1") || host.eq_ignore_ascii_case("localhost")
        });
        if !(issuer.scheme() == "https" || (issuer.scheme() == "http" && loopback))
            || issuer.host_str().is_none_or(str::is_empty)
            || issuer.path() != "/openidc"
            || !issuer.username().is_empty()
            || issuer.password().is_some()
            || issuer.query().is_some()
            || issuer.fragment().is_some()
        {
            return Err("Metadata publication requires HTTPS or loopback HTTP");
        }
        self.publish_metadata(key)
    }

    fn publish_metadata(&mut self, key: &str) -> Result<(), &'static str> {
        use rsa::traits::PublicKeyParts;
        let matching: Vec<_> = self
            .keys
            .iter()
            .filter(|candidate| candidate.id.as_deref() == Some(key))
            .collect();
        if matching.len() != 1 {
            return Err("Metadata signing key must match exactly one public trust key");
        }
        let public = &matching[0].key;
        self.metadata = Some(
            serde_json::json!({"keys":[{"kty":"RSA","use":"sig","kid":key,"alg":"RS256",
            "n":URL_SAFE_NO_PAD.encode(public.n().to_be_bytes_trimmed_vartime()),"e":URL_SAFE_NO_PAD.encode(public.e().to_be_bytes_trimmed_vartime())}]}),
        );
        Ok(())
    }

    fn discovery(&self) -> serde_json::Value {
        let base = &self.issuer;
        serde_json::json!({
            "issuer":base,"authorization_endpoint":format!("{base}/login"),"token_endpoint":format!("{base}/connect/token"),
            "userinfo_endpoint":format!("{base}/connect/userinfo"),"jwks_uri":format!("{base}/.well-known/jwks"),
            "end_session_endpoint":format!("{base}/connect/logout"),"registration_endpoint":format!("{base}/connect/register"),
            "scopes_supported":["openid","profile","email"],
            "response_types_supported":["code"],"grant_types_supported":["authorization_code","refresh_token"],
            "subject_types_supported":["public"],"id_token_signing_alg_values_supported":["RS256"],
            "token_endpoint_auth_methods_supported":["client_secret_post","client_secret_basic","none"],"code_challenge_methods_supported":["S256"]
        })
    }

    fn identity(&self, headers: &HeaderMap) -> Result<Object, AuthFailure> {
        // StringValues joins repeated headers with commas before JwtBearer parses.
        let authorization = headers
            .get_all(header::AUTHORIZATION)
            .iter()
            .map(|h| h.to_str())
            .collect::<Result<Vec<_>, _>>()
            .map_err(|_| AuthFailure::invalid())?
            .join(",");
        if !authorization
            .get(..7)
            .is_some_and(|p| p.eq_ignore_ascii_case("Bearer "))
        {
            return Err(AuthFailure::Missing);
        }
        let token = authorization[7..].trim();
        if token.is_empty() {
            return Err(AuthFailure::Missing);
        }
        if token.len() > 256_000 {
            return Err(AuthFailure::invalid());
        }
        let mut segments = token.split('.');
        let h = segments.next().ok_or_else(AuthFailure::invalid)?;
        let p = segments.next().ok_or_else(AuthFailure::invalid)?;
        let s = segments.next().ok_or_else(AuthFailure::invalid)?;
        if segments.next().is_some() {
            return Err(AuthFailure::invalid());
        }
        let header = Object::parse(
            &URL_SAFE_NO_PAD
                .decode(h)
                .map_err(|_| AuthFailure::invalid())?,
            true,
        )
        .ok_or_else(AuthFailure::invalid)?;
        let claims = Object::parse(
            &URL_SAFE_NO_PAD
                .decode(p)
                .map_err(|_| AuthFailure::invalid())?,
            false,
        )
        .ok_or_else(AuthFailure::invalid)?;
        let algorithm = header.string("alg").ok_or_else(AuthFailure::invalid)?;
        if s.is_empty() {
            return Err(AuthFailure::described("The signature is invalid"));
        }
        let signature = URL_SAFE_NO_PAD
            .decode(s)
            .map_err(|_| AuthFailure::invalid())?;
        let message = &token.as_bytes()[..h.len() + 1 + p.len()];
        let kid = header.string("kid");
        let matching = self.keys.iter().find(|k| kid.is_some() && k.id == kid);
        let valid = if let Some(key) = matching {
            verify(&key.key, &algorithm, message, &signature)
        } else {
            self.keys
                .iter()
                .any(|k| verify(&k.key, &algorithm, message, &signature))
        };
        if !valid {
            // IdentityModel diagnoses the payload before reporting unresolved
            // nonempty kid; missing kid and a resolved bad signature differ.
            if matching.is_none() && kid.as_ref().is_some_and(|id| !id.is_empty()) {
                self.validate_claims(&claims)?;
            }
            return Err(AuthFailure::described(if matching.is_some() {
                "The signature is invalid"
            } else {
                "The signature key was not found"
            }));
        }
        self.validate_claims(&claims)?;
        Ok(claims)
    }

    fn validate_claims(&self, claims: &Object) -> Result<(), AuthFailure> {
        let expires = claims
            .date("exp")
            .ok_or_else(|| AuthFailure::described("The token has no expiration"))?;
        let now = chrono::Utc::now();
        // Compare milliseconds so expiration at the skew boundary does not gain
        // an extra fractional second through integer timestamp truncation.
        if let Some(not_before) = claims.date("nbf") {
            if not_before > expires {
                return Err(AuthFailure::described(format!(
                    "The token lifetime is invalid; NotBefore: '{}', Expires: '{}'",
                    diagnostic_date(not_before),
                    diagnostic_date(expires)
                )));
            }
            if not_before * 1000 > now.timestamp_millis() + 300_000 {
                return Err(AuthFailure::described(format!(
                    "The token is not valid before '{}'",
                    diagnostic_date(not_before)
                )));
            }
        }
        if expires * 1000 < now.timestamp_millis() - 300_000 {
            return Err(AuthFailure::described(format!(
                "The token expired at '{}'",
                diagnostic_date(expires)
            )));
        }
        if claims.string("iss").as_deref() != Some(&self.issuer) {
            return Err(AuthFailure::described(format!(
                "The issuer '{}' is invalid",
                claims.string("iss").unwrap_or_else(|| "(null)".to_owned())
            )));
        }
        Ok(())
    }
}

fn verify(key: &RsaPublicKey, algorithm: &str, message: &[u8], signature: &[u8]) -> bool {
    // Key type and algorithm are coupled here. Never infer trust from token jwk,
    // jku, x5u or x5c; never reinterpret an RSA public key as an HMAC secret.
    let algorithm = match algorithm {
        "http://www.w3.org/2001/04/xmldsig-more#rsa-sha256" => "RS256",
        "http://www.w3.org/2001/04/xmldsig-more#rsa-sha384" => "RS384",
        "http://www.w3.org/2001/04/xmldsig-more#rsa-sha512" => "RS512",
        "http://www.w3.org/2007/05/xmldsig-more#sha256-rsa-MGF1" => "PS256",
        "http://www.w3.org/2007/05/xmldsig-more#sha384-rsa-MGF1" => "PS384",
        "http://www.w3.org/2007/05/xmldsig-more#sha512-rsa-MGF1" => "PS512",
        other => other,
    };
    match algorithm {
        "RS256" => key.verify(
            Pkcs1v15Sign::new::<Sha256>(),
            &Sha256::digest(message),
            signature,
        ),
        "RS384" => key.verify(
            Pkcs1v15Sign::new::<Sha384>(),
            &Sha384::digest(message),
            signature,
        ),
        "RS512" => key.verify(
            Pkcs1v15Sign::new::<Sha512>(),
            &Sha512::digest(message),
            signature,
        ),
        "PS256" => key.verify(Pss::<Sha256>::new(), &Sha256::digest(message), signature),
        "PS384" => key.verify(Pss::<Sha384>::new(), &Sha384::digest(message), signature),
        "PS512" => key.verify(Pss::<Sha512>::new(), &Sha512::digest(message), signature),
        _ => return false,
    }
    .is_ok()
}

async fn static_response(state: &OidcState, relative: &str) -> Response {
    let Some(root) = state.wwwroot.as_deref() else {
        return StatusCode::NOT_FOUND.into_response();
    };
    let Some((bytes, content_type)) = crate::webapp_static::read_static(root, relative).await
    else {
        return StatusCode::NOT_FOUND.into_response();
    };
    let mut response = Response::new(Body::from(bytes));
    response.headers_mut().insert(
        header::CONTENT_TYPE,
        content_type.parse().expect("static content type is valid"),
    );
    response
}

pub fn with_oidc(app: Router, state: OidcState) -> Router {
    app.layer(middleware::from_fn_with_state(Arc::new(state), endpoint))
}

async fn endpoint(State(state): State<Arc<OidcState>>, request: Request, next: Next) -> Response {
    let path = request.uri().path().strip_prefix('/').unwrap_or("");
    let (prefix, rest) = path.split_once('/').unwrap_or((path, ""));
    if !percent_encoding::percent_decode_str(prefix)
        .decode_utf8()
        .is_ok_and(|p| p.eq_ignore_ascii_case("openidc"))
    {
        return next.run(request).await;
    }
    let correlation = crate::http::correlation_id(request.headers());
    let route = percent_encoding::percent_decode_str(rest).decode_utf8();
    let decoded_route = route
        .ok()
        .map(|r| r.strip_suffix('/').unwrap_or(&r).to_owned());
    let route = decoded_route.as_ref().map(|r| r.to_ascii_lowercase());
    let user_info = route.as_deref() == Some("connect/userinfo");
    let authorize =
        state.login.is_some() && state.check.is_some() && route.as_deref() == Some("api/authorize");
    let login = state.login.is_some() && route.as_deref() == Some("api/login");
    let check = state.check.is_some() && route.as_deref() == Some("api/check");
    let sso_status = state.check.is_some() && route.as_deref() == Some("api/sso-status");
    let slo = (state.check.is_some() || state.logout.is_some()) && route.as_deref() == Some("slo");
    let token = state.token.is_some() && route.as_deref() == Some("connect/token");
    let logout = state.logout.is_some() && route.as_deref() == Some("connect/logout");
    let dynamic = state.dynamic.is_some() && route.as_deref() == Some("connect/register");
    let login_page_route = state.wwwroot.is_some() && route.as_deref() == Some("login");
    let login_page = login_page_route && request.method() == Method::GET;
    let asset_route = if state.wwwroot.is_some() {
        decoded_route.as_deref().filter(|route| {
            route.starts_with("assets/")
                || route.starts_with("img/")
                || matches!(*route, "passi-icon.png" | "favicon.ico")
        })
    } else {
        None
    };
    let asset_get = asset_route.filter(|_| request.method() == Method::GET);
    let metadata = state.metadata.is_some()
        && matches!(
            route.as_deref(),
            Some(".well-known/jwks" | ".well-known/openid-configuration")
        );
    let clients = state.clients.is_some() && route.as_deref() == Some("api/clients");
    // Match route literals without changing the case-sensitive identifier.
    let client_path = decoded_route.as_deref().and_then(|r| {
        let mut segments = r.split('/');
        if !segments.next()?.eq_ignore_ascii_case("api")
            || !segments.next()?.eq_ignore_ascii_case("clients")
        {
            return None;
        }
        let id = segments.next()?;
        let rotation = match segments.next() {
            None => false,
            Some(action) if action.eq_ignore_ascii_case("secret") && segments.next().is_none() => {
                true
            }
            _ => return None,
        };
        (state.clients.is_some() && !id.is_empty()).then_some((id, rotation))
    });
    let client_id = client_path.map(|(id, _)| id);
    let rotation = client_path.is_some_and(|(_, rotation)| rotation);
    let mut response = if rest.to_ascii_lowercase().contains("%2f")
        || !(user_info
            || authorize
            || login
            || check
            || sso_status
            || slo
            || token
            || logout
            || dynamic
            || metadata
            || clients
            || client_id.is_some()
            || login_page_route
            || asset_route.is_some()
            || route.as_deref() == Some("api/userloggedin"))
    {
        StatusCode::NOT_FOUND.into_response()
    } else if if rotation || token || dynamic {
        request.method() != Method::POST
    } else if client_id.is_some() {
        request.method() != Method::PUT && request.method() != Method::DELETE
    } else {
        request.method() != Method::GET
            && !((user_info || clients || login || check || logout || slo)
                && request.method() == Method::POST)
    } {
        let mut response = StatusCode::METHOD_NOT_ALLOWED.into_response();
        response.headers_mut().insert(
            header::ALLOW,
            if rotation || token || dynamic {
                "POST"
            } else if client_id.is_some() {
                "PUT, DELETE"
            } else if user_info || clients || login || check || logout || slo {
                "GET, POST"
            } else {
                "GET"
            }
            .parse()
            .unwrap(),
        );
        response
    } else if login_page {
        handle_login_page(&state, request.uri().query(), request.headers()).await
    } else if sso_status {
        handle_sso_status(&state, request.headers()).await
    } else if slo {
        handle_slo(&state, request).await
    } else if let Some(asset) = asset_get {
        static_response(&state, asset).await
    } else if logout {
        let identity = state.identity(request.headers()).ok();
        state
            .logout
            .as_ref()
            .unwrap()
            .handle(request, identity.as_ref())
            .await
    } else if token {
        let (parts, body) = request.into_parts();
        state
            .token
            .as_ref()
            .unwrap()
            .exchange(&parts.headers, body)
            .await
    } else if metadata {
        let value = if route.as_deref() == Some(".well-known/jwks") {
            state.metadata.as_ref().unwrap().clone()
        } else {
            state.discovery()
        };
        crate::http_format::json(StatusCode::OK, value, request.headers())
    } else if authorize {
        crate::oidc_authorize::authorize(
            state.check.as_ref().unwrap(),
            request.uri().query(),
            request.headers(),
        )
        .await
    } else if check {
        state
            .check
            .as_ref()
            .unwrap()
            .check(request.uri().query(), request.headers())
            .await
    } else if login {
        login_with_session_binding(&state, request.uri().query(), request.headers()).await
    } else if dynamic {
        let peer = peer_ip(&request);
        let (parts, body) = request.into_parts();
        state
            .dynamic
            .as_ref()
            .unwrap()
            .register(&parts.headers, peer, body)
            .await
    } else if clients || client_id.is_some() {
        match state.identity(request.headers()) {
            Ok(claims) => {
                let clients = state.clients.as_ref().unwrap();
                if let Some(id) = client_id {
                    if request.method() == Method::DELETE {
                        clients.delete(&claims, id, request.headers()).await
                    } else if rotation {
                        clients.rotate(&claims, id, request.headers()).await
                    } else {
                        let (parts, body) = request.into_parts();
                        clients.update(&claims, id, body, &parts.headers).await
                    }
                } else if request.method() == Method::POST {
                    let (parts, body) = request.into_parts();
                    clients.create(&claims, body, &parts.headers).await
                } else {
                    clients.list(&claims, request.headers()).await
                }
            }
            Err(failure) => challenge(failure),
        }
    } else if user_info {
        userinfo(&state, request).await
    } else {
        let identity = state.identity(request.headers()).ok();
        crate::http_format::json(
            StatusCode::OK,
            serde_json::json!({"isLoggedIn":identity.is_some(), "name":identity.and_then(|c| c.name())}),
            request.headers(),
        )
    };
    if !((login || check || token) && response.status() == StatusCode::INTERNAL_SERVER_ERROR) {
        response
            .headers_mut()
            .insert("x-correlation-id", correlation);
    }
    response
}

async fn handle_login_page(
    state: &OidcState,
    query: Option<&str>,
    headers: &HeaderMap,
) -> Response {
    if let Some(check) = &state.check
        && let Some(query_str) = query.filter(|q| !q.trim().is_empty())
        && crate::http_sessions::bind_string(Some(query_str), "client_id").is_some()
    {
        let prompt = crate::http_sessions::bind_string(Some(query_str), "prompt");
        if let Ok((params, client)) =
            crate::oidc_authorize::validate_request(check, Some(query_str), headers).await
        {
            let redirect_uri = params.redirect_uri.as_deref();
            if prompt.as_deref() != Some("login")
                && !client.is_dynamic
                && let Some(sso) = check.resolve_sso_session(headers).await
            {
                match check
                    .allows_user_access(&sso.subject, params.resource.as_deref())
                    .await
                {
                    Ok(true) => {
                        if let Ok(location) = check
                            .issue_sso_authorization_code(&params, &client.effective_scope, &sso)
                            .await
                            && let Ok(val) = location.parse()
                        {
                            let mut resp = StatusCode::FOUND.into_response();
                            resp.headers_mut().insert(header::LOCATION, val);
                            return crate::oidc_authorize::no_store(resp);
                        }
                    }
                    Ok(false) => {
                        if let Some(uri) = redirect_uri {
                            let location = crate::oidc_authorize::build_error_redirect(
                                uri,
                                "access_denied",
                                "Service access denied",
                                params.state.as_deref(),
                            );
                            if let Ok(val) = location.parse() {
                                let mut resp = StatusCode::FOUND.into_response();
                                resp.headers_mut().insert(header::LOCATION, val);
                                return crate::oidc_authorize::no_store(resp);
                            }
                        }
                    }
                    Err(()) => {}
                }
            }
            if prompt.as_deref() == Some("none")
                && let Some(uri) = redirect_uri
            {
                let location = crate::oidc_authorize::build_error_redirect(
                    uri,
                    "login_required",
                    "Login required",
                    params.state.as_deref(),
                );
                if let Ok(val) = location.parse() {
                    let mut resp = StatusCode::FOUND.into_response();
                    resp.headers_mut().insert(header::LOCATION, val);
                    return crate::oidc_authorize::no_store(resp);
                }
            }
        }
    }
    static_response(state, "index.html").await
}

async fn handle_sso_status(state: &OidcState, headers: &HeaderMap) -> Response {
    let Some(check) = &state.check else {
        return crate::oidc_authorize::no_store(crate::http_format::json(
            StatusCode::OK,
            serde_json::json!({"authenticated": false, "email": null}),
            headers,
        ));
    };
    let payload = match check.resolve_sso_session(headers).await {
        Some(sso)
            if check
                .allows_user_access(&sso.subject, None)
                .await
                .unwrap_or(false) =>
        {
            serde_json::json!({"authenticated": true, "email": sso.subject})
        }
        _ => serde_json::json!({"authenticated": false, "email": null}),
    };
    crate::oidc_authorize::no_store(crate::http_format::json(StatusCode::OK, payload, headers))
}

fn validate_slo_return_url(raw: Option<&str>, issuer: &str) -> String {
    let parsed_issuer = url::Url::parse(issuer).ok();
    let issuer_host = parsed_issuer
        .as_ref()
        .and_then(|u| u.host_str())
        .map(str::to_ascii_lowercase);
    let is_https_issuer = parsed_issuer
        .as_ref()
        .is_some_and(|u| u.scheme() == "https");
    let default_url = match (is_https_issuer, issuer_host.as_deref()) {
        (true, Some(host)) => format!("https://{host}/"),
        _ => "/".to_owned(),
    };
    let Some(raw) = raw.map(str::trim).filter(|s| !s.is_empty()) else {
        return default_url;
    };
    if raw.chars().any(char::is_control) {
        return default_url;
    }
    if raw.starts_with('/') && !raw.starts_with("//") && !raw.starts_with("/\\") {
        return match (is_https_issuer, issuer_host.as_deref()) {
            (true, Some(host)) => format!("https://{host}{raw}"),
            _ => raw.to_owned(),
        };
    }
    if let Ok(parsed) = url::Url::parse(raw)
        && parsed.scheme() == "https"
        && parsed.username().is_empty()
        && parsed.password().is_none()
        && let Some(host) = parsed.host_str().map(str::to_ascii_lowercase)
        && let Some(ref base_host) = issuer_host
        && (host == *base_host || host == format!("finance.{base_host}"))
    {
        return parsed.into();
    }
    default_url
}

fn slo_finance_url(issuer: &str) -> Option<String> {
    if let Ok(configured) = std::env::var("PASSI_SLO_FINANCE_URL") {
        let trimmed = configured.trim();
        if !trimmed.is_empty() {
            return Some(trimmed.to_owned());
        }
    }
    let parsed = url::Url::parse(issuer).ok()?;
    if parsed.scheme() == "https"
        && parsed
            .host_str()
            .is_some_and(|h| h.eq_ignore_ascii_case("passi.cloud"))
    {
        return Some("https://finance.passi.cloud/auth/slo".to_owned());
    }
    None
}

async fn handle_slo(state: &OidcState, request: Request) -> Response {
    if request
        .headers()
        .get("sec-fetch-site")
        .and_then(|v| v.to_str().ok())
        .is_some_and(|v| v.trim().eq_ignore_ascii_case("cross-site"))
    {
        return StatusCode::FORBIDDEN.into_response();
    }
    let method = request.method().clone();
    let query_str = request.uri().query().unwrap_or("").to_owned();
    let headers = request.headers().clone();

    let mut form_fields: Vec<(String, String)> = Vec::new();
    if method == Method::POST {
        let media = headers
            .get(header::CONTENT_TYPE)
            .and_then(|v| v.to_str().ok())
            .unwrap_or("")
            .split(';')
            .next()
            .unwrap_or("")
            .trim();
        if media.eq_ignore_ascii_case("application/x-www-form-urlencoded")
            && let Ok(bytes) = axum::body::to_bytes(request.into_body(), 16_384).await
        {
            form_fields = url::form_urlencoded::parse(&bytes).into_owned().collect();
        }
    }
    let query_fields: Vec<(String, String)> = url::form_urlencoded::parse(query_str.as_bytes())
        .into_owned()
        .collect();
    let param = |name: &str| -> Option<String> {
        form_fields
            .iter()
            .chain(query_fields.iter())
            .find(|(k, _)| k.eq_ignore_ascii_case(name))
            .map(|(_, v)| v.clone())
            .filter(|v| !v.trim().is_empty())
    };
    let return_url = validate_slo_return_url(param("return_url").as_deref(), &state.issuer);
    let from = param("from").unwrap_or_default();

    if let Some(check) = &state.check {
        let _ = check.revoke_sso_session(&headers).await;
    }

    let secure = state.issuer.starts_with("https://");
    let secure_attr = if secure { "; Secure" } else { "" };
    let location = if !from.eq_ignore_ascii_case("finance")
        && let Some(finance_slo) = slo_finance_url(&state.issuer)
    {
        format!(
            "{finance_slo}?return_url={}",
            crate::oidc_authorize::escape(&return_url)
        )
    } else {
        return_url
    };

    let mut response = StatusCode::FOUND.into_response();
    if let Ok(val) = location.parse() {
        response.headers_mut().insert(header::LOCATION, val);
    }
    let mut expire = |name: &str, path: &str| {
        if let Ok(val) = format!(
            "{name}=; Expires=Thu, 01 Jan 1970 00:00:00 GMT; Max-Age=0; Path={path}; HttpOnly; SameSite=Lax{secure_attr}"
        )
        .parse()
        {
            response.headers_mut().append(header::SET_COOKIE, val);
        }
    };
    expire(crate::oidc_check::SSO_COOKIE_NAME, "/openidc");
    expire("Passi-Login-Session", "/");
    expire(".AspNetCore.Cookies", "/");
    for chunk in 1..=10 {
        expire(&format!(".AspNetCore.CookiesC{chunk}"), "/");
    }
    expire(".AspNetCore.Cookies", "/mailler");
    for chunk in 1..=10 {
        expire(&format!(".AspNetCore.CookiesC{chunk}"), "/mailler");
    }
    expire(".Passi.Mail.Session", "/");
    for chunk in 1..=10 {
        expire(&format!(".Passi.Mail.SessionC{chunk}"), "/");
    }
    expire(".Passi.Mail.Session", "/mailler");
    for chunk in 1..=10 {
        expire(&format!(".Passi.Mail.SessionC{chunk}"), "/mailler");
    }
    crate::oidc_authorize::no_store(response)
}

fn peer_ip(request: &Request) -> Option<IpAddr> {
    request
        .extensions()
        .get::<axum::extract::ConnectInfo<SocketAddr>>()
        .map(|info| info.0.ip())
}

async fn login_with_session_binding(
    state: &OidcState,
    query: Option<&str>,
    headers: &HeaderMap,
) -> Response {
    let check = state.check.as_ref();
    let require_token =
        check.is_some_and(|c| c.is_production()) || headers.contains_key("X-Passi-Login-Token");
    if require_token
        && let Some(check) = check
        && let Err(response) =
            crate::oidc_authorize::verify_and_consume_login_token(check, query, headers).await
    {
        return response;
    }
    let response = state.login.as_ref().unwrap().login(query, headers).await;
    if response.status() == StatusCode::OK
        && require_token
        && let Some(check) = check
    {
        let (parts, body) = response.into_parts();
        let Ok(bytes) = axum::body::to_bytes(body, 65_536).await else {
            return StatusCode::INTERNAL_SERVER_ERROR.into_response();
        };
        if let Ok(value) = serde_json::from_slice::<serde_json::Value>(&bytes)
            && let Some(session_id) = value.get("sessionId").and_then(|v| v.as_str())
            && crate::oidc_authorize::bind_login_session(check, session_id, query, headers)
                .await
                .is_err()
        {
            return StatusCode::SERVICE_UNAVAILABLE.into_response();
        }
        return Response::from_parts(parts, Body::from(bytes));
    }
    response
}

async fn userinfo(state: &OidcState, request: Request) -> Response {
    let headers = request.headers().clone();
    let claims = match state.identity(request.headers()) {
        Ok(claims) => claims,
        Err(failure) => return challenge(failure),
    };
    if request.method() == Method::POST {
        let Some(antiforgery) = &state.logout else {
            return StatusCode::BAD_REQUEST.into_response();
        };
        let validation = antiforgery.validate(request, &claims).await;
        if validation.status() != StatusCode::OK {
            return validation;
        }
    }
    let first = |kind| claims.claims(kind).into_iter().next();
    let Some(subject) =
        first("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier")
            .filter(|s| !s.is_empty())
    else {
        return StatusCode::UNAUTHORIZED.into_response();
    };
    let name = claims.name();
    let email = first("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress")
        .or_else(|| name.clone());
    let mut body =
        serde_json::json!({"sub":subject,"email":email,"name":name,"preferred_username":name});
    for (claim, field) in [("Thumbprint", "thumbprint"), ("sessionId", "sessionId")] {
        if let Some(value) = first(claim).filter(|s| !s.is_empty()) {
            body[field] = value.into();
        }
    }
    let roles = claims.claims("http://schemas.microsoft.com/ws/2008/06/identity/claims/role");
    if !roles.is_empty() {
        body["roles"] = serde_json::json!(roles);
    }
    crate::http_format::json(StatusCode::OK, body, &headers)
}

fn challenge(failure: AuthFailure) -> Response {
    let mut response = StatusCode::UNAUTHORIZED.into_response();
    let challenge = match failure {
        AuthFailure::Missing => "Bearer".to_owned(),
        AuthFailure::Invalid(None) => "Bearer error=\"invalid_token\"".to_owned(),
        AuthFailure::Invalid(Some(description)) => format!(
            "Bearer error=\"invalid_token\", error_description=\"{}\"",
            description
        ),
    };
    response.headers_mut().insert(
        header::WWW_AUTHENTICATE,
        challenge
            .parse()
            .unwrap_or_else(|_| "Bearer error=\"invalid_token\"".parse().unwrap()),
    );
    response
}

fn diagnostic_date(seconds: i64) -> String {
    chrono::DateTime::from_timestamp(seconds, 0)
        .expect("clamped JWT date")
        .format("%m/%d/%Y %H:%M:%S")
        .to_string()
}

#[cfg(test)]
mod metadata_tests {
    use super::*;
    use crate::webapp_static::{read_static, safe_relative};
    fn state() -> OidcState {
        let mut modulus = [0xA5u8; 128];
        modulus[0] |= 0x80;
        modulus[127] |= 0x01;
        let n = URL_SAFE_NO_PAD.encode(modulus);
        let jwks = format!(
            r#"{{"keys":[{{"kty":"RSA","kid":"selected","n":"{n}","e":"AQAB"}},{{"kty":"RSA","kid":"other","n":"{n}","e":"AQAB"}}]}}"#
        );
        OidcState::from_jwks("http://127.0.0.1:53210/openidc".into(), jwks.as_bytes()).unwrap()
    }
    #[test]
    fn metadata_publishes_only_explicit_unique_key() {
        let run = "0123456789abcdef0123456789abcdef";
        let listener = "127.0.0.1:5088".parse().unwrap();
        let mut selected = state();
        assert!(selected.metadata.is_none());
        selected.enable_metadata("selected", run, listener).unwrap();
        let keys = selected.metadata.unwrap();
        assert_eq!(keys["keys"].as_array().unwrap().len(), 1);
        assert_eq!(keys["keys"][0]["kid"], "selected");
        assert_eq!(keys["keys"][0].as_object().unwrap().len(), 6);
        assert!(state().enable_metadata("missing", run, listener).is_err());
        assert!(
            state()
                .enable_metadata("selected", "bad", listener)
                .is_err()
        );
        assert!(
            state()
                .enable_metadata("selected", run, "0.0.0.0:5088".parse().unwrap())
                .is_err()
        );
        let mut duplicate = state();
        duplicate.keys[1].id = Some("selected".into());
        assert!(
            duplicate
                .enable_metadata("selected", run, listener)
                .is_err()
        );
        let mut external = state();
        external.issuer = "https://identity.example/openidc".into();
        assert!(external.enable_metadata("selected", run, listener).is_err());
    }

    #[test]
    fn production_metadata_requires_https_or_loopback_and_unique_key() {
        let mut production = state();
        production.issuer = "https://passi.cloud/openidc".into();
        production.enable_metadata_production("selected").unwrap();
        assert_eq!(production.metadata.unwrap()["keys"][0]["kid"], "selected");
        assert!(state().enable_metadata_production("missing").is_err());
        let mut insecure = state();
        insecure.issuer = "http://identity.example/openidc".into();
        assert!(insecure.enable_metadata_production("selected").is_err());
        let mut loopback = state();
        loopback.issuer = "http://127.0.0.1:15000/openidc".into();
        assert!(loopback.enable_metadata_production("selected").is_ok());
    }

    #[tokio::test]
    async fn static_page_and_assets_are_bounded_to_the_configured_root() {
        let name = format!("passi-oidc-static-{}", uuid::Uuid::new_v4().simple());
        let root = std::env::temp_dir().join(&name);
        let outside = std::env::temp_dir().join(format!("{name}-outside.txt"));
        std::fs::create_dir_all(root.join("assets")).unwrap();
        std::fs::write(root.join("index.html"), b"<div id=app></div>").unwrap();
        std::fs::write(root.join("assets/app.js"), b"console.log(1)").unwrap();
        std::fs::write(root.join("secret.txt"), b"secret").unwrap();
        std::fs::write(&outside, b"outside").unwrap();
        let root = root.canonicalize().unwrap();
        let (index, kind) = read_static(&root, "index.html").await.unwrap();
        assert_eq!(index, b"<div id=app></div>");
        assert_eq!(kind, "text/html; charset=utf-8");
        let (asset, kind) = read_static(&root, "assets/app.js").await.unwrap();
        assert_eq!(asset, b"console.log(1)");
        assert_eq!(kind, "text/javascript; charset=utf-8");
        assert!(read_static(&root, "../outside.txt").await.is_none());
        assert!(
            read_static(&root, "assets/../../outside.txt")
                .await
                .is_none()
        );
        assert!(read_static(&root, "assets\\app.js").await.is_none());
        assert!(read_static(&root, "/index.html").await.is_none());
        std::fs::remove_dir_all(&root).unwrap();
        let _ = std::fs::remove_file(&outside);
    }

    #[test]
    fn static_relative_paths_reject_empty_control_and_parent_segments() {
        assert!(safe_relative("index.html"));
        assert!(safe_relative("assets/app.js"));
        assert!(!safe_relative(""));
        assert!(!safe_relative("assets//app.js"));
        assert!(!safe_relative("../app.js"));
        assert!(!safe_relative("assets/./app.js"));
        assert!(!safe_relative("assets\\app.js"));
        assert!(!safe_relative("assets/app\n.js"));
    }

    #[tokio::test]
    async fn login_and_assets_are_served_by_the_oidc_middleware() {
        use axum::body::Body;
        use tower::ServiceExt;

        let name = format!("passi-oidc-routes-{}", uuid::Uuid::new_v4().simple());
        let root = std::env::temp_dir().join(&name);
        std::fs::create_dir_all(root.join("assets")).unwrap();
        std::fs::write(root.join("index.html"), b"login page").unwrap();
        std::fs::write(root.join("assets/app.js"), b"asset").unwrap();
        let mut state = state();
        state.wwwroot = Some(root.canonicalize().unwrap());
        let app = with_oidc(
            Router::new().fallback(|| async { StatusCode::NOT_FOUND }),
            state,
        );

        let login = app
            .clone()
            .oneshot(
                Request::builder()
                    .uri("/openidc/login")
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(login.status(), StatusCode::OK);
        assert_eq!(
            login.headers().get(header::CONTENT_TYPE).unwrap(),
            "text/html; charset=utf-8"
        );
        let body = http_body_util::BodyExt::collect(login.into_body())
            .await
            .unwrap()
            .to_bytes();
        assert_eq!(body.as_ref(), b"login page");

        let asset = app
            .clone()
            .oneshot(
                Request::builder()
                    .uri("/openidc/assets/app.js")
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(asset.status(), StatusCode::OK);
        assert_eq!(
            asset.headers().get(header::CONTENT_TYPE).unwrap(),
            "text/javascript; charset=utf-8"
        );

        let post = app
            .oneshot(
                Request::builder()
                    .method(Method::POST)
                    .uri("/openidc/login")
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(post.status(), StatusCode::METHOD_NOT_ALLOWED);
        let _ = std::fs::remove_dir_all(root);
    }

    #[test]
    fn slo_return_url_allows_only_local_passi_and_finance_origins() {
        let issuer = "https://passi.cloud/openidc";
        assert_eq!(
            validate_slo_return_url(None, issuer),
            "https://passi.cloud/"
        );
        assert_eq!(
            validate_slo_return_url(Some("/mailler/"), issuer),
            "https://passi.cloud/mailler/"
        );
        assert_eq!(
            validate_slo_return_url(Some("https://finance.passi.cloud/auth/login"), issuer),
            "https://finance.passi.cloud/auth/login"
        );
        assert_eq!(
            validate_slo_return_url(Some("https://evil.example/phish"), issuer),
            "https://passi.cloud/"
        );
        assert_eq!(
            validate_slo_return_url(Some("//evil.example/"), issuer),
            "https://passi.cloud/"
        );
        assert_eq!(
            slo_finance_url(issuer).as_deref(),
            Some("https://finance.passi.cloud/auth/slo")
        );
    }

    #[tokio::test]
    async fn slo_rejects_cross_site_and_expires_all_passi_cookies() {
        use axum::body::Body;

        let mut s = state();
        s.issuer = "https://passi.cloud/openidc".into();
        let listener = "127.0.0.1:5088".parse().unwrap();
        s.logout = crate::oidc_logout::Logout::from_environment(listener, &s.issuer)
            .await
            .unwrap();
        // Force route active via synthetic logout handle or direct handle_slo test:
        let cross_req = Request::builder()
            .method(Method::POST)
            .uri("/openidc/slo")
            .header("sec-fetch-site", "cross-site")
            .body(Body::empty())
            .unwrap();
        let cross_resp = handle_slo(&s, cross_req).await;
        assert_eq!(cross_resp.status(), StatusCode::FORBIDDEN);

        let ok_req = Request::builder()
            .method(Method::POST)
            .uri("/openidc/slo")
            .header("sec-fetch-site", "same-origin")
            .header(header::CONTENT_TYPE, "application/x-www-form-urlencoded")
            .body(Body::from("return_url=%2Fmailler%2F"))
            .unwrap();
        let ok_resp = handle_slo(&s, ok_req).await;
        assert_eq!(ok_resp.status(), StatusCode::FOUND);
        assert_eq!(
            ok_resp.headers().get(header::LOCATION).unwrap(),
            "https://finance.passi.cloud/auth/slo?return_url=https%3A%2F%2Fpassi.cloud%2Fmailler%2F"
        );
        let cookies: Vec<&str> = ok_resp
            .headers()
            .get_all(header::SET_COOKIE)
            .iter()
            .filter_map(|v| v.to_str().ok())
            .collect();
        assert!(
            cookies
                .iter()
                .any(|c| c.starts_with("Passi.Sso=;") && c.contains("Path=/openidc"))
        );
        assert!(
            cookies
                .iter()
                .any(|c| c.starts_with(".AspNetCore.Cookies=;") && c.contains("Path=/;"))
        );
        assert!(
            cookies
                .iter()
                .any(|c| c.starts_with(".Passi.Mail.Session=;") && c.contains("Path=/;"))
        );

        let from_finance = Request::builder()
            .method(Method::GET)
            .uri("/openidc/slo?from=finance&return_url=https%3A%2F%2Ffinance.passi.cloud%2Fauth%2Flogin")
            .header("sec-fetch-site", "same-site")
            .body(Body::empty())
            .unwrap();
        let fin_resp = handle_slo(&s, from_finance).await;
        assert_eq!(fin_resp.status(), StatusCode::FOUND);
        assert_eq!(
            fin_resp.headers().get(header::LOCATION).unwrap(),
            "https://finance.passi.cloud/auth/login"
        );
    }
}
