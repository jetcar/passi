//! Shared Google service-account RS256 OAuth2 token client and endpoint validation.

use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use rsa::{
    Pkcs1v15Sign, RsaPrivateKey,
    pkcs1::DecodeRsaPrivateKey,
    pkcs8::DecodePrivateKey,
    sha2::{Digest, Sha256},
};
use serde::Deserialize;
use serde_json::json;
use std::{
    path::Path,
    time::{Duration, Instant},
};
use tokio::sync::Mutex;

#[derive(Deserialize)]
struct ServiceAccount {
    project_id: Option<String>,
    private_key: String,
    client_email: String,
    token_uri: Option<String>,
}

#[derive(Deserialize)]
struct TokenResponse {
    access_token: String,
    expires_in: u64,
}

struct CachedToken {
    value: String,
    expires_at: Instant,
}

pub(crate) struct GcpServiceAccountAuth {
    client: reqwest::Client,
    token_uri: String,
    token_audience: String,
    project_id: String,
    client_email: String,
    scope: String,
    key: RsaPrivateKey,
    label: &'static str,
    token: Mutex<Option<CachedToken>>,
}

pub(crate) fn setting(name: &str) -> Option<String> {
    std::env::var(name).ok().filter(|value| !value.is_empty())
}

fn loopback(host: Option<&str>) -> bool {
    host.is_some_and(|host| {
        host.eq_ignore_ascii_case("127.0.0.1") || host.eq_ignore_ascii_case("localhost")
    })
}

fn internal_egress(host: Option<&str>) -> bool {
    host.is_some_and(|host| host.eq_ignore_ascii_case("passi-egress"))
}

pub(crate) fn validate_endpoint(
    value: &str,
    production: bool,
    allow_path: bool,
    label: &'static str,
) -> Result<String, &'static str> {
    let url = url::Url::parse(value).map_err(|_| match label {
        "Firebase" => "Invalid Firebase endpoint",
        _ => "Invalid Cloud Trace endpoint",
    })?;
    let loopback_http = !production && url.scheme() == "http" && loopback(url.host_str());
    let egress_http = url.scheme() == "http" && internal_egress(url.host_str());
    if !(url.scheme() == "https" || loopback_http || egress_http)
        || url.host_str().is_none_or(str::is_empty)
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
        || !(allow_path || egress_http || matches!(url.path(), "" | "/"))
    {
        return Err(match label {
            "Firebase" => "Firebase endpoints require HTTPS outside loopback tests",
            _ => "Cloud Trace endpoints require HTTPS outside loopback tests",
        });
    }
    Ok(value.trim_end_matches('/').to_owned())
}

pub(crate) fn parse_key(pem: &str, label: &'static str) -> Result<RsaPrivateKey, &'static str> {
    RsaPrivateKey::from_pkcs8_pem(pem)
        .or_else(|_| RsaPrivateKey::from_pkcs1_pem(pem))
        .map_err(|_| match label {
            "Firebase" => "Invalid Firebase private key",
            _ => "Invalid Cloud Trace private key",
        })
}

fn valid_project_id(value: &str) -> bool {
    !value.is_empty()
        && !value
            .chars()
            .any(|c| c.is_whitespace() || matches!(c, '/' | '?' | '#'))
}

impl GcpServiceAccountAuth {
    pub(crate) fn from_file(
        credentials_path: &str,
        project_override: Option<String>,
        scope: &str,
        production: bool,
        label: &'static str,
    ) -> Result<Self, &'static str> {
        let raw =
            std::fs::read_to_string(Path::new(credentials_path)).map_err(|_| match label {
                "Firebase" => "Cannot read Firebase credentials",
                _ => "Cannot read Cloud Trace credentials",
            })?;
        let account: ServiceAccount = serde_json::from_str(&raw).map_err(|_| match label {
            "Firebase" => "Invalid Firebase credentials",
            _ => "Invalid Cloud Trace credentials",
        })?;
        let project_id = project_override
            .or(account.project_id)
            .filter(|value| valid_project_id(value))
            .ok_or(match label {
                "Firebase" => "Firebase project ID is required",
                _ => "Cloud Trace project ID is required",
            })?;
        let token_audience = validate_endpoint(
            &account
                .token_uri
                .unwrap_or_else(|| "https://oauth2.googleapis.com/token".into()),
            production,
            true,
            label,
        )?;
        let token_uri = match setting("PASSI_GOOGLE_OAUTH_TOKEN_URL") {
            Some(override_url) => validate_endpoint(&override_url, production, true, label)?,
            None => token_audience.clone(),
        };
        if account.client_email.trim().is_empty() {
            return Err(match label {
                "Firebase" => "Firebase client email is required",
                _ => "Cloud Trace client email is required",
            });
        }
        let key = parse_key(&account.private_key, label)?;
        Ok(Self::from_parts_with_audience(
            token_uri,
            token_audience,
            project_id,
            account.client_email,
            scope.to_owned(),
            key,
            label,
        ))
    }

    #[cfg(test)]
    pub(crate) fn from_parts(
        token_uri: String,
        project_id: String,
        client_email: String,
        scope: String,
        key: RsaPrivateKey,
        label: &'static str,
    ) -> Self {
        let token_audience = token_uri.clone();
        Self::from_parts_with_audience(
            token_uri,
            token_audience,
            project_id,
            client_email,
            scope,
            key,
            label,
        )
    }

    fn from_parts_with_audience(
        token_uri: String,
        token_audience: String,
        project_id: String,
        client_email: String,
        scope: String,
        key: RsaPrivateKey,
        label: &'static str,
    ) -> Self {
        let client = reqwest::Client::builder()
            .redirect(reqwest::redirect::Policy::none())
            .no_proxy()
            .timeout(Duration::from_secs(15))
            .build()
            .expect("GCP HTTP client construction cannot fail");
        Self {
            client,
            token_uri,
            token_audience,
            project_id,
            client_email,
            scope,
            key,
            label,
            token: Mutex::new(None),
        }
    }

    pub(crate) fn client(&self) -> &reqwest::Client {
        &self.client
    }

    pub(crate) fn project_id(&self) -> &str {
        &self.project_id
    }

    pub(crate) async fn access_token(&self) -> Result<String, String> {
        let mut cached = self.token.lock().await;
        if let Some(token) = cached.as_ref()
            && token.expires_at > Instant::now() + Duration::from_secs(60)
        {
            return Ok(token.value.clone());
        }
        let label = self.label;
        let now = chrono::Utc::now().timestamp();
        let header = json!({"alg":"RS256","typ":"JWT"});
        let claims = json!({
            "iss": self.client_email,
            "scope": self.scope,
            "aud": self.token_audience,
            "iat": now,
            "exp": now + 3600,
        });
        let header = URL_SAFE_NO_PAD.encode(
            serde_json::to_vec(&header).map_err(|_| format!("{label} JWT encoding failed"))?,
        );
        let claims = URL_SAFE_NO_PAD.encode(
            serde_json::to_vec(&claims).map_err(|_| format!("{label} JWT encoding failed"))?,
        );
        let signing_input = format!("{header}.{claims}");
        let digest = Sha256::digest(signing_input.as_bytes());
        let signature = self
            .key
            .sign(Pkcs1v15Sign::new::<Sha256>(), &digest)
            .map_err(|_| format!("{label} JWT signing failed"))?;
        let assertion = format!("{signing_input}.{}", URL_SAFE_NO_PAD.encode(signature));
        let body = url::form_urlencoded::Serializer::new(String::new())
            .append_pair("grant_type", "urn:ietf:params:oauth:grant-type:jwt-bearer")
            .append_pair("assertion", &assertion)
            .finish();
        let response = self
            .client
            .post(&self.token_uri)
            .header(
                reqwest::header::CONTENT_TYPE,
                "application/x-www-form-urlencoded",
            )
            .body(body)
            .send()
            .await
            .map_err(|_| format!("{label} token request failed"))?;
        if !response.status().is_success() {
            return Err(format!(
                "{label} token endpoint returned HTTP {}",
                response.status().as_u16()
            ));
        }
        let token: TokenResponse = response
            .json()
            .await
            .map_err(|_| format!("Invalid {label} token response"))?;
        let lifetime = token.expires_in.saturating_sub(60).max(1);
        *cached = Some(CachedToken {
            value: token.access_token.clone(),
            expires_at: Instant::now() + Duration::from_secs(lifetime),
        });
        Ok(token.access_token)
    }
}
