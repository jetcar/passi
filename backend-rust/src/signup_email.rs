//! Production SendGrid transport for the legacy signup invitation email.
//!
//! Contract mode still uses the isolated email recorder. This transport is only
//! constructed when `PASSI_SENDGRID_API_KEY` is explicitly configured.

use serde_json::json;
use std::time::Duration;

pub struct SendGridSender {
    client: reqwest::Client,
    api_key: String,
    from: String,
    template_id: String,
    api_base: String,
}

fn setting(name: &str) -> Option<String> {
    std::env::var(name).ok().filter(|value| !value.is_empty())
}

fn loopback(host: Option<&str>) -> bool {
    host.is_some_and(|host| {
        host.eq_ignore_ascii_case("127.0.0.1") || host.eq_ignore_ascii_case("localhost")
    })
}

fn validate_api_base(value: &str, production: bool) -> Result<String, &'static str> {
    let url = url::Url::parse(value).map_err(|_| "Invalid SendGrid endpoint")?;
    let loopback_http = !production && url.scheme() == "http" && loopback(url.host_str());
    if !(url.scheme() == "https" || loopback_http)
        || url.host_str().is_none_or(str::is_empty)
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
        || !matches!(url.path(), "" | "/")
    {
        return Err("SendGrid requires HTTPS outside loopback tests");
    }
    Ok(value.trim_end_matches('/').to_owned())
}

impl SendGridSender {
    pub fn from_environment(production: bool) -> Result<Option<Self>, &'static str> {
        let Some(api_key) = setting("PASSI_SENDGRID_API_KEY") else {
            return Ok(None);
        };
        let template_id =
            setting("PASSI_SENDGRID_TEMPLATE_ID").ok_or("SendGrid template ID is required")?;
        let from = setting("PASSI_EMAIL_FROM").ok_or("Signup sender email is required")?;
        if !from.contains('@') || from.chars().any(char::is_whitespace) {
            return Err("Invalid signup sender email");
        }
        let api_base = validate_api_base(
            &setting("PASSI_SENDGRID_API_BASE")
                .unwrap_or_else(|| "https://api.sendgrid.com".into()),
            production,
        )?;
        Ok(Some(Self::from_parts(api_key, from, template_id, api_base)))
    }

    fn from_parts(api_key: String, from: String, template_id: String, api_base: String) -> Self {
        let client = reqwest::Client::builder()
            .redirect(reqwest::redirect::Policy::none())
            .no_proxy()
            .timeout(Duration::from_secs(15))
            .build()
            .expect("SendGrid HTTP client construction cannot fail");
        Self {
            client,
            api_key,
            from,
            template_id,
            api_base,
        }
    }

    pub async fn send(&self, email: &str, code: &str) -> Result<(), String> {
        let payload = json!({
            "personalizations": [{
                "to": [{"email": email}],
                "dynamic_template_data": {"code": code}
            }],
            "from": {"email": self.from},
            "template_id": self.template_id
        });
        let response = self
            .client
            .post(format!("{}/v3/mail/send", self.api_base))
            .bearer_auth(&self.api_key)
            .json(&payload)
            .send()
            .await
            .map_err(|_| "SendGrid request failed".to_owned())?;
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
        Err(format!("SendGrid returned HTTP {status}: {detail}"))
    }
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
    use tokio::sync::mpsc;

    #[derive(Debug)]
    struct Captured {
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
                "/v3/mail/send",
                post(
                    move |State(tx): State<mpsc::UnboundedSender<Captured>>,
                          headers: HeaderMap,
                          body: Bytes| async move {
                        let _ = tx.send(Captured {
                            authorization: headers
                                .get("authorization")
                                .and_then(|value| value.to_str().ok())
                                .map(str::to_owned),
                            body: String::from_utf8_lossy(&body).into_owned(),
                        });
                        if fail {
                            (StatusCode::INTERNAL_SERVER_ERROR, "synthetic failure")
                        } else {
                            (StatusCode::ACCEPTED, "")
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

    fn test_sender(base: &str) -> SendGridSender {
        SendGridSender::from_parts(
            "test-key".into(),
            "sender@example.test".into(),
            "template-1".into(),
            base.to_owned(),
        )
    }

    #[tokio::test]
    async fn sends_template_payload_and_bearer_key() {
        let (base, mut rx, server) = fake_server(false).await;
        let sender = test_sender(&base);
        sender.send("user@example.test", "123456").await.unwrap();
        let captured = rx.recv().await.unwrap();
        assert_eq!(captured.authorization.as_deref(), Some("Bearer test-key"));
        let body: serde_json::Value = serde_json::from_str(&captured.body).unwrap();
        assert_eq!(body["template_id"], "template-1");
        assert_eq!(body["from"]["email"], "sender@example.test");
        assert_eq!(
            body["personalizations"][0]["to"][0]["email"],
            "user@example.test"
        );
        assert_eq!(
            body["personalizations"][0]["dynamic_template_data"]["code"],
            "123456"
        );
        server.abort();
    }

    #[tokio::test]
    async fn reports_http_failure_without_leaking_the_key() {
        let (base, mut rx, server) = fake_server(true).await;
        let sender = test_sender(&base);
        let error = sender
            .send("user@example.test", "123456")
            .await
            .unwrap_err();
        assert!(error.contains("HTTP 500"));
        assert!(!error.contains("test-key"));
        let _ = rx.recv().await.unwrap();
        server.abort();
    }

    #[test]
    fn production_rejects_plain_http_api_bases() {
        assert!(validate_api_base("https://api.sendgrid.com", true).is_ok());
        assert!(validate_api_base("http://127.0.0.1:8080", true).is_err());
        assert!(validate_api_base("http://127.0.0.1:8080", false).is_ok());
        assert!(validate_api_base("https://api.sendgrid.com/path", true).is_err());
    }
}
