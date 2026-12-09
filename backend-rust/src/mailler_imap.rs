//! Bounded IMAP4rev1 transport for the isolated Mail contract host.
//! Only the protocol subset required by the import workflow is implemented.
use std::{
    collections::HashSet,
    io,
    pin::Pin,
    sync::Arc,
    task::{Context, Poll},
};
use tokio::{
    io::{AsyncBufReadExt, AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt, BufReader, ReadBuf},
    net::TcpStream,
};
use tokio_rustls::{
    TlsConnector,
    rustls::{
        self, ClientConfig, RootCertStore,
        client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier},
        pki_types::{CertificateDer, ServerName, UnixTime},
    },
};

pub(super) struct FolderInfo {
    pub name: String,
    pub display_name: String,
    pub has_children: bool,
}

enum Transport {
    Plain(TcpStream),
    Tls(Box<tokio_rustls::client::TlsStream<TcpStream>>),
}

impl AsyncRead for Transport {
    fn poll_read(
        self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &mut ReadBuf<'_>,
    ) -> Poll<io::Result<()>> {
        match self.get_mut() {
            Transport::Plain(stream) => Pin::new(stream).poll_read(cx, buf),
            Transport::Tls(stream) => Pin::new(stream.as_mut()).poll_read(cx, buf),
        }
    }
}

impl AsyncWrite for Transport {
    fn poll_write(
        self: Pin<&mut Self>,
        cx: &mut Context<'_>,
        buf: &[u8],
    ) -> Poll<io::Result<usize>> {
        match self.get_mut() {
            Transport::Plain(stream) => Pin::new(stream).poll_write(cx, buf),
            Transport::Tls(stream) => Pin::new(stream.as_mut()).poll_write(cx, buf),
        }
    }

    fn poll_flush(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<io::Result<()>> {
        match self.get_mut() {
            Transport::Plain(stream) => Pin::new(stream).poll_flush(cx),
            Transport::Tls(stream) => Pin::new(stream.as_mut()).poll_flush(cx),
        }
    }

    fn poll_shutdown(self: Pin<&mut Self>, cx: &mut Context<'_>) -> Poll<io::Result<()>> {
        match self.get_mut() {
            Transport::Plain(stream) => Pin::new(stream).poll_shutdown(cx),
            Transport::Tls(stream) => Pin::new(stream.as_mut()).poll_shutdown(cx),
        }
    }
}

pub(super) struct ImapConnection {
    reader: BufReader<Transport>,
    tag: u32,
}

impl ImapConnection {
    pub async fn connect(
        host: &str,
        port: u16,
        username: &str,
        password: &str,
    ) -> Result<Self, String> {
        let tcp = TcpStream::connect((host, port))
            .await
            .map_err(|error| error.to_string())?;
        let mut connection = if port == 993 {
            let tls = tls_connect(tcp, host).await?;
            Self {
                reader: BufReader::new(Transport::Tls(Box::new(tls))),
                tag: 0,
            }
        } else {
            Self {
                reader: BufReader::new(Transport::Plain(tcp)),
                tag: 0,
            }
        };
        let greeting = connection.read_line().await?;
        if greeting.starts_with("* BYE") {
            return Err("IMAP connection rejected".into());
        }
        if !greeting.starts_with("* OK") && !greeting.starts_with("* PREAUTH") {
            return Err("Invalid IMAP greeting".into());
        }
        let capabilities = connection.capability().await?;
        if port != 993
            && capabilities
                .iter()
                .any(|item| item.eq_ignore_ascii_case("STARTTLS"))
        {
            connection.execute("STARTTLS").await?;
            let tag = connection.tag;
            let Transport::Plain(tcp) = connection.reader.into_inner() else {
                return Err("Invalid STARTTLS state".into());
            };
            let tls = tls_connect(tcp, host).await?;
            connection = Self {
                reader: BufReader::new(Transport::Tls(Box::new(tls))),
                tag,
            };
            connection.capability().await?;
        }
        let login = format!("LOGIN {} {}", quote(username)?, quote(password)?);
        connection.execute(&login).await?;
        Ok(connection)
    }

    pub async fn list_folders(&mut self) -> Result<Vec<FolderInfo>, String> {
        let mut folders = Vec::new();
        let mut seen = HashSet::new();
        let mut pending = vec!["%".to_owned()];
        while let Some(pattern) = pending.pop() {
            let lines = self
                .execute(&format!("LIST \"\" {}", quote(&pattern)?))
                .await?;
            for line in lines {
                let Some((flags, delimiter, name)) = parse_list_line(&line) else {
                    continue;
                };
                if name.is_empty()
                    || flags
                        .iter()
                        .any(|flag| flag.eq_ignore_ascii_case("\\Noselect"))
                {
                    continue;
                }
                let has_children = flags
                    .iter()
                    .any(|flag| flag.eq_ignore_ascii_case("\\HasChildren"));
                if seen.insert(name.clone()) {
                    let display_name = name
                        .rsplit_once(delimiter.as_str())
                        .map_or_else(|| name.clone(), |(_, tail)| tail.to_owned());
                    folders.push(FolderInfo {
                        name: name.clone(),
                        display_name,
                        has_children,
                    });
                }
                if has_children {
                    pending.push(format!("{name}/%"));
                }
            }
        }
        folders.sort_by(|left, right| {
            left.display_name
                .to_lowercase()
                .cmp(&right.display_name.to_lowercase())
                .then_with(|| left.name.cmp(&right.name))
        });
        Ok(folders)
    }

    pub async fn select(&mut self, folder: &str) -> Result<(), String> {
        self.execute(&format!("EXAMINE {}", quote(folder)?))
            .await
            .map(|_| ())
    }

    pub async fn search_all(&mut self) -> Result<Vec<u32>, String> {
        let lines = self.execute("UID SEARCH ALL").await?;
        let mut result = Vec::new();
        for line in lines {
            let Some(values) = line.strip_prefix("* SEARCH ") else {
                continue;
            };
            for value in values.split_whitespace() {
                if let Ok(uid) = value.parse::<u32>() {
                    result.push(uid);
                }
            }
        }
        result.sort_unstable();
        result.dedup();
        Ok(result)
    }

    pub async fn fetch(&mut self, uid: u32) -> Result<Vec<u8>, String> {
        let tag = self.next_tag();
        self.write_command(&tag, &format!("UID FETCH {uid} (BODY.PEEK[])"))
            .await?;
        let mut literal = None;
        loop {
            let line = self.read_line().await?;
            if let Some(rest) = tagged_rest(&line, &tag) {
                if rest.starts_with("OK") {
                    return literal.ok_or_else(|| "IMAP fetch returned no literal".to_owned());
                }
                return Err(response_error(rest));
            }
            if let Some(length) = literal_length(&line) {
                let mut bytes = vec![0; length];
                self.reader
                    .read_exact(&mut bytes)
                    .await
                    .map_err(|error| error.to_string())?;
                literal = Some(bytes);
            }
        }
    }

    pub async fn logout(&mut self) {
        let _ = self.execute("LOGOUT").await;
    }

    async fn capability(&mut self) -> Result<Vec<String>, String> {
        let lines = self.execute("CAPABILITY").await?;
        let mut capabilities = Vec::new();
        for line in lines {
            if let Some(values) = line.strip_prefix("* CAPABILITY ") {
                capabilities.extend(values.split_whitespace().map(str::to_owned));
            }
        }
        Ok(capabilities)
    }

    async fn execute(&mut self, command: &str) -> Result<Vec<String>, String> {
        let tag = self.next_tag();
        self.write_command(&tag, command).await?;
        let mut untagged = Vec::new();
        loop {
            let line = self.read_line().await?;
            if let Some(rest) = tagged_rest(&line, &tag) {
                if rest.starts_with("OK") {
                    return Ok(untagged);
                }
                return Err(response_error(rest));
            }
            untagged.push(line);
        }
    }

    fn next_tag(&mut self) -> String {
        self.tag = self.tag.wrapping_add(1);
        format!("A{:04}", self.tag)
    }

    async fn write_command(&mut self, tag: &str, command: &str) -> Result<(), String> {
        self.reader
            .get_mut()
            .write_all(format!("{tag} {command}\r\n").as_bytes())
            .await
            .map_err(|error| error.to_string())?;
        self.reader
            .get_mut()
            .flush()
            .await
            .map_err(|error| error.to_string())
    }

    async fn read_line(&mut self) -> Result<String, String> {
        let mut line = String::new();
        let count = self
            .reader
            .read_line(&mut line)
            .await
            .map_err(|error| error.to_string())?;
        if count == 0 {
            return Err("IMAP connection closed".into());
        }
        if line.len() > 65_536 {
            return Err("IMAP line too long".into());
        }
        Ok(line.trim_end_matches(['\r', '\n']).to_owned())
    }
}

fn tagged_rest<'a>(line: &'a str, tag: &str) -> Option<&'a str> {
    line.strip_prefix(tag)?.strip_prefix(' ')
}

fn response_error(rest: &str) -> String {
    rest.strip_prefix("NO ")
        .or_else(|| rest.strip_prefix("BAD "))
        .unwrap_or(rest)
        .trim()
        .to_owned()
}

fn literal_length(line: &str) -> Option<usize> {
    let close = line.rfind('}')?;
    if close + 1 != line.len() {
        return None;
    }
    let open = line[..close].rfind('{')?;
    let value = line[open + 1..close].trim_end_matches('+');
    value.parse().ok()
}

fn quote(value: &str) -> Result<String, String> {
    if value.contains(['\r', '\n']) {
        return Err("Invalid IMAP value".into());
    }
    Ok(format!(
        "\"{}\"",
        value.replace('\\', "\\\\").replace('"', "\\\"")
    ))
}

fn parse_list_line(line: &str) -> Option<(Vec<String>, String, String)> {
    let rest = line.strip_prefix("* LIST ")?;
    let open = rest.find('(')?;
    let close = rest[open + 1..].find(')')? + open + 1;
    let flags = rest[open + 1..close]
        .split_whitespace()
        .map(str::to_owned)
        .collect::<Vec<_>>();
    let (delimiter, rest) = parse_atom(rest[close + 1..].trim_start())?;
    let (name, _) = parse_atom(rest.trim_start())?;
    Some((
        flags,
        if delimiter.is_empty() {
            "/".to_owned()
        } else {
            delimiter
        },
        name,
    ))
}

fn parse_atom(input: &str) -> Option<(String, &str)> {
    if let Some(rest) = input.strip_prefix('"') {
        let mut value = String::new();
        let mut escaped = false;
        for (index, character) in rest.char_indices() {
            if escaped {
                value.push(character);
                escaped = false;
            } else if character == '\\' {
                escaped = true;
            } else if character == '"' {
                return Some((value, &rest[index + character.len_utf8()..]));
            } else {
                value.push(character);
            }
        }
        return None;
    }
    if input.len() >= 3 && input[..3].eq_ignore_ascii_case("NIL") {
        return Some((String::new(), &input[3..]));
    }
    let end = input.find(' ').unwrap_or(input.len());
    Some((input[..end].to_owned(), &input[end..]))
}

async fn tls_connect(
    stream: TcpStream,
    host: &str,
) -> Result<tokio_rustls::client::TlsStream<TcpStream>, String> {
    let insecure = std::env::var("ALLOW_INSECURE_OIDC_TLS")
        .ok()
        .is_some_and(|value| value.eq_ignore_ascii_case("true"));
    let config = if insecure {
        ClientConfig::builder()
            .dangerous()
            .with_custom_certificate_verifier(Arc::new(NoVerification))
            .with_no_client_auth()
    } else {
        let mut roots = RootCertStore::empty();
        roots.extend(webpki_roots::TLS_SERVER_ROOTS.iter().cloned());
        ClientConfig::builder()
            .with_root_certificates(roots)
            .with_no_client_auth()
    };
    let server_name =
        ServerName::try_from(host.to_owned()).map_err(|_| "Invalid IMAP host".to_owned())?;
    TlsConnector::from(Arc::new(config))
        .connect(server_name, stream)
        .await
        .map_err(|error| error.to_string())
}

#[derive(Debug)]
struct NoVerification;

impl ServerCertVerifier for NoVerification {
    fn verify_server_cert(
        &self,
        _end_entity: &CertificateDer<'_>,
        _intermediates: &[CertificateDer<'_>],
        _server_name: &ServerName<'_>,
        _ocsp_response: &[u8],
        _now: UnixTime,
    ) -> Result<ServerCertVerified, rustls::Error> {
        Ok(ServerCertVerified::assertion())
    }

    fn verify_tls12_signature(
        &self,
        _message: &[u8],
        _cert: &CertificateDer<'_>,
        _dss: &rustls::DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, rustls::Error> {
        Ok(HandshakeSignatureValid::assertion())
    }

    fn verify_tls13_signature(
        &self,
        _message: &[u8],
        _cert: &CertificateDer<'_>,
        _dss: &rustls::DigitallySignedStruct,
    ) -> Result<HandshakeSignatureValid, rustls::Error> {
        Ok(HandshakeSignatureValid::assertion())
    }

    fn supported_verify_schemes(&self) -> Vec<rustls::SignatureScheme> {
        vec![
            rustls::SignatureScheme::RSA_PKCS1_SHA256,
            rustls::SignatureScheme::RSA_PSS_SHA256,
            rustls::SignatureScheme::ECDSA_NISTP256_SHA256,
            rustls::SignatureScheme::ED25519,
        ]
    }
}
