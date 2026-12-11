//! Logout confirmation, explicitly restricted to the local contract host.
//! Registered redirects use isolated stores; verified subject identities bind confirmation tokens.
use axum::{
    extract::{DefaultBodyLimit, FromRequest, Multipart, Request},
    http::{Method, StatusCode, header},
    response::{IntoResponse, Response},
};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use hmac::{Hmac, KeyInit, Mac};
use http_body_util::BodyExt;
use rsa::rand_core::{OsRng, RngCore};
use sha2::Sha256;

const COOKIE: &str = "Passi.Logout.Antiforgery";
const TOKEN: &str = "__RequestVerificationToken";
// Kestrel's default total request limit; form keys/values have separate limits.
const BODY_LIMIT: usize = 30_000_000;

fn setting(name: &str) -> Option<String> {
    std::env::var(name).ok().filter(|value| !value.is_empty())
}

/// True when any explicit production logout setting is present.
/// Partial configuration is rejected by `from_environment`.
pub fn configured() -> bool {
    [
        "PASSI_OIDC_LOGOUT_SECRET_PATH",
        "PASSI_OIDC_LOGOUT_REDIS_URL",
    ]
    .iter()
    .any(|name| setting(name).is_some())
}
pub struct Logout {
    secret: [u8; 32],
    stores: Option<LogoutStores>,
}

struct LogoutStores {
    redis: crate::redis_store::RedisStore,
    database: Option<crate::pg_pool::ReconnectingClient>,
}

impl LogoutStores {
    async fn connect_contract(run: &str, redis_url: &str) -> Result<Self, &'static str> {
        let hex32 = |s: &str| {
            s.len() == 32
                && s.bytes()
                    .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
        };
        let redis = url::Url::parse(redis_url).map_err(|_| "Invalid logout Redis configuration")?;
        let pg_url =
            std::env::var("PASSI_OIDC_POSTGRES_URL").map_err(|_| "Logout PostgreSQL required")?;
        let pg = url::Url::parse(&pg_url).map_err(|_| "Invalid logout PostgreSQL configuration")?;
        if redis.scheme() != "redis"
            || redis.host_str() != Some("127.0.0.1")
            || !redis.port().is_some_and(|p| p > 1024 && p != 6379)
            || !hex32(redis.username())
            || redis.password().is_some()
            || redis.path() != "/0"
            || redis.query().is_some()
            || redis.fragment().is_some()
            || pg.scheme() != "postgresql"
            || pg.host_str() != Some("127.0.0.1")
            || !pg.port().is_some_and(|p| p > 1024 && p != 5432)
            || pg.username() != "passi_contract"
            || !pg.password().is_some_and(hex32)
            || pg.path() != format!("/passi_identity_contract_{run}")
            || pg.query().is_some()
            || pg.fragment().is_some()
            || std::env::var("PASSI_CONTRACT_IDENTITY_RUN_ID")
                .ok()
                .as_deref()
                != Some(run)
        {
            return Err("Logout stores require matching isolated loopback configuration");
        }
        let redis_url = format!(
            "redis://:{}@127.0.0.1:{}/0",
            redis.username(),
            redis.port().unwrap()
        );
        Self::connect(&redis_url, Some(&pg_url)).await
    }

    async fn connect_production(
        redis_url: &str,
        pg_url: Option<&str>,
    ) -> Result<Self, &'static str> {
        Self::connect(redis_url, pg_url).await
    }

    async fn connect(redis_url: &str, pg_url: Option<&str>) -> Result<Self, &'static str> {
        let redis = crate::redis_store::RedisStore::connect(redis_url)
            .await
            .map_err(|_| "Logout Redis connection failed")?;
        let database = if let Some(pg_url) = pg_url {
            let (database, connection) = crate::pg_pool::connect(pg_url, tokio_postgres::NoTls)
                .await
                .map_err(|_| "Logout PostgreSQL connection failed")?;
            tokio::spawn(async move {
                if connection.await.is_err() {
                    eprintln!("Logout PostgreSQL connection closed with an error");
                }
            });
            Some(database)
        } else {
            None
        };
        Ok(Self { redis, database })
    }

    async fn allows(&self, id: &str, redirect: &str) -> Result<bool, ()> {
        let raw = self
            .redis
            .get_raw(&format!("OpenIDC.Models.OidcClient.oidc:client:{id}"))
            .await
            .map_err(|_| ())?;
        let client = match raw {
            None => serde_json::Value::Null,
            Some(raw) if raw.trim() == "null" => serde_json::Value::Null,
            Some(raw) => crate::redis_codec::decode::<serde_json::Value>(&raw).map_err(|_| ())?,
        };
        if let serde_json::Value::Object(client) = client {
            // Newtonsoft resolves property names case-insensitively. Duplicate or
            // case-colliding properties are a separate, unverified contract slice.
            let redirects = client.get("RedirectUris").or_else(|| {
                client
                    .iter()
                    .find(|(name, _)| name.eq_ignore_ascii_case("RedirectUris"))
                    .map(|(_, value)| value)
            });
            return match redirects {
                None | Some(serde_json::Value::Null) => Ok(false),
                Some(serde_json::Value::Array(uris)) => {
                    // Newtonsoft materializes the entire List<string> before Contains:
                    // a malformed later entry must fail even after an earlier match.
                    if uris.iter().any(|uri| uri.is_object() || uri.is_array()) {
                        return Err(());
                    }
                    Ok(uris.iter().any(|uri| match uri {
                        serde_json::Value::String(value) => value == redirect,
                        serde_json::Value::Number(value) if value.is_i64() || value.is_u64() => {
                            value.to_string() == redirect
                        }
                        _ => false,
                    }))
                }
                _ => Err(()),
            };
        }
        if !client.is_null() {
            return Err(());
        }
        let Some(database) = &self.database else {
            return Ok(false);
        };
        let row = database
            .query_opt(
                "SELECT \"RedirectUris\" FROM \"RegisteredClients\" WHERE \"ClientId\"=$1",
                &[&id],
            )
            .await
            .map_err(|_| ())?;
        let Some(row) = row else {
            return Ok(false);
        };
        let uris: Option<Vec<Option<String>>> = row.try_get(0).map_err(|_| ())?;
        // Logout uses ordinal List.Contains, not Check's URI normalization/port rules.
        Ok(uris
            .unwrap_or_default()
            .iter()
            .any(|uri| uri.as_deref() == Some(redirect)))
    }
}

fn validate_production_issuer(issuer: &str) -> Result<(), &'static str> {
    let url = url::Url::parse(issuer).map_err(|_| "Invalid logout issuer")?;
    let loopback = url.host_str().is_some_and(|host| {
        host.eq_ignore_ascii_case("127.0.0.1") || host.eq_ignore_ascii_case("localhost")
    });
    if !(url.scheme() == "https" || (url.scheme() == "http" && loopback))
        || url.host_str().is_none_or(str::is_empty)
        || url.path() != "/openidc"
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err("Logout requires HTTPS or loopback HTTP issuer");
    }
    Ok(())
}

fn validate_production_redis(endpoint: &str) -> Result<(), &'static str> {
    let url = url::Url::parse(endpoint).map_err(|_| "Invalid logout Redis")?;
    if !matches!(url.scheme(), "redis" | "rediss")
        || url.host_str().is_none_or(str::is_empty)
        || !matches!(url.path(), "" | "/" | "/0")
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err("Invalid logout Redis");
    }
    Ok(())
}

fn validate_production_database(connection: &str) -> Result<(), &'static str> {
    let url = url::Url::parse(connection).map_err(|_| "Invalid logout PostgreSQL")?;
    let database = url.path().trim_start_matches('/');
    if url.scheme() != "postgresql"
        || url.host_str().is_none_or(str::is_empty)
        || database.is_empty()
        || url.username().is_empty()
        || url.password().is_none_or(str::is_empty)
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err("Invalid logout PostgreSQL");
    }
    if url.username() == "passi_contract" || database.starts_with("passi_identity_contract_") {
        return Err("Logout production config cannot use synthetic database");
    }
    Ok(())
}

fn load_secret(path: &str) -> Result<[u8; 32], &'static str> {
    let path = std::path::Path::new(path);
    if !path.is_absolute() {
        return Err("Logout secret must be absolute");
    }
    if std::fs::metadata(path)
        .map_err(|_| "Cannot read logout secret")?
        .len()
        > 1024
    {
        return Err("Logout secret file too large");
    }
    let bytes = std::fs::read(path).map_err(|_| "Cannot read logout secret")?;
    parse_secret(&bytes)
}

fn parse_secret(bytes: &[u8]) -> Result<[u8; 32], &'static str> {
    let text = std::str::from_utf8(bytes).map_err(|_| "Invalid logout secret")?;
    let text = text.trim_matches(|c: char| c.is_ascii_whitespace());
    if text.len() != 64 || !text.bytes().all(|byte| byte.is_ascii_hexdigit()) {
        return Err("Logout secret must be 32 hex-encoded bytes");
    }
    let mut secret = [0; 32];
    for (index, byte) in secret.iter_mut().enumerate() {
        *byte = u8::from_str_radix(&text[index * 2..index * 2 + 2], 16)
            .map_err(|_| "Invalid logout secret")?;
    }
    Ok(secret)
}

impl Logout {
    pub async fn from_environment(
        listener: std::net::SocketAddr,
        issuer: &str,
    ) -> Result<Option<Self>, &'static str> {
        let run = setting("PASSI_CONTRACT_LOGOUT_RUN_ID");
        let contract_redis = setting("PASSI_CONTRACT_LOGOUT_REDIS_URL");
        let production = configured();
        if (run.is_some() || contract_redis.is_some()) && production {
            return Err("Both logout contract and production config are set");
        }
        if run.is_some() || contract_redis.is_some() {
            return Self::from_contract(listener, issuer, run, contract_redis).await;
        }
        if !production {
            return Ok(None);
        }
        Self::from_production(issuer).await
    }

    async fn from_contract(
        listener: std::net::SocketAddr,
        issuer: &str,
        run: Option<String>,
        redis: Option<String>,
    ) -> Result<Option<Self>, &'static str> {
        let Some(run) = run else {
            return Err("Logout stores require an explicit logout run ID");
        };
        let url = url::Url::parse(issuer).map_err(|_| "Invalid logout issuer")?;
        if !listener.ip().is_loopback()
            || run.len() != 32
            || !run
                .bytes()
                .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
            || url.scheme() != "http"
            || url.host_str() != Some("127.0.0.1")
            || !url.port().is_some_and(|p| p > 1024)
            || url.path() != "/openidc"
            || !url.username().is_empty()
            || url.password().is_some()
            || url.query().is_some()
            || url.fragment().is_some()
        {
            return Err("Logout requires explicit isolated loopback configuration");
        }
        let mut secret = [0; 32];
        OsRng.fill_bytes(&mut secret);
        let stores = match redis {
            Some(redis) => Some(LogoutStores::connect_contract(&run, &redis).await?),
            None => None,
        };
        Ok(Some(Self { secret, stores }))
    }

    async fn from_production(issuer: &str) -> Result<Option<Self>, &'static str> {
        validate_production_issuer(issuer)?;
        let path = setting("PASSI_OIDC_LOGOUT_SECRET_PATH").ok_or("Logout secret required")?;
        let secret = load_secret(&path)?;
        let redis = setting("PASSI_OIDC_LOGOUT_REDIS_URL").ok_or("Logout Redis required")?;
        validate_production_redis(&redis)?;
        let database = match setting("PASSI_OIDC_POSTGRES_URL") {
            Some(connection) => {
                validate_production_database(&connection)?;
                Some(connection)
            }
            None => None,
        };
        let stores = LogoutStores::connect_production(&redis, database.as_deref()).await?;
        Ok(Some(Self {
            secret,
            stores: Some(stores),
        }))
    }

    fn mac(&self, cookie: &[u8], identity: &[u8]) -> Hmac<Sha256> {
        let mut mac = Hmac::<Sha256>::new_from_slice(&self.secret).expect("fixed HMAC key size");
        mac.update(b"passi-local-logout-v2\0");
        mac.update(cookie);
        mac.update(identity);
        mac
    }

    pub async fn handle(
        &self,
        request: Request,
        claims: Option<&crate::oidc_claims::Object>,
    ) -> Response {
        self.handle_inner(request, claims, false).await
    }

    pub async fn validate(
        &self,
        request: Request,
        claims: &crate::oidc_claims::Object,
    ) -> Response {
        self.handle_inner(request, Some(claims), true).await
    }

    async fn handle_inner(
        &self,
        mut request: Request,
        claims: Option<&crate::oidc_claims::Object>,
        validation_only: bool,
    ) -> Response {
        // Authentication failures are anonymous for this AllowAnonymous action.
        // Verified fallback identities remain authenticated and include every claim.
        let identity = match claims {
            None => vec![0],
            Some(claims) => {
                const NAME_ID: &str =
                    "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier";
                const UPN: &str = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn";
                // Inbound JWT mapping turns sub/nameid into NameIdentifier. The
                // extractor inspects the FIRST claim of each preferred type; an
                // empty first claim falls to UPN, not a later NameIdentifier.
                let selected = [NAME_ID, UPN].into_iter().find_map(|kind| {
                    claims
                        .claims(kind)
                        .into_iter()
                        .next()
                        .filter(|value| !value.is_empty())
                        .map(|value| (kind, value))
                });
                if let Some((kind, subject)) = selected {
                    // Preferred identity excludes unrelated claims.
                    serde_json::to_vec(&(1, kind, subject, claims.string("iss")))
                        .expect("string tuple serializes")
                } else {
                    let all_claims = claims.logout_fallback();
                    // Every mapped type/value participates, including lifetime
                    // claims. All JWT claims share the validated issuer.
                    serde_json::to_vec(&(2, all_claims, claims.string("iss")))
                        .expect("claim tuples serialize")
                }
            }
        };
        let query = fields(request.uri().query().unwrap_or(""));
        let cookie = request
            .headers()
            .get(header::COOKIE)
            .and_then(|v| v.to_str().ok())
            .and_then(|v| {
                v.split(';')
                    .find_map(|part| part.trim().strip_prefix(&format!("{COOKIE}=")))
            })
            .and_then(|v| URL_SAFE_NO_PAD.decode(v).ok())
            .filter(|v| v.len() == 32);
        if request.method() == Method::GET {
            let cookie = cookie.unwrap_or_else(|| {
                let mut value = vec![0; 32];
                OsRng.fill_bytes(&mut value);
                value
            });
            let token =
                URL_SAFE_NO_PAD.encode(self.mac(&cookie, &identity).finalize().into_bytes());
            let mut hidden = String::new();
            for name in ["post_logout_redirect_uri", "client_id"] {
                if let Some(value) = parameter(&query, name) {
                    hidden.push_str(&format!(
                        "<input type=\"hidden\" name=\"{name}\" value=\"{}\" />",
                        escape(&value)
                    ));
                }
            }
            let html = format!(
                "<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\" /><title>Log out</title></head><body><main><h1>Log out</h1><p>Are you sure you want to sign out?</p><form action=\"/openidc/connect/logout\" method=\"post\">{hidden}<input type=\"hidden\" name=\"{TOKEN}\" value=\"{token}\" /><input name=\"Confirm\" type=\"submit\" value=\"Yes\" /></form></main></body></html>"
            );
            let mut response =
                ([(header::CONTENT_TYPE, "text/html; charset=utf-8")], html).into_response();
            response.headers_mut().insert(
                header::SET_COOKIE,
                format!(
                    "{COOKIE}={}; Path=/openidc; HttpOnly; SameSite=Strict",
                    URL_SAFE_NO_PAD.encode(cookie)
                )
                .parse()
                .unwrap(),
            );
            response
                .headers_mut()
                .insert(header::CACHE_CONTROL, "no-cache, no-store".parse().unwrap());
            return response;
        }
        let Some(cookie) = cookie else {
            return StatusCode::BAD_REQUEST.into_response();
        };
        let media = request
            .headers()
            .get(header::CONTENT_TYPE)
            .and_then(|v| v.to_str().ok())
            .unwrap_or("")
            .split(';')
            .next()
            .unwrap_or("")
            .trim();
        let is_multipart = media.eq_ignore_ascii_case("multipart/form-data");
        let is_form = media.eq_ignore_ascii_case("application/x-www-form-urlencoded");
        // Header presence, including an empty value, overrides form tokens in ASP.NET.
        // Join repeated values instead of accepting only the first valid token.
        let header_token = if request.headers().contains_key("requestverificationtoken") {
            let values: Result<Vec<_>, _> = request
                .headers()
                .get_all("requestverificationtoken")
                .iter()
                .map(|value| value.to_str())
                .collect();
            let Ok(values) = values else {
                return StatusCode::BAD_REQUEST.into_response();
            };
            Some(values.join(","))
        } else {
            None
        };
        if validation_only && let Some(token) = header_token.as_ref() {
            let Ok(token) = URL_SAFE_NO_PAD.decode(token) else {
                return StatusCode::BAD_REQUEST.into_response();
            };
            if self.mac(&cookie, &identity).verify_slice(&token).is_err() {
                return StatusCode::BAD_REQUEST.into_response();
            }
            // Userinfo does not bind the body. After validating the header,
            // discard chunks without parsing or buffering the entire body.
            // Dropping an unread streaming body can reset an HTTP/1 upload.
            let mut body = request.into_body();
            let mut remaining = BODY_LIMIT;
            while let Some(frame) = body.frame().await {
                let Ok(frame) = frame else {
                    return StatusCode::BAD_REQUEST.into_response();
                };
                if let Some(data) = frame.data_ref() {
                    let Some(rest) = remaining.checked_sub(data.len()) else {
                        return StatusCode::BAD_REQUEST.into_response();
                    };
                    remaining = rest;
                }
            }
            return StatusCode::OK.into_response();
        }
        let form = if is_multipart {
            let content_type = mailparse::parse_content_type(
                request
                    .headers()
                    .get(header::CONTENT_TYPE)
                    .and_then(|value| value.to_str().ok())
                    .unwrap_or(""),
            );
            if !content_type.params.get("boundary").is_some_and(|boundary| {
                !boundary.is_empty() && boundary.encode_utf16().count() <= 128
            }) {
                return StatusCode::BAD_REQUEST.into_response();
            }
            DefaultBodyLimit::max(BODY_LIMIT).apply(&mut request);
            let Ok(mut multipart) = Multipart::from_request(request, &()).await else {
                return StatusCode::BAD_REQUEST.into_response();
            };
            let mut fields = Vec::new();
            let mut section_count = 0;
            loop {
                let field = match multipart.next_field().await {
                    Ok(Some(field)) => field,
                    Ok(None) => break,
                    Err(_) => return StatusCode::BAD_REQUEST.into_response(),
                };
                section_count += 1;
                // ASP.NET counts file sections too, even though they are not form values.
                if section_count > 1024 {
                    return StatusCode::BAD_REQUEST.into_response();
                }
                // Multer's convenience accessors miss uppercase parameter names and
                // filename*. Parse disposition metadata independently, including quoted
                // pairs, while Axum retains ownership of body parsing and size limits.
                let disposition = field
                    .headers()
                    .get(header::CONTENT_DISPOSITION)
                    .and_then(|value| value.to_str().ok())
                    .map(mailparse::parse_content_disposition);
                let Some(disposition) = disposition else {
                    return StatusCode::BAD_REQUEST.into_response();
                };
                if disposition.disposition != mailparse::DispositionType::FormData {
                    // ASP.NET ignores attachment sections; they cannot supply form
                    // tokens or redirect fields, but still count toward the limit.
                    continue;
                }
                // ASP.NET keeps nonempty filenames separate from form values.
                if ["filename", "filename*"]
                    .iter()
                    .any(|name| disposition.params.get(*name).is_some_and(|v| !v.is_empty()))
                {
                    continue;
                }
                let Some(name) = disposition.params.get("name").cloned() else {
                    return StatusCode::BAD_REQUEST.into_response();
                };
                let Ok(value) = field.text().await else {
                    return StatusCode::BAD_REQUEST.into_response();
                };
                fields.push((name, value));
            }
            fields
        } else if is_form {
            let Ok(body) = axum::body::to_bytes(request.into_body(), BODY_LIMIT).await else {
                return StatusCode::BAD_REQUEST.into_response();
            };
            // FormPipeReader measures encoded bytes before percent-decoding.
            // Validate raw bytes before lossy UTF-8 conversion changes lengths.
            if body.split(|byte| *byte == b'&').any(|pair| {
                let equals = pair.iter().position(|byte| *byte == b'=');
                let (key_len, value_len) = equals
                    .map(|index| (index, pair.len() - index - 1))
                    .unwrap_or((pair.len(), 0));
                key_len > 2048 || value_len > 4_194_304
            }) {
                return StatusCode::BAD_REQUEST.into_response();
            }
            let fields = fields(&String::from_utf8_lossy(&body));
            if fields.len() > 1024 {
                return StatusCode::BAD_REQUEST.into_response();
            }
            fields
        } else {
            // The production action does not bind JSON/text bodies to redirect fields.
            Vec::new()
        };
        let Some(token) = header_token
            .or_else(|| parameter(&form, TOKEN))
            .and_then(|s| URL_SAFE_NO_PAD.decode(s).ok())
        else {
            return StatusCode::BAD_REQUEST.into_response();
        };
        if self.mac(&cookie, &identity).verify_slice(&token).is_err() {
            return StatusCode::BAD_REQUEST.into_response();
        }
        if validation_only {
            return StatusCode::OK.into_response();
        }
        let redirect = parameter(&form, "post_logout_redirect_uri")
            .or_else(|| parameter(&query, "post_logout_redirect_uri"))
            .unwrap_or_default();
        let local = redirect.starts_with('/')
            && !redirect.starts_with("//")
            && !redirect.starts_with("/\\")
            && !redirect.chars().any(char::is_control);
        let mut allowed = local;
        if !local
            && !redirect.is_empty()
            && let Some(id) = parameter(&form, "client_id")
                .or_else(|| parameter(&query, "client_id"))
                .filter(|v| !v.is_empty())
        {
            let Some(stores) = &self.stores else {
                return StatusCode::NOT_IMPLEMENTED.into_response();
            };
            allowed = match stores.allows(&id, &redirect).await {
                Ok(allowed) => allowed,
                Err(()) => return StatusCode::INTERNAL_SERVER_ERROR.into_response(),
            };
        }
        let target = if allowed { redirect.as_str() } else { "/" };
        let Ok(location) = target.parse() else {
            return StatusCode::BAD_REQUEST.into_response();
        };
        let mut response = StatusCode::FOUND.into_response();
        response.headers_mut().insert(header::LOCATION, location);
        response
    }
}

fn fields(value: &str) -> Vec<(String, String)> {
    url::form_urlencoded::parse(value.as_bytes())
        .into_owned()
        .collect()
}
fn parameter(fields: &[(String, String)], name: &str) -> Option<String> {
    let values: Vec<&str> = fields
        .iter()
        .filter(|(key, _)| key.eq_ignore_ascii_case(name))
        .map(|(_, value)| value.as_str())
        .collect();
    (!values.is_empty()).then(|| values.join(","))
}
fn escape(value: &str) -> String {
    value
        .replace('&', "&amp;")
        .replace('<', "&lt;")
        .replace('>', "&gt;")
        .replace('"', "&quot;")
        .replace('\'', "&#39;")
}

#[cfg(test)]
mod production_config_tests {
    use super::{
        parse_secret, validate_production_database, validate_production_issuer,
        validate_production_redis,
    };

    #[test]
    fn production_issuer_requires_https_or_loopback_http() {
        assert!(validate_production_issuer("https://passi.cloud/openidc").is_ok());
        assert!(validate_production_issuer("http://127.0.0.1:15000/openidc").is_ok());
        assert!(validate_production_issuer("http://localhost:15000/openidc").is_ok());
        for invalid in [
            "http://identity.example/openidc",
            "https://passi.cloud/openidc/",
            "https://passi.cloud/",
            "https://user:secret@passi.cloud/openidc",
            "https://passi.cloud/openidc?tenant=1",
            "https://passi.cloud/openidc#fragment",
        ] {
            assert!(validate_production_issuer(invalid).is_err(), "{invalid}");
        }
    }

    #[test]
    fn production_redis_accepts_internal_and_tls_endpoints() {
        for valid in [
            "redis://redis:6379",
            "redis://redis:6379/0",
            "rediss://cache.internal:6380/0",
            "redis://:password@redis:6379/0",
        ] {
            assert!(validate_production_redis(valid).is_ok(), "{valid}");
        }
        for invalid in [
            "http://redis:6379",
            "redis://redis:6379/1",
            "redis:///0",
            "redis://redis:6379/0?timeout=1",
            "redis://redis:6379/0#fragment",
        ] {
            assert!(validate_production_redis(invalid).is_err(), "{invalid}");
        }
    }

    #[test]
    fn production_database_rejects_synthetic_identity() {
        assert!(
            validate_production_database("postgresql://passi:secret@database:5432/passi").is_ok()
        );
        assert!(
            validate_production_database(
                "postgresql://passi_contract:secret@127.0.0.1:15432/passi_identity_contract_x"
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
    fn production_secret_requires_exactly_32_hex_encoded_bytes() {
        let expected = [0xab; 32];
        assert_eq!(
            parse_secret(b"abababababababababababababababababababababababababababababababab\n"),
            Ok(expected)
        );
        assert_eq!(
            parse_secret(b"ABABABABABABABABABABABABABABABABABABABABABABABABABABABABABABABAB"),
            Ok(expected)
        );
        for invalid in [
            b"abababababababababababababababab".as_slice(),
            b"ababababababababababababababababababababababababababababababababab".as_slice(),
            b"zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz".as_slice(),
        ] {
            assert!(parse_secret(invalid).is_err());
        }
    }
}
