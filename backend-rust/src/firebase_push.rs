//! Production Firebase Cloud Messaging transport for Auth/Start.
//!
//! The contract recorder remains the default in contract mode. This module is
//! only constructed when `PASSI_FIREBASE_CREDENTIALS_PATH` is explicitly set,
//! and it never accepts an HTTP endpoint in production.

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

pub struct FirebaseNotifier {
    client: reqwest::Client,
    token_uri: String,
    api_base: String,
    project_id: String,
    client_email: String,
    key: RsaPrivateKey,
    token: Mutex<Option<CachedToken>>,
}

fn setting(name: &str) -> Option<String> {
    std::env::var(name).ok().filter(|value| !value.is_empty())
}

fn loopback(host: Option<&str>) -> bool {
    host.is_some_and(|host| {
        host.eq_ignore_ascii_case("127.0.0.1") || host.eq_ignore_ascii_case("localhost")
    })
}

fn validate_endpoint(
    value: &str,
    production: bool,
    allow_path: bool,
) -> Result<String, &'static str> {
    let url = url::Url::parse(value).map_err(|_| "Invalid Firebase endpoint")?;
    let loopback_http = !production && url.scheme() == "http" && loopback(url.host_str());
    if !(url.scheme() == "https" || loopback_http)
        || url.host_str().is_none_or(str::is_empty)
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
        || !(allow_path || matches!(url.path(), "" | "/"))
    {
        return Err("Firebase endpoints require HTTPS outside loopback tests");
    }
    Ok(value.trim_end_matches('/').to_owned())
}

pub fn validate_api_base(value: &str, production: bool) -> Result<String, &'static str> {
    validate_endpoint(value, production, true)
}

fn parse_key(pem: &str) -> Result<RsaPrivateKey, &'static str> {
    RsaPrivateKey::from_pkcs8_pem(pem)
        .or_else(|_| RsaPrivateKey::from_pkcs1_pem(pem))
        .map_err(|_| "Invalid Firebase private key")
}

impl FirebaseNotifier {
    pub fn from_environment(production: bool) -> Result<Option<Self>, &'static str> {
        let Some(path) = setting("PASSI_FIREBASE_CREDENTIALS_PATH") else {
            return Ok(None);
        };
        let raw = std::fs::read_to_string(Path::new(&path))
            .map_err(|_| "Cannot read Firebase credentials")?;
        let account: ServiceAccount =
            serde_json::from_str(&raw).map_err(|_| "Invalid Firebase credentials")?;
        let project_id = setting("PASSI_FIREBASE_PROJECT_ID")
            .or(account.project_id)
            .filter(|value| {
                !value.is_empty()
                    && !value
                        .chars()
                        .any(|c| c.is_whitespace() || matches!(c, '/' | '?' | '#'))
            })
            .ok_or("Firebase project ID is required")?;
        let token_uri = validate_endpoint(
            &account
                .token_uri
                .unwrap_or_else(|| "https://oauth2.googleapis.com/token".into()),
            production,
            true,
        )?;
        let api_base = validate_endpoint(
            &setting("PASSI_FIREBASE_API_BASE")
                .unwrap_or_else(|| "https://fcm.googleapis.com".into()),
            production,
            false,
        )?;
        if account.client_email.trim().is_empty() {
            return Err("Firebase client email is required");
        }
        let key = parse_key(&account.private_key)?;
        Ok(Some(Self::from_parts(
            token_uri,
            api_base,
            project_id,
            account.client_email,
            key,
        )))
    }

    fn from_parts(
        token_uri: String,
        api_base: String,
        project_id: String,
        client_email: String,
        key: RsaPrivateKey,
    ) -> Self {
        let client = reqwest::Client::builder()
            .redirect(reqwest::redirect::Policy::none())
            .no_proxy()
            .timeout(Duration::from_secs(15))
            .build()
            .expect("Firebase HTTP client construction cannot fail");
        Self {
            client,
            token_uri,
            api_base,
            project_id,
            client_email,
            key,
            token: Mutex::new(None),
        }
    }

    async fn access_token(&self) -> Result<String, String> {
        let mut cached = self.token.lock().await;
        if let Some(token) = cached.as_ref()
            && token.expires_at > Instant::now() + Duration::from_secs(60)
        {
            return Ok(token.value.clone());
        }
        let now = chrono::Utc::now().timestamp();
        let header = json!({"alg":"RS256","typ":"JWT"});
        let claims = json!({
            "iss": self.client_email,
            "scope": "https://www.googleapis.com/auth/firebase.messaging",
            "aud": self.token_uri,
            "iat": now,
            "exp": now + 3600,
        });
        let header = URL_SAFE_NO_PAD
            .encode(serde_json::to_vec(&header).map_err(|_| "Firebase JWT encoding failed")?);
        let claims = URL_SAFE_NO_PAD
            .encode(serde_json::to_vec(&claims).map_err(|_| "Firebase JWT encoding failed")?);
        let signing_input = format!("{header}.{claims}");
        let digest = Sha256::digest(signing_input.as_bytes());
        let signature = self
            .key
            .sign(Pkcs1v15Sign::new::<Sha256>(), &digest)
            .map_err(|_| "Firebase JWT signing failed")?;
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
            .map_err(|_| "Firebase token request failed".to_owned())?;
        if !response.status().is_success() {
            return Err(format!(
                "Firebase token endpoint returned HTTP {}",
                response.status().as_u16()
            ));
        }
        let token: TokenResponse = response
            .json()
            .await
            .map_err(|_| "Invalid Firebase token response".to_owned())?;
        let lifetime = token.expires_in.saturating_sub(60).max(1);
        *cached = Some(CachedToken {
            value: token.access_token.clone(),
            expires_at: Instant::now() + Duration::from_secs(lifetime),
        });
        Ok(token.access_token)
    }

    pub async fn send(&self, token: &str, title: &str, body: &str) -> Result<(), String> {
        if token.trim().is_empty() {
            return Ok(());
        }
        let access_token = self.access_token().await?;
        let url = format!(
            "{}/v1/projects/{}/messages:send",
            self.api_base.trim_end_matches('/'),
            self.project_id
        );
        let message = json!({
            "message": {
                "token": token,
                "data": {"title": title, "body": body},
                "android": {"priority": "high"}
            }
        });
        let response = self
            .client
            .post(url)
            .bearer_auth(access_token)
            .json(&message)
            .send()
            .await
            .map_err(|_| "Firebase send request failed".to_owned())?;
        if response.status().is_success() {
            return Ok(());
        }
        let status = response.status().as_u16();
        let detail = response
            .text()
            .await
            .unwrap_or_default()
            .chars()
            .take(256)
            .collect::<String>();
        Err(format!("Firebase send returned HTTP {status}: {detail}"))
    }
}

pub fn truncate_error(value: &str) -> String {
    value.chars().take(256).collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use axum::{
        Router,
        body::Bytes,
        extract::State,
        http::{HeaderMap, StatusCode},
        routing::post,
    };
    use rsa::pkcs8::{EncodePrivateKey, LineEnding};
    use serde_json::Value;
    use tokio::sync::mpsc;

    #[derive(Debug)]
    struct Captured {
        path: String,
        authorization: Option<String>,
        body: String,
    }

    async fn fake_server(
        fail: bool,
    ) -> (
        String,
        mpsc::UnboundedReceiver<Captured>,
        tokio::task::JoinHandle<()>,
    ) {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = listener.local_addr().unwrap();
        let (tx, rx) = mpsc::unbounded_channel::<Captured>();
        let app = Router::new()
            .route(
                "/token",
                post(
                    |State(tx): State<mpsc::UnboundedSender<Captured>>,
                     headers: HeaderMap,
                     body: Bytes| async move {
                        let _ = tx.send(Captured {
                            path: "/token".into(),
                            authorization: headers
                                .get("authorization")
                                .and_then(|v| v.to_str().ok())
                                .map(str::to_owned),
                            body: String::from_utf8_lossy(&body).into_owned(),
                        });
                        axum::Json(json!({
                            "access_token": "test-access-token",
                            "expires_in": 3600
                        }))
                    },
                ),
            )
            .route(
                "/v1/projects/test-project/messages:send",
                post(
                    move |State(tx): State<mpsc::UnboundedSender<Captured>>,
                          headers: HeaderMap,
                          body: Bytes| async move {
                        let _ = tx.send(Captured {
                            path: "/v1/projects/test-project/messages:send".into(),
                            authorization: headers
                                .get("authorization")
                                .and_then(|v| v.to_str().ok())
                                .map(str::to_owned),
                            body: String::from_utf8_lossy(&body).into_owned(),
                        });
                        if fail {
                            (StatusCode::INTERNAL_SERVER_ERROR, "synthetic failure")
                        } else {
                            (StatusCode::OK, "{}")
                        }
                    },
                ),
            )
            .with_state(tx);
        let server = tokio::spawn(async move {
            let _ = axum::serve(listener, app).await;
        });
        (format!("http://{address}"), rx, server)
    }

    fn test_notifier(base: &str) -> FirebaseNotifier {
        let key = RsaPrivateKey::new(&mut rsa::rand_core::OsRng, 2048).unwrap();
        FirebaseNotifier::from_parts(
            format!("{base}/token"),
            base.to_owned(),
            "test-project".into(),
            "firebase@example.test".into(),
            key,
        )
    }

    #[tokio::test]
    async fn sends_data_only_message_and_caches_oauth_token() {
        let (base, mut rx, server) = fake_server(false).await;
        let notifier = test_notifier(&base);
        notifier
            .send("device-token", "Passi login", "{\"SessionId\":\"x\"}")
            .await
            .unwrap();
        notifier
            .send("device-token-2", "Passi login", "payload-2")
            .await
            .unwrap();
        let token = rx.recv().await.unwrap();
        assert_eq!(token.path, "/token");
        assert!(token.body.contains("grant_type=urn"));
        let first = rx.recv().await.unwrap();
        assert_eq!(
            first.authorization.as_deref(),
            Some("Bearer test-access-token")
        );
        let first_body: Value = serde_json::from_str(&first.body).unwrap();
        assert_eq!(first_body["message"]["token"], "device-token");
        assert_eq!(first_body["message"]["data"]["title"], "Passi login");
        assert_eq!(
            first_body["message"]["data"]["body"],
            "{\"SessionId\":\"x\"}"
        );
        assert_eq!(first_body["message"]["android"]["priority"], "high");
        assert!(first_body["message"].get("notification").is_none());
        let second = rx.recv().await.unwrap();
        assert_eq!(second.path, "/v1/projects/test-project/messages:send");
        assert_eq!(
            serde_json::from_str::<Value>(&second.body).unwrap()["message"]["data"]["body"],
            "payload-2"
        );
        assert!(
            tokio::time::timeout(Duration::from_millis(100), rx.recv())
                .await
                .is_err(),
            "OAuth token must be cached"
        );
        server.abort();
    }

    #[tokio::test]
    async fn reports_http_failure_without_leaking_the_token() {
        let (base, mut rx, server) = fake_server(true).await;
        let notifier = test_notifier(&base);
        let error = notifier
            .send("secret-device-token", "Passi login", "payload")
            .await
            .unwrap_err();
        assert!(error.contains("HTTP 500"));
        assert!(!error.contains("secret-device-token"));
        let _ = rx.recv().await.unwrap();
        let _ = rx.recv().await.unwrap();
        server.abort();
    }

    #[test]
    fn production_rejects_plain_http_endpoints() {
        assert!(validate_endpoint("https://fcm.googleapis.com", true, false).is_ok());
        assert!(validate_endpoint("http://127.0.0.1:8080", true, false).is_err());
        assert!(validate_endpoint("http://127.0.0.1:8080", false, false).is_ok());
        assert!(validate_endpoint("https://fcm.googleapis.com/path", true, false).is_err());
        assert!(validate_endpoint("https://fcm.googleapis.com/path", true, true).is_ok());
    }

    #[test]
    fn test_key_has_a_stable_pem_projection() {
        let key = RsaPrivateKey::new(&mut rsa::rand_core::OsRng, 2048).unwrap();
        let pem = key.to_pkcs8_pem(LineEnding::LF).unwrap();
        assert!(parse_key(&pem).is_ok());
    }
}
