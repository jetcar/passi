//! Reference-covered WebApp login lifecycle. Explicit isolated TLS dependencies only.
use crate::os_rng::OsRng;
use axum::{
    body::Body,
    http::{HeaderMap, HeaderValue, StatusCode, header},
    response::Response,
};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use chrono::{DateTime, Local, Utc};
use serde::Deserialize;
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::{
    collections::{BTreeMap, HashMap},
    net::SocketAddr,
    path::{Path, PathBuf},
    sync::{Arc, Mutex},
    time::{Duration, Instant},
};

const NAME: &str = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name";
const EMAIL: &str = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress";
const SUBJECT: &str = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier";
const PRODUCTION_SESSION_SECONDS: i64 = 30 * 86_400;
const ACCESS_TOKEN_REFRESH_LEEWAY_SECS: i64 = 60;
const REFRESH_CACHE_TTL: Duration = Duration::from_secs(15);
const REFRESH_CACHE_MAX_ENTRIES: usize = 1024;
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Config {
    run: String,
    adapter: String,
    scope: String,
    provider_url: String,
    tls_der_path: PathBuf,
    tls_key_path: PathBuf,
    tls_sha256: String,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct ProductionConfig {
    pub(crate) provider_url: String,
    pub(crate) client_id: String,
    #[serde(default)]
    pub(crate) trusted_forwarded_proto: bool,
}
#[derive(Clone)]
struct Pending {
    nonce: String,
    verifier: String,
    return_url: String,
    expires: Instant,
}
#[derive(Clone)]
struct RefreshedTokens {
    access_token: String,
    refresh_token: Option<String>,
    id_token: Option<String>,
    cached_at: Instant,
}
enum RefreshSlot {
    InFlight(Arc<tokio::sync::Notify>),
    Done(RefreshedTokens),
}
pub(crate) struct WebLogin {
    origin: url::Url,
    client_id: String,
    client: reqwest::Client,
    pending: Mutex<HashMap<String, Pending>>,
    token_endpoint: Mutex<Option<url::Url>>,
    refresh_slots: tokio::sync::Mutex<HashMap<String, RefreshSlot>>,
    tls_material: Option<(PathBuf, PathBuf)>,
    trusted_forwarded_proto: bool,
    session_lifetime_seconds: Option<i64>,
}
impl WebLogin {
    pub(crate) fn load(address: SocketAddr, run: &str) -> Result<Option<Self>, &'static str> {
        let Some(path) = std::env::var_os("PASSI_CONTRACT_WEB_LOGIN_CONFIG") else {
            return Ok(None);
        };
        if !address.ip().is_loopback() {
            return Err("Web login requires loopback listener");
        }
        let path = Path::new(&path)
            .canonicalize()
            .map_err(|_| "Cannot locate Web login config")?;
        if std::fs::metadata(&path)
            .map_err(|_| "Cannot inspect Web login config")?
            .len()
            > 65536
        {
            return Err("Oversized Web login config");
        }
        let c: Config = serde_json::from_slice(
            &std::fs::read(&path).map_err(|_| "Cannot read Web login config")?,
        )
        .map_err(|_| "Invalid Web login config")?;
        let origin = url::Url::parse(&c.provider_url).map_err(|_| "Invalid Web login provider")?;
        if c.run != run
            || c.adapter != "startup-observed-memory"
            || c.scope != "fresh-owned-login-state-only"
            || origin.scheme() != "https"
            || origin.host_str() != Some("127.0.0.1")
            || !origin.port().is_some_and(|p| p > 1024)
            || origin.path() != "/"
            || origin.query().is_some()
            || origin.fragment().is_some()
            || !origin.username().is_empty()
            || origin.password().is_some()
        {
            return Err("Web login requires owned synthetic provider");
        }
        let certificate = c
            .tls_der_path
            .canonicalize()
            .map_err(|_| "Missing Web login TLS certificate")?;
        let private_key = c
            .tls_key_path
            .canonicalize()
            .map_err(|_| "Missing Web login TLS key")?;
        if certificate.parent() != path.parent() || private_key.parent() != path.parent() {
            return Err("Web login TLS material outside evidence directory");
        }
        let bytes = std::fs::read(&certificate).map_err(|_| "Cannot read Web login certificate")?;
        if bytes.len() > 32768
            || Sha256::digest(&bytes)
                .iter()
                .map(|b| format!("{b:02X}"))
                .collect::<String>()
                != c.tls_sha256
        {
            return Err("Web login TLS certificate hash mismatch");
        }
        let client = reqwest::Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .https_only(true)
            .tls_built_in_root_certs(false)
            .add_root_certificate(
                reqwest::Certificate::from_der(&bytes)
                    .map_err(|_| "Invalid Web login certificate")?,
            )
            .timeout(Duration::from_secs(10))
            .build()
            .map_err(|_| "Cannot build Web login transport")?;
        Ok(Some(Self {
            origin,
            client_id: format!("web-login-{run}"),
            client,
            pending: Mutex::new(HashMap::new()),
            token_endpoint: Mutex::new(None),
            refresh_slots: tokio::sync::Mutex::new(HashMap::new()),
            tls_material: Some((certificate, private_key)),
            trusted_forwarded_proto: false,
            session_lifetime_seconds: None,
        }))
    }
    pub(crate) fn load_production(config: ProductionConfig) -> Result<Self, &'static str> {
        let mut origin =
            url::Url::parse(&config.provider_url).map_err(|_| "Invalid Web login provider")?;
        if origin.scheme() != "https"
            || origin.host_str().is_none_or(str::is_empty)
            || !origin.username().is_empty()
            || origin.password().is_some()
            || origin.query().is_some()
            || origin.fragment().is_some()
        {
            return Err("Web login requires an HTTPS provider origin");
        }
        let path = origin.path().trim_end_matches('/');
        if path == "/openidc" {
            origin.set_path("/");
        } else if !path.is_empty() {
            return Err("Web login provider must be an origin");
        }
        let client_id = config.client_id.trim();
        if client_id.is_empty()
            || client_id.len() > 200
            || client_id.chars().any(char::is_control)
            || !client_id
                .bytes()
                .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'.' | b'_' | b'~'))
        {
            return Err("Invalid Web login client id");
        }
        let client = reqwest::Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .https_only(true)
            .timeout(Duration::from_secs(10))
            .build()
            .map_err(|_| "Cannot build Web login transport")?;
        Ok(Self {
            origin,
            client_id: client_id.to_owned(),
            client,
            pending: Mutex::new(HashMap::new()),
            token_endpoint: Mutex::new(None),
            refresh_slots: tokio::sync::Mutex::new(HashMap::new()),
            tls_material: None,
            trusted_forwarded_proto: config.trusted_forwarded_proto,
            session_lifetime_seconds: Some(PRODUCTION_SESSION_SECONDS),
        })
    }
    pub(crate) fn tls_material(&self) -> Option<(PathBuf, PathBuf)> {
        self.tls_material.clone()
    }
    pub(crate) fn secure(&self, headers: &HeaderMap, transport_secure: bool) -> bool {
        transport_secure
            || (self.trusted_forwarded_proto
                && headers
                    .get("x-forwarded-proto")
                    .and_then(|value| value.to_str().ok())
                    .is_some_and(|value| value.eq_ignore_ascii_case("https")))
    }

    pub(crate) async fn refresh_session(
        &self,
        headers: &HeaderMap,
        context: &crate::news_context::NewsContext,
        ticket: &crate::news_context::SavedAuthTicket,
    ) -> Option<(String, Vec<HeaderValue>)> {
        let old_refresh = ticket.refresh_token.as_deref().filter(|v| !v.is_empty())?;
        let tokens = self.exchange_refresh_token_coalesced(old_refresh).await?;
        let now = Utc::now();
        let lifetime_seconds = self
            .session_lifetime_seconds
            .unwrap_or(PRODUCTION_SESSION_SECONDS);
        let expires = now.checked_add_signed(chrono::Duration::seconds(lifetime_seconds))?;
        let rfc = |date: DateTime<Utc>| date.format("%a, %d %b %Y %H:%M:%S GMT").to_string();

        let mut claims = ticket.claims.clone();
        replace_claim(&mut claims, "access_token", &tokens.access_token);
        if let Some(id_token) = &tokens.id_token {
            replace_claim(&mut claims, "id_token", id_token);
        }
        if let Some(refresh_token) = &tokens.refresh_token {
            replace_claim(&mut claims, "refresh_token", refresh_token);
        }

        let mut properties = ticket.properties.clone();
        properties.insert(".expires".into(), rfc(expires));
        properties.insert(".Token.access_token".into(), tokens.access_token.clone());
        if let Some(id_token) = &tokens.id_token {
            properties.insert(".Token.id_token".into(), id_token.clone());
        }
        if let Some(refresh_token) = &tokens.refresh_token {
            properties.insert(".Token.refresh_token".into(), refresh_token.clone());
        }

        let cookie = context.issue_web_cookie(claims, properties)?;
        let request_cookie = |key: &str| {
            headers
                .get_all(header::COOKIE)
                .iter()
                .filter_map(|value| value.to_str().ok())
                .flat_map(|value| value.split(';'))
                .filter_map(|value| value.trim().split_once('='))
                .rfind(|(name, _)| name.eq_ignore_ascii_case(key))
                .map(|(_, value)| value.trim_matches('"'))
        };
        let old_chunks = request_cookie(".AspNetCore.Cookies")
            .and_then(|value| value.strip_prefix("chunks-"))
            .filter(|value| !value.is_empty() && value.bytes().all(|b| b.is_ascii_digit()))
            .and_then(|value| value.parse::<usize>().ok())
            .unwrap_or(0);
        let mut set_cookies = Vec::new();
        for header_line in crate::admin_cookie::auth_cookie_headers(
            &cookie,
            Some(expires),
            "; path=/; secure; samesite=lax; httponly",
            old_chunks,
            |key| request_cookie(key).is_some_and(|value| !value.is_empty()),
        ) {
            if let Ok(value) = HeaderValue::from_str(&header_line) {
                set_cookies.push(value);
            }
        }
        Some((tokens.access_token, set_cookies))
    }

    async fn exchange_refresh_token_coalesced(
        &self,
        refresh_token: &str,
    ) -> Option<RefreshedTokens> {
        let key: String = Sha256::digest(refresh_token.as_bytes())
            .iter()
            .map(|b| format!("{b:02x}"))
            .collect();
        loop {
            let notify_waiter = {
                let mut slots = self.refresh_slots.lock().await;
                let now = Instant::now();
                slots.retain(|_, slot| match slot {
                    RefreshSlot::InFlight(_) => true,
                    RefreshSlot::Done(done) => {
                        now.saturating_duration_since(done.cached_at) < REFRESH_CACHE_TTL
                    }
                });
                match slots.get(&key) {
                    Some(RefreshSlot::Done(done)) => return Some(done.clone()),
                    Some(RefreshSlot::InFlight(notify)) => Some(Arc::clone(notify)),
                    None => {
                        if slots.len() >= REFRESH_CACHE_MAX_ENTRIES {
                            slots.retain(|_, slot| matches!(slot, RefreshSlot::InFlight(_)));
                        }
                        let notify = Arc::new(tokio::sync::Notify::new());
                        slots.insert(key.clone(), RefreshSlot::InFlight(Arc::clone(&notify)));
                        drop(slots);
                        let result = self.exchange_refresh_token(refresh_token).await;
                        let mut slots = self.refresh_slots.lock().await;
                        if let Some(tokens) = &result {
                            slots.insert(key.clone(), RefreshSlot::Done(tokens.clone()));
                        } else {
                            slots.remove(&key);
                        }
                        notify.notify_waiters();
                        return result;
                    }
                }
            };
            if let Some(notify) = notify_waiter {
                notify.notified().await;
            }
        }
    }

    async fn exchange_refresh_token(&self, refresh_token: &str) -> Option<RefreshedTokens> {
        let existing = self.token_endpoint.lock().ok()?.clone();
        let endpoint = match existing {
            Some(v) => v,
            None => {
                let discovery = self.discovery().await?;
                let resolved = self.endpoint(discovery.get("token_endpoint")?.as_str()?)?;
                if let Ok(mut cached) = self.token_endpoint.lock() {
                    *cached = Some(resolved.clone());
                }
                resolved
            }
        };
        let request = self
            .client
            .post(endpoint)
            .header("custom_trace_id", uuid::Uuid::new_v4().to_string())
            .form(&[
                ("grant_type", "refresh_token"),
                ("refresh_token", refresh_token),
                ("client_id", self.client_id.as_str()),
            ]);
        let response = crate::observability::send_traced(
            &self.client,
            "POST /openidc/connect/token (refresh)",
            request,
        )
        .await
        .ok()?;
        if !response.status().is_success() {
            return None;
        }
        let tokens: Value = response.json().await.ok()?;
        let access_token = tokens
            .get("access_token")
            .and_then(Value::as_str)
            .filter(|v| !v.is_empty())?
            .to_owned();
        let new_refresh = tokens
            .get("refresh_token")
            .and_then(Value::as_str)
            .filter(|v| !v.is_empty())
            .map(str::to_owned);
        let id_token = tokens
            .get("id_token")
            .and_then(Value::as_str)
            .filter(|v| !v.is_empty())
            .map(str::to_owned);
        Some(RefreshedTokens {
            access_token,
            refresh_token: new_refresh,
            id_token,
            cached_at: Instant::now(),
        })
    }
    fn endpoint(&self, value: &str) -> Option<url::Url> {
        let url = url::Url::parse(value).ok()?;
        (url.origin() == self.origin.origin()
            && url.username().is_empty()
            && url.password().is_none()
            && url.fragment().is_none())
        .then_some(url)
    }
    async fn discovery(&self) -> Option<Value> {
        let request = self
            .client
            .get(
                self.origin
                    .join("openidc/.well-known/openid-configuration")
                    .ok()?,
            )
            .header("custom_trace_id", uuid::Uuid::new_v4().to_string());
        let response = crate::observability::send_traced(
            &self.client,
            "GET /openidc/.well-known/openid-configuration",
            request,
        )
        .await
        .ok()?;
        if !response.status().is_success() {
            return None;
        }
        response.json().await.ok()
    }
    pub(crate) async fn handle(
        &self,
        context: &crate::news_context::NewsContext,
        headers: &HeaderMap,
        query: Option<&str>,
        callback: bool,
        secure: bool,
    ) -> Response {
        if !secure {
            return empty(StatusCode::INTERNAL_SERVER_ERROR);
        }
        let host = match headers.get(header::HOST).and_then(|v| v.to_str().ok()) {
            Some(v) => v,
            None => return empty(StatusCode::INTERNAL_SERVER_ERROR),
        };
        let redirect = format!("https://{host}/callback/login/local");
        let response = if callback {
            self.callback(context, headers, query, &redirect).await
        } else {
            self.begin(query, &redirect).await
        };
        response.unwrap_or_else(|| empty(StatusCode::INTERNAL_SERVER_ERROR))
    }
    async fn begin(&self, query: Option<&str>, redirect: &str) -> Option<Response> {
        let state = random(32);
        let nonce = random(32);
        let verifier = random(43);
        let return_url = crate::http_sessions::bind_string(query, "returnUrl")
            .filter(|s| local_url(s))
            .unwrap_or_else(|| "/".into());
        // Expired abandoned browser flows must not accumulate indefinitely.
        self.pending
            .lock()
            .ok()?
            .retain(|_, pending| pending.expires > Instant::now());
        self.pending.lock().ok()?.insert(
            state.clone(),
            Pending {
                nonce: nonce.clone(),
                verifier: verifier.clone(),
                return_url,
                expires: Instant::now() + Duration::from_secs(600),
            },
        );
        let discovery = self.discovery().await?;
        let mut authorize = self.endpoint(discovery.get("authorization_endpoint")?.as_str()?)?;
        let endpoint = self.endpoint(discovery.get("token_endpoint")?.as_str()?)?;
        *self.token_endpoint.lock().ok()? = Some(endpoint);
        let challenge = URL_SAFE_NO_PAD.encode(Sha256::digest(verifier.as_bytes()));
        authorize.query_pairs_mut().extend_pairs([
            ("client_id", self.client_id.as_str()),
            ("redirect_uri", redirect),
            ("response_type", "code"),
            ("scope", "openid profile email"),
            ("state", &state),
            ("nonce", &nonce),
            ("code_challenge", &challenge),
            ("code_challenge_method", "S256"),
        ]);
        found(authorize.as_str())
    }
    async fn callback(
        &self,
        context: &crate::news_context::NewsContext,
        headers: &HeaderMap,
        query: Option<&str>,
        redirect: &str,
    ) -> Option<Response> {
        let state = crate::http_sessions::bind_string(query, "state")?;
        let fail = |detail: &str| -> Option<Response> {
            eprintln!("web_login_callback_error detail=\"{detail}\"");
            None
        };
        let pending = match self
            .pending
            .lock()
            .ok()
            .and_then(|m| m.get(&state).cloned())
        {
            Some(value) => value,
            None => return fail("unknown pending state"),
        };
        if pending.expires <= Instant::now() {
            self.pending.lock().ok()?.remove(&state);
            return fail("pending state expired");
        }
        let code = match crate::http_sessions::bind_string(query, "code").filter(|c| !c.is_empty())
        {
            Some(value) => value,
            None => return fail("missing authorization code"),
        };
        let existing = self.token_endpoint.lock().ok()?.clone();
        let endpoint = match existing {
            Some(v) => v,
            None => {
                let discovery = self.discovery().await?;
                self.endpoint(discovery.get("token_endpoint")?.as_str()?)?
            }
        };
        let request = self
            .client
            .post(endpoint)
            .header("custom_trace_id", uuid::Uuid::new_v4().to_string())
            .form(&[
                ("grant_type", "authorization_code"),
                ("code", code.as_str()),
                ("redirect_uri", redirect),
                ("client_id", self.client_id.as_str()),
                ("code_verifier", pending.verifier.as_str()),
            ]);
        let response =
            crate::observability::send_traced(&self.client, "POST /openidc/connect/token", request)
                .await;
        let response = match response {
            Ok(value) => value,
            Err(error) => return fail(&format!("token transport: {error}")),
        };
        if !response.status().is_success() {
            return fail(&format!("token status {}", response.status()));
        }
        let tokens: Value = match response.json().await {
            Ok(value) => value,
            Err(error) => return fail(&format!("token json: {error}")),
        };
        let access = match tokens.get("access_token").and_then(Value::as_str) {
            Some(value) => value,
            None => return fail("token response missing access_token"),
        };
        let id = match tokens.get("id_token").and_then(Value::as_str) {
            Some(value) => value,
            None => return fail("token response missing id_token"),
        };
        let refresh = tokens
            .get("refresh_token")
            .and_then(Value::as_str)
            .unwrap_or("");
        let seconds = match tokens.get("expires_in") {
            None | Some(Value::Null) => 3600,
            Some(Value::String(value)) => value.trim().parse::<i32>().ok()?,
            Some(value) => i32::try_from(value.as_i64()?).ok()?,
        };
        // The reference calls ReadJwtToken, not ValidateToken: no signature,
        // issuer/audience/lifetime validation occurs in this WebApp layer.
        let parts: Vec<_> = id.split('.').collect();
        if parts.len() != 3 {
            return fail("id_token is not a compact JWT");
        }
        let payload: Value = match URL_SAFE_NO_PAD
            .decode(parts[1])
            .ok()
            .and_then(|bytes| serde_json::from_slice(&bytes).ok())
        {
            Some(value) => value,
            None => return fail("id_token payload decode"),
        };
        let mut principal = Vec::new();
        for (kind, value) in payload.as_object()? {
            match value {
                Value::Array(items) => {
                    for item in items {
                        principal.push((kind.clone(), claim_value(item)))
                    }
                }
                _ => principal.push((kind.clone(), claim_value(value))),
            }
        }
        principal.push(("access_token".into(), access.into()));
        principal.push(("id_token".into(), id.into()));
        if !refresh.is_empty() {
            principal.push(("refresh_token".into(), refresh.into()))
        }
        let find = |kind: &str| {
            principal
                .iter()
                .find(|(k, _)| k.eq_ignore_ascii_case(kind))
                .map(|(_, v)| v.clone())
        };
        let username = find("sub").or_else(|| find(SUBJECT)).unwrap_or_default();
        let thumb = match find("Thumbprint") {
            Some(value) if !value.is_empty() => value,
            Some(_) => return fail("empty Thumbprint claim"),
            None => {
                let mut names: Vec<_> = principal.iter().map(|(k, _)| k.as_str()).collect();
                names.sort_unstable();
                return fail(&format!("missing Thumbprint claim; claims={names:?}"));
            }
        };
        let session = find("sessionId").unwrap_or_default();
        let mut claims = Vec::new();
        if session.is_empty() {
            if let Err(detail) = self.verify_sso_id_token(id, &pending.nonce).await {
                return fail(detail);
            }
        } else {
            let mut session_url = self.origin.join("passiapi/api/Auth/session").ok()?;
            session_url.query_pairs_mut().extend_pairs([
                ("sessionId", session.as_str()),
                ("thumbprint", thumb.as_str()),
                ("username", username.as_str()),
            ]);
            let request = self
                .client
                .get(session_url)
                .header("custom_trace_id", uuid::Uuid::new_v4().to_string());
            let response = crate::observability::send_traced(
                &self.client,
                "GET /passiapi/api/Auth/session",
                request,
            )
            .await;
            let response = match response {
                Ok(value) => value,
                Err(error) => return fail(&format!("session transport: {error}")),
            };
            if response.status().is_success() {
                let proof: Value = match response.json().await {
                    Ok(value) => value,
                    Err(error) => return fail(&format!("session json: {error}")),
                };
                let field = |kind: &str| {
                    proof
                        .as_object()
                        .and_then(|body| {
                            body.iter()
                                .find(|(name, _)| name.eq_ignore_ascii_case(kind))
                                .map(|(_, value)| value)
                        })
                        .and_then(Value::as_str)
                };
                let cert = match field("PublicCert") {
                    Some(value) => value,
                    None => return fail("session proof missing PublicCert"),
                };
                let signature = match field("SignedHash") {
                    Some(value) => value,
                    None => return fail("session proof missing SignedHash"),
                };
                match crate::signature::verify_strict(&pending.nonce, signature, cert) {
                    Ok(true) => {}
                    Ok(false) => return fail("session proof signature invalid"),
                    Err(()) => return fail("session proof signature malformed"),
                }
                let certificate = match crate::signature::decode_base64(cert)
                    .and_then(|bytes| crate::signature::certificate(&bytes))
                {
                    Some(value) => value,
                    None => return fail("session proof certificate malformed"),
                };
                let before: DateTime<Local> = certificate
                    .tbs_certificate
                    .validity
                    .not_before
                    .to_system_time()
                    .into();
                let after: DateTime<Local> = certificate
                    .tbs_certificate
                    .validity
                    .not_after
                    .to_system_time()
                    .into();
                claims.push(("PublicCert".into(), cert.into()));
                // Current reference host is en-US; other culture formats remain a gap.
                claims.push(("ValidFrom".into(), before.format("%-m/%-d/%Y").to_string()));
                claims.push(("ValidTo".into(), after.format("%-m/%-d/%Y").to_string()));
            }
        }
        let email = find(EMAIL);
        let name = find(NAME);
        let has_subject = find(SUBJECT).is_some();
        claims.extend(principal);
        if let Some(email) = email {
            claims.push((EMAIL.into(), email))
        }
        if let Some(name) = name {
            claims.push((NAME.into(), name))
        }
        if !has_subject && !username.is_empty() {
            claims.push((SUBJECT.into(), username))
        }
        let now = Utc::now();
        let lifetime_seconds = self
            .session_lifetime_seconds
            .unwrap_or_else(|| i64::from(seconds));
        let expires = now.checked_add_signed(chrono::Duration::seconds(lifetime_seconds))?;
        let rfc = |date: DateTime<Utc>| date.format("%a, %d %b %Y %H:%M:%S GMT").to_string();
        let properties = BTreeMap::from([
            (".issued".into(), rfc(now)),
            (".expires".into(), rfc(expires)),
            (".persistent".into(), String::new()),
            (".redirect".into(), pending.return_url.clone()),
            (
                ".TokenNames".into(),
                "access_token;id_token;refresh_token".into(),
            ),
            (".Token.access_token".into(), access.into()),
            (".Token.id_token".into(), id.into()),
            (".Token.refresh_token".into(), refresh.into()),
        ]);
        self.pending.lock().ok()?.remove(&state);
        let cookie = match context.issue_web_cookie(claims, properties) {
            Some(value) => value,
            None => return fail("web cookie issuance failed"),
        };
        let location = pending
            .return_url
            .strip_prefix('~')
            .filter(|_| pending.return_url.starts_with("~/"))
            .unwrap_or(&pending.return_url);
        let mut response = match found(location) {
            Some(value) => value,
            None => return fail("return url is not a valid header value"),
        };
        let request_cookie = |key: &str| {
            headers
                .get_all(header::COOKIE)
                .iter()
                .filter_map(|value| value.to_str().ok())
                .flat_map(|value| value.split(';'))
                .filter_map(|value| value.trim().split_once('='))
                .rfind(|(name, _)| name.eq_ignore_ascii_case(key))
                .map(|(_, value)| value.trim_matches('"'))
        };
        let old_chunks = request_cookie(".AspNetCore.Cookies")
            .and_then(|value| value.strip_prefix("chunks-"))
            .filter(|value| !value.is_empty() && value.bytes().all(|b| b.is_ascii_digit()))
            .and_then(|value| value.parse::<usize>().ok())
            .unwrap_or(0);
        for header_line in crate::admin_cookie::auth_cookie_headers(
            &cookie,
            Some(expires),
            "; path=/; secure; samesite=lax; httponly",
            old_chunks,
            |key| request_cookie(key).is_some_and(|value| !value.is_empty()),
        ) {
            response
                .headers_mut()
                .append(header::SET_COOKIE, header_line.parse().ok()?);
        }
        response
            .headers_mut()
            .insert(header::CACHE_CONTROL, "no-store, no-cache".parse().ok()?);
        response
            .headers_mut()
            .insert(header::PRAGMA, "no-cache".parse().ok()?);
        response.headers_mut().insert(
            header::EXPIRES,
            "Thu, 01 Jan 1970 00:00:00 GMT".parse().ok()?,
        );
        Some(response)
    }
    async fn verify_sso_id_token(
        &self,
        token: &str,
        expected_nonce: &str,
    ) -> Result<(), &'static str> {
        let jwks_url = self
            .origin
            .join("openidc/.well-known/jwks")
            .map_err(|_| "invalid jwks url")?;
        let request = self
            .client
            .get(jwks_url)
            .header("custom_trace_id", uuid::Uuid::new_v4().to_string());
        let response = crate::observability::send_traced(
            &self.client,
            "GET /openidc/.well-known/jwks",
            request,
        )
        .await
        .map_err(|_| "jwks transport failed")?;
        if !response.status().is_success() {
            return Err("jwks status failed");
        }
        let jwks: Value = response.json().await.map_err(|_| "jwks json invalid")?;
        let expected_issuer = format!("{}openidc", self.origin.as_str());
        verify_id_token_with_jwks(
            token,
            &jwks,
            expected_issuer.trim_end_matches('/'),
            &self.client_id,
            expected_nonce,
            Utc::now().timestamp(),
        )
    }
}

fn verify_id_token_with_jwks(
    token: &str,
    jwks: &Value,
    expected_issuer: &str,
    expected_client_id: &str,
    expected_nonce: &str,
    now_ts: i64,
) -> Result<(), &'static str> {
    use rsa::{BoxedUint, Pkcs1v15Sign, RsaPublicKey};
    let parts: Vec<&str> = token.split('.').collect();
    if parts.len() != 3 {
        return Err("id_token malformed");
    }
    let header_json: Value = URL_SAFE_NO_PAD
        .decode(parts[0])
        .ok()
        .and_then(|b| serde_json::from_slice(&b).ok())
        .ok_or("id_token header invalid")?;
    if header_json.get("alg").and_then(Value::as_str) != Some("RS256") {
        return Err("id_token alg must be RS256");
    }
    let kid = header_json.get("kid").and_then(Value::as_str);
    let payload: Value = URL_SAFE_NO_PAD
        .decode(parts[1])
        .ok()
        .and_then(|b| serde_json::from_slice(&b).ok())
        .ok_or("id_token payload invalid")?;
    let sig = URL_SAFE_NO_PAD
        .decode(parts[2])
        .map_err(|_| "id_token signature decode failed")?;
    let keys = jwks
        .get("keys")
        .and_then(Value::as_array)
        .ok_or("jwks missing keys")?;
    let signing_input = format!("{}.{}", parts[0], parts[1]);
    let digest = Sha256::digest(signing_input.as_bytes());
    let mut verified = false;
    for key in keys {
        if key.get("kty").and_then(Value::as_str) != Some("RSA") {
            continue;
        }
        if let Some(expected_kid) = kid
            && key.get("kid").and_then(Value::as_str) != Some(expected_kid)
        {
            continue;
        }
        let (Some(n_b64), Some(e_b64)) = (
            key.get("n").and_then(Value::as_str),
            key.get("e").and_then(Value::as_str),
        ) else {
            continue;
        };
        let (Ok(n), Ok(e)) = (URL_SAFE_NO_PAD.decode(n_b64), URL_SAFE_NO_PAD.decode(e_b64)) else {
            continue;
        };
        if let Ok(pub_key) = RsaPublicKey::new(
            BoxedUint::from_be_slice_vartime(&n),
            BoxedUint::from_be_slice_vartime(&e),
        ) && pub_key
            .verify(Pkcs1v15Sign::new::<Sha256>(), &digest, &sig)
            .is_ok()
        {
            verified = true;
            break;
        }
    }
    if !verified {
        return Err("id_token signature invalid");
    }
    if payload.get("iss").and_then(Value::as_str) != Some(expected_issuer) {
        return Err("id_token issuer mismatch");
    }
    let aud_ok = match payload.get("aud") {
        Some(Value::String(s)) => s == expected_client_id,
        Some(Value::Array(arr)) => arr.iter().any(|v| v.as_str() == Some(expected_client_id)),
        _ => false,
    };
    if !aud_ok {
        return Err("id_token audience mismatch");
    }
    let exp = payload
        .get("exp")
        .and_then(Value::as_i64)
        .ok_or("id_token missing exp")?;
    if exp <= now_ts {
        return Err("id_token expired");
    }
    if payload.get("nonce").and_then(Value::as_str) != Some(expected_nonce) {
        return Err("id_token nonce mismatch");
    }
    Ok(())
}
fn random(size: usize) -> String {
    let mut bytes = vec![0; size];
    OsRng.fill_bytes(&mut bytes);
    URL_SAFE_NO_PAD.encode(bytes)
}
fn local_url(s: &str) -> bool {
    let s = s
        .strip_prefix('~')
        .filter(|_| s.starts_with("~/"))
        .unwrap_or(s);
    s.starts_with('/')
        && !s.starts_with("//")
        && !s.starts_with("/\\")
        && !s.chars().any(char::is_control)
}
fn claim_value(value: &Value) -> String {
    match value {
        Value::String(s) => s.clone(),
        Value::Null => String::new(),
        _ => value.to_string(),
    }
}
fn empty(status: StatusCode) -> Response {
    Response::builder()
        .status(status)
        .body(Body::empty())
        .unwrap()
}
fn found(location: &str) -> Option<Response> {
    Response::builder()
        .status(StatusCode::FOUND)
        .header(header::LOCATION, location)
        .body(Body::empty())
        .ok()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn config(provider_url: &str, client_id: &str) -> ProductionConfig {
        ProductionConfig {
            provider_url: provider_url.into(),
            client_id: client_id.into(),
            trusted_forwarded_proto: true,
        }
    }

    #[test]
    fn production_login_normalizes_provider_origin() {
        for value in ["https://passi.cloud", "https://passi.cloud/openidc"] {
            let login = WebLogin::load_production(config(value, "SampleApp"))
                .expect("valid production login");
            assert_eq!(login.origin.as_str(), "https://passi.cloud/");
            assert_eq!(login.client_id, "SampleApp");
            assert_eq!(login.tls_material(), None);
            assert_eq!(login.session_lifetime_seconds, Some(30 * 86_400));
        }
    }

    #[test]
    fn production_login_rejects_untrusted_providers() {
        for value in [
            "http://passi.cloud",
            "https://user:secret@passi.cloud",
            "https://passi.cloud/other",
            "https://passi.cloud?x=1",
            "https://passi.cloud#fragment",
        ] {
            assert!(
                WebLogin::load_production(config(value, "SampleApp")).is_err(),
                "{value}"
            );
        }
        for client_id in ["", "bad id", "bad/id", "bad\nid"] {
            assert!(
                WebLogin::load_production(config("https://passi.cloud", client_id)).is_err(),
                "{client_id:?}"
            );
        }
    }

    #[test]
    fn production_login_trusts_only_explicit_forwarded_https() {
        let login = WebLogin::load_production(config("https://passi.cloud", "SampleApp")).unwrap();
        let mut headers = HeaderMap::new();
        assert!(!login.secure(&headers, false));
        headers.insert("x-forwarded-proto", "http".parse().unwrap());
        assert!(!login.secure(&headers, false));
        headers.insert("x-forwarded-proto", "https".parse().unwrap());
        assert!(login.secure(&headers, false));
        assert!(login.secure(&HeaderMap::new(), true));
    }

    #[test]
    fn access_token_refresh_check_detects_expired_and_expiring_jwts() {
        let make_jwt = |exp: i64| {
            let header = URL_SAFE_NO_PAD.encode(r#"{"alg":"RS256"}"#);
            let payload = URL_SAFE_NO_PAD.encode(format!(r#"{{"exp":{exp}}}"#));
            format!("{header}.{payload}.sig")
        };
        let now = 1_700_000_000;
        assert!(!access_token_needs_refresh(&make_jwt(now + 3600), now));
        assert!(access_token_needs_refresh(&make_jwt(now + 30), now));
        assert!(access_token_needs_refresh(&make_jwt(now - 10), now));
        assert!(!access_token_needs_refresh("opaque-synthetic-token", now));
    }
}

pub(crate) fn access_token_needs_refresh(access_token: &str, now_unix: i64) -> bool {
    let mut parts = access_token.split('.');
    let (Some(_), Some(payload), Some(_), None) =
        (parts.next(), parts.next(), parts.next(), parts.next())
    else {
        return false;
    };
    let Ok(bytes) = URL_SAFE_NO_PAD.decode(payload) else {
        return false;
    };
    let Ok(json) = serde_json::from_slice::<Value>(&bytes) else {
        return false;
    };
    json.get("exp")
        .and_then(Value::as_i64)
        .is_some_and(|exp| exp <= now_unix + ACCESS_TOKEN_REFRESH_LEEWAY_SECS)
}

fn replace_claim(claims: &mut Vec<(String, String)>, name: &str, value: &str) {
    let mut replaced = false;
    for (k, v) in claims.iter_mut() {
        if k.eq_ignore_ascii_case(name) {
            *v = value.to_owned();
            replaced = true;
        }
    }
    if !replaced {
        claims.push((name.to_owned(), value.to_owned()));
    }
}
