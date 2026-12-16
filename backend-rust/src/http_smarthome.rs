//! Isolated SmartHome HTTP capability: real TLS/JWT trust and PostgreSQL owner policy.
use crate::os_rng::OsRng;
use axum::{
    Router,
    body::{Body, to_bytes},
    extract::{ConnectInfo, Request, State},
    http::{Method, StatusCode, header},
    middleware::{self, Next},
    response::{IntoResponse, Response},
};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use chrono::{DateTime, Timelike, Utc};
use rsa::{
    BoxedUint, Pkcs1v15Sign, RsaPublicKey,
    sha2::{Digest, Sha256},
};
use serde::{
    Deserialize, Deserializer,
    de::{IgnoredAny, MapAccess, Visitor},
};
use serde_json::{Value, json};
use std::{
    collections::HashMap,
    net::{IpAddr, SocketAddr},
    path::{Path, PathBuf},
    sync::Arc,
    time::{Duration, Instant},
};
use subtle::ConstantTimeEq;
use tokio::sync::Mutex;
use uuid::Uuid;

pub struct SmartHomeState {
    database: crate::pg_pool::DbPool,
    issuer: String,
    audience: String,
    client: reqwest::Client,
    keys: crate::signing_keys::SigningKeys<(String, RsaPublicKey)>,
    certificate: Option<PathBuf>,
    private_key: Option<PathBuf>,
    tls_address: Option<SocketAddr>,
    trust_forwarded_proto: bool,
    enrollment_limits: Mutex<HashMap<Option<IpAddr>, (Instant, u32)>>,
    has_schedules_schema: bool,
}
pub(crate) struct AgentIdentity {
    pub(crate) home: Uuid,
    pub(crate) owner: Uuid,
    pub(crate) token_hash: String,
    pub(crate) generation: i64,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Config {
    run: String,
    postgres_url: String,
    issuer_base_url: String,
    audience: String,
    tls_certificate_der_path: String,
    tls_private_key_path: String,
    tls_sha256: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProductionConfig {
    postgres_url: String,
    issuer_base_url: String,
    audience: String,
    tls_certificate_der_path: Option<String>,
    tls_private_key_path: Option<String>,
    tls_listen: Option<String>,
    #[serde(default)]
    trust_forwarded_proto: bool,
}

fn validate_production_database(connection: &str) -> Result<(), &'static str> {
    let url = url::Url::parse(connection).map_err(|_| "Invalid SmartHome database")?;
    let database = url.path().trim_start_matches('/');
    if url.scheme() != "postgresql"
        || url.host_str().is_none_or(str::is_empty)
        || database.is_empty()
        || url.username().is_empty()
        || url.password().is_none_or(str::is_empty)
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err("Invalid SmartHome database");
    }
    if url.username() == "passi_contract" || database.starts_with("passi_smarthome_contract_") {
        return Err("SmartHome production config cannot use synthetic database");
    }
    Ok(())
}

fn validate_production_issuer(value: &str) -> Result<url::Url, &'static str> {
    let url = url::Url::parse(value).map_err(|_| "Invalid SmartHome issuer")?;
    let loopback = url.host_str().is_some_and(|host| {
        host.eq_ignore_ascii_case("127.0.0.1") || host.eq_ignore_ascii_case("localhost")
    });
    if !(url.scheme() == "https" || (url.scheme() == "http" && loopback))
        || url.host_str().is_none_or(str::is_empty)
        || !matches!(url.path(), "" | "/")
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err("SmartHome issuer requires HTTPS or loopback HTTP");
    }
    Ok(url)
}
#[derive(Default)]
struct HomeCreation {
    name: Option<String>,
}
#[derive(Default)]
struct PowerRequest {
    command_id: Uuid,
    on: Option<bool>,
}
impl<'de> Deserialize<'de> for PowerRequest {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = PowerRequest;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("a power command request")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = PowerRequest::default();
                while let Some(key) = map.next_key::<String>()? {
                    if key.eq_ignore_ascii_case("commandId") {
                        value.command_id = map.next_value()?;
                    } else if key.eq_ignore_ascii_case("on") {
                        value.on = Some(map.next_value::<bool>()?);
                    } else {
                        map.next_value::<IgnoredAny>()?;
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}
#[derive(Default)]
struct HomeEnrollment {
    secret: Option<String>,
}
impl<'de> Deserialize<'de> for HomeEnrollment {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = HomeEnrollment;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("a home enrollment request")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = HomeEnrollment::default();
                while let Some(key) = map.next_key::<String>()? {
                    if key.eq_ignore_ascii_case("enrollmentSecret") {
                        value.secret = map.next_value::<Option<String>>()?;
                    } else {
                        map.next_value::<IgnoredAny>()?;
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}
impl<'de> Deserialize<'de> for HomeCreation {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = HomeCreation;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("a home creation request")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = HomeCreation::default();
                // Preserve wire order, including repeated exact and mixed-case keys.
                while let Some(key) = map.next_key::<String>()? {
                    if key.eq_ignore_ascii_case("name") {
                        value.name = map.next_value()?;
                    } else {
                        map.next_value::<IgnoredAny>()?;
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}
impl SmartHomeState {
    pub async fn from_environment(address: SocketAddr) -> Result<Option<Self>, &'static str> {
        let contract = std::env::var_os("PASSI_CONTRACT_SMARTHOME_CONFIG");
        let production = std::env::var_os("PASSI_SMARTHOME_CONFIG");
        match (contract, production) {
            (Some(_), Some(_)) => Err("Both SmartHome contract and production config are set"),
            (Some(path), None) => Self::from_contract(address, path).await,
            (None, Some(path)) => Self::from_production(path).await,
            (None, None) => Ok(None),
        }
    }

    pub fn tls_address(&self) -> Option<SocketAddr> {
        self.tls_address
    }

    async fn from_contract(
        address: SocketAddr,
        path: std::ffi::OsString,
    ) -> Result<Option<Self>, &'static str> {
        if !address.ip().is_loopback() {
            return Err("SmartHome requires loopback");
        }
        let path = std::fs::canonicalize(path).map_err(|_| "Cannot locate SmartHome config")?;
        let bytes = bounded_file(&path, 1_048_576)?;
        let cfg: Config = serde_json::from_slice(&bytes).map_err(|_| "Invalid SmartHome config")?;
        let hex32 = |v: &str| {
            v.len() == 32
                && v.bytes()
                    .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
        };
        let pg = url::Url::parse(&cfg.postgres_url).map_err(|_| "Invalid SmartHome database")?;
        let authority =
            url::Url::parse(&cfg.issuer_base_url).map_err(|_| "Invalid SmartHome issuer")?;
        if !hex32(&cfg.run)
            || pg.scheme() != "postgresql"
            || pg.host_str() != Some("127.0.0.1")
            || !pg.port().is_some_and(|p| p > 1024 && p != 5432)
            || pg.path() != format!("/passi_smarthome_contract_{}", cfg.run)
            || pg.username() != "passi_contract"
            || !pg.password().is_some_and(hex32)
            || pg.query().is_some()
            || pg.fragment().is_some()
            || authority.scheme() != "https"
            || authority.host_str() != Some("127.0.0.1")
            || !authority.port().is_some_and(|p| p > 1024)
            || authority.path() != "/"
            || !authority.username().is_empty()
            || authority.password().is_some()
            || authority.query().is_some()
            || authority.fragment().is_some()
            || cfg.audience != "PassiSmartHomeContract"
        {
            return Err("SmartHome requires isolated synthetic configuration");
        }
        let artifact = |name: &str| -> Result<PathBuf, &'static str> {
            let p = std::fs::canonicalize(name).map_err(|_| "Missing SmartHome TLS artifact")?;
            if p.parent() != path.parent() {
                return Err("SmartHome artifact outside run directory");
            }
            bounded_file(&p, 32768)?;
            Ok(p)
        };
        let certificate = artifact(&cfg.tls_certificate_der_path)?;
        let private_key = artifact(&cfg.tls_private_key_path)?;
        let der = bounded_file(&certificate, 32768)?;
        let hash = Sha256::digest(&der)
            .iter()
            .map(|b| format!("{b:02X}"))
            .collect::<String>();
        if hash != cfg.tls_sha256 {
            return Err("SmartHome certificate pin mismatch");
        }
        let client = reqwest::Client::builder()
            .tls_built_in_root_certs(false)
            .add_root_certificate(
                reqwest::Certificate::from_der(&der)
                    .map_err(|_| "Invalid SmartHome certificate")?,
            )
            .redirect(reqwest::redirect::Policy::none())
            .no_proxy()
            .timeout(Duration::from_secs(10))
            .build()
            .map_err(|_| "Cannot build SmartHome metadata client")?;
        let database =
            crate::pg_pool::DbPool::connect(&cfg.postgres_url, crate::pg_pool::pool_size())
                .await
                .map_err(|_| "Cannot connect SmartHome database")?;
        let has_schedules_schema = detect_schedules_schema(&database).await;
        Ok(Some(Self {
            database,
            issuer: format!("{}/openidc", cfg.issuer_base_url.trim_end_matches('/')),
            audience: cfg.audience,
            client,
            keys: crate::signing_keys::SigningKeys::default(),
            enrollment_limits: Mutex::new(HashMap::new()),
            certificate: Some(certificate),
            private_key: Some(private_key),
            tls_address: None,
            trust_forwarded_proto: false,
            has_schedules_schema,
        }))
    }

    async fn from_production(path: std::ffi::OsString) -> Result<Option<Self>, &'static str> {
        let path = std::fs::canonicalize(path).map_err(|_| "Cannot locate SmartHome config")?;
        let bytes = bounded_file(&path, 1_048_576)?;
        let cfg: ProductionConfig =
            serde_json::from_slice(&bytes).map_err(|_| "Invalid SmartHome config")?;
        validate_production_database(&cfg.postgres_url)?;
        let authority = validate_production_issuer(&cfg.issuer_base_url)?;
        if cfg.audience.is_empty() || cfg.audience == "PassiSmartHomeContract" {
            return Err("SmartHome production audience is invalid");
        }
        let (certificate, private_key, tls_address) = if cfg.trust_forwarded_proto {
            (None, None, None)
        } else {
            let certificate_path = cfg
                .tls_certificate_der_path
                .as_deref()
                .ok_or("Missing SmartHome TLS certificate path")?;
            let private_key_path = cfg
                .tls_private_key_path
                .as_deref()
                .ok_or("Missing SmartHome TLS private key path")?;
            let tls_listen = cfg
                .tls_listen
                .as_deref()
                .ok_or("Missing SmartHome TLS listen address")?;
            let certificate = std::path::Path::new(certificate_path);
            let private_key = std::path::Path::new(private_key_path);
            if !certificate.is_absolute() || !private_key.is_absolute() {
                return Err("SmartHome TLS paths must be absolute");
            }
            let certificate =
                std::fs::canonicalize(certificate).map_err(|_| "Missing SmartHome TLS artifact")?;
            let private_key =
                std::fs::canonicalize(private_key).map_err(|_| "Missing SmartHome TLS artifact")?;
            bounded_file(&certificate, 32768)?;
            bounded_file(&private_key, 16384)?;
            let tls_address: SocketAddr = tls_listen
                .parse()
                .map_err(|_| "Invalid SmartHome TLS listen address")?;
            (Some(certificate), Some(private_key), Some(tls_address))
        };
        let client = reqwest::Client::builder()
            .redirect(reqwest::redirect::Policy::none())
            .no_proxy()
            .timeout(Duration::from_secs(10))
            .build()
            .map_err(|_| "Cannot build SmartHome metadata client")?;
        let database =
            crate::pg_pool::DbPool::connect(&cfg.postgres_url, crate::pg_pool::pool_size())
                .await
                .map_err(|_| "Cannot connect SmartHome database")?;
        let has_schedules_schema = detect_schedules_schema(&database).await;
        Ok(Some(Self {
            database,
            issuer: format!("{}/openidc", authority.as_str().trim_end_matches('/')),
            audience: cfg.audience,
            client,
            keys: crate::signing_keys::SigningKeys::default(),
            certificate,
            private_key,
            tls_address,
            trust_forwarded_proto: cfg.trust_forwarded_proto,
            enrollment_limits: Mutex::new(HashMap::new()),
            has_schedules_schema,
        }))
    }

    pub(crate) fn has_schedules_schema(&self) -> bool {
        self.has_schedules_schema
    }

    pub(crate) async fn database_lock(&self) -> crate::pg_pool::DbGuard {
        self.database.lock().await
    }

    #[cfg(test)]
    pub(crate) async fn test_state(postgres_url: &str, issuer: &str, audience: &str) -> Arc<Self> {
        let database = crate::pg_pool::DbPool::connect(postgres_url, 4)
            .await
            .expect("connect test SmartHome database");
        let has_schedules_schema = detect_schedules_schema(&database).await;
        let client = reqwest::Client::builder()
            .redirect(reqwest::redirect::Policy::none())
            .no_proxy()
            .timeout(Duration::from_secs(10))
            .build()
            .expect("build test client");
        Arc::new(Self {
            database,
            issuer: issuer.to_owned(),
            audience: audience.to_owned(),
            client,
            keys: crate::signing_keys::SigningKeys::default(),
            certificate: None,
            private_key: None,
            tls_address: None,
            trust_forwarded_proto: true,
            enrollment_limits: Mutex::new(HashMap::new()),
            has_schedules_schema,
        })
    }

    pub fn tls_material(&self) -> Option<(&Path, &Path)> {
        self.certificate.as_deref().zip(self.private_key.as_deref())
    }
    async fn enrollment_permit(&self, peer: Option<IpAddr>) -> bool {
        let mut limits = self.enrollment_limits.lock().await;
        let now = Instant::now();
        let (start, count) = limits.entry(peer).or_insert((now, 0));
        let elapsed_windows = now.duration_since(*start).as_secs() / 60;
        if elapsed_windows > 0 {
            *start += Duration::from_secs(elapsed_windows * 60);
            *count = 0;
        }
        if *count >= 10 {
            return false;
        }
        *count += 1;
        true
    }
    async fn document(&self, url: &str) -> Option<Value> {
        let request = self.client.get(url);
        let mut response =
            crate::observability::send_traced(&self.client, "GET smarthome.document", request)
                .await
                .ok()?
                .error_for_status()
                .ok()?;
        if response.content_length().is_some_and(|n| n > 65536) {
            return None;
        }
        let mut bytes = Vec::new();
        while let Some(chunk) = response.chunk().await.ok()? {
            if bytes.len() + chunk.len() > 65536 {
                return None;
            }
            bytes.extend_from_slice(&chunk)
        }
        serde_json::from_slice(&bytes).ok()
    }
    async fn load_keys(&self) -> Option<Vec<(String, RsaPublicKey)>> {
        let metadata = self
            .document(&format!("{}/.well-known/openid-configuration", self.issuer))
            .await?;
        let jwks_uri = metadata.get("jwks_uri")?.as_str()?;
        let expected_jwks = [
            format!("{}/jwks", self.issuer),
            format!("{}/.well-known/jwks", self.issuer),
        ];
        if metadata.get("issuer")?.as_str() != Some(&self.issuer)
            || !expected_jwks.iter().any(|value| value == jwks_uri)
        {
            return None;
        }
        let jwks = self.document(jwks_uri).await?;
        let list = jwks.get("keys")?.as_array()?;
        if list.len() > 32 {
            return None;
        }
        let mut keys = Vec::new();
        for key in list {
            if key.get("kty")?.as_str() != Some("RSA") {
                continue;
            }
            if key.get("use").is_some_and(|v| v.as_str() != Some("sig"))
                || key.get("alg").is_some_and(|v| v.as_str() != Some("RS256"))
            {
                continue;
            }
            let n = URL_SAFE_NO_PAD.decode(key.get("n")?.as_str()?).ok()?;
            let e = URL_SAFE_NO_PAD.decode(key.get("e")?.as_str()?).ok()?;
            if !(256..=1024).contains(&n.len()) || e.len() > 8 {
                return None;
            }
            keys.push((
                key.get("kid")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_owned(),
                RsaPublicKey::new(
                    BoxedUint::from_be_slice_vartime(&n),
                    BoxedUint::from_be_slice_vartime(&e),
                )
                .ok()?,
            ));
        }
        Some(keys)
    }
    async fn authenticate(&self, token: &str) -> Option<Value> {
        if token.len() > 65536 {
            return None;
        }
        let parts = token.split('.').collect::<Vec<_>>();
        if parts.len() != 3 {
            return None;
        }
        let head: Value = serde_json::from_slice(&URL_SAFE_NO_PAD.decode(parts[0]).ok()?).ok()?;
        if head.get("alg")?.as_str() != Some("RS256") {
            return None;
        }
        let claims: Value = serde_json::from_slice(&URL_SAFE_NO_PAD.decode(parts[1]).ok()?).ok()?;
        let signature = URL_SAFE_NO_PAD.decode(parts[2]).ok()?;
        let kid = head.get("kid").and_then(Value::as_str);
        let cached = self
            .keys
            .get(
                |(id, _)| kid.is_none_or(|k| k == id),
                || async { self.load_keys().await.ok_or(()) },
            )
            .await
            .ok()?;
        let message = format!("{}.{}", parts[0], parts[1]);
        if !cached
            .iter()
            .filter(|(id, _)| kid.is_none_or(|k| k == id))
            .any(|(_, key)| {
                key.verify(
                    Pkcs1v15Sign::new::<Sha256>(),
                    &Sha256::digest(message.as_bytes()),
                    &signature,
                )
                .is_ok()
            })
        {
            return None;
        }
        let now = Utc::now();
        let exp = DateTime::from_timestamp(claims.get("exp")?.as_i64()?, 0)?;
        if exp < now - chrono::Duration::seconds(10)
            || claims.get("nbf").is_some_and(|n| {
                n.as_i64()
                    .and_then(|v| DateTime::from_timestamp(v, 0))
                    .is_none_or(|v| v > now + chrono::Duration::seconds(10) || v > exp)
            })
            || claims.get("iss")?.as_str() != Some(&self.issuer)
        {
            return None;
        }
        let audience_match = |v: &Value| {
            v.as_str().is_some_and(|s| {
                s == self.audience
                    || s.strip_suffix('/') == Some(self.audience.as_str())
                    || self.audience.strip_suffix('/') == Some(s)
            })
        };
        let aud = claims.get("aud")?;
        if !audience_match(aud) && !aud.as_array().is_some_and(|a| a.iter().any(audience_match)) {
            return None;
        }
        if claim(&claims, "client_id").as_deref() != Some(&self.audience)
            || !claim(&claims, "scope")?.split(' ').any(|s| s == "openid")
        {
            return None;
        }
        Some(claims)
    }
    async fn owner(&self, claims: &Value) -> Result<Option<Uuid>, tokio_postgres::Error> {
        let Some(subject) = claim(claims, "sub").filter(|s| !s.trim().is_empty()) else {
            return Ok(None);
        };
        let Some(thumb) = claim(claims, "Thumbprint").filter(|s| !s.trim().is_empty()) else {
            return Ok(None);
        };
        let mut db = self.database.lock().await;
        let tx = db.transaction().await?;
        tx.batch_execute("SELECT pg_advisory_xact_lock(72417022153401)")
            .await?;
        let rows=tx.query("SELECT u.\"Guid\" FROM \"Users\" u WHERE u.\"EmailHash\"=$1 AND u.\"Guid\" <> '00000000-0000-0000-0000-000000000000' AND EXISTS (SELECT 1 FROM \"Invitations\" i WHERE i.\"UserId\"=u.\"Id\" AND i.\"IsConfirmed\") AND EXISTS (SELECT 1 FROM \"Certificates\" c WHERE c.\"UserId\"=u.\"Id\" AND c.\"Thumbprint\"=$2) LIMIT 2",&[&subject,&thumb]).await?;
        if rows.len() != 1 {
            return Ok(None);
        }
        let owner: Uuid = rows[0].get(0);
        let has_access_tables: bool = tx
            .query_one(
                r#"SELECT to_regclass('public."UserAccountAccess"') IS NOT NULL
                   AND to_regclass('public."UserServiceAccess"') IS NOT NULL"#,
                &[],
            )
            .await?
            .get(0);
        if has_access_tables {
            let entitled: bool = tx
                .query_one(
                    r#"SELECT NOT COALESCE(a."IsSuspended",false)
                     AND COALESCE((SELECT g."IsEnabled" FROM "UserServiceAccess" g
                         JOIN "Users" service_user ON service_user."Id"=g."UserId"
                        WHERE service_user."Guid"=u."Guid" AND g."ServiceId"='passi'),true)
                     AND COALESCE((SELECT g."IsEnabled" FROM "UserServiceAccess" g
                         JOIN "Users" service_user ON service_user."Id"=g."UserId"
                        WHERE service_user."Guid"=u."Guid" AND g."ServiceId"='smarthome'),false)
                   FROM "Users" u LEFT JOIN "UserAccountAccess" a ON a."UserId"=u."Id"
                  WHERE u."Guid"=$1"#,
                    &[&owner],
                )
                .await?
                .get(0);
            if !entitled {
                return Ok(None);
            }
        }
        let pin = tx
            .query_opt(
                "SELECT \"OwnerId\" FROM \"SmartHomeOwners\" WHERE \"Id\"=1",
                &[],
            )
            .await?;
        let resolved = match pin {
            Some(row) => row.get::<_, Uuid>(0) == owner,
            None if subject == "admin@passi.cloud" => {
                tx.execute(
                    "INSERT INTO \"SmartHomeOwners\" (\"Id\",\"OwnerId\") VALUES (1,$1)",
                    &[&owner],
                )
                .await?;
                true
            }
            None => false,
        };
        tx.commit().await?;
        Ok(resolved.then_some(owner))
    }
}
fn bounded_file(path: &Path, max: u64) -> Result<Vec<u8>, &'static str> {
    let size = std::fs::metadata(path)
        .map_err(|_| "Cannot read SmartHome artifact")?
        .len();
    if size == 0 || size > max {
        return Err("Invalid SmartHome artifact size");
    }
    std::fs::read(path).map_err(|_| "Cannot read SmartHome artifact")
}
fn claim(claims: &Value, name: &str) -> Option<String> {
    let (_, v) = claims
        .as_object()?
        .iter()
        .find(|(k, _)| k.as_str() == name)?;
    let v = if let Some(a) = v.as_array() {
        a.first()?
    } else {
        v
    };
    match v {
        Value::String(s) => Some(s.clone()),
        Value::Null => None,
        _ => Some(v.to_string()),
    }
}
pub fn with_smarthome(router: Router, state: SmartHomeState) -> Router {
    with_smarthome_arc(router, Arc::new(state))
}
pub(crate) fn with_smarthome_arc(router: Router, state: Arc<SmartHomeState>) -> Router {
    router.layer(middleware::from_fn_with_state(state, dispatch))
}
async fn dispatch(
    State(state): State<Arc<SmartHomeState>>,
    request: Request,
    next: Next,
) -> Response {
    let path = request
        .uri()
        .path()
        .trim_end_matches('/')
        .to_ascii_lowercase();
    if path != "/passiapi/api/smarthome" && !path.starts_with("/passiapi/api/smarthome/") {
        return next.run(request).await;
    }
    let correlation = crate::http::correlation_id(request.headers());
    // Endpoint rate limiting precedes the HTTPS/query-token boundary in the reference pipeline.
    if enrollment_home(&request, &path).is_some()
        && !state
            .enrollment_permit(client_address(&state, &request))
            .await
    {
        let mut response = empty(StatusCode::TOO_MANY_REQUESTS);
        response
            .headers_mut()
            .insert("X-Correlation-Id", correlation);
        return response;
    }
    let mut response = handle(&state, request, &path).await;
    if response
        .headers()
        .get(header::CONTENT_TYPE)
        .is_some_and(|v| v == "application/json")
    {
        response.headers_mut().insert(
            header::CONTENT_TYPE,
            "application/json; charset=utf-8".parse().unwrap(),
        );
    }
    if !response.headers().contains_key(header::CACHE_CONTROL) {
        response
            .headers_mut()
            .insert(header::CACHE_CONTROL, "no-store".parse().unwrap());
    }
    response
        .headers_mut()
        .insert("X-Correlation-Id", correlation);
    response
}
pub(crate) fn empty(status: StatusCode) -> Response {
    Response::builder()
        .status(status)
        .body(Body::empty())
        .unwrap()
}
fn challenge(invalid: bool) -> Response {
    let mut r = empty(StatusCode::UNAUTHORIZED);
    r.headers_mut().insert(
        header::WWW_AUTHENTICATE,
        if invalid {
            "Bearer error=\"invalid_token\""
        } else {
            "Bearer"
        }
        .parse()
        .unwrap(),
    );
    r
}
fn peer_address(request: &Request) -> Option<IpAddr> {
    request
        .extensions()
        .get::<ConnectInfo<crate::transport_tls::TransportSecurity>>()
        .map(|info| info.0.peer_address().ip())
        .or_else(|| {
            request
                .extensions()
                .get::<ConnectInfo<SocketAddr>>()
                .map(|info| info.0.ip())
        })
}

fn client_address(state: &SmartHomeState, request: &Request) -> Option<IpAddr> {
    if state.trust_forwarded_proto {
        return forwarded_client(request.headers());
    }
    peer_address(request)
}

fn forwarded_client(headers: &axum::http::HeaderMap) -> Option<IpAddr> {
    headers
        .get_all("x-forwarded-for")
        .iter()
        .filter_map(|value| value.to_str().ok())
        .flat_map(|value| value.split(','))
        .filter_map(|value| value.trim().parse().ok())
        .next_back()
}
fn enrollment_home(request: &Request, path: &str) -> Option<Uuid> {
    if request.method() != Method::POST {
        return None;
    }
    let id = path
        .strip_prefix("/passiapi/api/smarthome/agent/homes/")?
        .strip_suffix("/enroll")?;
    Uuid::parse_str(id).ok()
}
async fn handle(state: &Arc<SmartHomeState>, request: Request, path: &str) -> Response {
    let transport_secure = request
        .extensions()
        .get::<ConnectInfo<crate::transport_tls::TransportSecurity>>()
        .is_some_and(|s| s.0.is_secure());
    let forwarded_secure = state.trust_forwarded_proto
        && request
            .headers()
            .get("x-forwarded-proto")
            .and_then(|value| value.to_str().ok())
            .is_some_and(|value| value.eq_ignore_ascii_case("https"));
    if (!transport_secure && !forwarded_secure)
        || request.uri().query().is_some_and(|q| {
            url::form_urlencoded::parse(q.as_bytes())
                .any(|(k, _)| k.eq_ignore_ascii_case("access_token"))
        })
    {
        return empty(StatusCode::BAD_REQUEST);
    }
    if matches!(
        path,
        "/passiapi/api/smarthome/agent/connect"
            | "/passiapi/api/smarthome/agent/exchange"
            | "/passiapi/api/smarthome/agent/exchange-schedule"
            | "/passiapi/api/smarthome/agent/disconnect"
    ) {
        return match agent_http_post(state, request, path).await {
            Ok(response) => response,
            Err(_) => empty(StatusCode::INTERNAL_SERVER_ERROR),
        };
    }
    if let Some(home) = enrollment_home(&request, path) {
        let bytes = match to_bytes(request.into_body(), 4096).await {
            Ok(bytes) => bytes,
            Err(_) => return empty(StatusCode::PAYLOAD_TOO_LARGE),
        };
        let body: HomeEnrollment = match serde_json::from_slice(&bytes) {
            Ok(body) => body,
            Err(_) => return empty(StatusCode::BAD_REQUEST),
        };
        let secret = body.secret.as_deref();
        if secret.is_none_or(|value| value.trim().is_empty()) {
            return field_validation(
                "EnrollmentSecret",
                "The EnrollmentSecret field is required.",
            );
        }
        let secret = secret.unwrap();
        if !(32..=256).contains(&secret.encode_utf16().count()) {
            return field_validation(
                "EnrollmentSecret",
                "The field EnrollmentSecret must be a string with a minimum length of 32 and a maximum length of 256.",
            );
        }
        return match enroll_home(state, home, secret).await {
            Ok(response) => response,
            Err(_) => empty(StatusCode::INTERNAL_SERVER_ERROR),
        };
    }
    let auth = request
        .headers()
        .get_all(header::AUTHORIZATION)
        .iter()
        .map(|v| v.to_str().unwrap_or(""))
        .collect::<Vec<_>>()
        .join(",");
    let Some((scheme, token)) = auth
        .split_once(' ')
        .filter(|(s, t)| s.eq_ignore_ascii_case("Bearer") && !t.trim().is_empty())
    else {
        return challenge(false);
    };
    let _ = scheme;
    let Some(claims) = state.authenticate(token.trim()).await else {
        return challenge(true);
    };
    let owner = match state.owner(&claims).await {
        Ok(Some(id)) => id,
        Ok(None) => return empty(StatusCode::FORBIDDEN),
        Err(_) => return empty(StatusCode::INTERNAL_SERVER_ERROR),
    };
    if request.method() == Method::POST
        && let Some((home, device, action)) = device_action_route(request.uri().path())
    {
        return match action {
            DeviceAction::Power => {
                let bytes = match to_bytes(request.into_body(), 65536).await {
                    Ok(bytes) => bytes,
                    Err(_) => return empty(StatusCode::PAYLOAD_TOO_LARGE),
                };
                let body: PowerRequest = match serde_json::from_slice(&bytes) {
                    Ok(body) => body,
                    Err(_) => return empty(StatusCode::BAD_REQUEST),
                };
                let Some(on) = body.on else {
                    return field_validation(
                        "$",
                        "JSON deserialization for type 'WebApiDto.SmartHome.PowerCommandRequest' was missing required properties including: 'on'.",
                    );
                };
                match queue_power(state, owner, home, &device, body.command_id, on).await {
                    Ok(response) => response,
                    Err(_) => empty(StatusCode::INTERNAL_SERVER_ERROR),
                }
            }
            DeviceAction::ScheduleReplace => {
                crate::smarthome_schedules::handle_schedule_replace(
                    state,
                    owner,
                    home,
                    &device,
                    request.into_body(),
                )
                .await
            }
            DeviceAction::ScheduleResume => {
                crate::smarthome_schedules::handle_schedule_resume(
                    state,
                    owner,
                    home,
                    &device,
                    request.into_body(),
                )
                .await
            }
        };
    }
    if request.method() == Method::POST
        && let Some(suffix) = path.strip_prefix("/passiapi/api/smarthome/homes/")
        && let Some((id, operation)) = suffix.split_once('/')
        && matches!(operation, "enrollment" | "revoke")
        && let Ok(home) = Uuid::parse_str(id)
    {
        return match owner_home_lifecycle(state, owner, home, operation == "enrollment").await {
            Ok(response) => response,
            Err(_) => empty(StatusCode::INTERNAL_SERVER_ERROR),
        };
    }
    match (request.method(), path) {
        (&Method::GET, "/passiapi/api/smarthome/access") => {
            axum::Json(json!({"allowed":true})).into_response()
        }
        (&Method::GET, "/passiapi/api/smarthome") => match dashboard(state, owner).await {
            Ok(v) => axum::Json(v).into_response(),
            Err(_) => empty(StatusCode::INTERNAL_SERVER_ERROR),
        },
        (&Method::POST, "/passiapi/api/smarthome/homes") => {
            let bytes = match to_bytes(request.into_body(), 65536).await {
                Ok(b) => b,
                Err(_) => return empty(StatusCode::PAYLOAD_TOO_LARGE),
            };
            let body: HomeCreation = match serde_json::from_slice(&bytes) {
                Ok(v) => v,
                Err(_) => return empty(StatusCode::BAD_REQUEST),
            };
            let name = body.name.as_deref();
            if name.is_none_or(|s| s.trim().is_empty()) {
                return name_validation("The Name field is required.");
            }
            let name = name.unwrap();
            if name.encode_utf16().count() > 80 {
                return name_validation(
                    "The field Name must be a string with a minimum length of 1 and a maximum length of 80.",
                );
            }
            if name.chars().any(char::is_control) {
                return (
                    StatusCode::BAD_REQUEST,
                    axum::Json(json!({"error":"invalid_name"})),
                )
                    .into_response();
            }
            match create_home(state, owner, name).await {
                Ok(response) => response,
                Err(_) => empty(StatusCode::INTERNAL_SERVER_ERROR),
            }
        }
        _ => empty(StatusCode::NOT_FOUND),
    }
}
fn name_validation(message: &str) -> Response {
    field_validation("Name", message)
}
fn field_validation(field: &str, message: &str) -> Response {
    let mut response = (
        StatusCode::BAD_REQUEST,
        axum::Json(json!({
            "type":"https://tools.ietf.org/html/rfc9110#section-15.5.1",
            "title":"One or more validation errors occurred.", "status":400,
            "errors":{(field):[message]}, "traceId":Uuid::new_v4().to_string()
        })),
    )
        .into_response();
    response.headers_mut().insert(
        header::CONTENT_TYPE,
        "application/problem+json; charset=utf-8".parse().unwrap(),
    );
    response
}
async fn enroll_home(
    state: &SmartHomeState,
    home: Uuid,
    secret: &str,
) -> Result<Response, Box<dyn std::error::Error + Send + Sync>> {
    let mut random = [0u8; 32];
    OsRng.try_fill_bytes(&mut random)?;
    let token = URL_SAFE_NO_PAD.encode(random);
    let mut db = state.database.lock().await;
    let tx = db.transaction().await?;
    tx.batch_execute("SELECT pg_advisory_xact_lock(72417022153401)")
        .await?;
    let row = tx.query_opt("SELECT \"OwnerId\",\"EnrollmentHash\",\"EnrollmentExpiresAt\" FROM \"SmartHomes\" WHERE \"Id\"=$1", &[&home]).await?;
    let now = Utc::now();
    let now = now.with_nanosecond(now.nanosecond() / 100 * 100).unwrap();
    let invalid = || {
        (
            StatusCode::UNAUTHORIZED,
            axum::Json(json!({"error":"invalid_enrollment"})),
        )
            .into_response()
    };
    let Some(row) = row else {
        return Ok(invalid());
    };
    let expires: Option<DateTime<Utc>> = row.get(2);
    let stored_hash: Option<String> = row.get(1);
    let syntax = secret.len() == 43
        && secret
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_');
    let hash = Sha256::digest(secret.as_bytes())
        .iter()
        .map(|b| format!("{b:02X}"))
        .collect::<String>();
    if expires.is_none_or(|expiry| expiry <= now)
        || !syntax
        || !stored_hash
            .is_some_and(|expected| bool::from(expected.as_bytes().ct_eq(hash.as_bytes())))
    {
        return Ok(invalid());
    }
    let owner: Uuid = row.get(0);
    let allowed: bool = tx.query_one("SELECT EXISTS (SELECT 1 FROM \"SmartHomeOwners\" WHERE \"Id\"=1 AND \"OwnerId\"=$1) AND EXISTS (SELECT 1 FROM \"Users\" WHERE \"Guid\"=$1)", &[&owner]).await?.get(0);
    if !allowed {
        return Ok((
            StatusCode::FORBIDDEN,
            axum::Json(json!({"error":"forbidden"})),
        )
            .into_response());
    }
    let expires = now + chrono::Duration::days(90);
    let token_hash = Sha256::digest(token.as_bytes())
        .iter()
        .map(|b| format!("{b:02X}"))
        .collect::<String>();
    tx.execute("UPDATE \"SmartHomes\" SET \"EnrollmentHash\"=NULL,\"EnrollmentExpiresAt\"=NULL,\"TokenHash\"=$2,\"TokenExpiresAt\"=$3 WHERE \"Id\"=$1", &[&home,&token_hash,&expires]).await?;
    tx.commit().await?;
    Ok(axum::Json(json!({"homeId":home,"token":token,"expiresAt":date(expires)})).into_response())
}
async fn agent_authenticated(
    state: &SmartHomeState,
    authorization: &str,
) -> Result<Option<AgentIdentity>, tokio_postgres::Error> {
    if authorization.len() > 512 {
        return Ok(None);
    }
    let Some(token) = authorization.strip_prefix("Bearer ") else {
        return Ok(None);
    };
    if token.len() != 43
        || !token
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_'))
    {
        return Ok(None);
    }
    let hash = Sha256::digest(token.as_bytes())
        .iter()
        .map(|b| format!("{b:02X}"))
        .collect::<String>();
    let mut db = state.database.lock().await;
    let tx = db.transaction().await?;
    tx.batch_execute("SELECT pg_advisory_xact_lock(72417022153401)")
        .await?;
    let row = tx
        .query_opt(
            "SELECT \"OwnerId\",\"TokenExpiresAt\",\"Id\",\"Generation\" FROM \"SmartHomes\" WHERE \"TokenHash\"=$1",
            &[&hash],
        )
        .await?;
    let Some(row) = row else {
        return Ok(None);
    };
    if row
        .get::<_, Option<DateTime<Utc>>>(1)
        .is_none_or(|expires| expires <= Utc::now())
    {
        return Ok(None);
    }
    let owner: Uuid = row.get(0);
    let allowed:bool=tx.query_one("SELECT EXISTS (SELECT 1 FROM \"SmartHomeOwners\" WHERE \"Id\"=1 AND \"OwnerId\"=$1) AND EXISTS (SELECT 1 FROM \"Users\" WHERE \"Guid\"=$1)",&[&owner]).await?.get(0);
    tx.commit().await?;
    Ok(allowed.then(|| AgentIdentity {
        home: row.get(2),
        owner,
        token_hash: hash,
        generation: row.get(3),
    }))
}
fn agent_connection_header(headers: &axum::http::HeaderMap) -> Option<&str> {
    let mut values = headers.get_all("x-agent-connection-id").iter();
    let value = values.next()?.to_str().ok()?;
    if values.next().is_some()
        || value.is_empty()
        || value.len() > 128
        || !value
            .bytes()
            .all(|byte| byte.is_ascii() && !byte.is_ascii_control())
    {
        return None;
    }
    Some(value)
}

fn agent_error_status(code: &str) -> StatusCode {
    match code {
        "invalid_agent" => StatusCode::UNAUTHORIZED,
        "forbidden" => StatusCode::FORBIDDEN,
        "unknown_command" => StatusCode::NOT_FOUND,
        "connection_replaced"
        | "command_operation_mismatch"
        | "command_connection_mismatch"
        | "home_offline_or_stale"
        | "invalid_or_stale_snapshot"
        | "stale_schedule_version"
        | "schedule_version_content_conflict"
        | "runtime_revision_conflict"
        | "schedule_cache_limit"
        | "schedule_not_supported" => StatusCode::CONFLICT,
        _ => StatusCode::BAD_REQUEST,
    }
}

fn agent_error_json(code: &str) -> Response {
    (
        agent_error_status(code),
        axum::Json(json!({ "error": code })),
    )
        .into_response()
}

async fn agent_http_post(
    state: &Arc<SmartHomeState>,
    request: Request,
    path: &str,
) -> Result<Response, Box<dyn std::error::Error + Send + Sync>> {
    let authorization = request
        .headers()
        .get_all(header::AUTHORIZATION)
        .iter()
        .map(|value| value.to_str().unwrap_or(""))
        .collect::<Vec<_>>()
        .join(",");
    let Some(identity) = agent_authenticated(state, &authorization).await? else {
        return Ok(agent_error_json("invalid_agent"));
    };
    if request.method() != Method::POST {
        return Ok(empty(StatusCode::METHOD_NOT_ALLOWED));
    }
    if path == "/passiapi/api/smarthome/agent/connect" {
        if to_bytes(request.into_body(), 4096).await.is_err() {
            return Ok(empty(StatusCode::PAYLOAD_TOO_LARGE));
        }
        let mut bytes = [0u8; 16];
        OsRng.try_fill_bytes(&mut bytes)?;
        let connection_id = URL_SAFE_NO_PAD.encode(bytes);
        return match agent_connection_change(state, &identity, &connection_id, true).await? {
            true => Ok(axum::Json(json!({
                "connectionId": connection_id,
                "serverTime": date(Utc::now()),
            }))
            .into_response()),
            false => Ok(agent_error_json("invalid_agent")),
        };
    }
    let Some(connection_id) = agent_connection_header(request.headers()).map(str::to_owned) else {
        return Ok(agent_error_json("invalid_connection"));
    };
    if path == "/passiapi/api/smarthome/agent/disconnect" {
        if to_bytes(request.into_body(), 4096).await.is_err() {
            return Ok(empty(StatusCode::PAYLOAD_TOO_LARGE));
        }
        let _ = agent_connection_change(state, &identity, &connection_id, false).await?;
        return Ok(empty(StatusCode::NO_CONTENT));
    }
    let Ok(bytes) = to_bytes(request.into_body(), 64 * 1024).await else {
        return Ok(empty(StatusCode::PAYLOAD_TOO_LARGE));
    };
    let Ok(payload) = serde_json::from_slice::<Value>(&bytes) else {
        return Ok(agent_error_json("invalid_request"));
    };
    let outcome = if path == "/passiapi/api/smarthome/agent/exchange" {
        agent_exchange(state, &identity, &connection_id, &payload).await?
    } else {
        crate::smarthome_schedules::agent_exchange_schedule(
            state,
            &identity,
            &connection_id,
            &payload,
        )
        .await?
    };
    Ok(match outcome {
        Ok(value) => axum::Json(value).into_response(),
        Err(code) => agent_error_json(code),
    })
}
pub(crate) async fn agent_connection_change(
    state: &SmartHomeState,
    identity: &AgentIdentity,
    connection: &str,
    connecting: bool,
) -> Result<bool, tokio_postgres::Error> {
    let mut db = state.database.lock().await;
    let tx = db.transaction().await?;
    // Even an obsolete disconnect participates in the same serialization as the reference.
    tx.batch_execute("SELECT pg_advisory_xact_lock(72417022153401)")
        .await?;
    let row = tx.query_opt(
        "SELECT \"OwnerId\",\"Generation\",\"TokenHash\",\"TokenExpiresAt\",\"ConnectionId\" FROM \"SmartHomes\" WHERE \"Id\"=$1",
        &[&identity.home],
    ).await?;
    let Some(row) = row else {
        return Ok(false);
    };
    if row.get::<_, i64>(1) != identity.generation {
        return Ok(false);
    }
    if connecting {
        let hash: Option<String> = row.get(2);
        if row.get::<_, Uuid>(0) != identity.owner
            || hash.as_deref().is_none_or(|hash| {
                !bool::from(hash.as_bytes().ct_eq(identity.token_hash.as_bytes()))
            })
            || row
                .get::<_, Option<DateTime<Utc>>>(3)
                .is_none_or(|expires| expires <= Utc::now())
        {
            return Ok(false);
        }
        let allowed: bool = tx.query_one(
            "SELECT EXISTS (SELECT 1 FROM \"SmartHomeOwners\" WHERE \"Id\"=1 AND \"OwnerId\"=$1) AND EXISTS (SELECT 1 FROM \"Users\" WHERE \"Guid\"=$1)",
            &[&identity.owner],
        ).await?.get(0);
        if !allowed {
            return Ok(false);
        }
    } else if row.get::<_, Option<String>>(4).as_deref() != Some(connection) {
        return Ok(false);
    }
    let now = Utc::now();
    tx.execute(
        "UPDATE \"SmartHomeCommands\" SET \"Status\"=CASE WHEN \"Status\"='queued' THEN 'expired' ELSE 'unknown' END,\"CompletedAt\"=$2,\"ErrorCode\"='connection_lost' WHERE \"HomeId\"=$1 AND \"Status\" IN ('queued','sent')",
        &[&identity.home, &now],
    ).await?;
    if connecting {
        tx.execute(
            "UPDATE \"SmartHomes\" SET \"ConnectionId\"=$2,\"ConnectedAt\"=$3,\"LastSeenAt\"=$3,\"AwaitingSnapshot\"=TRUE WHERE \"Id\"=$1",
            &[&identity.home, &connection, &now],
        ).await?;
    } else {
        tx.execute(
            "UPDATE \"SmartHomes\" SET \"ConnectionId\"=NULL WHERE \"Id\"=$1",
            &[&identity.home],
        )
        .await?;
    }
    tx.commit().await?;
    Ok(true)
}
fn dto_field<'a>(value: &'a Value, name: &str) -> Option<&'a Value> {
    value
        .as_object()?
        .iter()
        .rev()
        .find(|(key, _)| key.eq_ignore_ascii_case(name))
        .map(|(_, value)| value)
}
fn dto_date(value: Option<&Value>) -> Option<DateTime<Utc>> {
    DateTime::parse_from_rfc3339(value?.as_str()?)
        .ok()
        .map(|value| value.with_timezone(&Utc))
}
pub(crate) fn agent_identifier(value: Option<&str>) -> bool {
    value.is_some_and(|value| {
        !value.is_empty()
            && value.len() <= 80
            && value.as_bytes()[0].is_ascii_alphanumeric()
            && value
                .strip_suffix('\n')
                .unwrap_or(value)
                .bytes()
                .all(|byte| {
                    byte.is_ascii_alphanumeric() || matches!(byte, b'_' | b'.' | b':' | b'-')
                })
    })
}
fn snapshot_device(value: &Value) -> Value {
    let mut output = serde_json::Map::new();
    for name in [
        "Id",
        "Name",
        "Model",
        "Online",
        "Capabilities",
        "Power",
        "TemperatureCelsius",
        "UpdatedAt",
    ] {
        let default = match name {
            "Online" => json!(false),
            "Capabilities" => json!([]),
            "UpdatedAt" => json!("0001-01-01T00:00:00+00:00"),
            _ => Value::Null,
        };
        let mut field = dto_field(value, name).cloned().unwrap_or(default);
        if name == "UpdatedAt"
            && let Some(parsed) = field
                .as_str()
                .and_then(|text| DateTime::parse_from_rfc3339(text).ok())
        {
            field = json!(dotnet_offset_date(parsed));
        }
        output.insert(name.to_owned(), field);
    }
    Value::Object(output)
}
pub(crate) fn dotnet_offset_date(value: DateTime<chrono::FixedOffset>) -> String {
    let mut text = value.format("%Y-%m-%dT%H:%M:%S").to_string();
    let fraction = value.nanosecond() / 100;
    if fraction != 0 {
        text.push('.');
        text.push_str(format!("{fraction:07}").trim_end_matches('0'));
    }
    text.push_str(&value.format("%:z").to_string());
    text
}
pub(crate) async fn agent_exchange(
    state: &SmartHomeState,
    identity: &AgentIdentity,
    connection: &str,
    request: &Value,
) -> Result<Result<Value, &'static str>, Box<dyn std::error::Error + Send + Sync>> {
    let mut db = state.database.lock().await;
    let tx = db.transaction().await?;
    tx.batch_execute("SELECT pg_advisory_xact_lock(72417022153401)")
        .await?;
    let home_query = if state.has_schedules_schema {
        "SELECT \"OwnerId\",\"Generation\",\"TokenHash\",\"TokenExpiresAt\",\"ConnectionId\",\"ConnectedAt\",\"LastSeenAt\",\"SnapshotAt\",\"DevicesJson\"::text,\"SchedulesJson\"::text FROM \"SmartHomes\" WHERE \"Id\"=$1"
    } else {
        "SELECT \"OwnerId\",\"Generation\",\"TokenHash\",\"TokenExpiresAt\",\"ConnectionId\",\"ConnectedAt\",\"LastSeenAt\",\"SnapshotAt\",\"DevicesJson\"::text FROM \"SmartHomes\" WHERE \"Id\"=$1"
    };
    let row = tx.query_opt(home_query, &[&identity.home]).await?;
    let Some(row) = row else {
        return Ok(Err("invalid_agent"));
    };
    let hash: Option<String> = row.get(2);
    if row.get::<_, Uuid>(0) != identity.owner
        || row.get::<_, i64>(1) != identity.generation
        || hash
            .as_deref()
            .is_none_or(|hash| !bool::from(hash.as_bytes().ct_eq(identity.token_hash.as_bytes())))
        || row
            .get::<_, Option<DateTime<Utc>>>(3)
            .is_none_or(|expiry| expiry <= Utc::now())
    {
        return Ok(Err("invalid_agent"));
    }
    let allowed:bool = tx.query_one("SELECT EXISTS (SELECT 1 FROM \"SmartHomeOwners\" WHERE \"Id\"=1 AND \"OwnerId\"=$1) AND EXISTS (SELECT 1 FROM \"Users\" WHERE \"Guid\"=$1)", &[&identity.owner]).await?.get(0);
    if !allowed {
        return Ok(Err("forbidden"));
    }
    if row.get::<_, Option<String>>(4).as_deref() != Some(connection) {
        return Ok(Err("connection_replaced"));
    }
    let now = Utc::now();
    let now = now.with_nanosecond(now.nanosecond() / 100 * 100).unwrap();
    let snapshot = dto_date(dto_field(request, "SnapshotAt"));
    let empty = json!([]);
    let devices = dto_field(request, "Devices").unwrap_or(&empty).as_array();
    let results = dto_field(request, "Results").unwrap_or(&empty).as_array();
    if !request.is_object()
        || devices.is_none_or(|devices| devices.len() > 32)
        || results.is_none_or(|results| results.len() > 64)
        || snapshot.is_none_or(|snapshot| {
            snapshot < now - chrono::Duration::seconds(30)
                || snapshot > now + chrono::Duration::seconds(5)
                || row
                    .get::<_, Option<DateTime<Utc>>>(5)
                    .is_some_and(|connected| snapshot < connected)
                || row
                    .get::<_, Option<DateTime<Utc>>>(7)
                    .is_some_and(|previous| snapshot < previous)
        })
    {
        return Ok(Err("invalid_or_stale_snapshot"));
    }
    let snapshot = snapshot.unwrap();
    let results = results.unwrap();
    let devices = devices.unwrap();
    let mut ids = std::collections::HashSet::new();
    if devices.iter().any(|device| {
        device.is_null() || !ids.insert(dto_field(device, "Id").cloned().unwrap_or(Value::Null))
    }) {
        return Ok(Err("invalid_devices"));
    }
    let devices = devices.iter().map(snapshot_device).collect::<Vec<_>>();
    let previous: Value = serde_json::from_str(&row.get::<_, String>(8))?;
    for device in &devices {
        let name = device["Name"].as_str();
        let model = device["Model"].as_str();
        let capabilities = device["Capabilities"].as_array();
        let updated = dto_date(device.get("UpdatedAt"));
        let previous_updated = previous
            .as_array()
            .and_then(|list| list.iter().find(|old| old.get("Id") == device.get("Id")))
            .and_then(|old| dto_date(old.get("UpdatedAt")));
        let mut unique = std::collections::HashSet::new();
        if !agent_identifier(device["Id"].as_str())
            || name.is_none_or(|name| {
                name.trim().is_empty()
                    || name.encode_utf16().count() > 80
                    || name.chars().any(char::is_control)
            })
            || model.is_some_and(|model| model.encode_utf16().count() > 80)
            || capabilities.is_none_or(|capabilities| {
                capabilities.len() > 3
                    || capabilities.iter().any(|capability| {
                        !unique.insert(capability)
                            || !matches!(
                                capability.as_str(),
                                Some("power.read" | "power.set" | "temperature.read")
                            )
                    })
            })
            || updated.is_none_or(|updated| {
                updated > snapshot
                    || updated > now + chrono::Duration::seconds(5)
                    || updated < DateTime::UNIX_EPOCH
                    || previous_updated.is_some_and(|previous| updated < previous)
            })
            || (!device["Power"].is_null()
                && capabilities.is_none_or(|caps| !caps.contains(&json!("power.read"))))
            || (!device["TemperatureCelsius"].is_null()
                && (device["TemperatureCelsius"]
                    .as_f64()
                    .is_none_or(|temperature| {
                        !temperature.is_finite() || !(-100.0..=250.0).contains(&temperature)
                    })
                    || capabilities.is_none_or(|caps| !caps.contains(&json!("temperature.read")))))
        {
            return Ok(Err("invalid_device"));
        }
    }
    let mut result_ids = std::collections::HashSet::new();
    let mut duplicate = false;
    for result in results {
        let id = dto_field(result, "CommandId")
            .and_then(Value::as_str)
            .and_then(|id| Uuid::parse_str(id).ok());
        if !result.is_object()
            || id.is_none_or(|id| id.is_nil())
            || !matches!(
                dto_field(result, "Status").and_then(Value::as_str),
                Some("confirmed" | "failed" | "unknown")
            )
            || dto_field(result, "ErrorCode")
                .is_some_and(|error| !error.is_null() && !agent_identifier(error.as_str()))
        {
            return Ok(Err("invalid_result"));
        }
        if !result_ids.insert(id.unwrap()) {
            duplicate = true;
        }
    }
    if duplicate {
        return Ok(Err("duplicate_result"));
    }
    // Expiration precedes heartbeat renewal. All later domain failures drop this transaction.
    let online = row
        .get::<_, Option<DateTime<Utc>>>(6)
        .is_some_and(|last| last >= now - chrono::Duration::seconds(20))
        && row
            .get::<_, Option<DateTime<Utc>>>(3)
            .is_some_and(|expiry| expiry > now);
    let reason = if online {
        "command_timeout"
    } else {
        "connection_lost"
    };
    tx.execute("UPDATE \"SmartHomeCommands\" SET \"Status\"=CASE WHEN \"Status\"='queued' THEN 'expired' ELSE 'unknown' END,\"CompletedAt\"=$2,\"ErrorCode\"=$3 WHERE \"HomeId\"=$1 AND \"Status\" IN ('queued','sent') AND (NOT $4 OR \"ExpiresAt\"<=$2)", &[&identity.home,&now,&reason,&online]).await?;
    let stored = serde_json::to_string(&devices)?;
    if state.has_schedules_schema {
        let schedules_json = crate::smarthome_schedules::invalidate_absent_schedules(
            &devices,
            &row.get::<_, String>(9),
        )
        .to_string();
        tx.execute("UPDATE \"SmartHomes\" SET \"LastSeenAt\"=$2,\"SnapshotAt\"=$3,\"AwaitingSnapshot\"=FALSE,\"DevicesJson\"=$4::text::jsonb,\"SchedulesJson\"=$5::text::jsonb WHERE \"Id\"=$1", &[&identity.home,&now,&snapshot,&stored,&schedules_json]).await?;
    } else {
        tx.execute("UPDATE \"SmartHomes\" SET \"LastSeenAt\"=$2,\"SnapshotAt\"=$3,\"AwaitingSnapshot\"=FALSE,\"DevicesJson\"=$4::text::jsonb WHERE \"Id\"=$1", &[&identity.home,&now,&snapshot,&stored]).await?;
    }
    for result in results {
        let id = Uuid::parse_str(
            dto_field(result, "CommandId")
                .and_then(Value::as_str)
                .unwrap(),
        )?;
        let result_query = if state.has_schedules_schema {
            "SELECT \"ConnectionId\",\"Status\",\"DeviceId\",\"SentAt\",\"On\",\"Operation\" FROM \"SmartHomeCommands\" WHERE \"Id\"=$1 AND \"HomeId\"=$2"
        } else {
            "SELECT \"ConnectionId\",\"Status\",\"DeviceId\",\"SentAt\",\"On\" FROM \"SmartHomeCommands\" WHERE \"Id\"=$1 AND \"HomeId\"=$2"
        };
        let command = tx.query_opt(result_query, &[&id, &identity.home]).await?;
        let Some(command) = command else {
            return Ok(Err("unknown_command"));
        };
        if state.has_schedules_schema && command.get::<_, String>(5) != "power.set" {
            return Ok(Err("command_operation_mismatch"));
        }
        if command.get::<_, Option<String>>(0).as_deref() != Some(connection) {
            return Ok(Err("command_connection_mismatch"));
        }
        if command.get::<_, String>(1) != "sent" {
            continue;
        }
        let power = dto_field(result, "Power").and_then(Value::as_bool);
        let observed = dto_date(dto_field(result, "ObservedAt"));
        let device_id: String = command.get(2);
        let sent: Option<DateTime<Utc>> = command.get(3);
        let device = devices
            .iter()
            .find(|device| device["Id"].as_str() == Some(&device_id));
        let readback = power.is_some()
            && observed.zip(sent).is_some_and(|(observed, sent)| {
                observed >= sent
                    && observed <= now + chrono::Duration::seconds(5)
                    && device.is_some_and(|device| {
                        device["Online"].as_bool() == Some(true)
                            && dto_date(device.get("UpdatedAt"))
                                .is_some_and(|updated| updated >= observed)
                            && device["Power"].as_bool() == power
                    })
            });
        let requested = dto_field(result, "Status").and_then(Value::as_str).unwrap();
        let status = if requested == "confirmed" {
            if !readback {
                "unknown"
            } else if power == Some(command.get::<_, bool>(4)) {
                "confirmed"
            } else {
                "failed"
            }
        } else {
            requested
        };
        let error = if status == "confirmed" {
            None
        } else {
            Some(
                dto_field(result, "ErrorCode")
                    .and_then(Value::as_str)
                    .unwrap_or(if status == "unknown" {
                        "unconfirmed_result"
                    } else {
                        "device_rejected"
                    }),
            )
        };
        tx.execute("UPDATE \"SmartHomeCommands\" SET \"Status\"=$2,\"CompletedAt\"=$3,\"ErrorCode\"=$4 WHERE \"Id\"=$1", &[&id,&status,&now,&error]).await?;
    }
    let mut outgoing = Vec::new();
    let pending_query = if state.has_schedules_schema {
        "SELECT \"Id\",\"HomeId\",\"DeviceId\",\"On\",\"CreatedAt\",\"ExpiresAt\",\"SentAt\",\"Status\",\"CompletedAt\",\"ErrorCode\",\"ConnectionId\" FROM \"SmartHomeCommands\" WHERE \"HomeId\"=$1 AND \"Status\"='queued' AND \"Operation\"='power.set' ORDER BY \"CreatedAt\""
    } else {
        "SELECT \"Id\",\"HomeId\",\"DeviceId\",\"On\",\"CreatedAt\",\"ExpiresAt\",\"SentAt\",\"Status\",\"CompletedAt\",\"ErrorCode\",\"ConnectionId\" FROM \"SmartHomeCommands\" WHERE \"HomeId\"=$1 AND \"Status\"='queued' ORDER BY \"CreatedAt\""
    };
    for command in tx.query(pending_query, &[&identity.home]).await? {
        let id: Uuid = command.get(0);
        let device_id: String = command.get(2);
        let device = devices
            .iter()
            .find(|device| device["Id"].as_str() == Some(&device_id));
        let available = device.is_some_and(|device| {
            device["Online"].as_bool() == Some(true)
                && !device["Power"].is_null()
                && dto_date(device.get("UpdatedAt"))
                    .is_some_and(|updated| updated >= now - chrono::Duration::seconds(30))
                && device["Capabilities"].as_array().is_some_and(|caps| {
                    caps.contains(&json!("power.read")) && caps.contains(&json!("power.set"))
                })
        });
        if command.get::<_, DateTime<Utc>>(5) <= now
            || command.get::<_, Option<String>>(10).as_deref() != Some(connection)
            || !available
        {
            tx.execute("UPDATE \"SmartHomeCommands\" SET \"Status\"='expired',\"CompletedAt\"=$2,\"ErrorCode\"='device_unavailable' WHERE \"Id\"=$1", &[&id,&now]).await?;
        } else {
            tx.execute(
                "UPDATE \"SmartHomeCommands\" SET \"Status\"='sent',\"SentAt\"=$2 WHERE \"Id\"=$1",
                &[&id, &now],
            )
            .await?;
            let mut dto = if state.has_schedules_schema {
                crate::smarthome_schedules::command_projection_with_schedule(
                    &command,
                    None,
                    "power.set",
                    None,
                )
            } else {
                command_projection(&command, None)
            };
            dto["status"] = json!("sent");
            dto["sentAt"] = json!(date(now));
            outgoing.push(dto);
        }
    }
    tx.commit().await?;
    Ok(Ok(json!({"serverTime":date(now),"commands":outgoing})))
}
pub(crate) enum DeviceAction {
    Power,
    ScheduleReplace,
    ScheduleResume,
}

async fn detect_schedules_schema(database: &crate::pg_pool::DbPool) -> bool {
    let db = database.lock().await;
    db.query_one(
        "SELECT COUNT(DISTINCT column_name) FROM information_schema.columns WHERE table_schema='public' AND ((table_name='SmartHomes' AND column_name='SchedulesJson') OR (table_name='SmartHomeCommands' AND column_name IN ('Operation','PayloadJson')))",
        &[],
    )
    .await
    .map(|row| row.get::<_, i64>(0) == 3)
    .unwrap_or(false)
}

// Match routing case-insensitively while preserving the once-decoded device identifier.
pub(crate) fn device_action_route(path: &str) -> Option<(Uuid, String, DeviceAction)> {
    let segments = path.trim_end_matches('/').split('/').collect::<Vec<_>>();
    if segments.len() < 9
        || !segments[4].eq_ignore_ascii_case("homes")
        || !segments[6].eq_ignore_ascii_case("devices")
    {
        return None;
    }
    let action = if segments.len() == 9 && segments[8].eq_ignore_ascii_case("power") {
        DeviceAction::Power
    } else if segments.len() == 9 && segments[8].eq_ignore_ascii_case("schedule") {
        DeviceAction::ScheduleReplace
    } else if segments.len() == 10
        && segments[8].eq_ignore_ascii_case("schedule")
        && segments[9].eq_ignore_ascii_case("resume")
    {
        DeviceAction::ScheduleResume
    } else {
        return None;
    };
    let home = Uuid::parse_str(segments[5]).ok()?;
    let raw = segments[7].as_bytes();
    let mut decoded = Vec::new();
    let mut index = 0;
    while index < raw.len() {
        if raw[index] == b'%' {
            let high = char::from(*raw.get(index + 1)?).to_digit(16)?;
            let low = char::from(*raw.get(index + 2)?).to_digit(16)?;
            decoded.push((high * 16 + low) as u8);
            index += 3;
        } else {
            decoded.push(raw[index]);
            index += 1;
        }
    }
    Some((home, String::from_utf8(decoded).ok()?, action))
}
fn command_projection(row: &tokio_postgres::Row, completed: Option<DateTime<Utc>>) -> Value {
    json!({"id":row.get::<_,Uuid>(0),"homeId":row.get::<_,Uuid>(1),"deviceId":row.get::<_,String>(2),"operation":"power.set","on":row.get::<_,bool>(3),
        "createdAt":date(row.get(4)),"expiresAt":date(row.get(5)),"sentAt":optdate(row.get(6)),"status":row.get::<_,String>(7),
        "completedAt":optdate(completed.or_else(||row.get(8))),"errorCode":row.get::<_,Option<String>>(9)})
}
async fn queue_power(
    state: &SmartHomeState,
    owner: Uuid,
    home: Uuid,
    device: &str,
    id: Uuid,
    on: bool,
) -> Result<Response, Box<dyn std::error::Error + Send + Sync>> {
    let error = |status, code| (status, axum::Json(json!({"error":code}))).into_response();
    let mut db = state.database.lock().await;
    let tx = db.transaction().await?;
    tx.batch_execute("SELECT pg_advisory_xact_lock(72417022153401)")
        .await?;
    let allowed:bool=tx.query_one("SELECT EXISTS (SELECT 1 FROM \"SmartHomeOwners\" WHERE \"Id\"=1 AND \"OwnerId\"=$1) AND EXISTS (SELECT 1 FROM \"Users\" WHERE \"Guid\"=$1)",&[&owner]).await?.get(0);
    if !allowed {
        return Ok(error(StatusCode::FORBIDDEN, "forbidden"));
    }
    let row=tx.query_opt("SELECT \"ConnectionId\",\"TokenHash\",\"TokenExpiresAt\",\"LastSeenAt\",\"SnapshotAt\",\"ConnectedAt\",\"AwaitingSnapshot\",\"DevicesJson\"::text FROM \"SmartHomes\" WHERE \"Id\"=$1 AND \"OwnerId\"=$2",&[&home,&owner]).await?;
    let Some(row) = row else {
        return Ok(error(StatusCode::NOT_FOUND, "home_not_found"));
    };
    if id.is_nil()
        || device.is_empty()
        || device.len() > 80
        || !device.as_bytes()[0].is_ascii_alphanumeric()
        // .NET's non-multiline regex `$` also matches before one final newline.
        || !device.strip_suffix('\n').unwrap_or(device)
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || matches!(b, b'_' | b'.' | b':' | b'-'))
    {
        return Ok(error(StatusCode::BAD_REQUEST, "invalid_command"));
    }
    let command_sql = if state.has_schedules_schema {
        "SELECT \"Id\",\"HomeId\",\"DeviceId\",\"On\",\"CreatedAt\",\"ExpiresAt\",\"SentAt\",\"Status\",\"CompletedAt\",\"ErrorCode\",\"Operation\",\"PayloadJson\"::text FROM \"SmartHomeCommands\" WHERE \"Id\"=$1"
    } else {
        "SELECT \"Id\",\"HomeId\",\"DeviceId\",\"On\",\"CreatedAt\",\"ExpiresAt\",\"SentAt\",\"Status\",\"CompletedAt\",\"ErrorCode\" FROM \"SmartHomeCommands\" WHERE \"Id\"=$1"
    };
    let existing = tx.query_opt(command_sql, &[&id]).await?;
    if let Some(command) = &existing
        && (command.get::<_, Uuid>(1) != home
            || command.get::<_, String>(2) != device
            || (state.has_schedules_schema && command.get::<_, String>(10) != "power.set")
            || command.get::<_, bool>(3) != on)
    {
        return Ok(error(StatusCode::CONFLICT, "command_id_conflict"));
    }
    let now = Utc::now();
    let now = now.with_nanosecond(now.nanosecond() / 100 * 100).unwrap();
    let connection: Option<String> = row.get(0);
    let last: Option<DateTime<Utc>> = row.get(3);
    let snapshot: Option<DateTime<Utc>> = row.get(4);
    let connected: Option<DateTime<Utc>> = row.get(5);
    let online = connection.is_some()
        && row.get::<_, Option<String>>(1).is_some()
        && row
            .get::<_, Option<DateTime<Utc>>>(2)
            .is_some_and(|v| v > now)
        && last.is_some_and(|v| v >= now - chrono::Duration::seconds(20));
    let reason = if online {
        "command_timeout"
    } else {
        "connection_lost"
    };
    let changed=tx.query("UPDATE \"SmartHomeCommands\" SET \"Status\"=CASE WHEN \"Status\"='queued' THEN 'expired' ELSE 'unknown' END,\"CompletedAt\"=$2,\"ErrorCode\"=$3 WHERE \"HomeId\"=$1 AND \"Status\" IN ('queued','sent') AND (NOT $4 OR \"ExpiresAt\"<=$2) RETURNING \"Id\"",&[&home,&now,&reason,&online]).await?.iter().map(|r|r.get::<_,Uuid>(0)).collect::<Vec<_>>();
    if existing.is_some() {
        let current = tx.query_one(command_sql, &[&id]).await?;
        let dto = if state.has_schedules_schema {
            let op: String = current.get(10);
            let payload_raw: Option<String> = current.get(11);
            crate::smarthome_schedules::command_projection_with_schedule(
                &current,
                changed.contains(&id).then_some(now),
                &op,
                payload_raw.as_deref(),
            )
        } else {
            command_projection(&current, changed.contains(&id).then_some(now))
        };
        tx.commit().await?;
        return Ok(axum::Json(dto).into_response());
    }
    let fresh = online
        && !row.get::<_, bool>(6)
        && snapshot.zip(connected).is_some_and(|(s, c)| s >= c)
        && snapshot.is_some_and(|s| s >= now - chrono::Duration::seconds(30));
    // Error responses intentionally drop the transaction: preliminary expiry must roll back.
    if !fresh {
        return Ok(error(StatusCode::CONFLICT, "home_offline_or_stale"));
    }
    let devices: Value = serde_json::from_str(&row.get::<_, String>(7))?;
    let matches = devices
        .as_array()
        .ok_or("Invalid device snapshot")?
        .iter()
        .filter(|d| d.get("Id").and_then(Value::as_str) == Some(device))
        .collect::<Vec<_>>();
    if matches.len() > 1 {
        return Err("Duplicate device identifier".into());
    }
    let Some(target) = matches.first() else {
        return Ok(error(
            StatusCode::BAD_REQUEST,
            "unsupported_device_operation",
        ));
    };
    let capabilities = match target.get("Capabilities") {
        None => &[][..], // DeviceDto initializes an omitted property to an empty array.
        Some(value) => value
            .as_array()
            .ok_or("Invalid device capabilities")?
            .as_slice(),
    };
    if !capabilities.iter().any(|v| v.as_str() == Some("power.set"))
        || !capabilities
            .iter()
            .any(|v| v.as_str() == Some("power.read"))
    {
        return Ok(error(
            StatusCode::BAD_REQUEST,
            "unsupported_device_operation",
        ));
    }
    let updated = target
        .get("UpdatedAt")
        .and_then(Value::as_str)
        .and_then(|v| DateTime::parse_from_rfc3339(v).ok());
    if target.get("Online").and_then(Value::as_bool) != Some(true)
        || target.get("Power").and_then(Value::as_bool).is_none()
        || updated.is_none_or(|v| v < now - chrono::Duration::seconds(30))
    {
        return Ok(error(StatusCode::CONFLICT, "device_offline_or_stale"));
    }
    let pending:bool=tx.query_one("SELECT EXISTS (SELECT 1 FROM \"SmartHomeCommands\" WHERE \"HomeId\"=$1 AND \"DeviceId\"=$2 AND \"Status\" IN ('queued','sent') AND \"ExpiresAt\">$3)",&[&home,&device,&now]).await?.get(0);
    if pending {
        return Ok(error(StatusCode::CONFLICT, "command_in_progress"));
    }
    let expires = now + chrono::Duration::seconds(30);
    tx.execute("INSERT INTO \"SmartHomeCommands\" (\"Id\",\"HomeId\",\"DeviceId\",\"On\",\"CreatedAt\",\"ExpiresAt\",\"Status\",\"ConnectionId\") VALUES ($1,$2,$3,$4,$5,$6,'queued',$7)",&[&id,&home,&device,&on,&now,&expires,&connection]).await?;
    tx.commit().await?;
    let mut dto = json!({"id":id,"homeId":home,"deviceId":device,"operation":"power.set","on":on,"createdAt":date(now),"expiresAt":date(expires),"sentAt":null,"status":"queued","completedAt":null,"errorCode":null});
    if state.has_schedules_schema {
        dto["expectedVersion"] = Value::Null;
        dto["expectedRuntimeRevision"] = Value::Null;
        dto["configuration"] = Value::Null;
    }
    Ok(axum::Json(dto).into_response())
}
async fn owner_home_lifecycle(
    state: &SmartHomeState,
    owner: Uuid,
    home: Uuid,
    reenroll: bool,
) -> Result<Response, Box<dyn std::error::Error + Send + Sync>> {
    let secret = if reenroll {
        let mut random = [0u8; 32];
        OsRng.try_fill_bytes(&mut random)?;
        Some(URL_SAFE_NO_PAD.encode(random))
    } else {
        None
    };
    let mut db = state.database.lock().await;
    let tx = db.transaction().await?;
    tx.batch_execute("SELECT pg_advisory_xact_lock(72417022153401)")
        .await?;
    let allowed: bool = tx.query_one(
        "SELECT EXISTS (SELECT 1 FROM \"SmartHomeOwners\" WHERE \"Id\"=1 AND \"OwnerId\"=$1) AND EXISTS (SELECT 1 FROM \"Users\" WHERE \"Guid\"=$1)",
        &[&owner],
    ).await?.get(0);
    if !allowed {
        return Ok((
            StatusCode::FORBIDDEN,
            axum::Json(json!({"error":"forbidden"})),
        )
            .into_response());
    }
    let exists: bool = tx
        .query_one(
            "SELECT EXISTS (SELECT 1 FROM \"SmartHomes\" WHERE \"Id\"=$1 AND \"OwnerId\"=$2)",
            &[&home, &owner],
        )
        .await?
        .get(0);
    if !exists {
        return Ok((
            StatusCode::NOT_FOUND,
            axum::Json(json!({"error":"home_not_found"})),
        )
            .into_response());
    }
    let now = Utc::now();
    let now = now.with_nanosecond(now.nanosecond() / 100 * 100).unwrap();
    // Both future and overdue pending commands end when the connection is invalidated.
    tx.execute(
        "UPDATE \"SmartHomeCommands\" SET \"Status\"=CASE WHEN \"Status\"='queued' THEN 'expired' ELSE 'unknown' END,\"CompletedAt\"=$2,\"ErrorCode\"='connection_lost' WHERE \"HomeId\"=$1 AND \"Status\" IN ('queued','sent')",
        &[&home, &now],
    ).await?;
    tx.execute(
        // Match the reference's unchecked Int64 increment, including its wrap boundary.
        "UPDATE \"SmartHomes\" SET \"TokenHash\"=NULL,\"TokenExpiresAt\"=NULL,\"ConnectionId\"=NULL,\"Generation\"=CASE WHEN \"Generation\"=9223372036854775807 THEN -9223372036854775808 ELSE \"Generation\"+1 END WHERE \"Id\"=$1",
        &[&home],
    ).await?;
    let response = if let Some(secret) = secret {
        // The reference samples a new clock after invalidation for the replacement invitation.
        let now = Utc::now();
        let expires = now.with_nanosecond(now.nanosecond() / 100 * 100).unwrap()
            + chrono::Duration::minutes(10);
        let hash = Sha256::digest(secret.as_bytes())
            .iter()
            .map(|b| format!("{b:02X}"))
            .collect::<String>();
        tx.execute(
            "UPDATE \"SmartHomes\" SET \"EnrollmentHash\"=$2,\"EnrollmentExpiresAt\"=$3 WHERE \"Id\"=$1",
            &[&home,&hash,&expires],
        ).await?;
        axum::Json(json!({"homeId":home,"enrollmentSecret":secret,"expiresAt":date(expires)}))
            .into_response()
    } else {
        tx.execute("UPDATE \"SmartHomes\" SET \"EnrollmentHash\"=NULL,\"EnrollmentExpiresAt\"=NULL WHERE \"Id\"=$1", &[&home]).await?;
        empty(StatusCode::NO_CONTENT)
    };
    tx.commit().await?;
    Ok(response)
}
async fn create_home(
    state: &SmartHomeState,
    owner: Uuid,
    name: &str,
) -> Result<Response, Box<dyn std::error::Error + Send + Sync>> {
    let id = Uuid::new_v4();
    let mut random = [0u8; 32];
    OsRng.try_fill_bytes(&mut random)?;
    let secret = URL_SAFE_NO_PAD.encode(random);
    let hash = Sha256::digest(secret.as_bytes())
        .iter()
        .map(|b| format!("{b:02X}"))
        .collect::<String>();
    let mut db = state.database.lock().await;
    let tx = db.transaction().await?;
    tx.batch_execute("SELECT pg_advisory_xact_lock(72417022153401)")
        .await?;
    let allowed: bool = tx.query_one(
        "SELECT EXISTS (SELECT 1 FROM \"SmartHomeOwners\" WHERE \"Id\"=1 AND \"OwnerId\"=$1) AND EXISTS (SELECT 1 FROM \"Users\" WHERE \"Guid\"=$1)",
        &[&owner],
    ).await?.get(0);
    if !allowed {
        return Ok((
            StatusCode::FORBIDDEN,
            axum::Json(json!({"error":"forbidden"})),
        )
            .into_response());
    }
    let count: i64 = tx
        .query_one(
            "SELECT COUNT(*) FROM \"SmartHomes\" WHERE \"OwnerId\"=$1",
            &[&owner],
        )
        .await?
        .get(0);
    if count >= 10 {
        return Ok((
            StatusCode::CONFLICT,
            axum::Json(json!({"error":"home_limit"})),
        )
            .into_response());
    }
    let now = Utc::now();
    let expires =
        now.with_nanosecond(now.nanosecond() / 100 * 100).unwrap() + chrono::Duration::minutes(10);
    tx.execute(
        "INSERT INTO \"SmartHomes\" (\"Id\",\"OwnerId\",\"Name\",\"Generation\",\"EnrollmentHash\",\"EnrollmentExpiresAt\",\"AwaitingSnapshot\",\"DevicesJson\") VALUES ($1,$2,$3,1,$4,$5,FALSE,'[]'::jsonb)",
        &[&id,&owner,&name.trim(),&hash,&expires],
    ).await?;
    tx.commit().await?;
    Ok(
        axum::Json(json!({"homeId":id,"enrollmentSecret":secret,"expiresAt":date(expires)}))
            .into_response(),
    )
}
pub(crate) fn date(value: DateTime<Utc>) -> String {
    let mut s = value.format("%Y-%m-%dT%H:%M:%S").to_string();
    let fraction = value.nanosecond() / 100;
    if fraction != 0 {
        s.push('.');
        s.push_str(format!("{fraction:07}").trim_end_matches('0'));
    }
    s.push_str("+00:00");
    s
}
pub(crate) fn optdate(value: Option<DateTime<Utc>>) -> Value {
    value.map(|d| json!(date(d))).unwrap_or(Value::Null)
}
async fn dashboard(
    state: &SmartHomeState,
    owner: Uuid,
) -> Result<Value, Box<dyn std::error::Error + Send + Sync>> {
    let mut db = state.database.lock().await;
    let tx = db.transaction().await?;
    tx.batch_execute("SELECT pg_advisory_xact_lock(72417022153401)")
        .await?;
    let allowed:bool=tx.query_one("SELECT EXISTS (SELECT 1 FROM \"SmartHomeOwners\" WHERE \"Id\"=1 AND \"OwnerId\"=$1) AND EXISTS (SELECT 1 FROM \"Users\" WHERE \"Guid\"=$1)",&[&owner]).await?.get(0);
    if !allowed {
        return Err("Owner changed".into());
    }
    let now = Utc::now();
    let now = now.with_nanosecond(now.nanosecond() / 100 * 100).unwrap();
    let homes_sql = if state.has_schedules_schema {
        "SELECT \"Id\",\"Name\",\"ConnectionId\",\"TokenHash\",\"TokenExpiresAt\",\"LastSeenAt\",\"SnapshotAt\",\"ConnectedAt\",\"AwaitingSnapshot\",\"DevicesJson\"::text,\"SchedulesJson\"::text FROM \"SmartHomes\" WHERE \"OwnerId\"=$1 ORDER BY \"Name\""
    } else {
        "SELECT \"Id\",\"Name\",\"ConnectionId\",\"TokenHash\",\"TokenExpiresAt\",\"LastSeenAt\",\"SnapshotAt\",\"ConnectedAt\",\"AwaitingSnapshot\",\"DevicesJson\"::text FROM \"SmartHomes\" WHERE \"OwnerId\"=$1 ORDER BY \"Name\""
    };
    let rows = tx.query(homes_sql, &[&owner]).await?;
    let mut homes = Vec::new();
    for row in rows {
        let id: Uuid = row.get(0);
        let connection_id: Option<String> = row.get(2);
        let last: Option<DateTime<Utc>> = row.get(5);
        let snapshot: Option<DateTime<Utc>> = row.get(6);
        let connected: Option<DateTime<Utc>> = row.get(7);
        let online = connection_id.is_some()
            && row.get::<_, Option<String>>(3).is_some()
            && row
                .get::<_, Option<DateTime<Utc>>>(4)
                .is_some_and(|v| v > now)
            && last.is_some_and(|v| v >= now - chrono::Duration::seconds(20));
        let fresh = online
            && !row.get::<_, bool>(8)
            && snapshot.zip(connected).is_some_and(|(s, c)| s >= c)
            && snapshot.is_some_and(|s| s >= now - chrono::Duration::seconds(30));
        let reason = if online {
            "command_timeout"
        } else {
            "connection_lost"
        };
        let changed=tx.query("UPDATE \"SmartHomeCommands\" SET \"Status\"=CASE WHEN \"Status\"='queued' THEN 'expired' ELSE 'unknown' END,\"CompletedAt\"=$2,\"ErrorCode\"=$3 WHERE \"HomeId\"=$1 AND \"Status\" IN ('queued','sent') AND (NOT $4 OR \"ExpiresAt\"<=$2) RETURNING \"Id\"",&[&id,&now,&reason,&online]).await?.iter().map(|r|r.get::<_,Uuid>(0)).collect::<Vec<_>>();
        let mut commands = Vec::new();
        let commands_sql = if state.has_schedules_schema {
            "SELECT \"Id\",\"HomeId\",\"DeviceId\",\"On\",\"CreatedAt\",\"ExpiresAt\",\"SentAt\",\"Status\",\"CompletedAt\",\"ErrorCode\",\"Operation\",\"PayloadJson\"::text FROM \"SmartHomeCommands\" WHERE \"HomeId\"=$1 ORDER BY \"CreatedAt\" DESC LIMIT 100"
        } else {
            "SELECT \"Id\",\"DeviceId\",\"On\",\"CreatedAt\",\"ExpiresAt\",\"SentAt\",\"Status\",\"CompletedAt\",\"ErrorCode\" FROM \"SmartHomeCommands\" WHERE \"HomeId\"=$1 ORDER BY \"CreatedAt\" DESC LIMIT 100"
        };
        for c in tx.query(commands_sql, &[&id]).await? {
            if state.has_schedules_schema {
                let cid: Uuid = c.get(0);
                let op: String = c.get(10);
                let payload_raw: Option<String> = c.get(11);
                commands.push(
                    crate::smarthome_schedules::command_projection_with_schedule(
                        &c,
                        changed.contains(&cid).then_some(now),
                        &op,
                        payload_raw.as_deref(),
                    ),
                );
            } else {
                let cid: Uuid = c.get(0);
                commands.push(json!({"id":cid,"homeId":id,"deviceId":c.get::<_,String>(1),"operation":"power.set","on":c.get::<_,bool>(2),"createdAt":date(c.get(3)),"expiresAt":date(c.get(4)),"sentAt":optdate(c.get(5)),"status":c.get::<_,String>(6),"completedAt":if changed.contains(&cid){json!(date(now))}else{optdate(c.get(7))},"errorCode":c.get::<_,Option<String>>(8)}));
            }
        }
        let raw: Value = serde_json::from_str(&row.get::<_, String>(9))?;
        let mut devices = Vec::new();
        let empty_devices = Vec::new();
        let raw_devices = raw.as_array().unwrap_or(&empty_devices);
        for d in raw_devices {
            devices.push(json!({"id":d.get("Id"),"name":d.get("Name"),"model":d.get("Model"),"online":d.get("Online").and_then(Value::as_bool).unwrap_or(false),"capabilities":d.get("Capabilities").cloned().unwrap_or(json!([])),"power":d.get("Power"),"temperatureCelsius":d.get("TemperatureCelsius"),"updatedAt":d.get("UpdatedAt")}));
        }
        let mut home_dto = json!({"id":id,"name":row.get::<_,String>(1),"online":online,"lastSeenAt":optdate(last),"snapshotAt":optdate(snapshot),"stale":!fresh,"devices":devices,"commands":commands});
        if state.has_schedules_schema {
            let schedules_json: String = row.get(10);
            home_dto["schedules"] = Value::Array(crate::smarthome_schedules::schedule_views(
                fresh,
                connection_id.as_deref(),
                connected,
                raw_devices,
                &schedules_json,
                now,
            ));
        }
        homes.push(home_dto);
    }
    tx.commit().await?;
    Ok(json!({"serverTime":date(now),"homes":homes}))
}

#[cfg(test)]
mod snapshot_date_tests {
    use super::*;

    #[test]
    fn stored_device_dates_use_ticks_and_preserve_offset() {
        for (input, expected) in [
            (
                "2025-01-01T02:00:00.0000000+02:00",
                "2025-01-01T02:00:00+02:00",
            ),
            (
                "2025-01-01T00:00:00.1200000Z",
                "2025-01-01T00:00:00.12+00:00",
            ),
            (
                "2025-01-01T00:00:00.1234567-03:30",
                "2025-01-01T00:00:00.1234567-03:30",
            ),
            (
                "2025-01-01T00:00:00.0000001+00:00",
                "2025-01-01T00:00:00.0000001+00:00",
            ),
        ] {
            assert_eq!(
                snapshot_device(&json!({"updatedAt":input}))["UpdatedAt"],
                json!(expected)
            );
        }
    }
}

#[cfg(test)]
mod production_config_tests {
    use super::{validate_production_database, validate_production_issuer};

    #[test]
    fn production_database_rejects_synthetic_identity() {
        assert!(
            validate_production_database("postgresql://passi:secret@database:5432/passi").is_ok()
        );
        assert!(
            validate_production_database(
                "postgresql://passi_contract:secret@127.0.0.1:15432/passi_smarthome_contract_x"
            )
            .is_err()
        );
        for invalid in [
            "mysql://passi:secret@database:3306/passi",
            "postgresql://database/passi",
            "postgresql://passi@database:5432/passi",
            "postgresql://passi:secret@database:5432/",
            "postgresql://passi:secret@database:5432/passi?sslmode=disable",
        ] {
            assert!(validate_production_database(invalid).is_err(), "{invalid}");
        }
    }

    #[test]
    fn production_issuer_requires_https_or_loopback_http() {
        assert!(validate_production_issuer("https://passi.cloud").is_ok());
        assert!(validate_production_issuer("http://127.0.0.1:15000").is_ok());
        for invalid in [
            "http://passi.cloud",
            "https://passi.cloud/openidc",
            "https://user:secret@passi.cloud",
            "https://passi.cloud?x=1",
            "https://passi.cloud#fragment",
        ] {
            assert!(validate_production_issuer(invalid).is_err(), "{invalid}");
        }
    }
}

#[cfg(test)]
mod agent_http_tests {
    use super::{agent_connection_header, agent_error_status};
    use axum::http::{HeaderMap, StatusCode};

    #[test]
    fn connection_header_accepts_single_printable_ascii_token() {
        let mut headers = HeaderMap::new();
        assert_eq!(agent_connection_header(&headers), None);

        headers.insert("x-agent-connection-id", "conn_123-ABC".parse().unwrap());
        assert_eq!(agent_connection_header(&headers), Some("conn_123-ABC"));

        headers.append("x-agent-connection-id", "second".parse().unwrap());
        assert_eq!(agent_connection_header(&headers), None);

        let mut empty = HeaderMap::new();
        empty.insert("x-agent-connection-id", "".parse().unwrap());
        assert_eq!(agent_connection_header(&empty), None);

        let mut too_long = HeaderMap::new();
        too_long.insert("x-agent-connection-id", "a".repeat(129).parse().unwrap());
        assert_eq!(agent_connection_header(&too_long), None);
    }

    #[test]
    fn agent_error_statuses_distinguish_auth_conflict_not_found_and_bad_request() {
        assert_eq!(
            agent_error_status("invalid_agent"),
            StatusCode::UNAUTHORIZED
        );
        assert_eq!(agent_error_status("forbidden"), StatusCode::FORBIDDEN);
        assert_eq!(agent_error_status("unknown_command"), StatusCode::NOT_FOUND);
        assert_eq!(
            agent_error_status("connection_replaced"),
            StatusCode::CONFLICT
        );
        assert_eq!(
            agent_error_status("invalid_or_stale_snapshot"),
            StatusCode::CONFLICT
        );
        assert_eq!(
            agent_error_status("stale_schedule_version"),
            StatusCode::CONFLICT
        );
        assert_eq!(
            agent_error_status("invalid_connection"),
            StatusCode::BAD_REQUEST
        );
        assert_eq!(
            agent_error_status("invalid_request"),
            StatusCode::BAD_REQUEST
        );
    }
}

#[cfg(test)]
mod forwarded_tests {
    use super::forwarded_client;
    use axum::http::HeaderMap;

    #[test]
    fn forwarded_client_uses_the_rightmost_valid_address() {
        let mut headers = HeaderMap::new();
        assert_eq!(forwarded_client(&headers), None);
        headers.insert("x-forwarded-for", "198.51.100.7".parse().unwrap());
        assert_eq!(
            forwarded_client(&headers).map(|ip| ip.to_string()),
            Some("198.51.100.7".into())
        );
        headers.insert(
            "x-forwarded-for",
            "203.0.113.9, 198.51.100.7, invalid".parse().unwrap(),
        );
        assert_eq!(
            forwarded_client(&headers).map(|ip| ip.to_string()),
            Some("198.51.100.7".into())
        );
    }
}

#[cfg(test)]
mod signing_key_tests {
    use super::*;
    use crate::signing_keys::test_support::{Issuer, permit_refresh};
    #[tokio::test]
    #[ignore = "requires PASSI_TEST_RECOVERY_POSTGRES isolated PostgreSQL"]
    async fn smarthome_authentication_observes_rotated_revoked_and_unavailable_keys() {
        let peer = Issuer::start().await;
        let database = crate::pg_pool::DbPool::connect(
            &std::env::var("PASSI_TEST_RECOVERY_POSTGRES").unwrap(),
            1,
        )
        .await
        .unwrap();
        let state = SmartHomeState {
            database,
            issuer: format!("{}openidc", peer.origin),
            audience: "test-client".into(),
            client: reqwest::Client::builder().no_proxy().build().unwrap(),
            keys: Default::default(),
            certificate: None,
            private_key: None,
            tls_address: None,
            trust_forwarded_proto: false,
            enrollment_limits: Mutex::new(HashMap::new()),
            has_schedules_schema: false,
        };
        assert!(state.authenticate(&peer.token("old")).await.is_some());
        peer.rotate("new").await;
        assert!(state.authenticate(&peer.token("new")).await.is_none());
        assert_eq!(peer.count(), 1);
        permit_refresh(&state.keys, false).await;
        assert!(state.authenticate(&peer.token("new")).await.is_some());
        assert!(state.authenticate(&peer.token("old")).await.is_none());
        assert_eq!(peer.count(), 2);
        *peer.document.lock().await = json!({"keys":[]});
        permit_refresh(&state.keys, true).await;
        assert!(state.authenticate(&peer.token("new")).await.is_none());
        peer.rotate("new").await;
        permit_refresh(&state.keys, false).await;
        assert!(state.authenticate(&peer.token("new")).await.is_some());
        peer.server.abort();
        permit_refresh(&state.keys, true).await;
        assert!(state.authenticate(&peer.token("new")).await.is_none());
    }
}
