//! Explicitly isolated synthetic token exchange. Never enabled by public trust alone.
use crate::{
    redis_codec::{self, AuthorizationCode, RefreshToken},
    redis_store::RedisStore,
};
use axum::{
    body::{Body, to_bytes},
    http::{HeaderMap, StatusCode},
    response::{IntoResponse, Response},
};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use chrono::{Timelike, Utc};
use indexmap::IndexMap;
use rsa::{
    Pkcs1v15Sign, RsaPrivateKey, RsaPublicKey,
    pkcs8::DecodePrivateKey,
    sha2::{Digest, Sha256},
};
use serde_json::{Value, json};
use std::{net::SocketAddr, time::Duration};
use subtle::ConstantTimeEq;

pub struct TokenExchange {
    redis: RedisStore,
    database: Option<crate::pg_pool::ReconnectingClient>,
    user_access: Option<crate::user_access::UserAccessPolicy>,
    key: RsaPrivateKey,
    kid: String,
    issuer: String,
    is_production: bool,
}
pub fn configured() -> bool {
    [
        "PASSI_OIDC_TOKEN_REDIS_URL",
        "PASSI_OIDC_TOKEN_SIGNING_KEY_PATH",
        "PASSI_OIDC_TOKEN_KEY_ID",
    ]
    .iter()
    .any(|name| setting(name).is_some())
}
fn setting(name: &str) -> Option<String> {
    std::env::var(name).ok().filter(|v| !v.is_empty())
}

fn validate_production_redis(endpoint: &str) -> Result<(), &'static str> {
    let url = url::Url::parse(endpoint).map_err(|_| "Invalid production token Redis")?;
    if !matches!(url.scheme(), "redis" | "rediss")
        || url.host_str().is_none_or(str::is_empty)
        || !matches!(url.path(), "" | "/" | "/0")
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err("Invalid production token Redis");
    }
    Ok(())
}

fn validate_production_issuer(issuer: &str) -> Result<(), &'static str> {
    let url = url::Url::parse(issuer).map_err(|_| "Invalid production token issuer")?;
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
        return Err("Invalid production token issuer");
    }
    Ok(())
}

fn validate_production_database(connection: &str) -> Result<(), &'static str> {
    let url = url::Url::parse(connection).map_err(|_| "Invalid production token PostgreSQL")?;
    let database = url.path().trim_start_matches('/');
    if url.scheme() != "postgresql"
        || url.host_str().is_none_or(str::is_empty)
        || database.is_empty()
        || url.username().is_empty()
        || url.password().is_none_or(str::is_empty)
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err("Invalid production token PostgreSQL");
    }
    if url.username() == "passi_contract" || database.starts_with("passi_identity_contract_") {
        return Err("Token production config cannot use synthetic database");
    }
    Ok(())
}

impl TokenExchange {
    pub async fn from_environment(
        listener: SocketAddr,
        issuer: &str,
        keys: &[(Option<String>, RsaPublicKey)],
    ) -> Result<Option<Self>, &'static str> {
        if !configured() {
            return Ok(None);
        }
        if setting("PASSI_CONTRACT_TOKEN_RUN_ID").is_some() {
            Self::from_contract(listener, issuer, keys).await
        } else {
            Self::from_production(issuer, keys).await
        }
    }

    async fn from_contract(
        listener: SocketAddr,
        issuer: &str,
        keys: &[(Option<String>, RsaPublicKey)],
    ) -> Result<Option<Self>, &'static str> {
        let endpoint = setting("PASSI_OIDC_TOKEN_REDIS_URL").ok_or("Token Redis required")?;
        let path =
            setting("PASSI_OIDC_TOKEN_SIGNING_KEY_PATH").ok_or("Token signing key required")?;
        let kid = setting("PASSI_OIDC_TOKEN_KEY_ID").ok_or("Token signing key ID required")?;
        let run = setting("PASSI_CONTRACT_TOKEN_RUN_ID").ok_or("Synthetic token run required")?;
        let hex = |v: &str| {
            v.len() == 32
                && v.bytes()
                    .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
        };
        let url = url::Url::parse(&endpoint).map_err(|_| "Invalid token Redis")?;
        let authority = url::Url::parse(issuer).map_err(|_| "Invalid token issuer")?;
        if setting("PASSI_CONTRACT_TOKEN_CONSUMPTION_AUTHORIZATION").as_deref()
            != Some("fixture-owned-only")
            || !hex(&run)
            || !listener.ip().is_loopback()
            || !hex(url.username())
            || url.password().is_some()
            || !endpoint.starts_with(&format!("redis://{}@127.0.0.1:", url.username()))
            || url.scheme() != "redis"
            || url.host_str() != Some("127.0.0.1")
            || !url.port().is_some_and(|p| p > 1024 && p != 6379)
            || url.path() != "/0"
            || url.query().is_some()
            || url.fragment().is_some()
            || !issuer.starts_with("http://127.0.0.1:")
            || authority.host_str() != Some("127.0.0.1")
            || !authority.port().is_some_and(|p| p > 1024)
            || authority.path() != "/openidc"
            || authority.query().is_some()
            || authority.fragment().is_some()
            || !authority.username().is_empty()
            || authority.password().is_some()
        {
            return Err(
                "Token exchange requires explicit isolated fixture-owned consumption configuration",
            );
        }
        if std::fs::metadata(&path)
            .map_err(|_| "Cannot read synthetic signing key")?
            .len()
            > 16384
        {
            return Err("Signing key file too large");
        }
        let pem = std::fs::read_to_string(path).map_err(|_| "Cannot read synthetic signing key")?;
        let key =
            RsaPrivateKey::from_pkcs8_pem(&pem).map_err(|_| "Invalid synthetic signing key")?;
        key.validate().map_err(|_| "Invalid synthetic RSA key")?;
        let matched: Vec<_> = keys
            .iter()
            .filter(|(id, _)| id.as_deref() == Some(&kid))
            .collect();
        if matched.len() != 1 || matched[0].1 != key.to_public_key() {
            return Err("Synthetic signing key does not uniquely match public trust");
        }
        let database = if let Some(connection) = setting("PASSI_OIDC_POSTGRES_URL") {
            let pg =
                url::Url::parse(&connection).map_err(|_| "Invalid synthetic token PostgreSQL")?;
            if setting("PASSI_CONTRACT_IDENTITY_RUN_ID").as_deref() != Some(&run)
                || !connection.starts_with("postgresql://passi_contract:")
                || pg.scheme() != "postgresql"
                || pg.host_str() != Some("127.0.0.1")
                || !connection.contains("@127.0.0.1:")
                || pg.username() != "passi_contract"
                || !pg.password().is_some_and(hex)
                || !pg.port().is_some_and(|p| p > 1024 && p != 5432)
                || pg.path() != format!("/passi_identity_contract_{run}")
                || pg.query().is_some()
                || pg.fragment().is_some()
            {
                return Err(
                    "Token PostgreSQL requires matching isolated synthetic run configuration",
                );
            }
            let (client, driver) = crate::pg_pool::connect(&connection, tokio_postgres::NoTls)
                .await
                .map_err(|_| "Token PostgreSQL connection failed")?;
            tokio::spawn(async move {
                if driver.await.is_err() {
                    eprintln!("Token PostgreSQL connection closed with an error");
                }
            });
            Some(client)
        } else {
            None
        };
        let user_access =
            crate::user_access::UserAccessPolicy::from_environment(Some(&run), false).await?;
        let redis = RedisStore::connect(&format!(
            "redis://:{}@127.0.0.1:{}/0",
            url.username(),
            url.port().unwrap()
        ))
        .await
        .map_err(|_| "Token Redis connection failed")?;
        Ok(Some(Self {
            redis,
            database,
            user_access,
            key,
            kid,
            issuer: issuer.into(),
            is_production: false,
        }))
    }

    async fn from_production(
        issuer: &str,
        keys: &[(Option<String>, RsaPublicKey)],
    ) -> Result<Option<Self>, &'static str> {
        let endpoint = setting("PASSI_OIDC_TOKEN_REDIS_URL").ok_or("Token Redis required")?;
        validate_production_redis(&endpoint)?;
        validate_production_issuer(issuer)?;
        let path =
            setting("PASSI_OIDC_TOKEN_SIGNING_KEY_PATH").ok_or("Token signing key required")?;
        let path = std::path::Path::new(&path);
        if !path.is_absolute() {
            return Err("Token signing key must be absolute");
        }
        if std::fs::metadata(path)
            .map_err(|_| "Cannot read production signing key")?
            .len()
            > 16384
        {
            return Err("Signing key file too large");
        }
        let pem =
            std::fs::read_to_string(path).map_err(|_| "Cannot read production signing key")?;
        let key =
            RsaPrivateKey::from_pkcs8_pem(&pem).map_err(|_| "Invalid production signing key")?;
        key.validate().map_err(|_| "Invalid production RSA key")?;
        let kid = setting("PASSI_OIDC_TOKEN_KEY_ID").ok_or("Token signing key ID required")?;
        let matched: Vec<_> = keys
            .iter()
            .filter(|(id, _)| id.as_deref() == Some(&kid))
            .collect();
        if matched.len() != 1 || matched[0].1 != key.to_public_key() {
            return Err("Production signing key does not uniquely match public trust");
        }
        let database = if let Some(connection) = setting("PASSI_OIDC_POSTGRES_URL") {
            validate_production_database(&connection)?;
            let (client, driver) = crate::pg_pool::connect(&connection, tokio_postgres::NoTls)
                .await
                .map_err(|_| "Token PostgreSQL connection failed")?;
            tokio::spawn(async move {
                if driver.await.is_err() {
                    eprintln!("Token PostgreSQL connection closed with an error");
                }
            });
            Some(client)
        } else {
            None
        };
        let user_access =
            crate::user_access::UserAccessPolicy::from_environment(None, true).await?;
        let redis = RedisStore::connect(&endpoint)
            .await
            .map_err(|_| "Token Redis connection failed")?;
        Ok(Some(Self {
            redis,
            database,
            user_access,
            key,
            kid,
            issuer: issuer.into(),
            is_production: true,
        }))
    }

    pub(crate) async fn exchange(&self, headers: &HeaderMap, body: Body) -> Response {
        let media = headers
            .get("content-type")
            .and_then(|v| v.to_str().ok())
            .unwrap_or("")
            .split(';')
            .next()
            .unwrap_or("");
        if !media.eq_ignore_ascii_case("application/x-www-form-urlencoded") {
            return StatusCode::UNSUPPORTED_MEDIA_TYPE.into_response();
        }
        let Ok(bytes) = to_bytes(body, 1_048_576).await else {
            return StatusCode::BAD_REQUEST.into_response();
        };
        let mut form = IndexMap::<String, Option<String>>::new();
        for (key, value) in url::form_urlencoded::parse(&bytes) {
            form.entry(key.to_ascii_lowercase())
                .or_insert_with(|| (!value.trim().is_empty()).then(|| value.into_owned()));
        }
        let mut id = field(&form, "client_id");
        let mut secret = field(&form, "client_secret");
        if id.is_none() || secret.is_none() {
            let auth = headers
                .get_all("authorization")
                .iter()
                .filter_map(|v| v.to_str().ok())
                .collect::<Vec<_>>()
                .join(",");
            if auth
                .get(..6)
                .is_some_and(|v| v.eq_ignore_ascii_case("Basic "))
                && let Some(bytes) = crate::signature::decode_base64(auth[6..].trim())
            {
                let decoded = String::from_utf8_lossy(&bytes);
                if let Some((name, password)) = decoded.split_once(':') {
                    if id.is_none() {
                        id = Some(name.into());
                    }
                    if secret.is_none() {
                        secret = Some(password.into());
                    }
                }
            }
        }
        let grant = field(&form, "grant_type").unwrap_or_default();
        if !matches!(grant.trim(), "authorization_code" | "refresh_token") {
            return error(
                headers,
                StatusCode::BAD_REQUEST,
                "unsupported_grant_type",
                None,
            );
        }
        let client = match self.client(id.as_deref()).await {
            Ok(Some(value)) => value,
            Ok(None) => return error(headers, StatusCode::UNAUTHORIZED, "invalid_client", None),
            Err(_) => return StatusCode::INTERNAL_SERVER_ERROR.into_response(),
        };
        let confidential = client
            .get("RequireClientSecret")
            .and_then(Value::as_bool)
            .unwrap_or(false);
        let has_secret = secret.as_ref().is_some_and(|s| !s.is_empty());
        let invalid = |description| {
            error(
                headers,
                StatusCode::BAD_REQUEST,
                "invalid_grant",
                Some(description),
            )
        };
        let requested_resource = field(&form, "resource");
        let (subject, scopes, claims, nonce, resource) = if grant.trim() == "authorization_code" {
            let code = field(&form, "code").unwrap_or_default();
            let record = match self
                .redis
                .consume::<AuthorizationCode>(&redis_codec::authorization_code_key(&code))
                .await
            {
                Ok(Some(value)) => value,
                Ok(None) => return invalid("Invalid or expired authorization code"),
                Err(_) => return StatusCode::INTERNAL_SERVER_ERROR.into_response(),
            };
            if expired(&record.expires_at) {
                return invalid("Invalid or expired authorization code");
            }
            if !crate::user_access::resource_matches(
                record.resource.as_deref(),
                requested_resource.as_deref(),
            ) {
                return error(headers, StatusCode::BAD_REQUEST, "invalid_target", None);
            }
            let pkce = record
                .code_challenge
                .as_ref()
                .is_some_and(|s| !s.is_empty());
            if confidential && !has_secret {
                return error(headers, StatusCode::UNAUTHORIZED, "invalid_client", None);
            }
            if !pkce && !has_secret {
                return error(
                    headers,
                    StatusCode::BAD_REQUEST,
                    "invalid_request",
                    Some("Authentication required: provide either PKCE or client secret"),
                );
            }
            if has_secret {
                match self.valid_secret(id.as_deref(), secret.as_deref()).await {
                    Ok(true) => {}
                    Ok(false) => {
                        return error(headers, StatusCode::UNAUTHORIZED, "invalid_client", None);
                    }
                    Err(_) => return StatusCode::INTERNAL_SERVER_ERROR.into_response(),
                }
            }
            if record.client_id != id {
                return invalid("Client ID mismatch");
            }
            if record.redirect_uri != field(&form, "redirect_uri") {
                return invalid("Redirect URI mismatch");
            }
            let verifier = field(&form, "code_verifier");
            if pkce {
                if verifier.as_ref().is_none_or(|v| v.is_empty()) {
                    return error(
                        headers,
                        StatusCode::BAD_REQUEST,
                        "invalid_request",
                        Some("Code verifier required for PKCE"),
                    );
                }
                if !crate::auth::validate_code_challenge(
                    verifier.as_deref(),
                    record.code_challenge.as_deref(),
                    record.code_challenge_method.as_deref(),
                ) {
                    return invalid("Invalid code verifier");
                }
            }
            (
                record.subject,
                record.scopes,
                record.claims,
                record.nonce,
                record.resource,
            )
        } else {
            let public = client
                .get("IsPublicClient")
                .and_then(Value::as_bool)
                .unwrap_or(false);
            if refresh_requires_secret_check(confidential, public, has_secret) {
                match self.valid_secret(id.as_deref(), secret.as_deref()).await {
                    Ok(true) => {}
                    Ok(false) => {
                        return error(headers, StatusCode::UNAUTHORIZED, "invalid_client", None);
                    }
                    Err(_) => return StatusCode::INTERNAL_SERVER_ERROR.into_response(),
                }
            }
            let token = field(&form, "refresh_token").unwrap_or_default();
            let record = match self
                .redis
                .consume::<RefreshToken>(&redis_codec::refresh_token_key(&token))
                .await
            {
                Ok(Some(value)) => value,
                Ok(None) => return invalid("Invalid or expired refresh token"),
                Err(_) => return StatusCode::INTERNAL_SERVER_ERROR.into_response(),
            };
            if expired(&record.expires_at) {
                return invalid("Invalid or expired refresh token");
            }
            if record.client_id != id {
                return invalid("Client ID mismatch");
            }
            if !crate::user_access::resource_matches(
                record.resource.as_deref(),
                requested_resource.as_deref(),
            ) {
                return error(headers, StatusCode::BAD_REQUEST, "invalid_target", None);
            }
            if self.is_production
                && let Some(ref subj) = record.subject
            {
                let rev_key = crate::oidc_check::revoked_before_key(subj);
                match self.redis.get::<i64>(&rev_key).await {
                    Ok(Some(revoked_before)) if record.issued_at.unwrap_or(0) <= revoked_before => {
                        return invalid("Refresh token has been revoked");
                    }
                    Ok(_) => {}
                    Err(_) => return StatusCode::INTERNAL_SERVER_ERROR.into_response(),
                }
            }
            (
                record.subject,
                record.scopes,
                record.claims,
                None,
                record.resource,
            )
        };
        let (Some(subject), Some(id)) = (subject, id) else {
            return StatusCode::INTERNAL_SERVER_ERROR.into_response();
        };
        if crate::user_access::service_id(resource.as_deref()).is_none() {
            return error(headers, StatusCode::BAD_REQUEST, "invalid_target", None);
        }
        if let Some(policy) = &self.user_access {
            match policy.allows(&subject, resource.as_deref()).await {
                Ok(true) => {}
                Ok(false) => return invalid("Service access denied"),
                Err(_) => return StatusCode::INTERNAL_SERVER_ERROR.into_response(),
            }
        }
        let access = self.jwt(JwtInput {
            subject: &subject,
            id: &id,
            scopes: &scopes,
            claims: &claims,
            nonce: nonce.as_deref(),
            identity: false,
            resource: resource.as_deref(),
        });
        let identity = self.jwt(JwtInput {
            subject: &subject,
            id: &id,
            scopes: &scopes,
            claims: &claims,
            nonce: nonce.as_deref(),
            identity: true,
            resource: None,
        });
        let (Ok(access), Ok(identity)) = (access, identity) else {
            return StatusCode::INTERNAL_SERVER_ERROR.into_response();
        };
        let token = uuid::Uuid::new_v4().simple().to_string();
        let record = RefreshToken {
            token: Some(token.clone()),
            client_id: Some(id),
            resource,
            subject: Some(subject),
            scopes,
            expires_at: expiry(),
            claims,
            issued_at: self.is_production.then(|| Utc::now().timestamp()),
        };
        if self
            .redis
            .put(
                &redis_codec::refresh_token_key(&token),
                &record,
                Duration::from_secs(2_592_000),
            )
            .await
            .is_err()
        {
            return StatusCode::INTERNAL_SERVER_ERROR.into_response();
        }
        crate::http_format::json(
            StatusCode::OK,
            json!({"access_token":access,"token_type":"Bearer","expires_in":3600,"id_token":identity,"refresh_token":token}),
            headers,
        )
    }

    async fn client(&self, id: Option<&str>) -> Result<Option<serde_json::Map<String, Value>>, ()> {
        let Some(id) = id.filter(|v| !v.is_empty()) else {
            return Ok(None);
        };
        match self
            .redis
            .get::<Value>(&format!("OpenIDC.Models.OidcClient.oidc:client:{id}"))
            .await
            .map_err(|_| ())?
        {
            Some(Value::Object(value)) => return Ok(Some(value)),
            None | Some(Value::Null) => {}
            _ => return Err(()),
        }
        if let Some(value) = crate::oidc_clients::dynamic_client(&self.redis, id)
            .await
            .map_err(|_| ())?
        {
            return Ok(Some(value));
        }
        let Some(database) = &self.database else {
            return Ok(None);
        };
        let row=database.query_opt("SELECT \"ClientType\", \"ClientSecretHash\" FROM \"RegisteredClients\" WHERE \"ClientId\"=$1", &[&id]).await.map_err(|_|())?;
        Ok(row.map(|row|{
            let web=row.get::<_,String>(0)=="web";
            json!({"RequireClientSecret":web,"IsPublicClient":!web,"ClientSecretHash":row.get::<_,Option<String>>(1)}).as_object().unwrap().clone()
        }))
    }

    async fn valid_secret(&self, id: Option<&str>, secret: Option<&str>) -> Result<bool, ()> {
        // ClientStore.ValidateClientAsync performs a fresh lookup, including Redis precedence.
        let Some(client) = self.client(id).await? else {
            return Ok(false);
        };
        Ok(
            if let Some(hash) = client
                .get("ClientSecretHash")
                .and_then(Value::as_str)
                .filter(|v| !v.is_empty())
            {
                crate::auth::verify_client_secret(secret, Some(hash))
            } else {
                match (secret, client.get("ClientSecret").and_then(Value::as_str)) {
                    (Some(a), Some(b)) => bool::from(a.as_bytes().ct_eq(b.as_bytes())),
                    _ => false,
                }
            },
        )
    }

    fn jwt(&self, input: JwtInput<'_>) -> Result<String, ()> {
        let now = Utc::now().timestamp();
        let payload = token_payload(
            input.subject,
            input.id,
            input.scopes,
            input.claims,
            input.nonce,
            input.identity,
            input.resource,
            &self.issuer,
            now,
        )?;
        let header = json!({"alg":"RS256","typ":"JWT","kid":self.kid});
        let input = format!(
            "{}.{}",
            URL_SAFE_NO_PAD.encode(header.to_string()),
            URL_SAFE_NO_PAD.encode(payload.to_string())
        );
        let signature = self
            .key
            .sign_with_rng(
                &mut crate::os_rng::OsRng,
                Pkcs1v15Sign::new::<Sha256>(),
                &Sha256::digest(input.as_bytes()),
            )
            .map_err(|_| ())?;
        Ok(format!("{input}.{}", URL_SAFE_NO_PAD.encode(signature)))
    }
}

struct JwtInput<'a> {
    subject: &'a str,
    id: &'a str,
    scopes: &'a [String],
    claims: &'a IndexMap<String, Option<String>>,
    nonce: Option<&'a str>,
    identity: bool,
    resource: Option<&'a str>,
}
#[allow(clippy::too_many_arguments)]
fn token_payload(
    subject: &str,
    client: &str,
    scopes: &[String],
    claims: &IndexMap<String, Option<String>>,
    nonce: Option<&str>,
    identity: bool,
    resource: Option<&str>,
    issuer: &str,
    now: i64,
) -> Result<Value, ()> {
    let mut payload = json!({"sub":subject,"jti":uuid::Uuid::new_v4().to_string()});
    if identity {
        payload["iat"] = json!(now);
        payload["aud"] = json!(client);
        payload["azp"] = json!(client);
        if let Some(nonce) = nonce.filter(|value| !value.is_empty()) {
            payload["nonce"] = json!(nonce);
        }
        // TokenService inserts these literal, scope-gated claims before all custom
        // claims, even when their dictionary entries follow a mapped URI alias.
        for (name, scope) in [
            ("email", "email"),
            ("name", "profile"),
            ("preferred_username", "profile"),
        ] {
            if scopes.iter().any(|value| value == scope)
                && let Some(value) = claims.get(name)
            {
                append_claim(&mut payload, name, json!(value.as_ref().ok_or(())?));
            }
        }
    } else {
        payload["client_id"] = json!(client);
        payload["scope"] = json!(scopes.join(" "));
    }
    for (name, value) in claims {
        if identity && matches!(name.as_str(), "email" | "name" | "preferred_username") {
            continue;
        }
        append_claim(
            &mut payload,
            outbound_claim_name(name),
            json!(value.as_ref().ok_or(())?),
        );
    }
    // SecurityTokenDescriptor has priority over claim-supplied issuer/times;
    // its audience is appended rather than replacing an existing audience claim.
    payload["iss"] = json!(issuer);
    payload["exp"] = json!(now + 3600);
    payload["nbf"] = json!(now);
    payload["iat"] = json!(now);
    append_claim(
        &mut payload,
        "aud",
        json!(if identity {
            client
        } else {
            resource.unwrap_or(client)
        }),
    );
    Ok(payload)
}
fn append_claim(payload: &mut Value, name: &str, value: Value) {
    match payload.get_mut(name) {
        None => payload[name] = value,
        Some(Value::Array(values)) => values.push(value),
        Some(existing) => {
            let first = std::mem::replace(existing, Value::Null);
            *existing = json!([first, value]);
        }
    }
}
fn outbound_claim_name(name: &str) -> &str {
    match name {
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress" => "email",
        "http://schemas.microsoft.com/ws/2008/06/identity/claims/role" => "role",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name" => "unique_name",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier" => "nameid",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/thumbprint" => "certthumbprint",
        "http://schemas.xmlsoap.org/ws/2009/09/identity/claims/actor" => "actort",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/dateofbirth" => "birthdate",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/givenname" => "given_name",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/surname" => "family_name",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/gender" => "gender",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/webpage" => "website",
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn" => "upn",
        "http://schemas.microsoft.com/ws/2008/06/identity/claims/authenticationmethod" => {
            "authmethod"
        }
        "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/rsa" => "certpublickey",
        "http://schemas.microsoft.com/ws/2008/06/identity/claims/serialnumber" => {
            "certserialnumber"
        }
        "http://schemas.microsoft.com/ws/2008/06/identity/claims/windowsaccountname" => {
            "winaccountname"
        }
        "http://schemas.microsoft.com/ws/2008/06/identity/claims/groupsid" => "groupsid",
        _ => name,
    }
}
fn field(form: &IndexMap<String, Option<String>>, name: &str) -> Option<String> {
    form.get(name).cloned().flatten()
}
fn error(
    headers: &HeaderMap,
    status: StatusCode,
    code: &str,
    description: Option<&str>,
) -> Response {
    let mut body = json!({"error":code});
    if let Some(description) = description {
        body["error_description"] = json!(description);
    }
    crate::http_format::json(status, body, headers)
}
fn expired(value: &str) -> bool {
    chrono::DateTime::parse_from_rfc3339(value)
        .map(|v| v < Utc::now())
        .unwrap_or(true)
}
fn expiry() -> String {
    let value = Utc::now() + chrono::Duration::days(30);
    let fraction = format!("{:07}", value.nanosecond() / 100);
    format!(
        "{}{}Z",
        value.format("%Y-%m-%dT%H:%M:%S"),
        if value.nanosecond() / 100 == 0 {
            String::new()
        } else {
            format!(".{}", fraction.trim_end_matches('0'))
        }
    )
}

#[cfg(test)]
mod claim_collision_tests {
    use super::*;

    #[test]
    fn identity_standard_claims_precede_aliases_and_descriptor_wins() {
        let claims = IndexMap::from([
            (
                "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress".into(),
                Some("alias".into()),
            ),
            ("email".into(), Some("literal".into())),
            ("sub".into(), Some("custom".into())),
            ("aud".into(), Some("custom-audience".into())),
            ("exp".into(), Some("not-numeric".into())),
        ]);
        let identity = token_payload(
            "subject",
            "client",
            &["email".into()],
            &claims,
            None,
            true,
            None,
            "issuer",
            100,
        )
        .unwrap();
        assert_eq!(identity["email"], json!(["literal", "alias"]));
        assert_eq!(identity["sub"], json!(["subject", "custom"]));
        assert_eq!(
            identity["aud"],
            json!(["client", "custom-audience", "client"])
        );
        assert_eq!(identity["exp"], json!(3700));
        let access = token_payload(
            "subject",
            "client",
            &[],
            &claims,
            None,
            false,
            None,
            "issuer",
            100,
        )
        .unwrap();
        assert_eq!(access["email"], json!(["alias", "literal"]));
        assert_eq!(access["aud"], json!(["custom-audience", "client"]));
        let finance_access = token_payload(
            "subject",
            "client",
            &[],
            &claims,
            None,
            false,
            Some(crate::user_access::FINANCE_RESOURCE),
            "issuer",
            100,
        )
        .unwrap();
        assert_eq!(
            finance_access["aud"],
            json!(["custom-audience", crate::user_access::FINANCE_RESOURCE])
        );
        let unscoped = token_payload(
            "subject",
            "client",
            &[],
            &claims,
            None,
            true,
            None,
            "issuer",
            100,
        )
        .unwrap();
        assert_eq!(unscoped["email"], json!("alias"));
    }
}

fn refresh_requires_secret_check(confidential: bool, public: bool, has_secret: bool) -> bool {
    !((!confidential || public) && !has_secret)
}

#[cfg(test)]
mod production_config_tests {
    use super::{
        refresh_requires_secret_check, validate_production_database, validate_production_issuer,
        validate_production_redis,
    };

    #[test]
    fn refresh_secret_check_allows_non_confidential_without_secret() {
        assert!(!refresh_requires_secret_check(false, false, false));
        assert!(!refresh_requires_secret_check(false, true, false));
        assert!(refresh_requires_secret_check(false, false, true));
        assert!(refresh_requires_secret_check(true, false, false));
        assert!(refresh_requires_secret_check(true, false, true));
    }

    #[test]
    fn production_redis_accepts_internal_and_tls_endpoints() {
        for endpoint in [
            "redis://redis:6379",
            "rediss://:secret@redis:6379/0",
            "redis://:secret@127.0.0.1:6379/0",
        ] {
            assert!(validate_production_redis(endpoint).is_ok(), "{endpoint}");
        }
        for endpoint in [
            "http://redis:6379",
            "redis://redis:6379/1",
            "redis://redis:6379?x=1",
        ] {
            assert!(validate_production_redis(endpoint).is_err(), "{endpoint}");
        }
    }

    #[test]
    fn production_issuer_requires_https_or_loopback_http() {
        assert!(validate_production_issuer("https://passi.cloud/openidc").is_ok());
        assert!(validate_production_issuer("http://127.0.0.1:15000/openidc").is_ok());
        for issuer in [
            "http://passi.cloud/openidc",
            "https://passi.cloud/other",
            "https://passi.cloud/openidc?x=1",
            "https://user:secret@passi.cloud/openidc",
        ] {
            assert!(validate_production_issuer(issuer).is_err(), "{issuer}");
        }
    }

    #[test]
    fn production_database_rejects_synthetic_identity() {
        assert!(
            validate_production_database("postgresql://passi:secret@database:5432/passi").is_ok()
        );
        for connection in [
            "postgresql://passi_contract:secret@database:5432/passi",
            "postgresql://passi:secret@database:5432/passi_identity_contract_0123456789abcdef0123456789abcdef",
            "postgresql://passi:secret@database:5432/passi?sslmode=require",
        ] {
            assert!(
                validate_production_database(connection).is_err(),
                "{connection}"
            );
        }
    }
}
