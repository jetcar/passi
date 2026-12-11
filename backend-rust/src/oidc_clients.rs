//! Registered-client operations against the separate OpenIDC database.
use crate::oidc_claims::Object;
use crate::pg_pool::ReconnectingClient as Client;
use crate::redis_store::RedisStore;
use axum::{
    body::Body,
    http::{HeaderMap, StatusCode},
    response::{IntoResponse, Response},
};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use chrono::{DateTime, Utc};
use rsa::rand_core::{OsRng, RngCore};
use serde_json::{Value, json};

pub(crate) const DYNAMIC_CLIENT_KEY_PREFIX: &str = "OpenIDC.Models.OidcClient.oidc:dynamic:";

pub(crate) fn dynamic_client_key(id: &str) -> String {
    format!("{DYNAMIC_CLIENT_KEY_PREFIX}{id}")
}

pub(crate) async fn dynamic_client(
    redis: &RedisStore,
    id: &str,
) -> Result<Option<serde_json::Map<String, Value>>, ()> {
    let raw = redis
        .get_raw(&dynamic_client_key(id))
        .await
        .map_err(|_| ())?;
    match raw {
        None => Ok(None),
        Some(raw) if raw.trim() == "null" => Ok(None),
        Some(raw) => match crate::redis_codec::decode::<Value>(&raw).map_err(|_| ())? {
            Value::Object(value) => Ok(Some(value)),
            _ => Err(()),
        },
    }
}

pub struct ClientList {
    database: Client,
    allowed_callers: Vec<String>,
}

impl ClientList {
    pub fn new(database: Client, policy: Option<&str>) -> Self {
        let policy = policy
            .filter(|p| !p.trim().is_empty())
            .unwrap_or("SampleApp");
        Self {
            database,
            allowed_callers: policy
                .split(',')
                .map(str::trim)
                .filter(|p| !p.is_empty())
                .map(str::to_owned)
                .collect(),
        }
    }

    pub(crate) async fn list(&self, claims: &Object, headers: &HeaderMap) -> Response {
        let owner = match self.owner(claims, headers) {
            Ok(owner) => owner,
            Err(response) => return response,
        };
        match self.rows(&owner).await {
            Ok(rows) => crate::http_format::json(StatusCode::OK, Value::Array(rows), headers),
            // Never disclose connection details or stored secrets on a database failure.
            Err(_) => StatusCode::INTERNAL_SERVER_ERROR.into_response(),
        }
    }

    fn owner(&self, claims: &Object, headers: &HeaderMap) -> Result<String, Response> {
        let caller = claims.claims("client_id").into_iter().next();
        if !caller.is_some_and(|c| !c.is_empty() && self.allowed_callers.contains(&c)) {
            return Err(StatusCode::FORBIDDEN.into_response());
        }
        let owner = claims
            .claims("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier")
            .into_iter()
            .next();
        let Some(owner) = owner.filter(|s| !s.trim().is_empty()) else {
            return Err(crate::http_format::encoded(StatusCode::UNAUTHORIZED,
                json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.2", "title":"Unauthorized", "status":401, "traceId":uuid::Uuid::new_v4().to_string()}).to_string(),
                "application/problem+json", headers));
        };
        Ok(owner)
    }

    pub(crate) async fn delete(
        &self,
        claims: &Object,
        client_id: &str,
        headers: &HeaderMap,
    ) -> Response {
        let owner = match self.owner(claims, headers) {
            Ok(owner) => owner,
            Err(response) => return response,
        };
        if client_id.trim().is_empty() {
            return not_found(headers);
        }
        let id: uuid::Uuid = match self.database.query_opt("SELECT \"Id\" FROM \"RegisteredClients\" WHERE \"ClientId\"=$1 AND \"OwnerSubject\"=$2", &[&client_id,&owner]).await {
            Ok(Some(row)) => row.get(0),
            Ok(None) => return not_found(headers),
            Err(_) => return StatusCode::INTERNAL_SERVER_ERROR.into_response(),
        };
        match self
            .database
            .execute(
                "DELETE FROM \"RegisteredClients\" WHERE \"Id\"=$1 AND \"OwnerSubject\"=$2",
                &[&id, &owner],
            )
            .await
        {
            Ok(1) => StatusCode::NO_CONTENT.into_response(),
            _ => StatusCode::INTERNAL_SERVER_ERROR.into_response(),
        }
    }

    pub(crate) async fn create(
        &self,
        claims: &Object,
        body: Body,
        headers: &HeaderMap,
    ) -> Response {
        // MVC binds the body after authentication but before the action's caller gate.
        let input = match crate::http_input::json_body::<crate::http_input::ClientRegistration>(
            body, headers,
        )
        .await
        {
            Ok(input) => input,
            Err(response) => return response,
        };
        let owner = match self.owner(claims, headers) {
            Ok(owner) => owner,
            Err(response) => return response,
        };
        let (kind, name, uris) = match registration(input) {
            Ok(input) => input,
            Err(message) => return registration_error(message, headers),
        };
        match self.insert(&owner, &kind, &name, &uris).await {
            Ok(Some(value)) => crate::http_format::json(StatusCode::OK, value, headers),
            Ok(None) => {
                registration_error("You can register at most 20 applications".into(), headers)
            }
            Err(_) => StatusCode::INTERNAL_SERVER_ERROR.into_response(),
        }
    }

    pub(crate) async fn update(
        &self,
        claims: &Object,
        id: &str,
        body: Body,
        headers: &HeaderMap,
    ) -> Response {
        let input =
            match crate::http_input::json_body::<crate::http_input::ClientUpdate>(body, headers)
                .await
            {
                Ok(input) => input,
                Err(response) => return response,
            };
        let owner = match self.owner(claims, headers) {
            Ok(owner) => owner,
            Err(response) => return response,
        };
        match self.update_owned(&owner, id, input, headers).await {
            Ok(response) => response,
            Err(_) => StatusCode::INTERNAL_SERVER_ERROR.into_response(),
        }
    }

    async fn update_owned(
        &self,
        owner: &str,
        client_id: &str,
        input: crate::http_input::ClientUpdate,
        headers: &HeaderMap,
    ) -> Result<Response, Box<dyn std::error::Error + Send + Sync>> {
        // Ownership lookup precedes business validation and does not expose a foreign row.
        let row = if client_id.trim().is_empty() {
            None
        } else {
            self.database.query_opt("SELECT \"Id\", \"ClientType\", \"CreatedAt\" FROM \"RegisteredClients\" WHERE \"ClientId\"=$1 AND \"OwnerSubject\"=$2", &[&client_id, &owner]).await?
        };
        let Some(row) = row else {
            return Ok(not_found(headers));
        };
        let (name, uris) = match registration_fields(input.display_name, input.redirect_uris) {
            Ok(fields) => fields,
            Err(message) => return Ok(registration_error(message, headers)),
        };
        let id: uuid::Uuid = row.try_get(0)?;
        let kind: String = row.try_get(1)?;
        let created: DateTime<Utc> = row.try_get(2)?;
        let now = Utc::now();
        let changed = self.database.execute("UPDATE \"RegisteredClients\" SET \"DisplayName\"=$1, \"RedirectUris\"=$2, \"UpdatedAt\"=$3 WHERE \"Id\"=$4 AND \"OwnerSubject\"=$5", &[&name,&uris,&now,&id,&owner]).await?;
        if changed != 1 {
            return Ok(StatusCode::INTERNAL_SERVER_ERROR.into_response());
        }
        Ok(crate::http_format::json(
            StatusCode::OK,
            json!({"clientId":client_id,"displayName":name,"clientType":kind,"redirectUris":uris,"createdAt":timestamp(created),"clientSecret":null}),
            headers,
        ))
    }

    pub(crate) async fn rotate(
        &self,
        claims: &Object,
        client_id: &str,
        headers: &HeaderMap,
    ) -> Response {
        let owner = match self.owner(claims, headers) {
            Ok(owner) => owner,
            Err(response) => return response,
        };
        match self.rotate_owned(&owner, client_id, headers).await {
            Ok(response) => response,
            Err(_) => StatusCode::INTERNAL_SERVER_ERROR.into_response(),
        }
    }

    async fn rotate_owned(
        &self,
        owner: &str,
        client_id: &str,
        headers: &HeaderMap,
    ) -> Result<Response, Box<dyn std::error::Error + Send + Sync>> {
        let row = if client_id.trim().is_empty() {
            None
        } else {
            self.database.query_opt("SELECT \"Id\", \"ClientType\", \"CreatedAt\", \"DisplayName\", \"RedirectUris\" FROM \"RegisteredClients\" WHERE \"ClientId\"=$1 AND \"OwnerSubject\"=$2", &[&client_id,&owner]).await?
        };
        let Some(row) = row else {
            return Ok(not_found(headers));
        };
        let kind: String = row.try_get(1)?;
        if kind != "web" {
            return Ok(registration_error(
                "Only website clients have a secret".into(),
                headers,
            ));
        }
        let id: uuid::Uuid = row.try_get(0)?;
        let created: DateTime<Utc> = row.try_get(2)?;
        let name: String = row.try_get(3)?;
        let uris: Vec<Option<String>> = row.try_get(4)?;
        let mut bytes = [0u8; 32];
        OsRng.try_fill_bytes(&mut bytes)?;
        let secret = URL_SAFE_NO_PAD.encode(bytes);
        let hash = crate::auth::hash_client_secret(&secret);
        let now = Utc::now();
        let changed = self.database.execute("UPDATE \"RegisteredClients\" SET \"ClientSecretHash\"=$1, \"UpdatedAt\"=$2 WHERE \"Id\"=$3 AND \"OwnerSubject\"=$4", &[&hash,&now,&id,&owner]).await?;
        if changed != 1 {
            return Ok(StatusCode::INTERNAL_SERVER_ERROR.into_response());
        }
        Ok(crate::http_format::json(
            StatusCode::OK,
            json!({"clientId":client_id,"displayName":name,"clientType":kind,"redirectUris":uris,"createdAt":timestamp(created),"clientSecret":secret}),
            headers,
        ))
    }

    async fn insert(
        &self,
        owner: &str,
        kind: &str,
        name: &str,
        uris: &[String],
    ) -> Result<Option<Value>, Box<dyn std::error::Error + Send + Sync>> {
        // Match the reference's separate count and insert; no invented atomic quota.
        let count: i64 = self
            .database
            .query_one(
                "SELECT COUNT(*) FROM \"RegisteredClients\" WHERE \"OwnerSubject\" = $1",
                &[&owner],
            )
            .await?
            .try_get(0)?;
        if count >= 20 {
            return Ok(None);
        }
        let id = uuid::Uuid::new_v4();
        let mut identifier = [0u8; 18];
        OsRng.try_fill_bytes(&mut identifier)?;
        let client_id = format!("pc_{}", URL_SAFE_NO_PAD.encode(identifier));
        let secret = if kind == "web" {
            let mut bytes = [0u8; 32];
            OsRng.try_fill_bytes(&mut bytes)?;
            Some(URL_SAFE_NO_PAD.encode(bytes))
        } else {
            None
        };
        let hash = secret.as_deref().map(crate::auth::hash_client_secret);
        let now = Utc::now();
        // DateTime.UtcNow has 100ns precision. Npgsql/tokio-postgres persist microseconds.
        let now =
            DateTime::from_timestamp(now.timestamp(), now.timestamp_subsec_nanos() / 100 * 100)
                .unwrap();
        self.database.execute("INSERT INTO \"RegisteredClients\" (\"Id\",\"ClientId\",\"ClientSecretHash\",\"DisplayName\",\"ClientType\",\"RedirectUris\",\"OwnerSubject\",\"CreatedAt\",\"UpdatedAt\") VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$8)",
            &[&id,&client_id,&hash,&name,&kind,&uris,&owner,&now]).await?;
        Ok(Some(
            json!({"clientId":client_id,"displayName":name,"clientType":kind,"redirectUris":uris,"createdAt":timestamp(now),"clientSecret":secret}),
        ))
    }

    async fn rows(&self, owner: &str) -> Result<Vec<Value>, tokio_postgres::Error> {
        let rows = self.database.query(
            "SELECT \"ClientId\", \"DisplayName\", \"ClientType\", \"RedirectUris\", \"CreatedAt\" FROM \"RegisteredClients\" WHERE \"OwnerSubject\" = $1 ORDER BY \"CreatedAt\"",
            &[&owner],
        ).await?;
        rows.into_iter()
            .map(|row| {
                let created: DateTime<Utc> = row.try_get(4)?;
                Ok(json!({
                    "clientId":row.try_get::<_, String>(0)?,
                    "displayName":row.try_get::<_, String>(1)?,
                    "clientType":row.try_get::<_, String>(2)?,
                "redirectUris":row.try_get::<_, Vec<Option<String>>>(3)?,
                "createdAt":timestamp(created),
                    "clientSecret":null
                }))
            })
            .collect()
    }
}

fn timestamp(value: DateTime<Utc>) -> String {
    // System.Text.Json trims every trailing fractional zero, rather than
    // choosing Chrono's fixed 3/6/9-digit fractional groups.
    let whole = value.format("%Y-%m-%dT%H:%M:%S");
    let ticks = value.timestamp_subsec_nanos() / 100;
    if ticks == 0 {
        format!("{whole}Z")
    } else {
        let fraction = format!("{ticks:07}");
        format!("{whole}.{}Z", fraction.trim_end_matches('0'))
    }
}

fn registration_error(message: String, headers: &HeaderMap) -> Response {
    crate::http_format::json(StatusCode::BAD_REQUEST, json!({"errors":message}), headers)
}

fn not_found(headers: &HeaderMap) -> Response {
    crate::http_format::encoded(StatusCode::NOT_FOUND,
        json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.5", "title":"Not Found", "status":404, "traceId":uuid::Uuid::new_v4().to_string()}).to_string(),
        "application/problem+json", headers)
}

fn registration(
    input: crate::http_input::ClientRegistration,
) -> Result<(String, String, Vec<String>), String> {
    let kind = input.client_type.unwrap_or_default().trim().to_lowercase();
    if kind != "web" && kind != "app" {
        return Err("Client type must be 'web' or 'app'".into());
    }
    let (name, uris) = registration_fields(input.display_name, input.redirect_uris)?;
    Ok((kind, name, uris))
}

fn registration_fields(
    display_name: Option<String>,
    redirect_uris: Option<Vec<Option<String>>>,
) -> Result<(String, Vec<String>), String> {
    let name = display_name.unwrap_or_default().trim().to_owned();
    if name.is_empty() {
        return Err("Name is required".into());
    }
    if name.encode_utf16().count() > 100 {
        return Err("Name must be at most 100 characters".into());
    }
    let mut uris = Vec::new();
    for uri in redirect_uris.unwrap_or_default().into_iter().flatten() {
        let uri = uri.trim().to_owned();
        if !uri.is_empty() && !uris.contains(&uri) {
            uris.push(uri);
        }
    }
    if uris.is_empty() {
        return Err("At least one redirect URI is required".into());
    }
    if uris.len() > 10 {
        return Err("At most 10 redirect URIs are allowed".into());
    }
    for uri in &uris {
        if uri.encode_utf16().count() > 2048 {
            return Err("Redirect URI is too long".into());
        }
        let parsed = absolute_uri(uri)
            .ok_or_else(|| format!("Redirect URI is not an absolute URL: {uri}"))?;
        if parsed.fragment().is_some() {
            return Err(format!("Redirect URI must not contain a fragment: {uri}"));
        }
        let loopback = match parsed.host() {
            Some(url::Host::Domain(_)) => raw_host(uri).is_some_and(|host| {
                host.eq_ignore_ascii_case("localhost") || host.eq_ignore_ascii_case("loopback")
            }),
            Some(url::Host::Ipv4(address)) => {
                raw_host(uri).is_some_and(str::is_ascii) && address.is_loopback()
            }
            Some(url::Host::Ipv6(address)) => {
                address.is_loopback()
                    || address
                        .to_ipv4()
                        .is_some_and(|v4| v4 == std::net::Ipv4Addr::LOCALHOST)
            }
            None => false,
        };
        if parsed.scheme() != "https" && !(parsed.scheme() == "http" && loopback) {
            return Err(format!(
                "Redirect URI must use https (http is allowed only for localhost): {uri}"
            ));
        }
    }
    Ok((name, uris))
}

fn absolute_uri(value: &str) -> Option<url::Url> {
    let (scheme, rest) = value.split_once(':')?;
    if matches!(scheme.to_ascii_lowercase().as_str(), "http" | "https") {
        let authority = rest.strip_prefix("//")?.split(['/', '?', '#']).next()?;
        // WHATWG repairs these forms, whereas System.Uri rejects them. Never
        // canonicalize an invalid authority into an accepted redirect target.
        if authority.is_empty() || authority.chars().any(|c| c == '\\' || c.is_control()) {
            return None;
        }
        let host_port = authority.rsplit('@').next()?;
        if !host_port.starts_with('[') && host_port.split(':').next()?.contains('%') {
            return None;
        }
    }
    url::Url::parse(value).ok()
}

// System.Uri determines loopback before WHATWG/IDNA compatibility mapping.
fn raw_host(value: &str) -> Option<&str> {
    let authority = value.split_once("://")?.1.split(['/', '?', '#']).next()?;
    let host_port = authority.rsplit('@').next()?;
    if host_port.starts_with('[') {
        Some(host_port.split_once(']')?.0)
    } else {
        host_port.split(':').next()
    }
}
