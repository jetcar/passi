//! Reference-covered WebApp login lifecycle. Explicit isolated TLS dependencies only.
use axum::{
    body::Body,
    http::{HeaderMap, StatusCode, header},
    response::Response,
};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use chrono::{DateTime, Local, Utc};
use rsa::rand_core::{OsRng, RngCore};
use serde::Deserialize;
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::{
    collections::{BTreeMap, HashMap},
    net::SocketAddr,
    path::{Path, PathBuf},
    sync::Mutex,
    time::{Duration, Instant},
};

const NAME: &str = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name";
const EMAIL: &str = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress";
const SUBJECT: &str = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier";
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
#[derive(Clone)]
struct Pending {
    nonce: String,
    verifier: String,
    return_url: String,
    expires: Instant,
}
pub(crate) struct WebLogin {
    origin: url::Url,
    client_id: String,
    client: reqwest::Client,
    pending: Mutex<HashMap<String, Pending>>,
    token_endpoint: Mutex<Option<url::Url>>,
    certificate: PathBuf,
    private_key: PathBuf,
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
            certificate,
            private_key,
        }))
    }
    pub(crate) fn tls_material(&self) -> (PathBuf, PathBuf) {
        (self.certificate.clone(), self.private_key.clone())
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
        let response = self
            .client
            .get(
                self.origin
                    .join("openidc/.well-known/openid-configuration")
                    .ok()?,
            )
            .header("custom_trace_id", uuid::Uuid::new_v4().to_string())
            .send()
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
        let pending = self.pending.lock().ok()?.get(&state)?.clone();
        if pending.expires <= Instant::now() {
            self.pending.lock().ok()?.remove(&state);
            return None;
        }
        let code = crate::http_sessions::bind_string(query, "code").filter(|c| !c.is_empty())?;
        let existing = self.token_endpoint.lock().ok()?.clone();
        let endpoint = match existing {
            Some(v) => v,
            None => {
                let discovery = self.discovery().await?;
                self.endpoint(discovery.get("token_endpoint")?.as_str()?)?
            }
        };
        let response = self
            .client
            .post(endpoint)
            .header("custom_trace_id", uuid::Uuid::new_v4().to_string())
            .form(&[
                ("grant_type", "authorization_code"),
                ("code", code.as_str()),
                ("redirect_uri", redirect),
                ("client_id", self.client_id.as_str()),
                ("code_verifier", pending.verifier.as_str()),
            ])
            .send()
            .await
            .ok()?;
        if !response.status().is_success() {
            return None;
        }
        let tokens: Value = response.json().await.ok()?;
        let access = tokens.get("access_token")?.as_str()?;
        let id = tokens.get("id_token")?.as_str()?;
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
            return None;
        }
        let payload: Value =
            serde_json::from_slice(&URL_SAFE_NO_PAD.decode(parts[1]).ok()?).ok()?;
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
        let thumb = find("Thumbprint").filter(|s| !s.is_empty())?;
        let session = find("sessionId").unwrap_or_default();
        let mut session_url = self.origin.join("passiapi/api/Auth/session").ok()?;
        session_url.query_pairs_mut().extend_pairs([
            ("sessionId", session.as_str()),
            ("thumbprint", thumb.as_str()),
            ("username", username.as_str()),
        ]);
        let response = self
            .client
            .get(session_url)
            .header("custom_trace_id", uuid::Uuid::new_v4().to_string())
            .send()
            .await
            .ok()?;
        let mut claims = Vec::new();
        if response.status().is_success() {
            let proof: Value = response.json().await.ok()?;
            let cert = proof.get("PublicCert")?.as_str()?;
            let signature = proof.get("SignedHash")?.as_str()?;
            if !crate::signature::verify_strict(&pending.nonce, signature, cert).ok()? {
                return None;
            }
            let certificate =
                crate::signature::certificate(&crate::signature::decode_base64(cert)?)?;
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
        let expires = now.checked_add_signed(chrono::Duration::seconds(i64::from(seconds)))?;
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
        let cookie = context.issue_web_cookie(claims, properties)?;
        let mut response = found(
            pending
                .return_url
                .strip_prefix('~')
                .filter(|_| pending.return_url.starts_with("~/"))
                .unwrap_or(&pending.return_url),
        )?;
        let attributes = format!(
            "; expires={}; path=/; secure; samesite=lax; httponly",
            rfc(expires)
        );
        let name = ".AspNetCore.Cookies";
        let template_len = name.len() + 1 + attributes.len();
        let chunk_size = 4050 - template_len - 3;
        let new_chunks = if template_len + cookie.len() >= 4050 {
            cookie.len().div_ceil(chunk_size)
        } else {
            0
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
        let old_chunks = request_cookie(name)
            .and_then(|value| value.strip_prefix("chunks-"))
            .filter(|value| !value.is_empty() && value.bytes().all(|b| b.is_ascii_digit()))
            .and_then(|value| value.parse::<i32>().ok())
            .unwrap_or(0);
        // Match ChunkingCookieManager: delete only contiguous surplus chunks
        // actually received, stopping at the first missing/empty chunk.
        for index in (new_chunks + 1)..=(old_chunks.max(0) as usize) {
            let key = format!("{name}C{index}");
            if request_cookie(&key).is_none_or(str::is_empty) {
                break;
            }
            response.headers_mut().append(header::SET_COOKIE,
                format!("{key}=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/; secure; samesite=lax; httponly").parse().ok()?);
        }
        if template_len + cookie.len() >= 4050 {
            response.headers_mut().append(
                header::SET_COOKIE,
                format!(
                    "{name}=chunks-{}{attributes}",
                    cookie.len().div_ceil(chunk_size)
                )
                .parse()
                .ok()?,
            );
            for (index, chunk) in cookie.as_bytes().chunks(chunk_size).enumerate() {
                response.headers_mut().append(
                    header::SET_COOKIE,
                    format!(
                        "{name}C{}={}{attributes}",
                        index + 1,
                        std::str::from_utf8(chunk).ok()?
                    )
                    .parse()
                    .ok()?,
                );
            }
        } else {
            response.headers_mut().append(
                header::SET_COOKIE,
                format!("{name}={cookie}{attributes}").parse().ok()?,
            );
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
