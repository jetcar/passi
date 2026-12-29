//! Synthetic-only Check bridge and authorization-code issuance.
//! PostgreSQL client fallback is enabled only for isolated contract fixtures.
use crate::{oidc_login::LoginBackend, redis_store::RedisStore};
use axum::{
    http::{HeaderMap, StatusCode, header},
    response::{IntoResponse, Response},
};
use chrono::{Local, Timelike, Utc};
use serde::{Deserialize, Serialize};
use serde_json::{Value, json};
use std::{net::SocketAddr, time::Duration};
use x509_cert::der::Decode;

pub(crate) const SSO_COOKIE_NAME: &str = "Passi.Sso";
const SSO_KEY_PREFIX: &str = "openidc:sso:";
const REVOKED_BEFORE_PREFIX: &str = "openidc:revoked-before:";
const SSO_TTL_SECONDS: u64 = 30 * 86_400;
const SSO_TTL: Duration = Duration::from_secs(SSO_TTL_SECONDS);

#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub(crate) struct SsoSessionRecord {
    pub subject: String,
    pub thumbprint: String,
    pub auth_time: i64,
}

pub(crate) fn revoked_before_key(subject: &str) -> String {
    format!(
        "{REVOKED_BEFORE_PREFIX}{}",
        crate::oidc_authorize::sha256_hex_upper(subject.trim().to_ascii_lowercase().as_bytes())
    )
}

pub(crate) fn sso_cookie_value(headers: &HeaderMap) -> Option<String> {
    headers
        .get_all(header::COOKIE)
        .iter()
        .filter_map(|v| v.to_str().ok())
        .flat_map(|v| v.split(';'))
        .filter_map(|v| v.trim().split_once('='))
        .rfind(|(k, _)| k.eq_ignore_ascii_case(SSO_COOKIE_NAME))
        .map(|(_, v)| v.trim_matches('"').to_owned())
        .filter(|v| !v.is_empty())
}

pub(crate) fn sso_set_cookie_header(token: &str, secure: bool) -> String {
    let secure_attr = if secure { "; Secure" } else { "" };
    format!(
        "{SSO_COOKIE_NAME}={token}; Path=/openidc; Max-Age={SSO_TTL_SECONDS}; HttpOnly; SameSite=Lax{secure_attr}"
    )
}

pub struct CheckBackend {
    transport: CheckTransport,
    redis: RedisStore,
    database: Option<crate::pg_pool::ReconnectingClient>,
    user_access: Option<crate::user_access::UserAccessPolicy>,
}

enum CheckTransport {
    Contract(LoginBackend),
    Production {
        client: reqwest::Client,
        base: url::Url,
        check_path: String,
    },
}

impl CheckTransport {
    fn check_path(&self) -> &str {
        match self {
            Self::Contract(_) => "/controlled-check",
            Self::Production { check_path, .. } => check_path,
        }
    }

    async fn get(
        &self,
        path: &str,
        trace: &str,
    ) -> Result<(StatusCode, String), Box<dyn std::error::Error + Send + Sync>> {
        match self {
            Self::Contract(backend) => backend.send_request("GET", path, "", trace).await,
            Self::Production { client, base, .. } => {
                let url = base.join(path.trim_start_matches('/'))?;
                let request = client.get(url).header("custom_trace_id", trace);
                let response = crate::observability::send_traced(
                    client,
                    "GET /passiapi/api/auth/check",
                    request,
                )
                .await?;
                let status = response.status();
                let body = crate::oidc_login::bounded_response(response, 1_048_576).await?;
                Ok((status, String::from_utf8_lossy(&body).into_owned()))
            }
        }
    }
}

fn hex32(value: &str) -> bool {
    value.len() == 32
        && value
            .bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

fn configuration(
    redis: &str,
    backend: &str,
    run: &str,
    listener: SocketAddr,
) -> Result<(LoginBackend, String), &'static str> {
    let transport = LoginBackend::from_url(backend, listener)?;
    let url = url::Url::parse(redis).map_err(|_| "Invalid synthetic Check Redis configuration")?;
    if !hex32(run)
        || !hex32(url.username())
        || url.password().is_some()
        || !redis.starts_with(&format!("redis://{}@127.0.0.1:", url.username()))
        || url.scheme() != "redis"
        || url.host_str() != Some("127.0.0.1")
        || !url.port().is_some_and(|p| p > 1024 && p != 6379)
        || url.path() != "/0"
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err(
            "Check requires isolated password-protected loopback Redis and a synthetic run ID",
        );
    }
    // ServiceStack's password-only userinfo differs from redis-rs URL syntax.
    Ok((
        transport,
        format!(
            "redis://:{}@127.0.0.1:{}/0",
            url.username(),
            url.port().unwrap()
        ),
    ))
}

fn validate_production_backend(value: &str) -> Result<url::Url, &'static str> {
    let url = url::Url::parse(value).map_err(|_| "Invalid Check backend URL")?;
    let path = url.path();
    if !matches!(url.scheme(), "http" | "https")
        || url.host_str().is_none_or(str::is_empty)
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
        || !(path.is_empty() || path == "/" || (path.starts_with('/') && !path.ends_with('/')))
    {
        return Err(
            "Check backend requires an explicit HTTP(S) URL without credentials, query or fragment",
        );
    }
    Ok(url)
}

fn validate_production_request_path(value: &str) -> Result<(), &'static str> {
    if !value.starts_with('/')
        || value.starts_with("//")
        || value.contains('?')
        || value.contains('#')
        || value.chars().any(char::is_control)
    {
        return Err("Check request path must be a rooted path without query or fragment");
    }
    Ok(())
}

fn validate_production_redis(endpoint: &str) -> Result<(), &'static str> {
    let url = url::Url::parse(endpoint).map_err(|_| "Invalid Check Redis")?;
    if !matches!(url.scheme(), "redis" | "rediss")
        || url.host_str().is_none_or(str::is_empty)
        || !matches!(url.path(), "" | "/" | "/0")
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err("Invalid Check Redis");
    }
    Ok(())
}

fn validate_production_database(connection: &str) -> Result<(), &'static str> {
    let url = url::Url::parse(connection).map_err(|_| "Invalid Check PostgreSQL")?;
    let database = url.path().trim_start_matches('/');
    if url.scheme() != "postgresql"
        || url.host_str().is_none_or(str::is_empty)
        || database.is_empty()
        || url.username().is_empty()
        || url.password().is_none_or(str::is_empty)
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err("Invalid Check PostgreSQL");
    }
    if url.username() == "passi_contract" || database.starts_with("passi_identity_contract_") {
        return Err("Check production config cannot use synthetic database");
    }
    Ok(())
}

fn base_for_join(mut base: url::Url) -> url::Url {
    let path = base.path().to_owned();
    if !path.ends_with('/') {
        base.set_path(&format!("{path}/"));
    }
    base
}

impl CheckBackend {
    pub async fn from_environment(listener: SocketAddr) -> Result<Option<Self>, &'static str> {
        let configured = |name| std::env::var(name).ok().filter(|v| !v.is_empty());
        let redis = configured("PASSI_OIDC_CHECK_REDIS_URL");
        let backend = configured("PASSI_OIDC_CHECK_BACKEND_URL");
        let run = configured("PASSI_CONTRACT_CHECK_RUN_ID");
        match (redis, backend) {
            (None, None) => {
                if run.is_some() {
                    return Err(
                        "Check requires both isolated dependencies and PASSI_CONTRACT_CHECK_RUN_ID",
                    );
                }
                Ok(None)
            }
            (Some(redis), Some(backend)) => match run {
                Some(run) => {
                    if configured("PASSI_OIDC_CHECK_REQUEST_PATH").is_some() {
                        return Err("Check request path is production-only");
                    }
                    let (backend, url) = configuration(&redis, &backend, &run, listener)?;
                    let redis = RedisStore::connect(&url)
                        .await
                        .map_err(|_| "Synthetic Check Redis connection failed")?;
                    let database = match configured("PASSI_OIDC_POSTGRES_URL") {
                        None => None,
                        Some(connection) => {
                            let pg = url::Url::parse(&connection)
                                .map_err(|_| "Invalid synthetic Check PostgreSQL configuration")?;
                            let identity_run = configured("PASSI_CONTRACT_IDENTITY_RUN_ID");
                            if identity_run.as_deref() != Some(&run)
                                || pg.scheme() != "postgresql"
                                || pg.host_str() != Some("127.0.0.1")
                                || !pg.port().is_some_and(|p| p > 1024 && p != 5432)
                                || pg.path() != format!("/passi_identity_contract_{run}")
                                || pg.username() != "passi_contract"
                                || pg.password().is_none()
                                || pg.query().is_some()
                                || pg.fragment().is_some()
                            {
                                return Err(
                                    "Check requires matching isolated PostgreSQL configuration",
                                );
                            }
                            let (client, connection_task) =
                                crate::pg_pool::connect(&connection, tokio_postgres::NoTls)
                                    .await
                                    .map_err(|_| "Synthetic Check PostgreSQL connection failed")?;
                            tokio::spawn(async move {
                                let _ = connection_task.await;
                            });
                            Some(client)
                        }
                    };
                    let user_access =
                        crate::user_access::UserAccessPolicy::from_environment(Some(&run), false)
                            .await?;
                    Ok(Some(Self {
                        transport: CheckTransport::Contract(backend),
                        redis,
                        database,
                        user_access,
                    }))
                }
                None => {
                    let base = validate_production_backend(&backend)?;
                    let check_path = configured("PASSI_OIDC_CHECK_REQUEST_PATH")
                        .unwrap_or_else(|| "/api/auth/check".into());
                    validate_production_request_path(&check_path)?;
                    validate_production_redis(&redis)?;
                    let redis = RedisStore::connect(&redis)
                        .await
                        .map_err(|_| "Check Redis connection failed")?;
                    let database = match configured("PASSI_OIDC_POSTGRES_URL") {
                        None => None,
                        Some(connection) => {
                            validate_production_database(&connection)?;
                            let (client, connection_task) =
                                crate::pg_pool::connect(&connection, tokio_postgres::NoTls)
                                    .await
                                    .map_err(|_| "Check PostgreSQL connection failed")?;
                            tokio::spawn(async move {
                                if connection_task.await.is_err() {
                                    eprintln!("Check PostgreSQL connection closed with an error");
                                }
                            });
                            Some(client)
                        }
                    };
                    let user_access =
                        crate::user_access::UserAccessPolicy::from_environment(None, true).await?;
                    let client = reqwest::Client::builder()
                        .redirect(reqwest::redirect::Policy::none())
                        .no_proxy()
                        .timeout(Duration::from_secs(30))
                        .build()
                        .map_err(|_| "Cannot build Check backend client")?;
                    Ok(Some(Self {
                        transport: CheckTransport::Production {
                            client,
                            base: base_for_join(base),
                            check_path,
                        },
                        redis,
                        database,
                        user_access,
                    }))
                }
            },
            _ => Err(
                "Check requires both PASSI_OIDC_CHECK_REDIS_URL and PASSI_OIDC_CHECK_BACKEND_URL",
            ),
        }
    }

    pub(crate) fn is_production(&self) -> bool {
        matches!(self.transport, CheckTransport::Production { .. })
    }

    pub(crate) fn redis(&self) -> &RedisStore {
        &self.redis
    }

    pub(crate) fn is_redirect_allowed(
        requested: Option<&str>,
        client: &serde_json::Map<String, Value>,
    ) -> bool {
        allowed(requested, client)
    }

    pub(crate) async fn create_sso_session(
        &self,
        subject: &str,
        thumbprint: &str,
    ) -> Result<String, ()> {
        let token = crate::oidc_authorize::random_token()?;
        let key = format!(
            "{SSO_KEY_PREFIX}{}",
            crate::oidc_authorize::sha256_hex_upper(token.as_bytes())
        );
        let record = SsoSessionRecord {
            subject: subject.to_owned(),
            thumbprint: thumbprint.to_owned(),
            auth_time: Utc::now().timestamp(),
        };
        self.redis
            .put(&key, &record, SSO_TTL)
            .await
            .map_err(|_| ())?;
        Ok(token)
    }

    pub(crate) async fn resolve_sso_session(
        &self,
        headers: &HeaderMap,
    ) -> Option<SsoSessionRecord> {
        let token = sso_cookie_value(headers)?;
        let key = format!(
            "{SSO_KEY_PREFIX}{}",
            crate::oidc_authorize::sha256_hex_upper(token.as_bytes())
        );
        let record: SsoSessionRecord = self.redis.get(&key).await.ok()??;
        let now = Utc::now().timestamp();
        if record.subject.trim().is_empty()
            || record.thumbprint.trim().is_empty()
            || record.auth_time <= 0
            || now.saturating_sub(record.auth_time) > SSO_TTL_SECONDS as i64
        {
            return None;
        }
        let rev_key = revoked_before_key(&record.subject);
        if let Ok(Some(revoked_before)) = self.redis.get::<i64>(&rev_key).await
            && record.auth_time <= revoked_before
        {
            return None;
        }
        Some(record)
    }

    pub(crate) async fn revoke_sso_session(&self, headers: &HeaderMap) -> Option<String> {
        let token = sso_cookie_value(headers)?;
        let key = format!(
            "{SSO_KEY_PREFIX}{}",
            crate::oidc_authorize::sha256_hex_upper(token.as_bytes())
        );
        let record = self.redis.consume::<SsoSessionRecord>(&key).await.ok()??;
        let rev_key = revoked_before_key(&record.subject);
        let now = Utc::now().timestamp();
        let _ = self.redis.put(&rev_key, &now, SSO_TTL).await;
        Some(record.subject)
    }

    pub(crate) async fn allows_user_access(
        &self,
        subject: &str,
        resource: Option<&str>,
    ) -> Result<bool, ()> {
        if crate::user_access::service_id(resource).is_none() {
            return Ok(false);
        }
        match &self.user_access {
            Some(policy) => policy.allows(subject, resource).await.map_err(|_| ()),
            None => Ok(true),
        }
    }

    pub(crate) async fn issue_sso_authorization_code(
        &self,
        params: &crate::oidc_authorize::AuthParams,
        effective_scope: &str,
        sso: &SsoSessionRecord,
    ) -> Result<String, ()> {
        let redirect = params.redirect_uri.as_deref().ok_or(())?;
        let code = uuid::Uuid::new_v4().simple().to_string();
        let now = Utc::now() + chrono::Duration::minutes(5);
        let now = now
            .with_nanosecond(now.nanosecond() / 100 * 100)
            .ok_or(())?;
        #[derive(serde::Serialize)]
        struct Expiry(#[serde(with = "crate::sessions::dotnet_utc")] chrono::DateTime<Utc>);
        let expires_at = serde_json::to_value(Expiry(now))
            .map_err(|_| ())?
            .as_str()
            .ok_or(())?
            .to_owned();
        let claims = [
            ("email", Some(sso.subject.clone())),
            ("name", Some(sso.subject.clone())),
            ("preferred_username", Some(sso.subject.clone())),
            ("Thumbprint", Some(sso.thumbprint.clone())),
        ]
        .into_iter()
        .map(|(key, value)| (key.to_owned(), value))
        .collect();
        let scopes: Vec<String> = effective_scope
            .split_ascii_whitespace()
            .map(str::to_owned)
            .collect();
        let scopes = if scopes.is_empty() {
            vec!["openid".into(), "profile".into(), "email".into()]
        } else {
            scopes
        };
        let value = crate::redis_codec::AuthorizationCode {
            code: Some(code.clone()),
            client_id: params.client_id.clone(),
            subject: Some(sso.subject.clone()),
            redirect_uri: Some(redirect.to_owned()),
            resource: params.resource.clone(),
            scopes,
            expires_at,
            code_challenge: params.code_challenge.clone(),
            code_challenge_method: Some(
                params
                    .code_challenge_method
                    .clone()
                    .unwrap_or_else(|| "S256".into()),
            ),
            nonce: params.nonce.clone(),
            claims,
        };
        self.redis
            .put(
                &crate::redis_codec::authorization_code_key(&code),
                &value,
                Duration::from_secs(300),
            )
            .await
            .map_err(|_| ())?;
        let mut location = format!(
            "{redirect}{}code={code}",
            if redirect.contains('?') { "&" } else { "?" }
        );
        if let Some(state) = params.state.as_deref().filter(|s| !s.is_empty()) {
            location.push_str("&state=");
            location.push_str(&escape(state));
        }
        Ok(location)
    }

    pub(crate) async fn resolve_client(
        &self,
        id: &str,
    ) -> Result<Option<serde_json::Map<String, Value>>, StatusCode> {
        let client = match self
            .redis
            .get_raw(&format!("OpenIDC.Models.OidcClient.oidc:client:{id}"))
            .await
            .and_then(|raw| {
                // ServiceStack Get<string> treats a raw JSON null as a cache miss.
                // Keep this compatibility behavior local to the Check client lookup.
                match raw {
                    None => Ok(None),
                    Some(raw) if raw.trim() == "null" => Ok(None),
                    Some(raw) => crate::redis_codec::decode::<Value>(&raw)
                        .map(Some)
                        .map_err(Into::into),
                }
            }) {
            Ok(Some(Value::Object(client))) => Some(client),
            Ok(None | Some(Value::Null)) => None,
            _ => return Err(StatusCode::INTERNAL_SERVER_ERROR),
        };
        if let Some(client) = client {
            return Ok(Some(client));
        }
        match crate::oidc_clients::dynamic_client(&self.redis, id).await {
            Ok(Some(client)) => Ok(Some(client)),
            Ok(None) => match &self.database {
                Some(database) => match database
                    .query_opt(
                        "SELECT \"ClientType\", \"RedirectUris\", \"DisplayName\" FROM \"RegisteredClients\" WHERE \"ClientId\"=$1",
                        &[&id],
                    )
                    .await
                {
                    Ok(Some(row)) => {
                        let kind: String = row.try_get(0).map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?;
                        let uris: Vec<Option<String>> = row.try_get(1).map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?;
                        let display_name: String = row.try_get(2).unwrap_or_else(|_| id.to_owned());
                        let public = kind != "web";
                        Ok(Some(
                            serde_json::from_value(json!({
                                "DisplayName": display_name,
                                "IsPublicClient": public,
                                "RequiresPkce": public,
                                "IsDynamic": false,
                                "AllowedScopes": ["openid", "profile", "email"],
                                "RedirectUris": uris.into_iter().flatten().collect::<Vec<_>>()
                            }))
                            .unwrap(),
                        ))
                    }
                    Ok(None) => Ok(None),
                    Err(_) => Err(StatusCode::INTERNAL_SERVER_ERROR),
                },
                None => Ok(None),
            },
            Err(_) => Err(StatusCode::INTERNAL_SERVER_ERROR),
        }
    }

    pub(crate) async fn check(&self, query: Option<&str>, headers: &HeaderMap) -> Response {
        let error = |message: &str| {
            crate::http_format::json(StatusCode::BAD_REQUEST, json!({"errors":message}), headers)
        };
        let Some(id) = crate::http_sessions::bind_string(query, "client_id") else {
            return error("Invalid client_id");
        };
        let client = match self.resolve_client(&id).await {
            Ok(Some(client)) => client,
            Ok(None) => return error("Invalid client_id"),
            Err(status) => return status.into_response(),
        };
        let redirect = crate::http_sessions::bind_string(query, "redirect_uri");
        if !allowed(redirect.as_deref(), &client) {
            return error(
                "Invalid redirect_uri - must exactly match registered URI including protocol (http/https)",
            );
        }
        let session = crate::http_sessions::bind_string(query, "sessionId").unwrap_or_default();
        if self.is_production() {
            match crate::oidc_authorize::is_session_bound(self, &session, query, headers).await {
                Ok(true) => {}
                Ok(false) => {
                    return error("Login session is missing, expired, or invalid.");
                }
                Err(()) => return StatusCode::SERVICE_UNAVAILABLE.into_response(),
            }
        }
        // The production controller concatenates this query without escaping;
        // `&wait=25` keeps a single check alive while the user approves in the Passi app.
        let path = if self.is_production() {
            format!(
                "{}?sessionId={session}&wait=25",
                self.transport.check_path()
            )
        } else {
            format!("{}?sessionId={session}", self.transport.check_path())
        };
        let result = self.request(&path).await;
        if let Some((status, body)) = result {
            if status.is_success() {
                let Ok(response) = object(&body, Dto::Check) else {
                    return StatusCode::INTERNAL_SERVER_ERROR.into_response();
                };
                let thumb = match string_field(&response, "publicCertThumbprint") {
                    Ok(value) => value,
                    Err(_) => return StatusCode::INTERNAL_SERVER_ERROR.into_response(),
                };
                if let Some(thumb) = thumb {
                    match self.issue(query, &response, &thumb, &session).await {
                        Ok(Some((url, subject, thumbprint))) => {
                            if self.is_production() {
                                crate::oidc_authorize::consume_login_session(
                                    self, &session, query, headers,
                                )
                                .await;
                            }
                            let mut resp = crate::http_format::json(
                                StatusCode::OK,
                                json!({"redirect_url":url}),
                                headers,
                            );
                            if self.is_production()
                                && let Some(subject) = subject.as_deref().filter(|s| !s.is_empty())
                                && let Ok(token) =
                                    self.create_sso_session(subject, &thumbprint).await
                                && let Ok(val) = sso_set_cookie_header(&token, true).parse()
                            {
                                resp.headers_mut().append(header::SET_COOKIE, val);
                            }
                            return resp;
                        }
                        Ok(None) => {} // Failed session fetch falls back to original check body.
                        Err(ProofFailure::Bad(message)) => return error(&message),
                        Err(ProofFailure::Internal) => {
                            return StatusCode::INTERNAL_SERVER_ERROR.into_response();
                        }
                    }
                }
            }
            if !body.contains("Waiting for response") {
                return error(&body);
            }
        }
        crate::http_format::json(StatusCode::OK, json!({"continue":true}), headers)
    }

    async fn request(&self, path: &str) -> Option<(StatusCode, String)> {
        let trace = uuid::Uuid::new_v4().to_string();
        let mut result = None;
        for attempt in 0..10 {
            result =
                tokio::time::timeout(Duration::from_secs(28), self.transport.get(path, &trace))
                    .await
                    .ok()
                    .and_then(Result::ok);
            if result.as_ref().is_some_and(|(status, _)| {
                status.is_success() || *status == StatusCode::BAD_REQUEST
            }) {
                break;
            }
            if attempt < 9 {
                tokio::time::sleep(Duration::from_secs(1)).await;
            }
        }
        result
    }

    async fn issue(
        &self,
        query: Option<&str>,
        response: &serde_json::Map<String, Value>,
        thumb: &str,
        session_id: &str,
    ) -> Result<Option<(String, Option<String>, String)>, ProofFailure> {
        let username = string_field(response, "username")?;
        let path = format!(
            "/api/Certificate/Public?thumbprint={thumb}&username={}",
            username.as_deref().unwrap_or("")
        );
        let (status, body) = self.request(&path).await.ok_or(ProofFailure::Internal)?;
        if !status.is_success() {
            return Err(ProofFailure::Bad(format!("{body} ")));
        }
        let certificate = object(&body, Dto::Certificate)?;
        let public = string_field(&certificate, "publicCert")?.ok_or(ProofFailure::Internal)?;
        // Check uses CreateFromPem before CertHelper's broader certificate loader.
        // .NET accepts unwrapped Base64; Rust's PEM decoder requires 64 columns.
        // Decode the body directly, keeping this stage DER-only.
        let der = crate::signature::decode_base64(&public).ok_or(ProofFailure::Internal)?;
        let cert = x509_cert::Certificate::from_der(&der).map_err(|_| ProofFailure::Internal)?;
        let after: chrono::DateTime<Local> = cert
            .tbs_certificate
            .validity
            .not_after
            .to_system_time()
            .into();
        let before: chrono::DateTime<Local> = cert
            .tbs_certificate
            .validity
            .not_before
            .to_system_time()
            .into();
        if after.naive_local() < Utc::now().naive_utc()
            || before.naive_local() > Utc::now().naive_utc()
        {
            return Err(ProofFailure::Bad("Invalid Certificate".into()));
        }
        let path = format!(
            "/api/Auth/session?sessionId={session_id}&thumbprint={thumb}&username={}",
            username.as_deref().unwrap_or("")
        );
        let Some((status, body)) = self.request(&path).await else {
            return Ok(None);
        };
        if !status.is_success() {
            return Ok(None);
        }
        let session = object(&body, Dto::Session)?;
        let random = string_field(&session, "randomString")?;
        let signed = string_field(&session, "signedHash")?;
        let valid = match (
            random.filter(|v| !v.is_empty()),
            signed.filter(|v| !v.is_empty()),
        ) {
            (Some(random), Some(signed)) => {
                crate::signature::verify_strict(&random, &signed, &public)
                    .map_err(|_| ProofFailure::Internal)?
            }
            _ => false,
        };
        if !valid {
            return Err(ProofFailure::Bad("Invalid Signature".into()));
        }
        let bind = |name| crate::http_sessions::bind_string(query, name);
        let resource = bind("resource");
        if crate::user_access::service_id(resource.as_deref()).is_none() {
            return Err(ProofFailure::Bad("Invalid resource".into()));
        }
        if let Some(policy) = &self.user_access {
            let allowed = policy
                .allows(username.as_deref().unwrap_or_default(), resource.as_deref())
                .await
                .map_err(|_| ProofFailure::Internal)?;
            if !allowed {
                return Err(ProofFailure::Bad("Service access denied".into()));
            }
        }
        let code = uuid::Uuid::new_v4().simple().to_string();
        let redirect = bind("redirect_uri").ok_or(ProofFailure::Internal)?;
        let now = Utc::now() + chrono::Duration::minutes(5);
        let now = now
            .with_nanosecond(now.nanosecond() / 100 * 100)
            .ok_or(ProofFailure::Internal)?;
        #[derive(serde::Serialize)]
        struct Expiry(#[serde(with = "crate::sessions::dotnet_utc")] chrono::DateTime<Utc>);
        let expires_at = serde_json::to_value(Expiry(now))
            .map_err(|_| ProofFailure::Internal)?
            .as_str()
            .ok_or(ProofFailure::Internal)?
            .to_owned();
        let claims = [
            ("email", username.clone()),
            ("name", username.clone()),
            ("preferred_username", username.clone()),
            ("Thumbprint", Some(thumb.into())),
            ("sessionId", bind("sessionId")),
        ]
        .into_iter()
        .map(|(key, value)| (key.to_owned(), value))
        .collect();
        let subject_for_sso = username.clone();
        let value = crate::redis_codec::AuthorizationCode {
            code: Some(code.clone()),
            client_id: bind("client_id"),
            subject: username,
            redirect_uri: Some(redirect.clone()),
            resource,
            scopes: bind("scope")
                .map(|v| v.split(' ').map(str::to_owned).collect())
                .unwrap_or_else(|| vec!["openid".into(), "profile".into(), "email".into()]),
            expires_at,
            code_challenge: bind("code_challenge"),
            code_challenge_method: Some(
                bind("code_challenge_method").unwrap_or_else(|| "S256".into()),
            ),
            nonce: bind("nonce"),
            claims,
        };
        self.redis
            .put(
                &crate::redis_codec::authorization_code_key(&code),
                &value,
                Duration::from_secs(300),
            )
            .await
            .map_err(|_| ProofFailure::Internal)?;
        let mut location = format!(
            "{redirect}{}code={code}",
            if redirect.contains('?') { "&" } else { "?" }
        );
        if let Some(state) = bind("state") {
            location.push_str("&state=");
            location.push_str(&escape(&state));
        }
        Ok(Some((location, subject_for_sso, thumb.to_owned())))
    }
}

enum ProofFailure {
    Internal,
    Bad(String),
}
#[derive(Clone, Copy)]
enum Dto {
    Check,
    Certificate,
    Session,
}

use serde::de::{DeserializeSeed, Error, IgnoredAny, MapAccess, Visitor};
impl<'de> DeserializeSeed<'de> for Dto {
    type Value = serde_json::Map<String, Value>;
    fn deserialize<D: serde::Deserializer<'de>>(
        self,
        deserializer: D,
    ) -> Result<Self::Value, D::Error> {
        deserializer.deserialize_map(self)
    }
}
impl<'de> Visitor<'de> for Dto {
    type Value = serde_json::Map<String, Value>;
    fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
        formatter.write_str("backend DTO object")
    }
    fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
        let mut result = serde_json::Map::new();
        while let Some(key) = map.next_key::<String>()? {
            let key = key.to_ascii_lowercase();
            let strings: &[&str] = match self {
                Dto::Check => &["username", "publiccertthumbprint"],
                Dto::Certificate => &[
                    "thumbprint",
                    "publiccert",
                    "parentcertsignature",
                    "parentcertid",
                ],
                Dto::Session => &["signedhash", "publiccert", "randomstring"],
            };
            if strings.contains(&key.as_str()) {
                let value: Value = map.next_value()?;
                let value = match value {
                    Value::Null | Value::String(_) => value,
                    Value::Number(_) | Value::Bool(_) => Value::String(value.to_string()),
                    _ => return Err(M::Error::custom("Invalid DTO string")),
                };
                // Validate every occurrence before replacing, including mixed-case aliases.
                result.insert(key, value);
            } else if matches!(self, Dto::Certificate) && key == "userid" {
                let value: Value = map.next_value()?;
                let valid = match value {
                    Value::Number(value) => value.as_i64().is_some(),
                    Value::String(value) => value.trim().parse::<i64>().is_ok(),
                    _ => false,
                };
                if !valid {
                    return Err(M::Error::custom("Invalid DTO integer"));
                }
            } else if (matches!(self, Dto::Certificate) && key == "creationtime")
                || (matches!(self, Dto::Session) && key == "expirationtime")
            {
                let value: String = map.next_value()?;
                // These unused fields still undergo Newtonsoft DateTime conversion.
                // Preserve the established ISO timestamp forms; broader culture-dependent
                // date grammar has not passed the shared reference gate.
                if chrono::DateTime::parse_from_rfc3339(&value).is_err()
                    && chrono::NaiveDateTime::parse_from_str(&value, "%Y-%m-%dT%H:%M:%S%.f")
                        .is_err()
                {
                    return Err(M::Error::custom("Invalid DTO date"));
                }
            } else {
                map.next_value::<IgnoredAny>()?;
            }
        }
        Ok(result)
    }
}
fn object(body: &str, shape: Dto) -> Result<serde_json::Map<String, Value>, ProofFailure> {
    let mut deserializer = serde_json::Deserializer::from_str(body);
    let result = shape
        .deserialize(&mut deserializer)
        .map_err(|_| ProofFailure::Internal)?;
    deserializer.end().map_err(|_| ProofFailure::Internal)?;
    Ok(result)
}
fn string_field(
    object: &serde_json::Map<String, Value>,
    name: &str,
) -> Result<Option<String>, ProofFailure> {
    match object
        .iter()
        .find(|(key, _)| key.eq_ignore_ascii_case(name))
        .map(|(_, value)| value)
    {
        None | Some(Value::Null) => Ok(None),
        Some(Value::String(value)) => Ok(Some(value.clone())),
        Some(value @ (Value::Bool(_) | Value::Number(_))) => Ok(Some(value.to_string())),
        _ => Err(ProofFailure::Internal),
    }
}
fn escape(value: &str) -> String {
    value
        .bytes()
        .map(|b| {
            if b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.' | b'~') {
                (b as char).to_string()
            } else {
                format!("%{b:02X}")
            }
        })
        .collect()
}

fn allowed(requested: Option<&str>, client: &serde_json::Map<String, Value>) -> bool {
    let Some(requested) = requested.and_then(|v| url::Url::parse(v).ok()) else {
        return false;
    };
    let public = client
        .get("IsPublicClient")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    client
        .get("RedirectUris")
        .and_then(Value::as_array)
        .is_some_and(|uris| {
            uris.iter()
                .filter_map(Value::as_str)
                .filter_map(|v| url::Url::parse(v).ok())
                .any(|registered| {
                    requested.scheme() == registered.scheme()
                        && requested.host_str() == registered.host_str()
                        && requested.path() == registered.path()
                        && ((public
                            && requested.scheme() == "http"
                            && matches!(
                                requested.host_str(),
                                Some("localhost" | "127.0.0.1" | "[::1]")
                            ))
                            || requested.port_or_known_default()
                                == registered.port_or_known_default())
                })
        })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn dto_aliases_replace_only_after_eager_validation() {
        let value = object(
            r#"{"signedHash":null,"SIGNEDHASH":"last","randomString":42}"#,
            Dto::Session,
        )
        .ok()
        .unwrap();
        assert_eq!(value["signedhash"], "last");
        assert_eq!(value["randomstring"], "42");
        assert!(object(r#"{"username":{},"username":"valid"}"#, Dto::Check).is_err());
        assert!(object(r#"{"PublicCert":{},"PUBLICCERT":null}"#, Dto::Session).is_err());
        assert!(object(r#"{"UserId":null}"#, Dto::Certificate).is_err());
        assert!(object(r#"{"CreationTime":null}"#, Dto::Certificate).is_err());
        assert!(object(r#"{"ExpirationTime":"not-a-date"}"#, Dto::Session).is_err());
        assert!(
            object(
                r#"{"UserId":"42","CreationTime":"2000-01-02T03:04:05.1234567Z"}"#,
                Dto::Certificate
            )
            .is_ok()
        );
        assert!(
            object(
                r#"{"ExpirationTime":"2000-01-02T03:04:05+03:00"}"#,
                Dto::Session
            )
            .is_ok()
        );
    }
    #[test]
    fn production_configuration_is_explicit() {
        assert!(validate_production_backend("http://192.168.0.208:5004/passiapi").is_ok());
        assert!(validate_production_backend("https://passi.cloud/passiapi").is_ok());
        assert!(validate_production_backend("http://passiwebapi:5004").is_ok());
        for invalid in [
            "ftp://passiwebapi:5004/passiapi",
            "http://user:secret@passiwebapi:5004/passiapi",
            "http://passiwebapi:5004/passiapi/",
            "http://passiwebapi:5004/passiapi?x=1",
            "http://passiwebapi:5004/passiapi#fragment",
        ] {
            assert!(validate_production_backend(invalid).is_err(), "{invalid}");
        }
        assert!(validate_production_request_path("/api/auth/check").is_ok());
        for invalid in ["api/auth/check", "//api", "/api?x=1", "/api#fragment", ""] {
            assert!(
                validate_production_request_path(invalid).is_err(),
                "{invalid}"
            );
        }
        assert!(validate_production_redis("redis://redis:6379/0").is_ok());
        assert!(validate_production_redis("rediss://cache.internal:6380").is_ok());
        assert!(validate_production_redis("redis://redis:6379/1").is_err());
        assert!(
            validate_production_database("postgresql://passi:secret@database:5432/passi").is_ok()
        );
        assert!(
            validate_production_database(
                "postgresql://passi_contract:secret@127.0.0.1:15432/passi_identity_contract_x"
            )
            .is_err()
        );
        let base = base_for_join(url::Url::parse("http://192.168.0.208:5004/passiapi").unwrap());
        assert_eq!(
            base.join("api/auth/check?sessionId=s").unwrap().as_str(),
            "http://192.168.0.208:5004/passiapi/api/auth/check?sessionId=s"
        );
    }

    #[test]
    fn synthetic_configuration_is_fail_closed() {
        let password = "0123456789abcdef0123456789abcdef";
        let listener = "127.0.0.1:5088".parse().unwrap();
        let valid = format!("redis://{password}@127.0.0.1:52345/0");
        let backend = "http://127.0.0.1:52346/";
        assert!(
            configuration(&valid, backend, password, listener)
                .unwrap()
                .1
                .starts_with("redis://:")
        );
        for invalid in [
            valid.replace("127.0.0.1", "localhost"),
            valid.replace("52345", "6379"),
            valid.replace("/0", "/1"),
            valid.replace(password, "short"),
            format!("{valid}?x=1"),
            valid.replace("redis://", "rediss://"),
            valid.replace("@127", ":x@127"),
        ] {
            assert!(configuration(&invalid, backend, password, listener).is_err());
        }
        assert!(configuration(&valid, backend, "", listener).is_err());
        assert!(configuration(&valid, backend, password, "0.0.0.0:5088".parse().unwrap()).is_err());
        assert!(configuration(&valid, "http://example.com:52346/", password, listener).is_err());
    }
}

#[cfg(test)]
mod pem_regression {
    use x509_cert::der::{Decode, DecodePem};
    #[test]
    fn unwrapped_dotnet_certificate_body_is_valid_der() {
        // Synthetic public certificate; validity dates are irrelevant to parsing.
        let public = "MIICzDCCAbSgAwIBAgIIcopP3Ksy47cwDQYJKoZIhvcNAQELBQAwJjEkMCIGA1UEAxMbc3ludGhldGljLXBhcnNlci1yZWdyZXNzaW9uMB4XDTI2MTIwMTA1NTMwMFoXDTI2MTIwNTA1NTMwMFowJjEkMCIGA1UEAxMbc3ludGhldGljLXBhcnNlci1yZWdyZXNzaW9uMIIBIjANBgkqhkiG9w0BAQEFAAOCAQ8AMIIBCgKCAQEAwavJgcvHnxEvbafXim/GUVph4KELhLeQI8ko2sJ/oXYTGcuKhHolOKjK+/emznwmBuZeAtRugyLbTc9x0VjEKFGhsMKCBiS5cAcz2t+zmYN7if/8/qNUtKnsn/PRY0uC1Wd1sAqHlogDmXrBk8SBiFlsvEe0XXL6wHZDraQOVC6NDrl5C1iXanOr4h/APK1L2RTnTLIbSPNsxwCniziU7lVFgYoJsf0xxSYnqc5+bnopcsko63may+guR3UFF/bLMgC1BNchItXCORMA+Zegq98C38JLO/3yLfaC1/kyyHE2YxBcQTQD0bKHpj9y/VMZEgHjQLgUGm4hwPQWVM347QIDAQABMA0GCSqGSIb3DQEBCwUAA4IBAQBAARTYsI7i9Jjet5bmm3Rtf2/sPIVrxmeVlqjOCasFSbsdu/oHmmjOwfk0ZCl7nJjoIgqsaQuoEI3p2auou8rEkCNlmPRgGumiU+boVQrhDv5x00ME0IVkBACzCZq98x37zSOpdexMjo11pPM8ZzdicShtxgrguZDOjFeBxTIJitZiQGFEf+DRgCysR0KDYad/jSdaYHHP/ObjyvYmgIWUjeEjlkVQKjJcsdSw5ThwekNXJqxz38FysI41viWemUTuq02w/iH66xokAVlrZ9ZVqAcIQRN52AKy4lEybfens6Um/HtC9Ul1EmTfnK1H0r7zhv2/paRWDGC1NN0jRSux";
        let pem = format!("-----BEGIN CERTIFICATE-----\r\n{public}\r\n-----END CERTIFICATE-----");
        assert!(x509_cert::Certificate::from_pem(pem.as_bytes()).is_err());
        let der = crate::signature::decode_base64(public).unwrap();
        assert!(x509_cert::Certificate::from_der(&der).is_ok());
    }
}
