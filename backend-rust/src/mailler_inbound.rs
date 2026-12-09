//! Production inbound SMTP listener preserving the .NET Mailler behavior.
use base64::{Engine as _, engine::general_purpose::STANDARD};
use chrono::{DateTime, NaiveDateTime, Utc};
use mailparse::{MailHeaderMap, ParsedMail};
use serde_json::Value;
use std::{sync::Arc, time::Duration};
use subtle::ConstantTimeEq;
use tokio::{
    io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt},
    net::{TcpListener, TcpStream},
};
use tokio_rustls::{
    TlsAcceptor,
    rustls::{
        self,
        pki_types::{CertificateDer, PrivateKeyDer, PrivatePkcs8KeyDer},
    },
};

const MAX_MESSAGE_BYTES: usize = 25 * 1024 * 1024;
const MAX_LINE_BYTES: usize = 1_048_576;

pub(crate) struct ReceiveConfig {
    ports: Vec<u16>,
    tls: Option<TlsAcceptor>,
    hostname: String,
    auth_ports: Vec<u16>,
    username: Option<String>,
    password: Option<String>,
    require_starttls: bool,
}

fn read_artifact(path: &str, maximum: u64) -> Result<Vec<u8>, &'static str> {
    let path = std::path::Path::new(path);
    if !path.is_absolute() {
        return Err("Mail SMTP receive artifact must be absolute");
    }
    let metadata = std::fs::metadata(path).map_err(|_| "Missing Mail SMTP receive artifact")?;
    if !metadata.is_file() || metadata.len() > maximum {
        return Err("Invalid Mail SMTP receive artifact");
    }
    std::fs::read(path).map_err(|_| "Cannot read Mail SMTP receive artifact")
}

impl ReceiveConfig {
    pub(crate) fn from_config(config: &Value) -> Result<Option<Self>, &'static str> {
        let Some(receive) = config.get("smtpReceive") else {
            return Ok(None);
        };
        let ports = match receive.get("ports") {
            None | Some(Value::Null) => vec![25, 587, 465],
            Some(value) => {
                let values = value.as_array().ok_or("Invalid Mail SMTP receive ports")?;
                let mut ports = Vec::new();
                for value in values {
                    let port = value
                        .as_u64()
                        .and_then(|value| u16::try_from(value).ok())
                        .filter(|port| *port > 0)
                        .ok_or("Invalid Mail SMTP receive port")?;
                    if !ports.contains(&port) {
                        ports.push(port);
                    }
                }
                if ports.is_empty() {
                    return Err("Mail SMTP receive ports are empty");
                }
                ports
            }
        };
        let hostname = receive
            .get("hostname")
            .and_then(Value::as_str)
            .unwrap_or("mailler")
            .trim()
            .to_owned();
        if hostname.is_empty()
            || hostname
                .chars()
                .any(|c| c.is_control() || c.is_whitespace())
        {
            return Err("Invalid Mail SMTP hostname");
        }
        let auth_ports = match receive.get("authPorts") {
            None | Some(Value::Null) => Vec::new(),
            Some(value) => {
                let values = value.as_array().ok_or("Invalid Mail SMTP auth ports")?;
                let mut auth_ports = Vec::new();
                for value in values {
                    let port = value
                        .as_u64()
                        .and_then(|value| u16::try_from(value).ok())
                        .filter(|port| *port > 0)
                        .ok_or("Invalid Mail SMTP auth port")?;
                    if !auth_ports.contains(&port) {
                        auth_ports.push(port);
                    }
                }
                auth_ports
            }
        };
        if auth_ports.iter().any(|port| !ports.contains(port)) {
            return Err("Mail SMTP auth port is not a receive port");
        }
        let username = receive
            .get("username")
            .and_then(Value::as_str)
            .filter(|value| !value.is_empty())
            .map(str::to_owned);
        let password = receive
            .get("password")
            .and_then(Value::as_str)
            .filter(|value| !value.is_empty())
            .map(str::to_owned);
        if auth_ports.is_empty() && (username.is_some() || password.is_some()) {
            return Err("Mail SMTP auth ports are required with credentials");
        }
        if !auth_ports.is_empty() && (username.is_none() || password.is_none()) {
            return Err("Mail SMTP auth credentials are required");
        }
        let require_starttls = receive
            .get("requireStartTls")
            .and_then(Value::as_bool)
            .unwrap_or(true);
        let certificate = receive.get("certDerPath").and_then(Value::as_str);
        let private_key = receive.get("keyDerPath").and_then(Value::as_str);
        let tls = match (certificate, private_key) {
            (None, None) => None,
            (Some(certificate), Some(private_key)) => {
                let certificate = read_artifact(certificate, 32768)?;
                let private_key = read_artifact(private_key, 16384)?;
                let config = rustls::ServerConfig::builder_with_provider(Arc::new(
                    rustls::crypto::ring::default_provider(),
                ))
                .with_safe_default_protocol_versions()
                .map_err(|_| "Invalid Mail SMTP TLS")?
                .with_no_client_auth()
                .with_single_cert(
                    vec![CertificateDer::from(certificate)],
                    PrivateKeyDer::Pkcs8(PrivatePkcs8KeyDer::from(private_key)),
                )
                .map_err(|_| "Invalid Mail SMTP TLS")?;
                Some(TlsAcceptor::from(Arc::new(config)))
            }
            _ => return Err("Mail SMTP TLS certificate and key must be supplied together"),
        };
        if ports.contains(&465) && tls.is_none() {
            return Err("Mail SMTP port 465 requires TLS material");
        }
        if tls.is_none() && auth_ports.iter().any(|port| *port != 465) {
            return Err("Mail SMTP auth requires TLS material");
        }
        Ok(Some(Self {
            ports,
            tls,
            hostname,
            auth_ports,
            username,
            password,
            require_starttls,
        }))
    }
}

pub(crate) async fn start(postgres_url: String, config: ReceiveConfig) -> Result<(), &'static str> {
    let config = Arc::new(config);
    for &port in &config.ports {
        let listener = TcpListener::bind(("0.0.0.0", port))
            .await
            .map_err(|_| "Cannot bind Mail SMTP listener")?;
        let config = Arc::clone(&config);
        let postgres_url = postgres_url.clone();
        tokio::spawn(async move {
            loop {
                match listener.accept().await {
                    Ok((socket, _)) => {
                        let config = Arc::clone(&config);
                        let postgres_url = postgres_url.clone();
                        tokio::spawn(async move {
                            handle(socket, port, config, postgres_url).await;
                        });
                    }
                    Err(_) => tokio::time::sleep(Duration::from_millis(100)).await,
                }
            }
        });
    }
    Ok(())
}

async fn handle(socket: TcpStream, port: u16, config: Arc<ReceiveConfig>, postgres_url: String) {
    if port == 465 {
        let Some(acceptor) = config.tls.as_ref() else {
            return;
        };
        if let Ok(mut tls) = acceptor.accept(socket).await {
            session(&mut tls, port, &config, &postgres_url, true, true, None).await;
        }
    } else if config.tls.is_some() {
        starttls_session(socket, port, config, postgres_url).await;
    } else {
        let mut socket = socket;
        session(&mut socket, port, &config, &postgres_url, true, false, None).await;
    }
}

async fn starttls_session(
    mut socket: TcpStream,
    port: u16,
    config: Arc<ReceiveConfig>,
    postgres_url: String,
) {
    if !write_line(&mut socket, "220 Mailler SMTP Server").await {
        return;
    }
    loop {
        let Some(line) = read_line(&mut socket).await else {
            return;
        };
        let command = line.trim();
        if command_value(command, "EHLO").is_some() || command_value(command, "HELO").is_some() {
            let _ = write_line(&mut socket, &format!("250-{}", config.hostname)).await;
            let _ = write_line(&mut socket, "250-STARTTLS").await;
            let _ = write_line(&mut socket, "250 OK").await;
        } else if command.eq_ignore_ascii_case("STARTTLS") {
            let _ = write_line(&mut socket, "220 Ready to start TLS").await;
            let Some(acceptor) = config.tls.as_ref() else {
                return;
            };
            if let Ok(mut tls) = acceptor.accept(socket).await {
                session(&mut tls, port, &config, &postgres_url, false, true, None).await;
            }
            return;
        } else if command.eq_ignore_ascii_case("QUIT") {
            let _ = write_line(&mut socket, "221 Bye").await;
            return;
        } else if command.eq_ignore_ascii_case("NOOP") {
            let _ = write_line(&mut socket, "250 OK").await;
        } else if command_value(command, "MAIL FROM:").is_some()
            || command_value(command, "RCPT TO:").is_some()
            || command_value(command, "AUTH ").is_some()
            || command.eq_ignore_ascii_case("DATA")
            || command.eq_ignore_ascii_case("RSET")
        {
            session(
                &mut socket,
                port,
                &config,
                &postgres_url,
                false,
                false,
                Some(line),
            )
            .await;
            return;
        } else {
            let _ = write_line(&mut socket, "530 Must issue STARTTLS first").await;
        }
    }
}

async fn session<S: AsyncRead + AsyncWrite + Unpin>(
    stream: &mut S,
    port: u16,
    config: &ReceiveConfig,
    postgres_url: &str,
    greet: bool,
    secure: bool,
    first_line: Option<String>,
) {
    if greet && !write_line(stream, "220 Mailler SMTP Server").await {
        return;
    }
    let require_auth = config.auth_ports.contains(&port);
    let mut authenticated = false;
    let mut recipients = Vec::new();
    let mut reading_data = false;
    let mut message = Vec::new();
    let mut total = 0usize;
    let mut pending = first_line;
    loop {
        let line = if let Some(line) = pending.take() {
            line
        } else {
            let Some(line) = read_line(stream).await else {
                return;
            };
            line
        };
        if reading_data {
            if line == "." {
                reading_data = false;
                if persist(postgres_url, &recipients, &message).await.is_ok() {
                    let _ = write_line(stream, "250 Message accepted for delivery").await;
                } else {
                    let _ = write_line(stream, "451 Requested action aborted").await;
                }
                recipients.clear();
                message.clear();
                total = 0;
                continue;
            }
            let data = if let Some(stripped) = line.strip_prefix("..") {
                format!(".{stripped}")
            } else {
                line
            };
            total = total.saturating_add(data.len() + 2);
            if total > MAX_MESSAGE_BYTES {
                reading_data = false;
                recipients.clear();
                message.clear();
                let _ = write_line(stream, "552 Message size exceeds fixed maximum").await;
                continue;
            }
            message.push(data);
            continue;
        }
        let command = line.trim();
        if command_value(command, "EHLO").is_some() || command_value(command, "HELO").is_some() {
            let _ = write_line(stream, &format!("250-{}", config.hostname)).await;
            if config.tls.is_some() && port != 465 && !secure {
                let _ = write_line(stream, "250-STARTTLS").await;
            }
            if require_auth && secure {
                let _ = write_line(stream, "250-AUTH PLAIN LOGIN").await;
            }
            let _ = write_line(stream, "250 OK").await;
        } else if command_value(command, "AUTH ").is_some() {
            if !require_auth {
                let _ = write_line(stream, "503 Authentication not enabled").await;
            } else if config.require_starttls && !secure {
                let _ = write_line(stream, "538 Encryption required for authentication").await;
            } else {
                handle_auth(stream, command, config, &mut authenticated).await;
            }
        } else if command_value(command, "MAIL FROM:").is_some() {
            if require_auth && config.require_starttls && !secure {
                let _ = write_line(stream, "530 Must issue STARTTLS first").await;
            } else if require_auth && !authenticated {
                let _ = write_line(stream, "530 Authentication required").await;
            } else {
                recipients.clear();
                let _ = write_line(stream, "250 OK").await;
            }
        } else if let Some(value) = command_value(command, "RCPT TO:") {
            if let Some(recipient) = extract_address(value) {
                recipients.push(recipient);
            }
            let _ = write_line(stream, "250 OK").await;
        } else if command.eq_ignore_ascii_case("DATA") {
            if recipients.is_empty() {
                let _ = write_line(stream, "554 No valid recipients").await;
            } else {
                reading_data = true;
                message.clear();
                total = 0;
                let _ = write_line(stream, "354 End data with <CR><LF>.<CR><LF>").await;
            }
        } else if command.eq_ignore_ascii_case("RSET") {
            recipients.clear();
            message.clear();
            reading_data = false;
            let _ = write_line(stream, "250 OK").await;
        } else if command.eq_ignore_ascii_case("NOOP") {
            let _ = write_line(stream, "250 OK").await;
        } else if command.eq_ignore_ascii_case("QUIT") {
            let _ = write_line(stream, "221 Bye").await;
            return;
        } else if command.eq_ignore_ascii_case("STARTTLS") {
            let _ = write_line(stream, "454 TLS not available").await;
        } else {
            let _ = write_line(stream, "250 OK").await;
        }
    }
}

async fn handle_auth<S: AsyncRead + AsyncWrite + Unpin>(
    stream: &mut S,
    command: &str,
    config: &ReceiveConfig,
    authenticated: &mut bool,
) {
    let Some(expected_user) = config.username.as_deref() else {
        let _ = write_line(stream, "535 Authentication failed").await;
        return;
    };
    let Some(expected_password) = config.password.as_deref() else {
        let _ = write_line(stream, "535 Authentication failed").await;
        return;
    };
    let rest = command_value(command, "AUTH ").unwrap_or("").trim();
    let credentials = if let Some(token) = command_value(rest, "PLAIN ") {
        STANDARD
            .decode(token.trim())
            .ok()
            .and_then(|bytes| String::from_utf8(bytes).ok())
            .and_then(|decoded| {
                let mut parts = decoded.split('\0');
                let _ = parts.next()?;
                Some((parts.next()?.to_owned(), parts.next()?.to_owned()))
            })
    } else if rest.eq_ignore_ascii_case("LOGIN") {
        if !write_line(stream, "334 VXNlcm5hbWU6").await {
            return;
        }
        let user = read_line(stream)
            .await
            .and_then(|value| STANDARD.decode(value.trim()).ok())
            .and_then(|bytes| String::from_utf8(bytes).ok());
        if !write_line(stream, "334 UGFzc3dvcmQ6").await {
            return;
        }
        let password = read_line(stream)
            .await
            .and_then(|value| STANDARD.decode(value.trim()).ok())
            .and_then(|bytes| String::from_utf8(bytes).ok());
        user.zip(password)
    } else {
        None
    };
    let valid = credentials.is_some_and(|(user, password)| {
        bool::from(user.as_bytes().ct_eq(expected_user.as_bytes()))
            & bool::from(password.as_bytes().ct_eq(expected_password.as_bytes()))
    });
    if valid {
        *authenticated = true;
        let _ = write_line(stream, "235 2.7.0 Authentication successful").await;
    } else {
        let _ = write_line(stream, "535 5.7.8 Authentication failed").await;
    }
}

fn command_value<'a>(command: &'a str, prefix: &str) -> Option<&'a str> {
    command
        .get(..prefix.len())
        .filter(|head| head.eq_ignore_ascii_case(prefix))
        .map(|_| &command[prefix.len()..])
}

fn extract_address(input: &str) -> Option<String> {
    let trimmed = input.trim();
    let trimmed = trimmed
        .strip_prefix('<')
        .and_then(|value| value.strip_suffix('>'))
        .unwrap_or(trimmed)
        .trim();
    (!trimmed.is_empty()).then(|| trimmed.to_owned())
}

async fn read_line<S: AsyncRead + Unpin>(stream: &mut S) -> Option<String> {
    let mut bytes = Vec::new();
    loop {
        let byte = stream.read_u8().await.ok()?;
        if byte == b'\n' {
            break;
        }
        bytes.push(byte);
        if bytes.len() > MAX_LINE_BYTES {
            return None;
        }
    }
    if bytes.last() == Some(&b'\r') {
        bytes.pop();
    }
    Some(String::from_utf8_lossy(&bytes).into_owned())
}

async fn write_line<S: AsyncWrite + Unpin>(stream: &mut S, line: &str) -> bool {
    stream.write_all(line.as_bytes()).await.is_ok() && stream.write_all(b"\r\n").await.is_ok()
}

struct Parsed {
    message_id: Option<String>,
    from: String,
    to: String,
    cc: String,
    subject: String,
    received: NaiveDateTime,
    text: String,
    html: String,
}

fn parse_message(raw: &[u8]) -> Result<Parsed, ()> {
    let parsed = mailparse::parse_mail(raw).map_err(|_| ())?;
    let header = |name: &str| {
        parsed
            .headers
            .get_first_value(name)
            .filter(|value| !value.is_empty())
    };
    let (mut text, mut html) = (None, None);
    collect_bodies(&parsed, &mut text, &mut html);
    Ok(Parsed {
        message_id: header("Message-Id"),
        from: header("From").unwrap_or_default(),
        to: header("To").unwrap_or_default(),
        cc: header("Cc").unwrap_or_default(),
        subject: header("Subject").unwrap_or_else(|| "(no subject)".into()),
        received: header("Date")
            .and_then(|value| mailparse::dateparse(&value).ok())
            .and_then(|timestamp| DateTime::<Utc>::from_timestamp(timestamp, 0))
            .map(|value| value.naive_utc())
            .unwrap_or_else(|| Utc::now().naive_utc()),
        text: text.unwrap_or_default(),
        html: html.unwrap_or_default(),
    })
}

fn collect_bodies(mail: &ParsedMail, text: &mut Option<String>, html: &mut Option<String>) {
    let attachment = mail
        .headers
        .get_first_value("Content-Disposition")
        .is_some_and(|value| value.to_ascii_lowercase().starts_with("attachment"));
    if !attachment {
        if mail.ctype.mimetype == "text/plain" && text.is_none() {
            *text = mail.get_body().ok();
        } else if mail.ctype.mimetype == "text/html" && html.is_none() {
            *html = mail.get_body().ok();
        }
    }
    for part in &mail.subparts {
        collect_bodies(part, text, html);
    }
}

async fn persist(postgres_url: &str, recipients: &[String], message: &[String]) -> Result<(), ()> {
    if recipients.is_empty() || message.is_empty() {
        return Ok(());
    }
    let raw = message.join("\r\n");
    let parsed = parse_message(raw.as_bytes())?;
    let created = Utc::now().naive_utc();
    let (client, connection) = tokio_postgres::connect(postgres_url, tokio_postgres::NoTls)
        .await
        .map_err(|_| ())?;
    tokio::spawn(async move {
        let _ = connection.await;
    });
    for recipient in recipients {
        let Some(row) = client
            .query_opt(
                "SELECT id FROM email_accounts WHERE email_address=$1",
                &[recipient],
            )
            .await
            .map_err(|_| ())?
        else {
            continue;
        };
        let account: i32 = row.get(0);
        client
            .execute(
                "INSERT INTO messages(account_id,message_id,from_address,to_addresses,cc_addresses,subject,body_text,body_html,received_date,folder,is_read,is_starred,created_at,raw_headers) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,'INBOX',false,false,$10,'{}'::jsonb)",
                &[
                    &account,
                    &parsed.message_id,
                    &parsed.from,
                    &parsed.to,
                    &parsed.cc,
                    &parsed.subject,
                    &parsed.text,
                    &parsed.html,
                    &parsed.received,
                    &created,
                ],
            )
            .await
            .map_err(|_| ())?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::{ReceiveConfig, parse_message};
    use serde_json::json;

    #[test]
    fn receive_config_is_explicit() {
        let plain = json!({"smtpReceive":{"ports":[2525],"hostname":"mailler"}});
        let config = ReceiveConfig::from_config(&plain).unwrap().unwrap();
        assert_eq!(config.ports, vec![2525]);
        assert!(config.tls.is_none());
        assert!(ReceiveConfig::from_config(&json!({})).unwrap().is_none());
        for invalid in [
            json!({"smtpReceive":{"ports":[]}}),
            json!({"smtpReceive":{"ports":[0]}}),
            json!({"smtpReceive":{"ports":[465]}}),
            json!({"smtpReceive":{"ports":[2525],"hostname":"bad name"}}),
            json!({"smtpReceive":{"ports":[2525],"certDerPath":"/x"}}),
            json!({"smtpReceive":{"ports":[2525],"authPorts":[2525]}}),
            json!({"smtpReceive":{"ports":[2525],"username":"u","password":"p"}}),
            json!({"smtpReceive":{"ports":[2525],"authPorts":[2587],"username":"u","password":"p"}}),
            json!({"smtpReceive":{"ports":[2525],"authPorts":[2525],"username":"u","password":"p"}}),
        ] {
            assert!(ReceiveConfig::from_config(&invalid).is_err(), "{invalid}");
        }
    }

    #[test]
    fn parses_mime_headers_and_alternative_bodies() {
        let raw = b"From: Sender <sender@example.test>\r\nTo: Inbox <inbox@example.test>\r\nCc: Copy <copy@example.test>\r\nSubject: =?utf-8?B?SGVsbG8gSW5ib3VuZA==?=\r\nMessage-Id: <inbound@example.test>\r\nDate: Tue, 01 Dec 2026 10:00:00 +0000\r\nMIME-Version: 1.0\r\nContent-Type: multipart/alternative; boundary=b\r\n\r\n--b\r\nContent-Type: text/plain; charset=utf-8\r\n\r\nHello inbound\r\n--b\r\nContent-Type: text/html; charset=utf-8\r\n\r\n<p>Hello inbound</p>\r\n--b--\r\n";
        let parsed = parse_message(raw).unwrap();
        assert_eq!(parsed.subject, "Hello Inbound");
        assert_eq!(parsed.message_id.as_deref(), Some("<inbound@example.test>"));
        assert_eq!(parsed.from, "Sender <sender@example.test>");
        assert_eq!(parsed.text, "Hello inbound");
        assert_eq!(parsed.html, "<p>Hello inbound</p>");
    }
}
