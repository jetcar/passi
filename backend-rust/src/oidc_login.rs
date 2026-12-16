//! Synthetic loopback-only Login bridge; production outbound remains disabled.
use axum::{
    body::Bytes,
    http::{HeaderMap, StatusCode},
    response::{IntoResponse, Response},
};
use http_body_util::{BodyExt, Full, Limited};
use hyper_util::rt::TokioIo;
use crate::os_rng::OsRng;
use serde::{
    Deserialize, Deserializer,
    de::{Error as _, IgnoredAny, MapAccess, Visitor},
};
use serde_json::{Value, json};
use std::{net::SocketAddr, time::Duration};

pub struct LoginBackend {
    transport: LoginTransport,
}

enum LoginTransport {
    Contract(SocketAddr),
    Production {
        client: reqwest::Client,
        base: url::Url,
        start_path: String,
    },
}

struct ConnectionTask(tokio::task::JoinHandle<()>);
impl Drop for ConnectionTask {
    fn drop(&mut self) {
        self.0.abort();
    }
}

fn production_mode() -> Result<bool, &'static str> {
    match std::env::var("PASSI_PRODUCTION")
        .ok()
        .filter(|value| !value.is_empty())
    {
        None => Ok(false),
        Some(value) if value.eq_ignore_ascii_case("1") || value.eq_ignore_ascii_case("true") => {
            Ok(true)
        }
        Some(value) if value.eq_ignore_ascii_case("0") || value.eq_ignore_ascii_case("false") => {
            Ok(false)
        }
        Some(_) => Err("Invalid PASSI_PRODUCTION"),
    }
}

fn validate_production_url(value: &str) -> Result<url::Url, &'static str> {
    let url = url::Url::parse(value).map_err(|_| "Invalid Login backend URL")?;
    let path = url.path();
    if !matches!(url.scheme(), "http" | "https")
        || url.host_str().is_none_or(str::is_empty)
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
        || !(path.is_empty() || path == "/" || (path.starts_with('/') && !path.ends_with('/')))
    {
        return Err(
            "Login backend requires an explicit HTTP(S) URL without credentials, query or fragment",
        );
    }
    Ok(url)
}

fn validate_request_path(value: &str) -> Result<(), &'static str> {
    if !value.starts_with('/')
        || value.starts_with("//")
        || value.contains('?')
        || value.contains('#')
        || value.chars().any(char::is_control)
    {
        return Err("Login request path must be a rooted path without query or fragment");
    }
    Ok(())
}

fn base_for_join(mut base: url::Url) -> url::Url {
    let path = base.path().to_owned();
    if !path.ends_with('/') {
        base.set_path(&format!("{path}/"));
    }
    base
}

impl LoginBackend {
    pub fn from_environment(listener: SocketAddr) -> Result<Option<Self>, &'static str> {
        let Some(value) = std::env::var("PASSI_OIDC_LOGIN_BACKEND_URL")
            .ok()
            .filter(|v| !v.is_empty())
        else {
            return Ok(None);
        };
        if production_mode()? {
            Self::from_production(&value).map(Some)
        } else {
            Self::from_url(&value, listener).map(Some)
        }
    }

    fn from_production(value: &str) -> Result<Self, &'static str> {
        let base = validate_production_url(value)?;
        let start_path = std::env::var("PASSI_OIDC_LOGIN_REQUEST_PATH")
            .ok()
            .filter(|v| !v.is_empty())
            .unwrap_or_else(|| "/api/auth/start".into());
        validate_request_path(&start_path)?;
        let client = reqwest::Client::builder()
            .redirect(reqwest::redirect::Policy::none())
            .no_proxy()
            .timeout(Duration::from_secs(30))
            .build()
            .map_err(|_| "Cannot build Login backend client")?;
        Ok(Self {
            transport: LoginTransport::Production {
                client,
                base: base_for_join(base),
                start_path,
            },
        })
    }

    pub(crate) fn from_url(value: &str, listener: SocketAddr) -> Result<Self, &'static str> {
        let url = url::Url::parse(value).map_err(|_| "Invalid Login backend URL")?;
        let port = url
            .port()
            .ok_or("Login backend requires explicit nondefault port")?;
        if !value.starts_with("http://127.0.0.1:")
            || !listener.ip().is_loopback()
            || url.scheme() != "http"
            || url.host_str() != Some("127.0.0.1")
            || port <= 1024
            || url.path() != "/"
            || url.query().is_some()
            || url.fragment().is_some()
            || !url.username().is_empty()
            || url.password().is_some()
        {
            return Err("Login backend requires isolated loopback HTTP configuration");
        }
        Ok(Self {
            transport: LoginTransport::Contract(SocketAddr::from(([127, 0, 0, 1], port))),
        })
    }

    fn start_path(&self) -> &str {
        match &self.transport {
            LoginTransport::Contract(_) => "/controlled-start",
            LoginTransport::Production { start_path, .. } => start_path,
        }
    }

    pub(crate) async fn login(&self, query: Option<&str>, headers: &HeaderMap) -> Response {
        let username = crate::http_sessions::bind_string(query, "username");
        let return_url = crate::http_sessions::bind_string(query, "redirect_uri");
        let caller = crate::http_sessions::bind_string(query, "client_id")
            .unwrap_or_else(|| "SampleApp".into());
        let nonce = match crate::http_sessions::bind_string(query, "nonce") {
            Some(nonce) => nonce,
            // The reference establishes a ten-digit value, using the original
            // generator's Int32 upper bound; full distribution parity is unmeasured.
            None => match random_range(1_000_000_000, i32::MAX as u32) {
                Ok(number) => number.to_string(),
                Err(_) => return failure(),
            },
        };
        let color = match random_range(1, 5) {
            Ok(number) => number,
            Err(_) => return failure(),
        };
        let number = match random_range(10, 100) {
            Ok(number) => number,
            Err(_) => return failure(),
        };
        let outbound = json!({"username":username,"clientId":caller,"returnUrl":return_url,
            "checkColor":color,"checkNumber":number,"randomString":nonce})
        .to_string();
        let trace = uuid::Uuid::new_v4().to_string();
        let mut result = None;
        for attempt in 0..10 {
            result = tokio::time::timeout(Duration::from_secs(10), self.send(&outbound, &trace))
                .await
                .ok()
                .and_then(Result::ok);
            if result.as_ref().is_some_and(|(status, _)| {
                status.is_success()
                    || *status == StatusCode::BAD_REQUEST
                    || *status == StatusCode::TOO_MANY_REQUESTS
            }) {
                break;
            }
            if attempt < 9 {
                tokio::time::sleep(Duration::from_secs(1)).await;
            }
        }
        if let Some((status, body)) = result {
            if status.is_success() {
                let Some((session, devices)) = response_payload(&body) else {
                    return failure();
                };
                return crate::http_format::json(
                    StatusCode::OK,
                    json!({
                        "username":username,"rememberLogin":false,"returnUrl":return_url,
                        "checkColor":match color {1=>"blue",2=>"red",3=>"green",_=>"yellow"},
                        "checkNumber":number,"sessionId":session,"randomString":nonce,"registeredDevices":devices
                    }),
                    headers,
                );
            }
            let out_status = if status == StatusCode::TOO_MANY_REQUESTS {
                StatusCode::TOO_MANY_REQUESTS
            } else {
                StatusCode::BAD_REQUEST
            };
            return crate::http_format::json(
                out_status,
                json!({"errors":error_message(&body)}),
                headers,
            );
        }
        crate::http_format::json(
            StatusCode::BAD_REQUEST,
            json!({"errors":"Internal error"}),
            headers,
        )
    }

    async fn send(
        &self,
        body: &str,
        trace: &str,
    ) -> Result<(StatusCode, String), Box<dyn std::error::Error + Send + Sync>> {
        self.send_request("POST", self.start_path(), body, trace)
            .await
    }

    pub(crate) async fn send_request(
        &self,
        method: &str,
        path: &str,
        body: &str,
        trace: &str,
    ) -> Result<(StatusCode, String), Box<dyn std::error::Error + Send + Sync>> {
        match &self.transport {
            LoginTransport::Contract(address) => {
                // Literal socket address prevents DNS, proxy, redirects, or TLS from
                // opening any outbound destination beyond the configured test listener.
                let socket = tokio::net::TcpStream::connect(*address).await?;
                let (mut sender, connection) =
                    hyper::client::conn::http1::handshake(TokioIo::new(socket)).await?;
                let _connection = ConnectionTask(tokio::spawn(async move {
                    let _ = connection.await;
                }));
                let mut request = hyper::Request::builder()
                    .method(method)
                    .uri(path)
                    .header("host", address.to_string())
                    .header("custom_trace_id", trace)
                    .header("connection", "close");
                if method == "POST" {
                    request = request.header("content-type", "application/json; charset=utf-8");
                }
                let request = request.body(Full::new(Bytes::copy_from_slice(body.as_bytes())))?;
                async {
                    let response = sender.send_request(request).await?;
                    let status = response.status();
                    let bytes = Limited::new(response.into_body(), 1_048_576)
                        .collect()
                        .await?
                        .to_bytes();
                    Ok((status, String::from_utf8_lossy(&bytes).into_owned()))
                }
                .await
            }
            LoginTransport::Production { client, base, .. } => {
                let url = base.join(path.trim_start_matches('/'))?;
                let method = reqwest::Method::from_bytes(method.as_bytes())?;
                let is_post = method == reqwest::Method::POST;
                let mut request = client.request(method, url).header("custom_trace_id", trace);
                if is_post {
                    request = request
                        .header("content-type", "application/json; charset=utf-8")
                        .body(body.to_owned());
                }
                let response = crate::observability::send_traced(
                    client,
                    "POST /passiapi/api/auth/start",
                    request,
                )
                .await?;
                let status = response.status();
                let bytes = bounded_response(response, 1_048_576).await?;
                Ok((status, String::from_utf8_lossy(&bytes).into_owned()))
            }
        }
    }
}

/// Bound bytes retained when reading a trusted upstream response, including
/// chunked responses that do not declare a Content-Length.
pub(crate) async fn bounded_response(
    mut response: reqwest::Response,
    limit: usize,
) -> Result<Vec<u8>, Box<dyn std::error::Error + Send + Sync>> {
    if response
        .content_length()
        .is_some_and(|length| length > limit as u64)
    {
        return Err(std::io::Error::other("Backend response too large").into());
    }
    let mut body = Vec::new();
    while let Some(chunk) = response.chunk().await? {
        if chunk.len() > limit.saturating_sub(body.len()) {
            return Err(std::io::Error::other("Backend response too large").into());
        }
        body.extend_from_slice(&chunk);
    }
    Ok(body)
}

// Rejection sampling preserves uniform bounds without modulo bias.
fn random_range(low: u32, high: u32) -> Result<u32, getrandom::Error> {
    let width = high - low;
    let limit = u32::MAX - u32::MAX % width;
    loop {
        let mut bytes = [0; 4];
        OsRng.try_fill_bytes(&mut bytes)?;
        let number = u32::from_le_bytes(bytes);
        if number < limit {
            return Ok(low + number % width);
        }
    }
}

fn response_payload(body: &str) -> Option<(uuid::Uuid, Vec<Option<String>>)> {
    let response: IncomingLogin = serde_json::from_str(body).ok()?;
    Some((response.session, response.devices))
}

#[derive(Default)]
struct IncomingLogin {
    session: uuid::Uuid,
    devices: Vec<Option<String>>,
}

impl<'de> Deserialize<'de> for IncomingLogin {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = IncomingLogin;
            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("Login response object")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut result = IncomingLogin::default();
                while let Some(key) = map.next_key::<String>()? {
                    // Validate every occurrence before replacing: Newtonsoft rejects
                    // an invalid first duplicate even when a later value is valid.
                    if key.eq_ignore_ascii_case("sessionId") {
                        let value: String = map.next_value()?;
                        result.session = crate::http_sessions::parse_guid(&value)
                            .ok_or_else(|| M::Error::custom("Invalid session Guid"))?;
                    } else if key.eq_ignore_ascii_case("registeredDevices") {
                        let values: Option<Vec<Value>> = map.next_value()?;
                        result.devices = values
                            .unwrap_or_default()
                            .iter()
                            .map(|value| {
                                scalar_string(value)
                                    .ok_or_else(|| M::Error::custom("Invalid device string"))
                            })
                            .collect::<Result<_, _>>()?;
                    } else {
                        map.next_value::<IgnoredAny>()?;
                    }
                }
                Ok(result)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

fn scalar_string(value: &Value) -> Option<Option<String>> {
    match value {
        Value::Null => Some(None),
        Value::String(s) => Some(Some(s.clone())),
        Value::Number(n) => Some(Some(n.to_string())),
        Value::Bool(v) => Some(Some(v.to_string())),
        _ => None,
    }
}

struct ErrorEnvelope(Option<String>);
impl<'de> Deserialize<'de> for ErrorEnvelope {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = ErrorEnvelope;
            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("error object")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut result = None;
                while let Some(key) = map.next_key::<String>()? {
                    if key.eq_ignore_ascii_case("errors") {
                        result = scalar_string(&map.next_value::<Value>()?)
                            .ok_or_else(|| M::Error::custom("Invalid error string"))?;
                    } else {
                        map.next_value::<IgnoredAny>()?;
                    }
                }
                Ok(ErrorEnvelope(result))
            }
        }
        deserializer.deserialize_map(Object)
    }
}

fn error_message(body: &str) -> String {
    if body.trim().is_empty() {
        return "Internal error".into();
    }
    if let Ok(ErrorEnvelope(Some(message))) = serde_json::from_str(body)
        && !message.trim().is_empty()
    {
        return message;
    }
    if let Ok(value) = serde_json::from_str::<Value>(body)
        && let Some(Some(message)) = scalar_string(&value)
        && !message.trim().is_empty()
    {
        return message;
    }
    decode_html(body).trim().trim_matches('"').to_owned()
}

fn decode_html(input: &str) -> String {
    let mut output = String::new();
    let mut rest = input;
    while let Some(at) = rest.find('&') {
        output.push_str(&rest[..at]);
        rest = &rest[at..];
        let decoded = rest.find(';').and_then(|end| {
            let name = &rest[1..end];
            let value =
                if let Some(hex) = name.strip_prefix("#x").or_else(|| name.strip_prefix("#X")) {
                    u32::from_str_radix(hex, 16).ok().and_then(char::from_u32)
                } else if let Some(decimal) = name.strip_prefix('#') {
                    decimal.parse().ok().and_then(char::from_u32)
                } else {
                    html_entity(name)
                };
            value.map(|value| (end, value))
        });
        if let Some((end, value)) = decoded {
            output.push(value);
            rest = &rest[end + 1..];
        } else {
            output.push('&');
            rest = &rest[1..];
        }
    }
    output.push_str(rest);
    output
}

include!("oidc_login_entities.rs");

fn failure() -> Response {
    // The production controller lets these exceptions reach Kestrel, which clears
    // its response headers. The routing layer also omits correlation for this500.
    StatusCode::INTERNAL_SERVER_ERROR.into_response()
}

#[cfg(test)]
mod tests {
    use super::*;

    async fn local_response(
        wire: &'static [u8],
    ) -> (reqwest::Response, tokio::task::JoinHandle<()>) {
        use tokio::io::{AsyncReadExt, AsyncWriteExt};
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = listener.local_addr().unwrap();
        let peer = tokio::spawn(async move {
            let (mut socket, _) = listener.accept().await.unwrap();
            let mut request = Vec::new();
            while !request.ends_with(b"\r\n\r\n") {
                let mut byte = [0];
                if socket.read(&mut byte).await.unwrap() == 0 {
                    return;
                }
                request.push(byte[0]);
            }
            socket.write_all(wire).await.unwrap();
            let mut buffer = [0; 1024];
            while matches!(socket.read(&mut buffer).await, Ok(n) if n > 0) {}
        });
        let response = reqwest::Client::builder()
            .no_proxy()
            .timeout(Duration::from_secs(3))
            .build()
            .unwrap()
            .get(format!("http://{address}/"))
            .send()
            .await
            .unwrap();
        (response, peer)
    }

    #[tokio::test]
    async fn production_response_limit_accepts_exact_boundary() {
        let (response, peer) = local_response(
            b"HTTP/1.1 200 OK\r\nContent-Length: 4\r\nConnection: close\r\n\r\nabcd",
        )
        .await;
        assert_eq!(bounded_response(response, 4).await.unwrap(), b"abcd");
        tokio::time::timeout(Duration::from_secs(3), peer)
            .await
            .unwrap()
            .unwrap();
    }

    #[tokio::test]
    async fn production_response_limit_rejects_declared_size_before_body() {
        let (response, peer) =
            local_response(b"HTTP/1.1 200 OK\r\nContent-Length: 500000000\r\n\r\n").await;
        let error = bounded_response(response, 4).await.unwrap_err();
        assert_eq!(error.to_string(), "Backend response too large");
        tokio::time::timeout(Duration::from_secs(3), peer)
            .await
            .unwrap()
            .unwrap();
    }

    #[tokio::test]
    async fn production_response_limit_rejects_chunked_overflow_without_eof() {
        let (response, peer) = local_response(
            b"HTTP/1.1 200 OK\r\nTransfer-Encoding: chunked\r\n\r\n4\r\nabcd\r\n1\r\ne\r\n",
        )
        .await;
        let error = bounded_response(response, 4).await.unwrap_err();
        assert_eq!(error.to_string(), "Backend response too large");
        tokio::time::timeout(Duration::from_secs(3), peer)
            .await
            .unwrap()
            .unwrap();
    }

    #[test]
    fn explicit_transport_configuration_cannot_escape_loopback() {
        let listener = "127.0.0.1:0".parse().unwrap();
        assert!(LoginBackend::from_url("http://127.0.0.1:51483/", listener).is_ok());
        for value in [
            "https://127.0.0.1:51483/",
            "http://localhost:51483/",
            "http://127.1:51483/",
            "http://2130706433:51483/",
            "http://example.com:51483/",
            "http://127.0.0.1/",
            "http://127.0.0.1:80/",
            "http://127.0.0.1:51483/other",
            "http://user@127.0.0.1:51483/",
            "http://127.0.0.1:51483/?query",
            "http://127.0.0.1:51483/#fragment",
        ] {
            assert!(LoginBackend::from_url(value, listener).is_err(), "{value}");
        }
        assert!(
            LoginBackend::from_url("http://127.0.0.1:51483/", "0.0.0.0:5088".parse().unwrap())
                .is_err()
        );
    }

    #[test]
    fn production_configuration_is_explicit() {
        assert!(validate_production_url("http://passiwebapi:5004/passiapi").is_ok());
        assert!(validate_production_url("https://passi.cloud/passiapi").is_ok());
        assert!(validate_production_url("http://passiwebapi:5004").is_ok());
        for invalid in [
            "ftp://passiwebapi:5004/passiapi",
            "http://user:secret@passiwebapi:5004/passiapi",
            "http://passiwebapi:5004/passiapi/",
            "http://passiwebapi:5004/passiapi?x=1",
            "http://passiwebapi:5004/passiapi#fragment",
        ] {
            assert!(validate_production_url(invalid).is_err(), "{invalid}");
        }
        assert!(validate_request_path("/api/auth/start").is_ok());
        for invalid in ["api/auth/start", "//api", "/api?x=1", "/api#fragment", ""] {
            assert!(validate_request_path(invalid).is_err(), "{invalid}");
        }
        let base = base_for_join(url::Url::parse("http://passiwebapi:5004/passiapi").unwrap());
        assert_eq!(
            base.join("api/auth/start").unwrap().as_str(),
            "http://passiwebapi:5004/passiapi/api/auth/start"
        );
    }

    #[tokio::test]
    async fn cancelling_hung_transport_closes_its_connection() {
        use tokio::io::AsyncReadExt;
        let server = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let backend = LoginBackend {
            transport: LoginTransport::Contract(server.local_addr().unwrap()),
        };
        let (ready, received) = tokio::sync::oneshot::channel();
        let peer = tokio::spawn(async move {
            let (mut socket, _) = server.accept().await.unwrap();
            let mut first = [0; 4096];
            assert!(socket.read(&mut first).await.unwrap() > 0);
            ready.send(()).unwrap();
            // Deliberately never send a response. Cancellation must close the
            // real transport, not merely abandon a background connection task.
            loop {
                match socket.read(&mut first).await {
                    Ok(0) | Err(_) => break,
                    Ok(_) => {}
                }
            }
        });
        let request = tokio::spawn(async move { backend.send("{}", "test-trace").await });
        tokio::time::timeout(Duration::from_secs(3), received)
            .await
            .unwrap()
            .unwrap();
        request.abort();
        assert!(request.await.unwrap_err().is_cancelled());
        tokio::time::timeout(Duration::from_secs(3), peer)
            .await
            .unwrap()
            .unwrap();
    }
}
