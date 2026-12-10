//! Production Firebase Cloud Messaging transport for Auth/Start.
//!
//! The contract recorder remains the default in contract mode. This module is
//! only constructed when `PASSI_FIREBASE_CREDENTIALS_PATH` is explicitly set,
//! and it never accepts an HTTP endpoint in production.

use crate::gcp_auth::{GcpServiceAccountAuth, setting, validate_endpoint};
use serde_json::json;

const FCM_SCOPE: &str = "https://www.googleapis.com/auth/firebase.messaging";

pub struct FirebaseNotifier {
    auth: GcpServiceAccountAuth,
    api_base: String,
}

pub fn validate_api_base(value: &str, production: bool) -> Result<String, &'static str> {
    validate_endpoint(value, production, true, "Firebase")
}

impl FirebaseNotifier {
    pub fn from_environment(production: bool) -> Result<Option<Self>, &'static str> {
        let Some(path) = setting("PASSI_FIREBASE_CREDENTIALS_PATH") else {
            return Ok(None);
        };
        let auth = GcpServiceAccountAuth::from_file(
            &path,
            setting("PASSI_FIREBASE_PROJECT_ID"),
            FCM_SCOPE,
            production,
            "Firebase",
        )?;
        let api_base = validate_endpoint(
            &setting("PASSI_FIREBASE_API_BASE")
                .unwrap_or_else(|| "https://fcm.googleapis.com".into()),
            production,
            false,
            "Firebase",
        )?;
        Ok(Some(Self { auth, api_base }))
    }

    #[cfg(test)]
    fn from_parts(
        token_uri: String,
        api_base: String,
        project_id: String,
        client_email: String,
        key: rsa::RsaPrivateKey,
    ) -> Self {
        Self {
            auth: GcpServiceAccountAuth::from_parts(
                token_uri,
                project_id,
                client_email,
                FCM_SCOPE.into(),
                key,
                "Firebase",
            ),
            api_base,
        }
    }

    pub async fn send(&self, token: &str, title: &str, body: &str) -> Result<(), String> {
        if token.trim().is_empty() {
            return Ok(());
        }
        crate::observability::trace_span("fcm.send", async {
            let access_token = self.auth.access_token().await?;
            let url = format!(
                "{}/v1/projects/{}/messages:send",
                self.api_base.trim_end_matches('/'),
                self.auth.project_id()
            );
            let message = json!({
                "message": {
                    "token": token,
                    "data": {"title": title, "body": body},
                    "android": {"priority": "high"}
                }
            });
            let request = self
                .auth
                .client()
                .post(url)
                .bearer_auth(access_token)
                .json(&message);
            let response = crate::observability::send_traced(
                self.auth.client(),
                "POST fcm.messages.send",
                request,
            )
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
        })
        .await
    }
}

pub fn truncate_error(value: &str) -> String {
    value.chars().take(256).collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::gcp_auth::parse_key;
    use axum::{
        Router,
        body::Bytes,
        extract::State,
        http::{HeaderMap, StatusCode},
        routing::post,
    };
    use rsa::RsaPrivateKey;
    use rsa::pkcs8::{EncodePrivateKey, LineEnding};
    use serde_json::Value;
    use std::time::Duration;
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
        assert!(validate_endpoint("https://fcm.googleapis.com", true, false, "Firebase").is_ok());
        assert!(validate_endpoint("http://127.0.0.1:8080", true, false, "Firebase").is_err());
        assert!(validate_endpoint("http://127.0.0.1:8080", false, false, "Firebase").is_ok());
        assert!(
            validate_endpoint("https://fcm.googleapis.com/path", true, false, "Firebase").is_err()
        );
        assert!(
            validate_endpoint("https://fcm.googleapis.com/path", true, true, "Firebase").is_ok()
        );
    }

    #[test]
    fn test_key_has_a_stable_pem_projection() {
        let key = RsaPrivateKey::new(&mut rsa::rand_core::OsRng, 2048).unwrap();
        let pem = key.to_pkcs8_pem(LineEnding::LF).unwrap();
        assert!(parse_key(&pem, "Firebase").is_ok());
    }
}
