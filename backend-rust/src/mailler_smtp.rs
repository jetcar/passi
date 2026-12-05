//! Bounded SMTP transport for the isolated Mail contract host. Never relays externally.
use base64::{Engine as _, engine::general_purpose::STANDARD};
use mailparse::{MailAddr, SingleInfo};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt, BufReader},
    net::TcpStream,
};

pub(super) fn mailboxes(raw: &str) -> Result<Vec<SingleInfo>, ()> {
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
pub(super) struct Message<'a> {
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
async fn reply(stream: &mut BufReader<TcpStream>, expected: u16) -> Result<(), ()> {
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
        let code = std::str::from_utf8(&line[..3])
            .map_err(|_| ())?
            .parse::<u16>()
            .map_err(|_| ())?;
        if code != expected {
            return Err(());
        }
        if line[3] == b' ' {
            return Ok(());
        }
        if line[3] != b'-' {
            return Err(());
        }
    }
    Err(())
}
async fn command(
    stream: &mut BufReader<TcpStream>,
    command: &str,
    expected: u16,
) -> Result<(), ()> {
    stream
        .get_mut()
        .write_all(command.as_bytes())
        .await
        .map_err(|_| ())?;
    reply(stream, expected).await
}
pub(super) async fn deliver(
    port: u16,
    from: &str,
    recipients: &[String],
    data: &[u8],
) -> Result<(), ()> {
    if port <= 1024 || recipients.is_empty() {
        return Err(());
    }
    tokio::time::timeout(std::time::Duration::from_secs(15), async {
        let mut stream = BufReader::new(
            TcpStream::connect((std::net::Ipv4Addr::LOCALHOST, port))
                .await
                .map_err(|_| ())?,
        );
        reply(&mut stream, 220).await?;
        command(&mut stream, "EHLO localhost\r\n", 250).await?;
        command(&mut stream, &format!("MAIL FROM:<{from}>\r\n"), 250).await?;
        for recipient in recipients {
            command(&mut stream, &format!("RCPT TO:<{recipient}>\r\n"), 250).await?;
        }
        command(&mut stream, "DATA\r\n", 354).await?;
        for line in data.split_inclusive(|b| *b == b'\n') {
            if line.first() == Some(&b'.') {
                stream.get_mut().write_all(b".").await.map_err(|_| ())?;
            }
            stream.get_mut().write_all(line).await.map_err(|_| ())?;
        }
        stream.get_mut().write_all(b".\r\n").await.map_err(|_| ())?;
        reply(&mut stream, 250).await?;
        command(&mut stream, "QUIT\r\n", 221).await
    })
    .await
    .map_err(|_| ())?
}
