//! Bounded OIDC identity response using explicitly configured static RSA trust.
use crate::oidc_claims::Object;
use axum::{
    Router,
    extract::{Request, State},
    http::{HeaderMap, Method, StatusCode, header},
    middleware::{self, Next},
    response::{IntoResponse, Response},
};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use rsa::{
    BigUint, Pkcs1v15Sign, Pss, RsaPublicKey,
    sha2::{Digest, Sha256, Sha384, Sha512},
};
use serde::Deserialize;
use std::sync::Arc;

pub struct OidcState {
    issuer: String,
    keys: Vec<TrustKey>,
    clients: Option<crate::oidc_clients::ClientList>,
    login: Option<crate::oidc_login::LoginBackend>,
    check: Option<crate::oidc_check::CheckBackend>,
    metadata: Option<serde_json::Value>,
    token: Option<crate::oidc_token::TokenExchange>,
    logout: Option<crate::oidc_logout::Logout>,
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
            let key = RsaPublicKey::new(BigUint::from_bytes_be(&n), BigUint::from_bytes_be(&e))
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
        })
    }

    pub fn with_clients(mut self, clients: crate::oidc_clients::ClientList) -> Self {
        self.clients = Some(clients);
        self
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
        use rsa::traits::PublicKeyParts;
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
            "n":URL_SAFE_NO_PAD.encode(public.n().to_bytes_be()),"e":URL_SAFE_NO_PAD.encode(public.e().to_bytes_be())}]}),
        );
        Ok(())
    }

    fn discovery(&self) -> serde_json::Value {
        let base = &self.issuer;
        serde_json::json!({
            "issuer":base,"authorization_endpoint":format!("{base}/login"),"token_endpoint":format!("{base}/connect/token"),
            "userinfo_endpoint":format!("{base}/connect/userinfo"),"jwks_uri":format!("{base}/.well-known/jwks"),
            "end_session_endpoint":format!("{base}/connect/logout"),"scopes_supported":["openid","profile","email","roles"],
            "response_types_supported":["code"],"grant_types_supported":["authorization_code","refresh_token"],
            "subject_types_supported":["public"],"id_token_signing_alg_values_supported":["RS256"],
            "token_endpoint_auth_methods_supported":["client_secret_post","client_secret_basic","none"],"code_challenge_methods_supported":["S256","plain"]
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
        "PS256" => key.verify(Pss::new::<Sha256>(), &Sha256::digest(message), signature),
        "PS384" => key.verify(Pss::new::<Sha384>(), &Sha384::digest(message), signature),
        "PS512" => key.verify(Pss::new::<Sha512>(), &Sha512::digest(message), signature),
        _ => return false,
    }
    .is_ok()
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
    let login = state.login.is_some() && route.as_deref() == Some("api/login");
    let check = state.check.is_some() && route.as_deref() == Some("api/check");
    let token = state.token.is_some() && route.as_deref() == Some("connect/token");
    let logout = state.logout.is_some() && route.as_deref() == Some("connect/logout");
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
            || login
            || check
            || token
            || logout
            || metadata
            || clients
            || client_id.is_some()
            || route.as_deref() == Some("api/userloggedin"))
    {
        StatusCode::NOT_FOUND.into_response()
    } else if if rotation || token {
        request.method() != Method::POST
    } else if client_id.is_some() {
        request.method() != Method::PUT && request.method() != Method::DELETE
    } else {
        request.method() != Method::GET
            && !((user_info || clients || login || check || logout)
                && request.method() == Method::POST)
    } {
        let mut response = StatusCode::METHOD_NOT_ALLOWED.into_response();
        response.headers_mut().insert(
            header::ALLOW,
            if rotation || token {
                "POST"
            } else if client_id.is_some() {
                "PUT, DELETE"
            } else if user_info || clients || login || check || logout {
                "GET, POST"
            } else {
                "GET"
            }
            .parse()
            .unwrap(),
        );
        response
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
    } else if check {
        state
            .check
            .as_ref()
            .unwrap()
            .check(request.uri().query(), request.headers())
            .await
    } else if login {
        state
            .login
            .as_ref()
            .unwrap()
            .login(request.uri().query(), request.headers())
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
    fn state() -> OidcState {
        OidcState::from_jwks("http://127.0.0.1:53210/openidc".into(), br#"{"keys":[{"kty":"RSA","kid":"selected","n":"DKE","e":"EQ"},{"kty":"RSA","kid":"other","n":"DKE","e":"EQ"}]}"#).unwrap()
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
}
