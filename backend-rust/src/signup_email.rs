//! Production SMTP transport (e.g. Gmail SMTP) for the legacy signup invitation email.
//!
//! Contract mode still uses the isolated email recorder. This transport is only
//! constructed when `PASSI_SMTP_HOST` is explicitly configured.

use crate::http_mailler::smtp::{Message, Transport, mailboxes};
use mailparse::SingleInfo;
use serde_json::{Map, Value};
use std::time::Duration;
use uuid::Uuid;

const MAX_ATTEMPTS: usize = 3;
const RETRY_DELAY: Duration = Duration::from_secs(2);

pub struct SmtpSignupSender {
    transport: Transport,
    from: SingleInfo,
    retry_delay: Duration,
}

fn env_setting(name: &str) -> Option<String> {
    std::env::var(name).ok().filter(|value| !value.is_empty())
}

impl SmtpSignupSender {
    pub fn from_environment(production: bool) -> Result<Option<Self>, &'static str> {
        Self::from_lookup(production, env_setting)
    }

    fn from_lookup(
        production: bool,
        get: impl Fn(&str) -> Option<String>,
    ) -> Result<Option<Self>, &'static str> {
        let host = get("PASSI_SMTP_HOST").map(|v| v.trim().to_owned());
        let port_raw = get("PASSI_SMTP_PORT");
        let security_raw = get("PASSI_SMTP_SECURITY");
        let username = get("PASSI_SMTP_USERNAME");
        let password = get("PASSI_SMTP_PASSWORD");
        let helo = get("PASSI_SMTP_HELO");
        let ca_path = get("PASSI_SMTP_CA_DER_PATH");
        let tls_server_name = get("PASSI_SMTP_TLS_SERVER_NAME");
        let from_raw = get("PASSI_EMAIL_FROM");

        let Some(host) = host.filter(|value| !value.is_empty()) else {
            if [
                port_raw.as_deref(),
                security_raw.as_deref(),
                username.as_deref(),
                password.as_deref(),
                helo.as_deref(),
                ca_path.as_deref(),
            ]
            .into_iter()
            .any(|v| v.is_some_and(|s| !s.is_empty()))
            {
                return Err("PASSI_SMTP_HOST is required when SMTP settings are present");
            }
            return Ok(None);
        };

        let from_raw = from_raw
            .as_deref()
            .map(str::trim)
            .filter(|v| !v.is_empty())
            .ok_or("Signup sender email is required")?;
        let mut senders = mailboxes(from_raw).map_err(|()| "Invalid signup sender email")?;
        if senders.len() != 1 {
            return Err("Signup sender email must be a single address");
        }
        let from = senders.remove(0);

        let port: u16 = match port_raw.as_deref().map(str::trim).filter(|v| !v.is_empty()) {
            Some(raw) => raw
                .parse::<u16>()
                .ok()
                .filter(|port| *port > 0)
                .ok_or("Invalid signup SMTP port")?,
            None => match security_raw.as_deref().map(str::trim) {
                Some(sec) if sec.eq_ignore_ascii_case("tls") => 465,
                _ => 587,
            },
        };

        let security = match security_raw
            .as_deref()
            .map(str::trim)
            .filter(|v| !v.is_empty())
        {
            Some(value) => value.to_ascii_lowercase(),
            None if port == 465 => "tls".to_owned(),
            None => "starttls".to_owned(),
        };
        if production && security == "none" {
            return Err("Signup SMTP requires TLS or STARTTLS in production");
        }

        if production && (username.is_none() || password.is_none()) {
            return Err("Signup SMTP username and password are required in production");
        }

        let mut smtp = Map::new();
        smtp.insert("host".into(), Value::String(host));
        smtp.insert("port".into(), Value::from(port));
        smtp.insert("security".into(), Value::String(security));
        if let Some(username) = username {
            smtp.insert("username".into(), Value::String(username));
        }
        if let Some(password) = password {
            smtp.insert("password".into(), Value::String(password));
        }
        if let Some(helo) = helo {
            smtp.insert("helo".into(), Value::String(helo));
        }
        if let Some(ca_path) = ca_path {
            smtp.insert("tlsCaDerPath".into(), Value::String(ca_path));
        }
        if let Some(tls_server_name) = tls_server_name {
            smtp.insert("tlsServerName".into(), Value::String(tls_server_name));
        }

        let transport = Transport::from_config(&Value::Object(Map::from_iter([(
            "smtp".to_owned(),
            Value::Object(smtp),
        )])))?
        .ok_or("Signup SMTP configuration failed")?;

        Ok(Some(Self {
            transport,
            from,
            retry_delay: RETRY_DELAY,
        }))
    }

    pub async fn send(&self, email: &str, code: &str) -> Result<(), String> {
        if code.is_empty() || !code.bytes().all(|b| b.is_ascii_alphanumeric()) {
            return Err("Invalid signup verification code".to_owned());
        }
        let recipients =
            mailboxes(email).map_err(|()| "Invalid signup recipient email".to_owned())?;
        if recipients.len() != 1 {
            return Err("Signup recipient must be a single address".to_owned());
        }
        let recipient_addrs = vec![recipients[0].addr.clone()];
        let domain = self
            .from
            .addr
            .split_once('@')
            .map(|(_, d)| d)
            .unwrap_or("passi.cloud");
        let message_id = format!("{}@{domain}", Uuid::new_v4().simple());
        let subject = format!("Passi code {code}");
        let text = format!("Enter this code in application: {code}");
        let html = format!(
            "<html><body><table border=\"0\" cellpadding=\"0\" cellspacing=\"0\" width=\"100%\" >\
             <tr><td>Enter this code in application.</td></tr>\
             <tr><td><b>{code}</b></td></tr>\
             </table></body></html>"
        );
        let rendered = Message {
            from: &self.from,
            to: &recipients,
            cc: &[],
            subject: &subject,
            text: Some(&text),
            html: Some(&html),
            id: &message_id,
        }
        .render()
        .map_err(|()| "Failed to render signup email".to_owned())?;

        crate::observability::trace_span("smtp.send", async {
            for attempt in 0..MAX_ATTEMPTS {
                if self
                    .transport
                    .deliver(&self.from.addr, &recipient_addrs, &rendered)
                    .await
                    .is_ok()
                {
                    return Ok(());
                }
                if attempt + 1 < MAX_ATTEMPTS {
                    tokio::time::sleep(self.retry_delay).await;
                }
            }
            Err("Signup SMTP delivery failed after retries".to_owned())
        })
        .await
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use base64::{Engine as _, engine::general_purpose::STANDARD};
    use std::collections::HashMap;
    use std::sync::{
        Arc,
        atomic::{AtomicUsize, Ordering},
    };
    use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
    use tokio::net::TcpListener;
    use tokio::sync::mpsc;

    #[derive(Debug)]
    struct CapturedSmtp {
        auth_plain: Option<String>,
        mail_from: String,
        rcpt_to: String,
        data: String,
    }

    async fn read_data_body<R: AsyncBufReadExt + Unpin>(reader: &mut R) -> String {
        let mut out = String::new();
        loop {
            let mut line = String::new();
            let read = reader.read_line(&mut line).await.unwrap();
            assert!(read > 0, "unexpected EOF during SMTP DATA");
            if line == ".\r\n" || line == ".\n" {
                break;
            }
            if let Some(stripped) = line.strip_prefix("..") {
                out.push('.');
                out.push_str(stripped);
            } else {
                out.push_str(&line);
            }
        }
        out
    }

    async fn spawn_fake_smtp(
        failures_before_ok: usize,
    ) -> (
        u16,
        mpsc::UnboundedReceiver<CapturedSmtp>,
        tokio::task::JoinHandle<()>,
    ) {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = listener.local_addr().unwrap().port();
        let (tx, rx) = mpsc::unbounded_channel();
        let remaining_failures = Arc::new(AtomicUsize::new(failures_before_ok));

        let handle = tokio::spawn(async move {
            loop {
                let Ok((stream, _)) = listener.accept().await else {
                    break;
                };
                let tx = tx.clone();
                let remaining_failures = remaining_failures.clone();
                tokio::spawn(async move {
                    let (read_half, mut write_half) = stream.into_split();
                    let mut reader = BufReader::new(read_half);
                    if write_half
                        .write_all(b"220 localhost ESMTP\r\n")
                        .await
                        .is_err()
                    {
                        return;
                    }
                    let mut auth_plain = None;
                    let mut mail_from = String::new();
                    let mut rcpt_to = String::new();
                    let mut line = String::new();
                    while reader.read_line(&mut line).await.unwrap_or(0) > 0 {
                        let cmd = line.trim_end_matches(['\r', '\n']).to_owned();
                        line.clear();
                        if cmd.starts_with("EHLO ") {
                            let _ = write_half
                                .write_all(b"250-localhost\r\n250 AUTH PLAIN LOGIN\r\n")
                                .await;
                        } else if let Some(token) = cmd.strip_prefix("AUTH PLAIN ") {
                            auth_plain = Some(token.to_owned());
                            let _ = write_half
                                .write_all(b"235 Authentication successful\r\n")
                                .await;
                        } else if let Some(rest) = cmd.strip_prefix("MAIL FROM:") {
                            mail_from = rest.to_owned();
                            let _ = write_half.write_all(b"250 OK\r\n").await;
                        } else if let Some(rest) = cmd.strip_prefix("RCPT TO:") {
                            rcpt_to = rest.to_owned();
                            let _ = write_half.write_all(b"250 OK\r\n").await;
                        } else if cmd == "DATA" {
                            if remaining_failures
                                .fetch_update(Ordering::SeqCst, Ordering::SeqCst, |v| {
                                    v.checked_sub(1)
                                })
                                .is_ok()
                            {
                                let _ = write_half
                                    .write_all(b"451 Temporary local failure\r\n")
                                    .await;
                                break;
                            }
                            let _ = write_half
                                .write_all(b"354 End data with <CR><LF>.<CR><LF>\r\n")
                                .await;
                            let data = read_data_body(&mut reader).await;
                            let _ = tx.send(CapturedSmtp {
                                auth_plain: auth_plain.clone(),
                                mail_from: mail_from.clone(),
                                rcpt_to: rcpt_to.clone(),
                                data,
                            });
                            let _ = write_half.write_all(b"250 Queued\r\n").await;
                        } else if cmd == "QUIT" {
                            let _ = write_half.write_all(b"221 Bye\r\n").await;
                            break;
                        } else {
                            let _ = write_half.write_all(b"502 Unrecognized\r\n").await;
                        }
                    }
                });
            }
        });
        (port, rx, handle)
    }

    fn lookup_from(pairs: &[(&str, &str)]) -> impl Fn(&str) -> Option<String> {
        let map: HashMap<String, String> = pairs
            .iter()
            .map(|(k, v)| ((*k).to_owned(), (*v).to_owned()))
            .collect();
        move |key| map.get(key).cloned()
    }

    #[tokio::test]
    async fn sends_html_invitation_with_auth_and_retries_transient_error() {
        let (port, mut rx, server) = spawn_fake_smtp(1).await;
        let port_str = port.to_string();
        let mut sender = SmtpSignupSender::from_lookup(
            false,
            lookup_from(&[
                ("PASSI_SMTP_HOST", "127.0.0.1"),
                ("PASSI_SMTP_PORT", &port_str),
                ("PASSI_SMTP_SECURITY", "none"),
                ("PASSI_SMTP_USERNAME", "smtp-user@gmail.com"),
                ("PASSI_SMTP_PASSWORD", "super-secret-app-pw"),
                ("PASSI_EMAIL_FROM", "admin@passi.cloud"),
            ]),
        )
        .unwrap()
        .unwrap();
        sender.retry_delay = Duration::from_millis(5);

        sender.send("user@example.test", "654321").await.unwrap();
        let captured = rx.recv().await.unwrap();
        assert_eq!(
            captured.auth_plain.as_deref(),
            Some(
                STANDARD
                    .encode(b"\0smtp-user@gmail.com\0super-secret-app-pw")
                    .as_str()
            )
        );
        assert_eq!(captured.mail_from, "<admin@passi.cloud>");
        assert_eq!(captured.rcpt_to, "<user@example.test>");
        let decoded = mailparse::parse_mail(captured.data.as_bytes()).unwrap();
        assert_eq!(
            decoded
                .headers
                .iter()
                .find(|h| h.get_key_ref().eq_ignore_ascii_case("Subject"))
                .map(|h| h.get_value())
                .as_deref(),
            Some("Passi code 654321")
        );
        let full_body: String = decoded
            .subparts
            .iter()
            .filter_map(|part| part.get_body().ok())
            .collect();
        assert!(full_body.contains("<b>654321</b>"));
        server.abort();
    }

    #[tokio::test]
    async fn reports_failure_without_leaking_smtp_password() {
        let (port, _rx, server) = spawn_fake_smtp(5).await;
        let port_str = port.to_string();
        let mut sender = SmtpSignupSender::from_lookup(
            false,
            lookup_from(&[
                ("PASSI_SMTP_HOST", "127.0.0.1"),
                ("PASSI_SMTP_PORT", &port_str),
                ("PASSI_SMTP_SECURITY", "none"),
                ("PASSI_SMTP_USERNAME", "smtp-user@gmail.com"),
                ("PASSI_SMTP_PASSWORD", "super-secret-app-pw"),
                ("PASSI_EMAIL_FROM", "admin@passi.cloud"),
            ]),
        )
        .unwrap()
        .unwrap();
        sender.retry_delay = Duration::from_millis(5);

        let err = sender
            .send("user@example.test", "123456")
            .await
            .unwrap_err();
        assert!(!err.contains("super-secret-app-pw"));
        server.abort();
    }

    #[test]
    fn validates_production_gmail_smtp_configuration() {
        assert!(
            SmtpSignupSender::from_lookup(true, lookup_from(&[]))
                .unwrap()
                .is_none()
        );
        assert!(
            SmtpSignupSender::from_lookup(
                true,
                lookup_from(&[
                    ("PASSI_SMTP_HOST", "smtp.gmail.com"),
                    ("PASSI_SMTP_USERNAME", "admin@passi.cloud"),
                    ("PASSI_SMTP_PASSWORD", "app-password"),
                    ("PASSI_EMAIL_FROM", "admin@passi.cloud"),
                ]),
            )
            .unwrap()
            .is_some()
        );
        // Rejects plain SMTP in production even on loopback.
        assert!(
            SmtpSignupSender::from_lookup(
                true,
                lookup_from(&[
                    ("PASSI_SMTP_HOST", "127.0.0.1"),
                    ("PASSI_SMTP_SECURITY", "none"),
                    ("PASSI_SMTP_USERNAME", "u"),
                    ("PASSI_SMTP_PASSWORD", "p"),
                    ("PASSI_EMAIL_FROM", "admin@passi.cloud"),
                ]),
            )
            .is_err()
        );
        // Rejects missing credentials in production.
        assert!(
            SmtpSignupSender::from_lookup(
                true,
                lookup_from(&[
                    ("PASSI_SMTP_HOST", "smtp.gmail.com"),
                    ("PASSI_EMAIL_FROM", "admin@passi.cloud"),
                ]),
            )
            .is_err()
        );
        // Rejects partial config without host.
        assert!(
            SmtpSignupSender::from_lookup(true, lookup_from(&[("PASSI_SMTP_PORT", "587")]))
                .is_err()
        );
    }
}
