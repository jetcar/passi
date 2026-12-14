//! Bounded SMTP transport for the isolated Mail contract host. Never relays externally.
use base64::{Engine as _, engine::general_purpose::STANDARD};
use mailparse::{MailAddr, SingleInfo};
use serde_json::Value;
use std::{net::IpAddr, sync::Arc, time::Duration};
use tokio::{
    io::{AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt},
    net::TcpStream,
};
use tokio_rustls::{
    TlsConnector,
    client::TlsStream,
    rustls::{
        self,
        pki_types::{CertificateDer, ServerName},
    },
};

pub(crate) fn mailboxes(raw: &str) -> Result<Vec<SingleInfo>, ()> {
    if raw.chars().any(|c| c.is_control()) {
        return Err(());
    }
    let parsed = mailparse::addrparse(raw).map_err(|_| ())?;
    let mut result = Vec::new();
    for item in parsed.iter() {
        match item {
            MailAddr::Single(value) => result.push(value.clone()),
            MailAddr::Group(value) => result.extend(value.addrs.clone()),
        }
    }
    if result
        .iter()
        .any(|m| !m.addr.is_ascii() || m.addr.contains(['<', '>', '\r', '\n']))
    {
        return Err(());
    }
    Ok(result)
}
fn encoded(value: &str) -> String {
    format!("=?utf-8?B?{}?=", STANDARD.encode(value.as_bytes()))
}
fn addresses(values: &[SingleInfo]) -> String {
    values
        .iter()
        .map(|value| match &value.display_name {
            Some(name) => format!("{} <{}>", encoded(name), value.addr),
            None => value.addr.clone(),
        })
        .collect::<Vec<_>>()
        .join(", ")
}
fn content(kind: &str, body: &str, single: bool) -> String {
    let mut text = body
        .replace("\r\n", "\n")
        .replace('\r', "\n")
        .replace('\n', "\r\n");
    if single && !text.ends_with("\r\n") {
        text.push_str("\r\n");
    }
    let encoded = STANDARD.encode(text.as_bytes());
    let mut out = format!(
        "Content-Type: text/{kind}; charset=utf-8\r\nContent-Transfer-Encoding: base64\r\n\r\n"
    );
    for chunk in encoded.as_bytes().chunks(76) {
        out.push_str(std::str::from_utf8(chunk).expect("base64 is ASCII"));
        out.push_str("\r\n");
    }
    out
}
pub(crate) struct Message<'a> {
    pub from: &'a SingleInfo,
    pub to: &'a [SingleInfo],
    pub cc: &'a [SingleInfo],
    pub subject: &'a str,
    pub text: Option<&'a str>,
    pub html: Option<&'a str>,
    pub id: &'a str,
}
impl Message<'_> {
    pub fn render(&self) -> Result<Vec<u8>, ()> {
        if self.subject.chars().any(|c| c == '\r' || c == '\n') {
            return Err(());
        }
        let mut out = format!(
            "From: {}\r\nTo: {}\r\nSubject: {}\r\nMessage-Id: <{}>\r\nDate: {}\r\nMIME-Version: 1.0\r\n",
            addresses(std::slice::from_ref(self.from)),
            addresses(self.to),
            encoded(self.subject),
            self.id,
            chrono::Utc::now().to_rfc2822()
        );
        if !self.cc.is_empty() {
            out.push_str(&format!("Cc: {}\r\n", addresses(self.cc)));
        }
        match (self.text, self.html) {
            (Some(text), Some(html)) => {
                let boundary = format!("alternative_{}", uuid::Uuid::new_v4().simple());
                out.push_str(&format!("Content-Type: multipart/alternative; boundary=\"{boundary}\"\r\n\r\n--{boundary}\r\n{}\r\n--{boundary}\r\n{}\r\n--{boundary}--\r\n", content("plain",text,false), content("html",html,false)));
            }
            (_, Some(html)) => out.push_str(&content("html", html, true)),
            (text, None) => out.push_str(&content("plain", text.unwrap_or(""), true)),
        }
        if out.len() > 1024 * 1024 {
            return Err(());
        }
        Ok(out.into_bytes())
    }
}
#[derive(Clone, Copy, PartialEq)]
enum Security {
    None,
    StartTls,
    Tls,
}

pub(crate) struct Transport {
    host: String,
    tls_server_name: Option<String>,
    port: u16,
    security: Security,
    username: Option<String>,
    password: Option<String>,
    helo: String,
    ca: Option<Vec<u8>>,
    production: bool,
}

impl Transport {
    pub(super) fn contract(port: u16) -> Self {
        Self {
            host: "127.0.0.1".into(),
            tls_server_name: None,
            port,
            security: Security::None,
            username: None,
            password: None,
            helo: "localhost".into(),
            ca: None,
            production: false,
        }
    }

    pub(crate) fn from_config(config: &Value) -> Result<Option<Self>, &'static str> {
        let Some(smtp) = config.get("smtp") else {
            return Ok(None);
        };
        let host = smtp
            .get("host")
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .ok_or("Mail SMTP host required")?;
        if host.chars().any(|c| c.is_control() || c.is_whitespace()) {
            return Err("Invalid Mail SMTP host");
        }
        let port = smtp
            .get("port")
            .and_then(Value::as_u64)
            .and_then(|value| u16::try_from(value).ok())
            .filter(|port| *port > 0)
            .ok_or("Mail SMTP port required")?;
        let security = match smtp
            .get("security")
            .and_then(Value::as_str)
            .ok_or("Mail SMTP security required")?
        {
            "tls" => Security::Tls,
            "starttls" => Security::StartTls,
            "none" => Security::None,
            _ => return Err("Invalid Mail SMTP security"),
        };
        let loopback = host.eq_ignore_ascii_case("127.0.0.1")
            || host.eq_ignore_ascii_case("localhost")
            || host == "::1";
        if security == Security::None && !loopback {
            return Err("Mail SMTP without TLS is loopback-only");
        }
        let username = smtp
            .get("username")
            .and_then(Value::as_str)
            .filter(|value| !value.is_empty())
            .map(str::to_owned);
        let password = smtp
            .get("password")
            .and_then(Value::as_str)
            .filter(|value| !value.is_empty())
            .map(str::to_owned);
        if username.is_some() != password.is_some() {
            return Err("Mail SMTP credentials must be supplied together");
        }
        let helo = smtp
            .get("helo")
            .and_then(Value::as_str)
            .unwrap_or("passi.cloud")
            .trim()
            .to_owned();
        if helo.is_empty()
            || !helo
                .bytes()
                .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'.' | b'-' | b'_'))
        {
            return Err("Invalid Mail SMTP HELO name");
        }
        let ca = match smtp.get("tlsCaDerPath").and_then(Value::as_str) {
            None => None,
            Some(value) => {
                let path = std::path::Path::new(value);
                if !path.is_absolute() {
                    return Err("Mail SMTP CA path must be absolute");
                }
                let metadata = std::fs::metadata(path).map_err(|_| "Missing Mail SMTP CA")?;
                if !metadata.is_file() || metadata.len() > 32768 {
                    return Err("Invalid Mail SMTP CA");
                }
                Some(std::fs::read(path).map_err(|_| "Cannot read Mail SMTP CA")?)
            }
        };
        let tls_server_name = smtp
            .get("tlsServerName")
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty())
            .map(str::to_owned);
        if tls_server_name
            .as_deref()
            .is_some_and(|v| v.chars().any(|c| c.is_control() || c.is_whitespace()))
        {
            return Err("Invalid Mail SMTP TLS server name");
        }
        Ok(Some(Self {
            host: host.to_owned(),
            tls_server_name,
            port,
            security,
            username,
            password,
            helo,
            ca,
            production: true,
        }))
    }

    pub(super) fn production(&self) -> bool {
        self.production
    }

    fn tls_connector(&self) -> Result<TlsConnector, ()> {
        let mut roots = rustls::RootCertStore::empty();
        roots.extend(webpki_roots::TLS_SERVER_ROOTS.iter().cloned());
        if let Some(ca) = &self.ca {
            roots
                .add(CertificateDer::from(ca.clone()))
                .map_err(|_| ())?;
        }
        let config = rustls::ClientConfig::builder_with_provider(Arc::new(
            rustls::crypto::ring::default_provider(),
        ))
        .with_safe_default_protocol_versions()
        .map_err(|_| ())?
        .with_root_certificates(roots)
        .with_no_client_auth();
        Ok(TlsConnector::from(Arc::new(config)))
    }

    async fn connect_tls(&self, tcp: TcpStream) -> Result<TlsStream<TcpStream>, ()> {
        let sni_host = self.tls_server_name.as_deref().unwrap_or(&self.host);
        let server = match ServerName::try_from(sni_host.to_owned()) {
            Ok(name) => name,
            Err(_) => ServerName::IpAddress(sni_host.parse::<IpAddr>().map_err(|_| ())?.into()),
        };
        self.tls_connector()?
            .connect(server, tcp)
            .await
            .map_err(|_| ())
    }

    pub(crate) async fn deliver(
        &self,
        from: &str,
        recipients: &[String],
        data: &[u8],
    ) -> Result<(), ()> {
        if recipients.is_empty() {
            return Err(());
        }
        tokio::time::timeout(Duration::from_secs(30), async {
            match self.security {
                Security::Tls => {
                    let tcp = TcpStream::connect((self.host.as_str(), self.port))
                        .await
                        .map_err(|_| ())?;
                    let mut tls = self.connect_tls(tcp).await?;
                    if reply_code(&mut tls).await? != 220 {
                        return Err(());
                    }
                    self.session(&mut tls, from, recipients, data).await
                }
                Security::StartTls => {
                    let mut tcp = TcpStream::connect((self.host.as_str(), self.port))
                        .await
                        .map_err(|_| ())?;
                    if reply_code(&mut tcp).await? != 220 {
                        return Err(());
                    }
                    if command(&mut tcp, &format!("EHLO {}\r\n", self.helo)).await? != 250 {
                        return Err(());
                    }
                    if command(&mut tcp, "STARTTLS\r\n").await? != 220 {
                        return Err(());
                    }
                    let mut tls = self.connect_tls(tcp).await?;
                    self.session(&mut tls, from, recipients, data).await
                }
                Security::None => {
                    let mut tcp = TcpStream::connect((self.host.as_str(), self.port))
                        .await
                        .map_err(|_| ())?;
                    if reply_code(&mut tcp).await? != 220 {
                        return Err(());
                    }
                    self.session(&mut tcp, from, recipients, data).await
                }
            }
        })
        .await
        .map_err(|_| ())?
    }

    async fn session<S: AsyncRead + AsyncWrite + Unpin>(
        &self,
        stream: &mut S,
        from: &str,
        recipients: &[String],
        data: &[u8],
    ) -> Result<(), ()> {
        if command(stream, &format!("EHLO {}\r\n", self.helo)).await? != 250 {
            return Err(());
        }
        if let (Some(username), Some(password)) = (&self.username, &self.password) {
            let token = STANDARD.encode(format!("\0{username}\0{password}").as_bytes());
            let code = command(stream, &format!("AUTH PLAIN {token}\r\n")).await?;
            if code != 235 {
                if !matches!(code, 500 | 502 | 504) {
                    return Err(());
                }
                if command(stream, "AUTH LOGIN\r\n").await? != 334
                    || command(
                        stream,
                        &format!("{}\r\n", STANDARD.encode(username.as_bytes())),
                    )
                    .await?
                        != 334
                    || command(
                        stream,
                        &format!("{}\r\n", STANDARD.encode(password.as_bytes())),
                    )
                    .await?
                        != 235
                {
                    return Err(());
                }
            }
        }
        if command(stream, &format!("MAIL FROM:<{from}>\r\n")).await? != 250 {
            return Err(());
        }
        for recipient in recipients {
            if !matches!(
                command(stream, &format!("RCPT TO:<{recipient}>\r\n")).await?,
                250 | 251
            ) {
                return Err(());
            }
        }
        if command(stream, "DATA\r\n").await? != 354 {
            return Err(());
        }
        for line in data.split_inclusive(|byte| *byte == b'\n') {
            if line.first() == Some(&b'.') {
                stream.write_all(b".").await.map_err(|_| ())?;
            }
            stream.write_all(line).await.map_err(|_| ())?;
        }
        if !data.ends_with(b"\r\n") {
            stream.write_all(b"\r\n").await.map_err(|_| ())?;
        }
        stream.write_all(b".\r\n").await.map_err(|_| ())?;
        if reply_code(stream).await? != 250 {
            return Err(());
        }
        let _ = command(stream, "QUIT\r\n").await;
        Ok(())
    }
}

async fn reply_code<S: AsyncRead + Unpin>(stream: &mut S) -> Result<u16, ()> {
    let mut code = None;
    for _ in 0..64 {
        let mut line = Vec::new();
        loop {
            let byte = stream.read_u8().await.map_err(|_| ())?;
            line.push(byte);
            if byte == b'\n' {
                break;
            }
            if line.len() > 16384 {
                return Err(());
            }
        }
        if line.len() < 5 || !line[..3].iter().all(u8::is_ascii_digit) {
            return Err(());
        }
        let current = std::str::from_utf8(&line[..3])
            .map_err(|_| ())?
            .parse::<u16>()
            .map_err(|_| ())?;
        if let Some(code) = code {
            if code != current {
                return Err(());
            }
        } else {
            code = Some(current);
        }
        match line[3] {
            b' ' => return Ok(current),
            b'-' => {}
            _ => return Err(()),
        }
    }
    Err(())
}

async fn command<S: AsyncRead + AsyncWrite + Unpin>(
    stream: &mut S,
    command: &str,
) -> Result<u16, ()> {
    stream.write_all(command.as_bytes()).await.map_err(|_| ())?;
    reply_code(stream).await
}

#[cfg(test)]
mod tests {
    use super::Transport;
    use serde_json::json;

    #[test]
    fn production_smtp_config_is_explicit() {
        let valid = json!({"smtp":{"host":"smtp.example.com","port":587,"security":"starttls","username":"user","password":"pass","helo":"passi.cloud"}});
        let transport = Transport::from_config(&valid).unwrap().unwrap();
        assert!(transport.production());
        for invalid in [
            json!({"smtp":{"port":587,"security":"starttls"}}),
            json!({"smtp":{"host":"smtp.example.com","port":0,"security":"starttls"}}),
            json!({"smtp":{"host":"smtp.example.com","port":587}}),
            json!({"smtp":{"host":"smtp.example.com","port":587,"security":"none"}}),
            json!({"smtp":{"host":"smtp.example.com","port":587,"security":"starttls","username":"user"}}),
            json!({"smtp":{"host":"smtp.example.com","port":587,"security":"starttls","helo":"bad name"}}),
        ] {
            assert!(Transport::from_config(&invalid).is_err(), "{invalid}");
        }
        assert!(Transport::from_config(&json!({})).unwrap().is_none());
    }
}
