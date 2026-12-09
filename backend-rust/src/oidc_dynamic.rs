//! OIDC dynamic client registration with the production bounded Redis index.
use crate::oidc_clients::dynamic_client_key;
use crate::redis_store::RedisStore;
use axum::{
    body::{Body, to_bytes},
    http::{HeaderMap, StatusCode, header},
    response::{IntoResponse, Response},
};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use chrono::{SecondsFormat, Utc};
use rsa::rand_core::{OsRng, RngCore};
use serde::Deserialize;
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{net::IpAddr, time::Duration};

const INDEX: &str = "oidc:dynamic:index";
const GLOBAL_RATE_KEY: &str = "ratelimit:openidc:registration";
const PER_IP_RATE_KEY: &str = "ratelimit:openidc:registration:";
const MAX_REDIRECT_URIS: usize = 10;
const MAX_REDIRECT_URI_LENGTH: usize = 2048;
const MAX_CLIENT_NAME: usize = 200;
const MAX_SCOPE: usize = 200;

pub(crate) struct DynamicRegistration {
    redis: RedisStore,
    capacity: u32,
    rate_limit: u32,
    lifetime: Duration,
}

#[derive(Deserialize)]
struct RegistrationRequest {
    redirect_uris: Option<Vec<String>>,
    client_name: Option<String>,
    #[serde(default = "default_auth_method")]
    token_endpoint_auth_method: String,
    #[serde(default = "default_grants")]
    grant_types: Vec<String>,
    #[serde(default = "default_response_types")]
    response_types: Vec<String>,
    #[serde(default = "default_scope")]
    scope: String,
    client_secret: Option<Value>,
    jwks_uri: Option<Value>,
    jwks: Option<Value>,
}

fn default_auth_method() -> String {
    "none".into()
}
fn default_grants() -> Vec<String> {
    vec!["authorization_code".into(), "refresh_token".into()]
}
fn default_response_types() -> Vec<String> {
    vec!["code".into()]
}
fn default_scope() -> String {
    "openid profile email".into()
}

impl DynamicRegistration {
    pub(crate) async fn from_environment() -> Result<Option<Self>, &'static str> {
        let Some(url) = std::env::var("PASSI_OIDC_DYNAMIC_REDIS_URL")
            .ok()
            .filter(|value| !value.is_empty())
        else {
            return Ok(None);
        };
        let redis = RedisStore::connect(&url)
            .await
            .map_err(|_| "Dynamic registration Redis connection failed")?;
        Ok(Some(Self {
            redis,
            capacity: setting("PASSI_OIDC_DYNAMIC_CAPACITY", 10_000, 100_000)?,
            rate_limit: setting("PASSI_OIDC_DYNAMIC_RATE_LIMIT", 30, 1_000)?,
            lifetime: Duration::from_secs(
                u64::from(setting("PASSI_OIDC_DYNAMIC_LIFETIME_DAYS", 30, 90)?) * 86_400,
            ),
        }))
    }

    pub(crate) async fn register(
        &self,
        headers: &HeaderMap,
        peer: Option<IpAddr>,
        body: Body,
    ) -> Response {
        let media = headers
            .get(header::CONTENT_TYPE)
            .and_then(|value| value.to_str().ok())
            .unwrap_or("")
            .split(';')
            .next()
            .unwrap_or("")
            .trim()
            .to_ascii_lowercase();
        if media != "application/json"
            && media != "text/json"
            && !(media.starts_with("application/") && media.ends_with("+json"))
        {
            return StatusCode::UNSUPPORTED_MEDIA_TYPE.into_response();
        }
        let bytes = match to_bytes(body, 16_384).await {
            Ok(bytes) if bytes.is_empty() => {
                return registration_error("invalid_client_metadata", headers);
            }
            Ok(bytes) => bytes,
            Err(_) => return StatusCode::PAYLOAD_TOO_LARGE.into_response(),
        };
        let request: RegistrationRequest = match serde_json::from_slice(&bytes) {
            Ok(request) => request,
            Err(_) => return registration_error("invalid_client_metadata", headers),
        };
        let (allowed, retry) = match self
            .redis
            .try_acquire_fixed_window(GLOBAL_RATE_KEY, self.rate_limit, Duration::from_secs(60))
            .await
        {
            Ok(value) => value,
            Err(_) => return registration_error("temporarily_unavailable", headers),
        };
        if !allowed {
            return rate_limited(retry, headers);
        }
        let ip = client_ip(headers, peer);
        let key = format!("{PER_IP_RATE_KEY}{}", hex_sha256(&ip));
        let (allowed, retry) = match self
            .redis
            .try_acquire_fixed_window(&key, 5, Duration::from_secs(60))
            .await
        {
            Ok(value) => value,
            Err(_) => return registration_error("temporarily_unavailable", headers),
        };
        if !allowed {
            return rate_limited(retry, headers);
        }
        if let Err(code) = validate(&request) {
            return registration_error(code, headers);
        }
        let now = Utc::now();
        let expires = now + chrono::Duration::from_std(self.lifetime).unwrap_or_default();
        let id = format!(
            "mcp_{}",
            URL_SAFE_NO_PAD.encode({
                let mut bytes = [0u8; 32];
                OsRng.fill_bytes(&mut bytes);
                bytes
            })
        );
        let redirects = request.redirect_uris.clone().unwrap_or_default();
        let scopes = scope_list(&request.scope);
        let name = request.client_name.unwrap_or_else(|| "MCP client".into());
        let client = json!({
            "ClientId": id,
            "ClientSecret": null,
            "DisplayName": name,
            "RedirectUris": redirects,
            "AllowedScopes": scopes,
            "GrantTypes": ["authorization_code", "refresh_token"],
            "RequiresPkce": true,
            "ConsentType": null,
            "CreatedAt": now.to_rfc3339_opts(SecondsFormat::Micros, true),
            "ClientSecretHash": null,
            "RequireClientSecret": false,
            "IsPublicClient": true,
            "IsDynamic": true,
            "ExpiresAt": expires.to_rfc3339_opts(SecondsFormat::Micros, true),
        });
        let key = dynamic_client_key(&id);
        match self
            .redis
            .try_add_bounded(INDEX, &key, &client, self.capacity, self.lifetime)
            .await
        {
            Ok(true) => {}
            Ok(false) | Err(_) => {
                return registration_error("temporarily_unavailable", headers);
            }
        }
        let mut response = crate::http_format::json(
            StatusCode::CREATED,
            json!({
                "client_id": id,
                "client_id_issued_at": now.timestamp(),
                "client_id_expires_at": expires.timestamp(),
                "client_name": name,
                "redirect_uris": redirects,
                "token_endpoint_auth_method": "none",
                "grant_types": ["authorization_code", "refresh_token"],
                "response_types": ["code"],
                "scope": scopes.join(" "),
            }),
            headers,
        );
        response
            .headers_mut()
            .insert(header::CACHE_CONTROL, "no-store".parse().unwrap());
        response
            .headers_mut()
            .insert(header::PRAGMA, "no-cache".parse().unwrap());
        response
    }
}

fn validate(request: &RegistrationRequest) -> Result<(), &'static str> {
    let Some(redirects) = request.redirect_uris.as_ref() else {
        return Err("invalid_redirect_uri");
    };
    if redirects.is_empty() || redirects.len() > MAX_REDIRECT_URIS {
        return Err("invalid_redirect_uri");
    }
    if redirects.iter().any(|uri| !safe_redirect(uri)) {
        return Err("invalid_redirect_uri");
    }
    if request.token_endpoint_auth_method != "none"
        || request.client_secret.is_some()
        || request.jwks_uri.is_some()
        || request.jwks.is_some()
        || !exact_set(
            &request.grant_types,
            &["authorization_code", "refresh_token"],
        )
        || !exact_set(&request.response_types, &["code"])
        || request.client_name.as_ref().is_some_and(|name| {
            name.chars().count() > MAX_CLIENT_NAME || name.chars().any(char::is_control)
        })
        || request.scope.len() > MAX_SCOPE
    {
        return Err("invalid_client_metadata");
    }
    let scopes = scope_list(&request.scope);
    if scopes.is_empty()
        || scopes
            .iter()
            .any(|scope| !matches!(scope.as_str(), "openid" | "email" | "profile"))
    {
        return Err("invalid_client_metadata");
    }
    Ok(())
}

fn safe_redirect(value: &str) -> bool {
    if value.is_empty()
        || value.len() > MAX_REDIRECT_URI_LENGTH
        || value.chars().any(char::is_whitespace)
        || value.chars().any(char::is_control)
        || value.chars().any(|c| matches!(c, '*' | '#' | '\\'))
        || !valid_percent_encoding(value)
    {
        return false;
    }
    let Ok(url) = url::Url::parse(value) else {
        return false;
    };
    if url.host_str().is_none_or(str::is_empty)
        || !url.username().is_empty()
        || url.password().is_some()
        || url.fragment().is_some()
    {
        return false;
    }
    match url.scheme() {
        "https" => true,
        "http" => matches!(
            url.host_str(),
            Some("localhost" | "127.0.0.1" | "[::1]" | "::1")
        ),
        _ => false,
    }
}

fn valid_percent_encoding(value: &str) -> bool {
    let bytes = value.as_bytes();
    let mut index = 0;
    while index < bytes.len() {
        if bytes[index] == b'%' {
            if index + 2 >= bytes.len()
                || !bytes[index + 1].is_ascii_hexdigit()
                || !bytes[index + 2].is_ascii_hexdigit()
            {
                return false;
            }
            index += 3;
        } else {
            index += 1;
        }
    }
    true
}

fn scope_list(value: &str) -> Vec<String> {
    let mut scopes = Vec::new();
    for scope in value.split_whitespace() {
        if !scopes.iter().any(|existing| existing == scope) {
            scopes.push(scope.to_owned());
        }
    }
    scopes
}

fn exact_set(actual: &[String], expected: &[&str]) -> bool {
    actual.len() == expected.len()
        && expected
            .iter()
            .all(|expected| actual.iter().any(|actual| actual == expected))
}

fn setting(name: &str, fallback: u32, maximum: u32) -> Result<u32, &'static str> {
    match std::env::var(name) {
        Ok(value) => value
            .parse::<u32>()
            .ok()
            .filter(|value| *value > 0)
            .map(|value| value.min(maximum))
            .ok_or("Invalid dynamic registration setting"),
        Err(_) => Ok(fallback),
    }
}

fn hex_sha256(value: &str) -> String {
    Sha256::digest(value.as_bytes())
        .iter()
        .map(|byte| format!("{byte:02X}"))
        .collect()
}

fn client_ip(headers: &HeaderMap, peer: Option<IpAddr>) -> String {
    headers
        .get_all("x-forwarded-for")
        .iter()
        .filter_map(|value| value.to_str().ok())
        .flat_map(|value| value.split(','))
        .filter_map(|value| value.trim().parse::<IpAddr>().ok())
        .next_back()
        .or(peer)
        .map(|ip| ip.to_string())
        .unwrap_or_else(|| "unknown".into())
}

fn registration_error(error: &str, headers: &HeaderMap) -> Response {
    crate::http_format::json(StatusCode::BAD_REQUEST, json!({ "error": error }), headers)
}

fn rate_limited(retry: Duration, headers: &HeaderMap) -> Response {
    let mut response = crate::http_format::json(
        StatusCode::TOO_MANY_REQUESTS,
        json!({ "error": "temporarily_unavailable" }),
        headers,
    );
    let seconds = retry.as_millis().div_ceil(1000).max(1);
    response
        .headers_mut()
        .insert(header::RETRY_AFTER, seconds.to_string().parse().unwrap());
    response
}

#[cfg(test)]
mod tests {
    use super::*;

    fn request() -> RegistrationRequest {
        RegistrationRequest {
            redirect_uris: Some(vec!["https://example.com/cb".into()]),
            client_name: Some("MCP".into()),
            token_endpoint_auth_method: "none".into(),
            grant_types: default_grants(),
            response_types: default_response_types(),
            scope: default_scope(),
            client_secret: None,
            jwks_uri: None,
            jwks: None,
        }
    }

    #[test]
    fn accepts_safe_redirects() {
        for uri in [
            "https://client.example/cb?registered=1",
            "http://127.0.0.1:4242/callback",
            "http://[::1]:4242/callback",
            "http://localhost:4242/callback",
        ] {
            let mut value = request();
            value.redirect_uris = Some(vec![uri.into()]);
            assert!(validate(&value).is_ok(), "{uri}");
        }
    }

    #[test]
    fn rejects_unsafe_metadata() {
        for uri in [
            "http://example.com/cb",
            "http://localhost.evil.example/cb",
            "http://192.168.1.1/cb",
            "https://*.example.com/cb",
            "https://example.com/*",
            "https://example.com/cb#fragment",
            "https://user:pass@example.com/cb",
            "javascript:alert(1)",
            "//example.com/cb",
            "https://example.com/\\evil",
            " https://example.com/cb",
            "https://example.com/%zz",
            "",
        ] {
            let mut value = request();
            value.redirect_uris = Some(vec![uri.into()]);
            assert_eq!(validate(&value), Err("invalid_redirect_uri"), "{uri}");
        }
        let mut value = request();
        value.token_endpoint_auth_method = "client_secret_post".into();
        assert_eq!(validate(&value), Err("invalid_client_metadata"));
        value = request();
        value.client_secret = Some(json!("secret"));
        assert_eq!(validate(&value), Err("invalid_client_metadata"));
        value = request();
        value.scope = "admin".into();
        assert_eq!(validate(&value), Err("invalid_client_metadata"));
    }

    #[test]
    fn scope_list_is_distinct_and_preserves_order() {
        assert_eq!(
            scope_list("openid email openid profile"),
            vec!["openid", "email", "profile"]
        );
    }
}
