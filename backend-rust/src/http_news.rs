//! Public news reads, enabled only for an isolated synthetic database.
use axum::{
    Router,
    body::Body,
    extract::{Request, State},
    http::{HeaderMap, Method, StatusCode, header},
    middleware::{self, Next},
    response::Response,
};
use chrono::{DateTime, Timelike, Utc};
use serde::Deserialize;
use serde_json::{Map, Value, json};
use std::{
    collections::HashMap,
    net::SocketAddr,
    sync::{Arc, Mutex},
    time::{Duration, Instant},
};
use uuid::Uuid;

pub struct NewsState {
    database: crate::pg_pool::ReconnectingClient,
    public_base: String,
    reaction_windows: Mutex<HashMap<String, (Instant, u64)>>,
    board_game_limiter: crate::board_games::BoardGameRateLimiter,
    context: Option<crate::news_context::NewsContext>,
    oauth_bff: Option<OAuthBff>,
    smart_home_bff: Option<crate::smart_home_bff::SmartHomeBff>,
    web_login: Option<crate::web_login::WebLogin>,
}
impl NewsState {
    pub(crate) fn database(&self) -> &crate::pg_pool::ReconnectingClient {
        &self.database
    }
    pub(crate) fn context(&self) -> &crate::news_context::NewsContext {
        self.context
            .as_ref()
            .expect("NewsContext verified before handler dispatch")
    }
    pub(crate) fn board_game_limiter(&self) -> &crate::board_games::BoardGameRateLimiter {
        &self.board_game_limiter
    }
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct OAuthBffConfig {
    upstream_url: String,
    redirect_origin: Option<String>,
    #[serde(default)]
    public_url: Option<String>,
}
struct OAuthBff {
    base: String,
    public_base: String,
    client: reqwest::Client,
    allowed_origins: Vec<url::Origin>,
}
// Kestrel UrlDecoder keeps encoded slashes and invalid UTF8 escapes as literal text.
// Decode only complete scalar sequences, leaving a failed prefix available for the
// next scan so a later valid sequence can still decode independently.
fn bff_route_component(input: &str) -> Option<String> {
    fn byte_at(bytes: &[u8], at: usize) -> Option<u8> {
        if bytes.get(at) != Some(&b'%') {
            return None;
        }
        let hi = char::from(*bytes.get(at + 1)?).to_digit(16)?;
        let lo = char::from(*bytes.get(at + 2)?).to_digit(16)?;
        Some((hi * 16 + lo) as u8)
    }
    let source = input.as_bytes();
    let mut output = Vec::with_capacity(source.len());
    let mut at = 0;
    while at < source.len() {
        let Some(first) = byte_at(source, at) else {
            output.push(source[at]);
            at += 1;
            continue;
        };
        if first == 0 {
            return None;
        }
        if first == b'/' {
            output.extend_from_slice(&source[at..at + 3]);
            at += 3;
            continue;
        }
        if first.is_ascii() {
            output.push(first);
            at += 3;
            continue;
        }
        let width = match first {
            0xc2..=0xdf => 2,
            0xe0..=0xef => 3,
            0xf0..=0xf4 => 4,
            _ => 0,
        };
        let mut scalar = [0; 4];
        scalar[0] = first;
        let complete = width != 0
            && (1..width).all(|offset| {
                if let Some(value) = byte_at(source, at + offset * 3) {
                    scalar[offset] = value;
                    value & 0xc0 == 0x80
                } else {
                    false
                }
            });
        if complete && std::str::from_utf8(&scalar[..width]).is_ok() {
            output.extend_from_slice(&scalar[..width]);
            at += width * 3;
        } else {
            output.extend_from_slice(&source[at..at + 3]);
            at += 3;
        }
    }
    String::from_utf8(output).ok()
}
// MediaTypeHeaderValue.CharSet selects the first named parameter and retains quotes.
// A raw-preserving scanner is needed: MIME/mail parsers commonly unquote values and
// collapse duplicate parameters. Validate the whole header before returning a charset.
fn bff_charset(input: &str) -> Option<String> {
    fn token(b: u8) -> bool {
        b.is_ascii_alphanumeric() || b"!#$%&'*+-.^_`|~".contains(&b)
    }
    fn whitespace(bytes: &[u8], at: &mut usize) {
        while bytes.get(*at).is_some_and(|b| matches!(b, b' ' | b'\t')) {
            *at += 1;
        }
    }
    fn read_token<'a>(input: &'a str, at: &mut usize) -> Option<&'a str> {
        let start = *at;
        while input.as_bytes().get(*at).is_some_and(|b| token(*b)) {
            *at += 1;
        }
        (*at > start).then(|| &input[start..*at])
    }
    let bytes = input.as_bytes();
    let mut at = 0;
    whitespace(bytes, &mut at);
    read_token(input, &mut at)?;
    whitespace(bytes, &mut at);
    if bytes.get(at) != Some(&b'/') {
        return None;
    }
    at += 1;
    whitespace(bytes, &mut at);
    read_token(input, &mut at)?;
    whitespace(bytes, &mut at);
    let mut charset = None;
    let mut found = false;
    while at < bytes.len() {
        if bytes[at] != b';' {
            return None;
        }
        at += 1;
        whitespace(bytes, &mut at);
        let name = read_token(input, &mut at)?;
        whitespace(bytes, &mut at);
        let mut value = None;
        if bytes.get(at) == Some(&b'=') {
            at += 1;
            whitespace(bytes, &mut at);
            let start = at;
            if bytes.get(at) == Some(&b'"') {
                at += 1;
                loop {
                    match *bytes.get(at)? {
                        b'"' => {
                            at += 1;
                            break;
                        }
                        b'\\' => {
                            at += 1;
                            let escaped = *bytes.get(at)?;
                            if matches!(escaped, 0 | b'\r' | b'\n') {
                                return None;
                            }
                            at += 1;
                        }
                        0 | b'\r' | b'\n' => return None,
                        _ => at += 1,
                    }
                }
            } else {
                read_token(input, &mut at)?;
            }
            value = Some(&input[start..at]);
            whitespace(bytes, &mut at);
        }
        if !found && name.eq_ignore_ascii_case("charset") {
            found = true;
            charset = value.map(str::to_ascii_lowercase);
        }
    }
    charset
}
// RestSharp 114 HttpResponseExtensions.GetResponseString uses Encoding.GetEncoding and
// StreamReader. Its selected encoding's preamble takes precedence over BOM detection.
fn bff_response_text(content_type: Option<&str>, bytes: &[u8]) -> String {
    #[derive(Clone, Copy)]
    enum Encoding {
        Utf8,
        Utf16Le,
        Utf16Be,
        Utf32Le,
        Utf32Be,
        Latin1,
        Ascii,
    }
    use Encoding::*;
    let charset = content_type.and_then(bff_charset);
    // Unknown labels (including unavailable code-page providers and quoted names) fall
    // back to UTF8 in this host. Additional .NET encoding aliases remain outside evidence.
    let selected = match charset.as_deref() {
        Some("utf-16" | "unicode") => Utf16Le,
        Some("utf-16be" | "unicodefffe") => Utf16Be,
        Some("utf-32") => Utf32Le,
        Some("utf-32be") => Utf32Be,
        Some("iso-8859-1" | "latin1") => Latin1,
        Some("us-ascii" | "ascii") => Ascii,
        _ => Utf8,
    };
    let preamble: &[u8] = match selected {
        Utf8 => &[0xef, 0xbb, 0xbf],
        Utf16Le => &[0xff, 0xfe],
        Utf16Be => &[0xfe, 0xff],
        Utf32Le => &[0xff, 0xfe, 0, 0],
        Utf32Be => &[0, 0, 0xfe, 0xff],
        Latin1 | Ascii => &[],
    };
    let (encoding, bytes) = if !preamble.is_empty() && bytes.starts_with(preamble) {
        (selected, &bytes[preamble.len()..])
    } else if bytes.starts_with(&[0xff, 0xfe, 0, 0]) {
        (Utf32Le, &bytes[4..])
    } else if bytes.starts_with(&[0, 0, 0xfe, 0xff]) {
        (Utf32Be, &bytes[4..])
    } else if bytes.starts_with(&[0xff, 0xfe]) {
        (Utf16Le, &bytes[2..])
    } else if bytes.starts_with(&[0xfe, 0xff]) {
        (Utf16Be, &bytes[2..])
    } else if bytes.starts_with(&[0xef, 0xbb, 0xbf]) {
        (Utf8, &bytes[3..])
    } else {
        (selected, bytes)
    };
    match encoding {
        Utf8 => String::from_utf8_lossy(bytes).into_owned(),
        Latin1 => bytes.iter().map(|b| char::from(*b)).collect(),
        Ascii => bytes
            .iter()
            .map(|b| if b.is_ascii() { char::from(*b) } else { '?' })
            .collect(),
        Utf16Le | Utf16Be => {
            let units = bytes.as_chunks::<2>().0.iter().map(|p| {
                if matches!(encoding, Utf16Le) {
                    u16::from_le_bytes([p[0], p[1]])
                } else {
                    u16::from_be_bytes([p[0], p[1]])
                }
            });
            let mut text: String = char::decode_utf16(units)
                .map(|c| c.unwrap_or(char::REPLACEMENT_CHARACTER))
                .collect();
            if !bytes.len().is_multiple_of(2) {
                text.push(char::REPLACEMENT_CHARACTER);
            }
            text
        }
        Utf32Le | Utf32Be => {
            let mut text: String = bytes
                .as_chunks::<4>()
                .0
                .iter()
                .map(|p| {
                    let unit = if matches!(encoding, Utf32Le) {
                        u32::from_le_bytes([p[0], p[1], p[2], p[3]])
                    } else {
                        u32::from_be_bytes([p[0], p[1], p[2], p[3]])
                    };
                    char::from_u32(unit).unwrap_or(char::REPLACEMENT_CHARACTER)
                })
                .collect();
            if !bytes.len().is_multiple_of(4) {
                text.push(char::REPLACEMENT_CHARACTER);
            }
            text
        }
    }
}
impl OAuthBff {
    fn new_production(config: OAuthBffConfig) -> Result<Self, &'static str> {
        if config.redirect_origin.is_some() {
            return Err("Production OAuth BFF cannot redirect to a local origin");
        }
        let base = config.upstream_url.trim_end_matches('/').to_owned();
        let url = url::Url::parse(&base).map_err(|_| "Invalid BFF upstream")?;
        if url.scheme() != "https"
            || url.host_str().is_none_or(str::is_empty)
            || url.path() != "/openidc"
            || !url.username().is_empty()
            || url.password().is_some()
            || url.query().is_some()
            || url.fragment().is_some()
        {
            return Err("Production BFF requires an HTTPS OIDC origin");
        }
        let public_base = match config.public_url {
            Some(value) => {
                let public = url::Url::parse(value.trim_end_matches('/'))
                    .map_err(|_| "Invalid BFF public URL")?;
                if public.scheme() != "https"
                    || public.host_str().is_none_or(str::is_empty)
                    || public.path() != "/openidc"
                    || !public.username().is_empty()
                    || public.password().is_some()
                    || public.query().is_some()
                    || public.fragment().is_some()
                {
                    return Err("Production BFF requires an HTTPS public OIDC URL");
                }
                public.as_str().trim_end_matches('/').to_owned()
            }
            None => base.clone(),
        };
        let client = reqwest::Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .timeout(Duration::from_secs(10))
            .build()
            .map_err(|_| "Cannot create BFF client")?;
        Ok(Self {
            base,
            public_base,
            client,
            allowed_origins: vec![url.origin()],
        })
    }

    fn new(config: OAuthBffConfig) -> Result<Self, &'static str> {
        let base = config.upstream_url.trim_end_matches('/').to_owned();
        let url = url::Url::parse(&base).map_err(|_| "Invalid BFF upstream")?;
        if url.scheme() != "http"
            || url.host_str() != Some("127.0.0.1")
            || !url.port().is_some_and(|p| p > 1024)
            || url.path() != "/openidc"
            || !url.username().is_empty()
            || url.password().is_some()
            || url.query().is_some()
            || url.fragment().is_some()
        {
            return Err("BFF requires isolated loopback upstream");
        }
        let mut allowed_origins = vec![url.origin()];
        if let Some(origin) = config.redirect_origin {
            let redirect = url::Url::parse(&origin).map_err(|_| "Invalid BFF redirect origin")?;
            if redirect.scheme() != "http"
                || redirect.host_str() != Some("127.0.0.1")
                || !redirect.port().is_some_and(|p| p > 1024)
                || redirect.path() != "/"
                || !redirect.username().is_empty()
                || redirect.password().is_some()
                || redirect.query().is_some()
                || redirect.fragment().is_some()
            {
                return Err("BFF requires isolated loopback redirect origin");
            }
            allowed_origins.push(redirect.origin());
        }
        // RestSharp 114 redirects explicitly; reqwest's policy differs on credentials/query propagation.
        let client = reqwest::Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .timeout(Duration::from_secs(10))
            .build()
            .map_err(|_| "Cannot create BFF client")?;
        Ok(Self {
            public_base: base.clone(),
            base,
            client,
            allowed_origins,
        })
    }
    async fn attempt(
        &self,
        token: &str,
        trace: &str,
        original_method: &Method,
        path: &str,
        original_body: Option<&str>,
    ) -> Option<(StatusCode, String)> {
        let mut url = url::Url::parse(&format!("{}/api/clients{path}", self.base)).ok()?;
        let mut method = original_method.clone();
        let mut request_body = original_body;
        for hop in 0..=50 {
            let mut request = self
                .client
                .request(method.clone(), url.clone())
                .header("custom_trace_id", trace);
            if hop == 0 {
                request = request.bearer_auth(token);
            }
            if let Some(body) = request_body {
                request = request
                    .header(header::CONTENT_TYPE, "application/json; charset=utf-8")
                    .body(body.to_owned());
            }
            let span_name = format!("{method} /api/clients{path}");
            let response = crate::observability::send_traced(&self.client, &span_name, request)
                .await
                .ok()?;
            let status = response.status();
            let location = response
                .headers()
                .get(header::LOCATION)
                .and_then(|v| v.to_str().ok())
                .map(str::to_owned);
            let content_type = response
                .headers()
                .get(header::CONTENT_TYPE)
                .and_then(|v| v.to_str().ok())
                .map(str::to_owned);
            let body = bff_response_text(content_type.as_deref(), &response.bytes().await.ok()?);
            if hop == 50
                || !matches!(status.as_u16(), 301 | 302 | 303 | 307 | 308)
                || location.is_none()
            {
                return Some((status, body));
            }
            let mut next = url.join(location.as_deref()?).ok()?;
            // These allowed origins are explicit owned contract dependencies, never arbitrary local services.
            if !self.allowed_origins.contains(&next.origin())
                || !next.username().is_empty()
                || next.password().is_some()
            {
                return None;
            }
            if next.query().is_none() && url.query().is_some_and(|q| !q.is_empty()) {
                next.set_query(url.query());
            }
            if (matches!(status.as_u16(), 301 | 302) && method == Method::POST)
                || (status == StatusCode::SEE_OTHER
                    && method != Method::GET
                    && method != Method::HEAD)
            {
                method = Method::GET;
                request_body = None;
            } else {
                // RestSharp rebuilds redirect content from the original request.
                // Only this hop's conversion to GET suppresses it; a subsequent
                // GET-to-GET redirect can therefore carry the original body.
                request_body = original_body;
            }
            url = next;
        }
        None
    }
    async fn forward(
        &self,
        token: &str,
        headers: &HeaderMap,
        method: Method,
        path: &str,
    ) -> Response {
        self.forward_body(token, headers, method, path, None).await
    }
    async fn forward_body(
        &self,
        token: &str,
        headers: &HeaderMap,
        method: Method,
        path: &str,
        body: Option<&str>,
    ) -> Response {
        let trace = Uuid::new_v4().to_string();
        let mut last = None;
        for attempt in 0..10 {
            // One deadline covers every hop of an attempt, matching RestRequest.Timeout.
            last = tokio::time::timeout(
                Duration::from_secs(10),
                self.attempt(token, &trace, &method, path, body),
            )
            .await
            .ok()
            .flatten();
            if last.as_ref().is_some_and(|(status, _)| {
                status.is_success() || *status == StatusCode::BAD_REQUEST
            }) {
                break;
            }
            if attempt < 9 {
                tokio::time::sleep(Duration::from_secs(1)).await;
            }
        }
        if let Some((status, body)) = last {
            let mut response = Response::new(Body::from(body));
            *response.status_mut() = status;
            response
                .headers_mut()
                .insert(header::CONTENT_TYPE, "application/json".parse().unwrap());
            response
        } else {
            crate::http_format::json(
                StatusCode::BAD_GATEWAY,
                json!({"errors":"Identity service unavailable"}),
                headers,
            )
        }
    }
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Config {
    run: String,
    postgres_url: String,
    container: String,
    public_url_base: Option<String>,
    identity_url_base: Option<String>,
    baseline_snapshot: String,
    context: Option<crate::news_context::Config>,
    oauth_bff: Option<OAuthBffConfig>,
    smart_home_bff: Option<crate::smart_home_bff::Config>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProductionConfig {
    postgres_url: String,
    public_url_base: String,
    identity_url_base: Option<String>,
    context: Option<crate::news_context::Config>,
    web_login: Option<crate::web_login::ProductionConfig>,
    oauth_bff: Option<OAuthBffConfig>,
    smart_home_bff: Option<crate::smart_home_bff::ProductionConfig>,
}

fn validate_production_database(connection: &str) -> Result<(), &'static str> {
    let url = url::Url::parse(connection).map_err(|_| "Invalid News database URL")?;
    let database = url.path().trim_start_matches('/');
    if url.scheme() != "postgresql"
        || url.host_str().is_none_or(str::is_empty)
        || database.is_empty()
        || url.username().is_empty()
        || url.password().is_none_or(str::is_empty)
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err("Invalid News database URL");
    }
    if url.username() == "passi_contract" || database.starts_with("passi_news_contract_") {
        return Err("News production config cannot use synthetic database");
    }
    Ok(())
}

fn validate_production_base(value: &str) -> Result<url::Url, &'static str> {
    let url = url::Url::parse(value).map_err(|_| "Invalid News public URL")?;
    if !matches!(url.scheme(), "http" | "https")
        || url.host_str().is_none_or(str::is_empty)
        || url
            .host_str()
            .is_some_and(|host| host.ends_with(".example.test"))
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err("Invalid News public URL");
    }
    Ok(url)
}

fn hex32(s: &str) -> bool {
    s.len() == 32
        && s.bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}
impl NewsState {
    pub fn web_login_tls_material(&self) -> Option<(std::path::PathBuf, std::path::PathBuf)> {
        self.web_login
            .as_ref()
            .and_then(crate::web_login::WebLogin::tls_material)
    }
    pub async fn from_environment(address: SocketAddr) -> Result<Option<Self>, &'static str> {
        let contract = std::env::var_os("PASSI_CONTRACT_NEWS_CONFIG");
        let production = std::env::var_os("PASSI_NEWS_CONFIG");
        match (contract, production) {
            (Some(_), Some(_)) => Err("Both News contract and production config are set"),
            (Some(path), None) => Self::from_contract(address, path).await,
            (None, Some(path)) => Self::from_production(address, path).await,
            (None, None) => Ok(None),
        }
    }

    async fn from_contract(
        address: SocketAddr,
        path: std::ffi::OsString,
    ) -> Result<Option<Self>, &'static str> {
        if !address.ip().is_loopback() {
            return Err("News contract host must bind loopback");
        }
        if std::fs::metadata(&path)
            .map_err(|_| "Cannot read News config")?
            .len()
            > 1_048_576
        {
            return Err("News config too large");
        }
        let c: Config =
            serde_json::from_slice(&std::fs::read(&path).map_err(|_| "Cannot read News config")?)
                .map_err(|_| "Invalid News config")?;
        let u = url::Url::parse(&c.postgres_url).map_err(|_| "Invalid News database URL")?;
        if !hex32(&c.run)
            || c.container != format!("passi-news-contract-{}", c.run)
            || std::env::var("PASSI_CONTRACT_NEWS_RUN_ID").ok().as_deref() != Some(c.run.as_str())
            || std::env::var("PASSI_CONTRACT_NEWS_POSTGRES_URL")
                .ok()
                .as_deref()
                != Some(c.postgres_url.as_str())
            || u.scheme() != "postgresql"
            || u.host_str() != Some("127.0.0.1")
            || !u.port().is_some_and(|p| p > 1024 && p != 5432)
            || u.path() != format!("/passi_news_contract_{}", c.run)
            || u.username() != "passi_contract"
            || !u.password().is_some_and(hex32)
            || u.query().is_some()
            || u.fragment().is_some()
            || c.baseline_snapshot.len() != 64
            || !c
                .baseline_snapshot
                .bytes()
                .all(|b| b.is_ascii_digit() || (b'A'..=b'F').contains(&b))
        {
            return Err("News requires isolated synthetic configuration");
        }
        for base in [&c.public_url_base, &c.identity_url_base]
            .into_iter()
            .flatten()
        {
            if base.is_empty() {
                continue;
            }
            let url = url::Url::parse(base).map_err(|_| "Invalid synthetic News public URL")?;
            if !matches!(url.scheme(), "http" | "https")
                || !url.host_str().is_some_and(|h| h.ends_with(".example.test"))
                || !url.username().is_empty()
                || url.password().is_some()
                || url.query().is_some()
                || url.fragment().is_some()
            {
                return Err("News requires synthetic public URLs");
            }
        }
        let public_base = c
            .public_url_base
            .or(c.identity_url_base)
            .unwrap_or_default()
            .trim_end_matches('/')
            .to_owned();
        let (database, connection) =
            crate::pg_pool::connect(&c.postgres_url, tokio_postgres::NoTls)
                .await
                .map_err(|_| "Cannot connect isolated News database")?;
        tokio::spawn(async move {
            if connection.await.is_err() {
                eprintln!("News database connection failed");
            }
        });
        let context = match c.context {
            Some(config) => {
                let database_guard = database.read().await;
                Some(crate::news_context::NewsContext::load(config, &database_guard).await?)
            }
            None => None,
        };
        let web_login = crate::web_login::WebLogin::load(address, &c.run)?;
        if web_login.is_some() && context.is_none() {
            return Err("Web login requires real cookie protection configuration");
        }
        if c.smart_home_bff.is_some() && context.is_none() {
            return Err("SmartHome BFF requires real cookie and antiforgery configuration");
        }
        let config_path = std::path::Path::new(&path);
        let smart_home_bff = c
            .smart_home_bff
            .map(|config| {
                crate::smart_home_bff::SmartHomeBff::new(
                    config,
                    config_path.parent().unwrap_or(std::path::Path::new(".")),
                )
            })
            .transpose()?;
        Ok(Some(Self {
            database,
            public_base,
            reaction_windows: Mutex::new(HashMap::new()),
            board_game_limiter: crate::board_games::BoardGameRateLimiter::default(),
            context,
            oauth_bff: c.oauth_bff.map(OAuthBff::new).transpose()?,
            smart_home_bff,
            web_login,
        }))
    }

    async fn from_production(
        _address: SocketAddr,
        path: std::ffi::OsString,
    ) -> Result<Option<Self>, &'static str> {
        if std::fs::metadata(&path)
            .map_err(|_| "Cannot read News config")?
            .len()
            > 1_048_576
        {
            return Err("News config too large");
        }
        let c: ProductionConfig =
            serde_json::from_slice(&std::fs::read(&path).map_err(|_| "Cannot read News config")?)
                .map_err(|_| "Invalid News config")?;
        validate_production_database(&c.postgres_url)?;
        let public = validate_production_base(&c.public_url_base)?;
        if let Some(identity) = &c.identity_url_base {
            validate_production_base(identity)?;
        }
        if (c.web_login.is_some() || c.oauth_bff.is_some() || c.smart_home_bff.is_some())
            && c.context.is_none()
        {
            return Err("WebApp BFF and login require cookie protection configuration");
        }
        let (database, connection) =
            crate::pg_pool::connect(&c.postgres_url, tokio_postgres::NoTls)
                .await
                .map_err(|_| "Cannot connect News database")?;
        tokio::spawn(async move {
            if connection.await.is_err() {
                eprintln!("News database connection failed");
            }
        });
        let context = match c.context {
            Some(config) => {
                let mut database_guard = database.write().await;
                Some(
                    crate::news_context::NewsContext::load_production(config, &mut database_guard)
                        .await?,
                )
            }
            None => None,
        };
        if let Some(context) = &context {
            context.enable_refresh(c.postgres_url.clone());
        }
        let web_login = c
            .web_login
            .map(crate::web_login::WebLogin::load_production)
            .transpose()?;
        let oauth_bff = c.oauth_bff.map(OAuthBff::new_production).transpose()?;
        let smart_home_bff = c
            .smart_home_bff
            .map(crate::smart_home_bff::SmartHomeBff::new_production)
            .transpose()?;
        Ok(Some(Self {
            database,
            public_base: public.as_str().trim_end_matches('/').to_owned(),
            reaction_windows: Mutex::new(HashMap::new()),
            board_game_limiter: crate::board_games::BoardGameRateLimiter::default(),
            context,
            oauth_bff,
            smart_home_bff,
            web_login,
        }))
    }
    async fn posts(
        &self,
        skip: i64,
        take: i64,
        visitor: Option<&str>,
    ) -> Result<Vec<Value>, tokio_postgres::Error> {
        let rows=self.database.query("SELECT \"Id\",\"Slug\",\"Title\",\"Summary\",\"PublishedAt\" FROM \"NewsPosts\" WHERE \"PublishedAt\" IS NOT NULL ORDER BY \"PublishedAt\" DESC OFFSET $1 LIMIT $2",&[&skip,&take]).await?;
        let ids: Vec<Uuid> = rows.iter().map(|r| r.get(0)).collect();
        let reactions=self.database.query("SELECT \"PostId\",\"VisitorId\",\"Reaction\" FROM \"NewsReactions\" WHERE \"PostId\" = ANY($1)",&[&ids]).await?;
        Ok(rows.into_iter().map(|r| {
            let id:Uuid=r.get(0); let mut counts=Map::new(); let mut mine=Vec::new();
            for kind in ["like","love","celebrate","rocket","eyes"] { counts.insert(kind.into(),json!(reactions.iter().filter(|v|v.get::<_,Uuid>(0)==id && v.get::<_,String>(2)==kind).count())); }
            for v in &reactions { if v.get::<_,Uuid>(0)==id && visitor.is_some_and(|visitor|v.get::<_,String>(1)==visitor) { mine.push(v.get::<_,String>(2)); } }
            let published:DateTime<Utc>=r.get(4);
            json!({"slug":r.get::<_,String>(1),"title":r.get::<_,String>(2),"summary":r.get::<_,String>(3),"publishedAt":utc_date(published),"reactions":{"counts":counts,"mine":mine}})
        }).collect())
    }
}
fn admin_denial(state: &NewsState, uri: &axum::http::Uri, headers: &HeaderMap) -> Option<Response> {
    admin_denial_for(
        uri,
        headers,
        state
            .context
            .as_ref()
            .and_then(|context| context.admin_access(headers)),
    )
}
fn admin_denial_for(
    uri: &axum::http::Uri,
    headers: &HeaderMap,
    access: Option<bool>,
) -> Option<Response> {
    match access {
        None => return Some(crate::http_format::encoded(StatusCode::UNAUTHORIZED,
            json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.2","title":"Unauthorized","status":401,"traceId":Uuid::new_v4().simple().to_string()}).to_string(),
            "application/problem+json", headers)),
        Some(false) => {
            // Legacy UseMvc has no endpoint API metadata: the real cookie handler redirects Forbid.
            let Some(host) = headers.get(header::HOST).and_then(|value| value.to_str().ok()) else { return Some(empty(StatusCode::BAD_REQUEST)); };
            const QUERY: &percent_encoding::AsciiSet = &percent_encoding::NON_ALPHANUMERIC.remove(b'-').remove(b'.').remove(b'_').remove(b'~');
            let return_url = uri.path_and_query().map_or(uri.path(), |value| value.as_str());
            let location = format!("http://{host}/Account/AccessDenied?ReturnUrl={}", percent_encoding::utf8_percent_encode(return_url, QUERY));
            let Ok(location) = location.parse() else { return Some(empty(StatusCode::BAD_REQUEST)); };
            let mut response = empty(StatusCode::FOUND);
            response.headers_mut().insert(header::LOCATION, location);
            return Some(response);
        }
        Some(true) => {}
    }
    None
}
async fn admin_read_response(
    state: &NewsState,
    uri: &axum::http::Uri,
    headers: &HeaderMap,
    slug: Option<&str>,
) -> Response {
    if let Some(response) = admin_denial(state, uri, headers) {
        return response;
    }
    let columns = "SELECT \"Id\",\"Slug\",\"Title\",\"Summary\",\"BodyMarkdown\",\"PublishedAt\",\"CreatedAt\",\"UpdatedAt\",\"AuthorEmail\" FROM \"NewsPosts\"";
    let rows = if let Some(slug) = slug {
        state
            .database
            .query(&format!("{columns} WHERE \"Slug\"=$1 LIMIT 1"), &[&slug])
            .await
    } else {
        state.database.query(&format!("{columns} ORDER BY (\"PublishedAt\" IS NULL) DESC, \"PublishedAt\" DESC, \"CreatedAt\" DESC"), &[]).await
    };
    let rows = match rows {
        Ok(rows) => rows,
        Err(_) => return empty(StatusCode::INTERNAL_SERVER_ERROR),
    };
    if let Some(slug) = slug
        && rows.is_empty()
    {
        return crate::http_format::json(
            StatusCode::NOT_FOUND,
            json!({"errors":format!("News post '{slug}' not found")}),
            headers,
        );
    }
    let posts: Vec<Value> = rows.iter().map(|row| json!({
        "id":row.get::<_,Uuid>(0), "slug":row.get::<_,String>(1), "title":row.get::<_,String>(2),
        "summary":row.get::<_,Option<String>>(3), "bodyMarkdown":row.get::<_,String>(4),
        "publishedAt":row.get::<_,Option<DateTime<Utc>>>(5).map(utc_date),
        "createdAt":utc_date(row.get(6)), "updatedAt":utc_date(row.get(7)), "authorEmail":row.get::<_,Option<String>>(8)
    })).collect();
    crate::http_format::json(
        StatusCode::OK,
        if slug.is_some() {
            posts.into_iter().next().unwrap()
        } else {
            json!(posts)
        },
        headers,
    )
}
async fn detail(state: &NewsState, slug: &str, headers: &HeaderMap) -> Response {
    let rows=state.database.query("SELECT \"Id\",\"Slug\",\"Title\",\"Summary\",\"PublishedAt\",\"BodyMarkdown\" FROM \"NewsPosts\" WHERE \"PublishedAt\" IS NOT NULL AND \"Slug\"=$1 LIMIT 1",&[&slug]).await;
    let row = match rows {
        Ok(mut rows) => rows.pop(),
        Err(_) => return empty(StatusCode::INTERNAL_SERVER_ERROR),
    };
    let Some(row) = row else {
        return crate::http_format::encoded(StatusCode::NOT_FOUND,json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.5","title":"Not Found","status":404,"traceId":Uuid::new_v4().simple().to_string()}).to_string(),"application/problem+json",headers);
    };
    let id: Uuid = row.get(0);
    let reactions = match state
        .database
        .query(
            "SELECT \"VisitorId\",\"Reaction\" FROM \"NewsReactions\" WHERE \"PostId\"=$1",
            &[&id],
        )
        .await
    {
        Ok(rows) => rows,
        Err(_) => return empty(StatusCode::INTERNAL_SERVER_ERROR),
    };
    let mut counts = Map::new();
    for kind in ["like", "love", "celebrate", "rocket", "eyes"] {
        counts.insert(
            kind.into(),
            json!(
                reactions
                    .iter()
                    .filter(|r| r.get::<_, String>(1) == kind)
                    .count()
            ),
        );
    }
    let visitor = visitor(headers);
    let mine: Vec<String> = reactions
        .iter()
        .filter(|r| {
            visitor
                .as_deref()
                .is_some_and(|v| r.get::<_, String>(0) == v)
        })
        .map(|r| r.get(1))
        .collect();
    let body: String = row.get(5);
    crate::http_format::json(
        StatusCode::OK,
        json!({"slug":row.get::<_,String>(1),"title":row.get::<_,String>(2),"summary":row.get::<_,String>(3),"publishedAt":utc_date(row.get(4)),"reactions":{"counts":counts,"mine":mine},"html":crate::news_markdown::render(&body)}),
        headers,
    )
}
pub fn with_news(router: Router, state: NewsState) -> Router {
    router.layer(middleware::from_fn_with_state(Arc::new(state), dispatch))
}
async fn dispatch(State(state): State<Arc<NewsState>>, request: Request, next: Next) -> Response {
    let path = request
        .uri()
        .path()
        .strip_suffix('/')
        .unwrap_or(request.uri().path());
    if path.eq_ignore_ascii_case("/api/Status") {
        // The selected WebApp legacy-MVC host exposes a public empty health
        // action. Unsupported verbs do not match its route.
        let mut response = empty(if request.method() == Method::GET {
            StatusCode::OK
        } else {
            StatusCode::NOT_FOUND
        });
        response.headers_mut().insert(
            "X-Correlation-ID",
            crate::http::correlation_id(request.headers()),
        );
        return response;
    }
    if path.eq_ignore_ascii_case("/auth/login") && state.web_login.is_some() {
        let mut location = "/login".to_owned();
        if let Some(query) = request.uri().query() {
            location.push('?');
            location.push_str(query);
        }
        let mut response = empty(if request.method() == Method::GET {
            StatusCode::FOUND
        } else {
            StatusCode::NOT_FOUND
        });
        if request.method() == Method::GET {
            let value = location
                .parse()
                .unwrap_or_else(|_| "/login".parse().unwrap());
            response.headers_mut().insert(header::LOCATION, value);
        }
        response.headers_mut().insert(
            "X-Correlation-ID",
            crate::http::correlation_id(request.headers()),
        );
        return response;
    }
    let segments: Vec<_> = path.split('/').collect();
    let login_callback = segments.len() == 4
        && segments[1].eq_ignore_ascii_case("callback")
        && segments[2].eq_ignore_ascii_case("login")
        && !segments[3].is_empty();
    if (path.eq_ignore_ascii_case("/login") || login_callback)
        && let (Some(login), Some(context)) = (&state.web_login, &state.context)
    {
        if request.method() != Method::GET {
            return empty(StatusCode::NOT_FOUND);
        }
        let transport_secure = request
            .extensions()
            .get::<axum::extract::ConnectInfo<crate::transport_tls::TransportSecurity>>()
            .is_some_and(|v| v.0.is_secure());
        let secure = login.secure(request.headers(), transport_secure);
        return login
            .handle(
                context,
                request.headers(),
                request.uri().query(),
                login_callback,
                secure,
            )
            .await;
    }
    let logout = path.eq_ignore_ascii_case("/logout");
    let logout_callback = segments.len() == 4
        && segments[1].eq_ignore_ascii_case("callback")
        && segments[2].eq_ignore_ascii_case("logout")
        && !segments[3].is_empty();
    if state.context.is_some() && (logout || logout_callback) {
        let correlation = crate::http::correlation_id(request.headers());
        let mut response = if logout && request.method() == Method::POST {
            web_logout(&state, request).await
        } else if logout_callback && request.method() == Method::GET {
            let mut response = empty(StatusCode::FOUND);
            response
                .headers_mut()
                .insert(header::LOCATION, "/".parse().unwrap());
            response
        } else {
            empty(StatusCode::NOT_FOUND)
        };
        response
            .headers_mut()
            .insert("X-Correlation-ID", correlation);
        return response;
    }
    let sliding = state
        .context
        .as_ref()
        .is_some_and(|ctx| ctx.sliding_expiration());
    let request_headers = if sliding && request.headers().contains_key(header::COOKIE) {
        Some(request.headers().clone())
    } else {
        None
    };
    let renewal = request_headers
        .as_ref()
        .and_then(|hdrs| state.context.as_ref()?.prepare_renewal(hdrs, Utc::now()));
    match dispatch_webapp_api(&state, request).await {
        Ok(mut response) => {
            if let (Some(renewal), Some(hdrs), Some(context)) =
                (renewal, &request_headers, &state.context)
                && response.extensions().get::<BffUnhandledError>().is_none()
            {
                context.apply_renewal(&mut response, renewal, hdrs);
            }
            response
        }
        Err(request) => next.run(*request).await,
    }
}

async fn dispatch_webapp_api(
    state: &Arc<NewsState>,
    request: Request,
) -> Result<Response, Box<Request>> {
    let path = request
        .uri()
        .path()
        .strip_suffix('/')
        .unwrap_or(request.uri().path());
    let segments: Vec<_> = path.split('/').collect();
    if segments
        .get(1)
        .is_some_and(|s| s.eq_ignore_ascii_case("api"))
        && segments
            .get(2)
            .is_some_and(|s| s.eq_ignore_ascii_case("smarthome"))
        && state.smart_home_bff.is_some()
        && state.context.is_some()
    {
        let correlation = crate::http::correlation_id(request.headers());
        let mut response = smart_home_bff_request(state, request).await;
        if response.extensions().get::<BffUnhandledError>().is_none() {
            response
                .headers_mut()
                .insert("X-Correlation-ID", correlation);
        }
        return Ok(response);
    }
    if request.method() == Method::POST
        && path.eq_ignore_ascii_case("/api/oauthclients")
        && state.oauth_bff.is_some()
        && state.context.is_some()
    {
        let correlation = crate::http::correlation_id(request.headers());
        let mut response = write_oauth_client(state, request, None).await;
        if response.extensions().get::<BffUnhandledError>().is_none() {
            response
                .headers_mut()
                .insert("X-Correlation-ID", correlation);
        }
        return Ok(response);
    }
    if request.method() == Method::PUT
        && segments.len() == 4
        && segments[1].eq_ignore_ascii_case("api")
        && segments[2].eq_ignore_ascii_case("oauthclients")
        && !segments[3].is_empty()
        && state.oauth_bff.is_some()
        && state.context.is_some()
    {
        let client_id = match bff_route_component(segments[3]) {
            Some(value) => value,
            None => return Ok(reaction_problem(StatusCode::BAD_REQUEST, request.headers())),
        };
        let correlation = crate::http::correlation_id(request.headers());
        let mut response = write_oauth_client(state, request, Some(&client_id)).await;
        // An unhandled controller argument error clears the reference host's response headers.
        if response.extensions().get::<BffUnhandledError>().is_none()
            && !(client_id.trim().is_empty()
                && response.status() == StatusCode::INTERNAL_SERVER_ERROR)
        {
            response
                .headers_mut()
                .insert("X-Correlation-ID", correlation);
        }
        return Ok(response);
    }
    let rotation = request.method() == Method::POST
        && segments.len() == 5
        && segments[4].eq_ignore_ascii_case("secret");
    let deletion = request.method() == Method::DELETE && segments.len() == 4;
    if (rotation || deletion)
        && segments[1].eq_ignore_ascii_case("api")
        && segments[2].eq_ignore_ascii_case("oauthclients")
        && !segments[3].is_empty()
        && state.oauth_bff.is_some()
        && state.context.is_some()
    {
        let client_id = match bff_route_component(segments[3]) {
            Some(value) => value,
            None => return Ok(reaction_problem(StatusCode::BAD_REQUEST, request.headers())),
        };
        let correlation = crate::http::correlation_id(request.headers());
        let mut response = bodyless_oauth_client(state, request, &client_id, deletion).await;
        if !(client_id.trim().is_empty() && response.status() == StatusCode::INTERNAL_SERVER_ERROR)
        {
            response
                .headers_mut()
                .insert("X-Correlation-ID", correlation);
        }
        return Ok(response);
    }
    if request.method() == Method::GET
        && (path.eq_ignore_ascii_case("/api/oauthclients")
            || path.eq_ignore_ascii_case("/api/oauthclients/context"))
        && let (Some(bff), Some(context)) = (&state.oauth_bff, &state.context)
    {
        let mut response = if !context.user_identity(request.headers()).0 {
            admin_denial_for(request.uri(), request.headers(), None).unwrap()
        } else if path.eq_ignore_ascii_case("/api/oauthclients/context") {
            context
                .response_with_discovery(
                    request.headers(),
                    Some(&format!(
                        "{}/.well-known/openid-configuration",
                        bff.public_base
                    )),
                )
                .unwrap_or_else(|_| empty(StatusCode::INTERNAL_SERVER_ERROR))
        } else if let Some(mut session) = resolve_bff_token(state, request.headers()).await {
            let mut resp = bff
                .forward(&session.access_token, request.headers(), Method::GET, "")
                .await;
            if resp.status() == StatusCode::UNAUTHORIZED
                && refresh_bff_token_on_401(state, request.headers(), &mut session).await
            {
                resp = bff
                    .forward(&session.access_token, request.headers(), Method::GET, "")
                    .await;
            }
            attach_set_cookies(&mut resp, &session.set_cookies);
            resp
        } else {
            admin_denial_for(request.uri(), request.headers(), None).unwrap()
        };
        response.headers_mut().insert(
            "X-Correlation-ID",
            crate::http::correlation_id(request.headers()),
        );
        return Ok(response);
    }
    if path.eq_ignore_ascii_case("/api/board-games/interest/token") && state.context.is_some() {
        let correlation = crate::http::correlation_id(request.headers());
        let mut response =
            crate::board_games::handle_token(state, request.method(), request.headers());
        response
            .headers_mut()
            .insert("X-Correlation-ID", correlation);
        return Ok(response);
    }
    if path.eq_ignore_ascii_case("/api/board-games/interest") && state.context.is_some() {
        let correlation = crate::http::correlation_id(request.headers());
        let mut response = crate::board_games::handle_subscribe(state, request).await;
        response
            .headers_mut()
            .insert("X-Correlation-ID", correlation);
        return Ok(response);
    }
    if (path.eq_ignore_ascii_case("/api/userinfo")
        || path.eq_ignore_ascii_case("/api/userloggedin"))
        && request.method() == Method::GET
        && let Some(context) = &state.context
    {
        let (authenticated, claims) = context.user_identity(request.headers());
        let body = if path.eq_ignore_ascii_case("/api/userinfo") {
            json!(
                claims
                    .into_iter()
                    .map(|(kind, value)| json!({"type":kind,"value":value}))
                    .collect::<Vec<_>>()
            )
        } else {
            json!(authenticated)
        };
        let mut response = crate::http_format::json(StatusCode::OK, body, request.headers());
        response.headers_mut().insert(
            "X-Correlation-ID",
            crate::http::correlation_id(request.headers()),
        );
        return Ok(response);
    }
    if path.eq_ignore_ascii_case("/api/news/admin/preview")
        && state.context.is_some()
        && request.method() == Method::POST
    {
        let correlation = crate::http::correlation_id(request.headers());
        let mut response = admin_write(state, request, false, None).await;
        response
            .headers_mut()
            .insert("X-Correlation-ID", correlation);
        return Ok(response);
    }
    if path.eq_ignore_ascii_case("/api/news/admin/posts")
        && state.context.is_some()
        && request.method() == Method::POST
    {
        let correlation = crate::http::correlation_id(request.headers());
        let mut response = admin_write(state, request, true, None).await;
        response
            .headers_mut()
            .insert("X-Correlation-ID", correlation);
        return Ok(response);
    }
    if segments.len() == 7
        && segments[1].eq_ignore_ascii_case("api")
        && segments[2].eq_ignore_ascii_case("news")
        && segments[3].eq_ignore_ascii_case("admin")
        && segments[4].eq_ignore_ascii_case("posts")
        && !segments[5].is_empty()
        && (segments[6].eq_ignore_ascii_case("publish")
            || segments[6].eq_ignore_ascii_case("unpublish"))
        && state.context.is_some()
        && request.method() == Method::POST
    {
        let publish = segments[6].eq_ignore_ascii_case("publish");
        let slug = percent_encoding::percent_decode_str(segments[5])
            .decode_utf8_lossy()
            .into_owned();
        let correlation = crate::http::correlation_id(request.headers());
        let mut response = publication_transition(state, request, &slug, publish).await;
        response
            .headers_mut()
            .insert("X-Correlation-ID", correlation);
        return Ok(response);
    }
    let admin_read = (segments.len() == 5 || segments.len() == 6 && !segments[5].is_empty())
        && segments[1].eq_ignore_ascii_case("api")
        && segments[2].eq_ignore_ascii_case("news")
        && segments[3].eq_ignore_ascii_case("admin")
        && segments[4].eq_ignore_ascii_case("posts")
        && state.context.is_some();
    if admin_read && segments.len() == 6 && request.method() == Method::DELETE {
        let slug = percent_encoding::percent_decode_str(segments[5])
            .decode_utf8_lossy()
            .into_owned();
        let correlation = crate::http::correlation_id(request.headers());
        let mut response = admin_delete(state, request, &slug).await;
        response
            .headers_mut()
            .insert("X-Correlation-ID", correlation);
        return Ok(response);
    }
    if admin_read && segments.len() == 6 && request.method() == Method::PUT {
        let slug = percent_encoding::percent_decode_str(segments[5])
            .decode_utf8_lossy()
            .into_owned();
        let correlation = crate::http::correlation_id(request.headers());
        let mut response = admin_write(state, request, true, Some(slug)).await;
        response
            .headers_mut()
            .insert("X-Correlation-ID", correlation);
        return Ok(response);
    }
    if admin_read && request.method() == Method::GET {
        let slug = segments.get(5).map(|s| {
            percent_encoding::percent_decode_str(s)
                .decode_utf8_lossy()
                .into_owned()
        });
        let correlation = crate::http::correlation_id(request.headers());
        let mut response =
            admin_read_response(state, request.uri(), request.headers(), slug.as_deref()).await;
        response
            .headers_mut()
            .insert("X-Correlation-ID", correlation);
        return Ok(response);
    }
    let reaction_route = segments.len() == 6
        && segments[1].eq_ignore_ascii_case("api")
        && segments[2].eq_ignore_ascii_case("news")
        && segments[4].eq_ignore_ascii_case("reactions")
        && !segments[3].is_empty()
        && !segments[5].is_empty()
        && state.context.is_some();
    if reaction_route {
        let slug = percent_encoding::percent_decode_str(segments[3])
            .decode_utf8_lossy()
            .into_owned();
        let kind = percent_encoding::percent_decode_str(segments[5])
            .decode_utf8_lossy()
            .into_owned();
        let correlation = crate::http::correlation_id(request.headers());
        let mut response = if request.method() == Method::PUT || request.method() == Method::DELETE
        {
            let on = request.method() == Method::PUT;
            put_reaction(state, request, &slug, &kind, on).await
        } else {
            empty(StatusCode::NOT_FOUND)
        };
        response
            .headers_mut()
            .insert("X-Correlation-ID", correlation);
        return Ok(response);
    }
    let context = path.eq_ignore_ascii_case("/api/news/context") && state.context.is_some();
    let rss = path.eq_ignore_ascii_case("/news/rss.xml");
    let slug = path
        .get(..10)
        .filter(|prefix| prefix.eq_ignore_ascii_case("/api/news/"))
        .and_then(|_| path.get(10..))
        .filter(|s| !s.is_empty() && !s.contains('/') && !s.eq_ignore_ascii_case("context"))
        .map(|s| {
            percent_encoding::percent_decode_str(s)
                .decode_utf8_lossy()
                .into_owned()
        });
    if !rss && !path.eq_ignore_ascii_case("/api/news") && slug.is_none() && !context {
        return Err(Box::new(request));
    }
    let correlation = crate::http::correlation_id(request.headers());
    let mut response = if request.method() != Method::GET {
        empty(StatusCode::NOT_FOUND)
    } else {
        if context {
            state
                .context
                .as_ref()
                .unwrap()
                .response(request.headers())
                .unwrap_or_else(|_| empty(StatusCode::INTERNAL_SERVER_ERROR))
        } else if let Some(slug) = slug {
            detail(state, &slug, request.headers()).await
        } else {
            read(state, request.uri(), request.headers(), rss).await
        }
    };
    response
        .headers_mut()
        .insert("X-Correlation-ID", correlation);
    Ok(response)
}
fn empty(status: StatusCode) -> Response {
    Response::builder()
        .status(status)
        .body(Body::empty())
        .unwrap()
}
async fn web_logout(state: &NewsState, request: Request) -> Response {
    let (parts, body) = request.into_parts();
    let context = state.context.as_ref().unwrap();
    let header_token = parts
        .headers
        .contains_key("RequestVerificationToken")
        .then(|| {
            parts
                .headers
                .get_all("RequestVerificationToken")
                .iter()
                .filter_map(|v| v.to_str().ok())
                .collect::<Vec<_>>()
                .join(",")
        });
    if header_token
        .as_ref()
        .is_some_and(|token| !context.validate(&parts.headers, token))
    {
        return empty(StatusCode::BAD_REQUEST);
    }
    let form_type = parts
        .headers
        .get(header::CONTENT_TYPE)
        .and_then(|v| v.to_str().ok())
        .and_then(|v| v.split(';').next())
        .unwrap_or("")
        .trim();
    let form = if form_type.eq_ignore_ascii_case("application/x-www-form-urlencoded")
        || form_type.eq_ignore_ascii_case("multipart/form-data")
    {
        match reaction_form(&parts.headers, body).await {
            Ok(form) => form,
            Err(_) => return empty(StatusCode::BAD_REQUEST),
        }
    } else {
        Vec::new()
    };
    if header_token.is_none() {
        let token = form
            .iter()
            .filter(|(key, _)| key.eq_ignore_ascii_case("__RequestVerificationToken"))
            .map(|(_, value)| value.as_str())
            .collect::<Vec<_>>()
            .join(",");
        if !context.validate(&parts.headers, &token) {
            return empty(StatusCode::BAD_REQUEST);
        }
    }
    let query: Vec<_> = url::form_urlencoded::parse(parts.uri.query().unwrap_or("").as_bytes())
        .into_owned()
        .collect();
    let target = form
        .iter()
        .chain(query.iter())
        .find(|(key, _)| key.eq_ignore_ascii_case("returnUrl"))
        .map(|(_, value)| value.as_str())
        .unwrap_or("/");
    let target = target
        .strip_prefix('~')
        .filter(|_| target.starts_with("~/"))
        .unwrap_or(target);
    let local = target.starts_with('/')
        && !target.starts_with("//")
        && !target.starts_with("/\\")
        && !target.chars().any(char::is_control);
    let mut response = empty(StatusCode::FOUND);
    let headers = response.headers_mut();
    headers.insert(
        header::LOCATION,
        if local { target } else { "/" }
            .parse()
            .unwrap_or_else(|_| "/".parse().unwrap()),
    );
    headers.insert(header::SET_COOKIE, ".AspNetCore.Cookies=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/; secure; samesite=lax; httponly".parse().unwrap());
    headers.insert(header::CACHE_CONTROL, "no-store, no-cache".parse().unwrap());
    headers.insert(header::PRAGMA, "no-cache".parse().unwrap());
    headers.insert(
        header::EXPIRES,
        "Thu, 01 Jan 1970 00:00:00 GMT".parse().unwrap(),
    );
    response
}
async fn read(
    state: &NewsState,
    uri: &axum::http::Uri,
    headers: &HeaderMap,
    rss: bool,
) -> Response {
    let mut errors = Map::new();
    let (skip, take) = if rss {
        (0, 20)
    } else {
        let pairs: Vec<_> =
            url::form_urlencoded::parse(uri.query().unwrap_or("").as_bytes()).collect();
        let mut bind = |name: &str, default: i32| {
            let values: Vec<_> = pairs
                .iter()
                .filter(|(k, _)| k.eq_ignore_ascii_case(name))
                .map(|(_, v)| v.as_ref())
                .collect();
            let Some(first) = values.first() else {
                return default;
            };
            if let Ok(value) = first.trim().parse::<i32>() {
                return value;
            }
            let attempted = values.join(",");
            let message = if first.trim().is_empty() {
                format!("The value '{attempted}' is invalid.")
            } else {
                format!("The value '{attempted}' is not valid.")
            };
            errors.insert(name.into(), json!([message]));
            default
        };
        (
            i64::from(bind("skip", 0).max(0)),
            i64::from(bind("take", 10).clamp(1, 50)),
        )
    };
    if !errors.is_empty() {
        return crate::http_format::encoded(StatusCode::BAD_REQUEST,json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":errors,"traceId":Uuid::new_v4().simple().to_string()}).to_string(),"application/problem+json",headers);
    }
    let visitor = visitor(headers);
    let posts = match state.posts(skip, take, visitor.as_deref()).await {
        Ok(v) => v,
        Err(_) => return empty(StatusCode::INTERNAL_SERVER_ERROR),
    };
    if !rss {
        return crate::http_format::json(StatusCode::OK, json!(posts), headers);
    }
    Response::builder()
        .status(StatusCode::OK)
        .header(header::CONTENT_TYPE, "application/rss+xml; charset=utf-8")
        .body(Body::from(feed(&state.public_base, &posts)))
        .unwrap()
}
fn reaction_problem(status: StatusCode, headers: &HeaderMap) -> Response {
    let (title, section) = if status == StatusCode::BAD_REQUEST {
        ("Bad Request", "1")
    } else {
        ("Not Found", "5")
    };
    crate::http_format::encoded(status,json!({"type":format!("https://tools.ietf.org/html/rfc9110#section-15.5.{section}"),"title":title,"status":status.as_u16(),"traceId":Uuid::new_v4().simple().to_string()}).to_string(),"application/problem+json",headers)
}
async fn put_reaction(
    state: &NewsState,
    request: Request,
    slug: &str,
    kind: &str,
    on: bool,
) -> Response {
    use crate::os_rng::OsRng;
    let peer = request
        .extensions()
        .get::<axum::extract::ConnectInfo<SocketAddr>>()
        .map(|p| p.0.ip().to_string())
        .unwrap_or_else(|| "unknown".into());
    let (parts, body) = request.into_parts();
    let headers = &parts.headers;
    let header_values: Vec<_> = headers
        .get_all("RequestVerificationToken")
        .iter()
        .filter_map(|v| v.to_str().ok())
        .collect();
    let header_token = (!header_values.is_empty()).then(|| header_values.join(","));
    let context = state.context.as_ref().unwrap();
    if header_token
        .as_ref()
        .is_some_and(|token| !context.validate(headers, token))
    {
        return reaction_problem(StatusCode::BAD_REQUEST, headers);
    }
    let media = headers
        .get(header::CONTENT_TYPE)
        .and_then(|v| v.to_str().ok())
        .unwrap_or("")
        .split(';')
        .next()
        .unwrap_or("")
        .trim();
    let has_form = media.eq_ignore_ascii_case("application/x-www-form-urlencoded")
        || media.eq_ignore_ascii_case("multipart/form-data");
    // Route parameters still cause MVC's form value provider to read a form after
    // a valid header has satisfied antiforgery. Preserve that validation stage.
    let fields = if has_form {
        match reaction_form(headers, body).await {
            Ok(fields) => fields,
            Err(message) => {
                if header_token.is_none() {
                    return reaction_problem(StatusCode::BAD_REQUEST, headers);
                }
                return crate::http_format::encoded(StatusCode::BAD_REQUEST,json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{"": [format!("Failed to read the request form. {message}")]},"traceId":Uuid::new_v4().simple().to_string()}).to_string(),"application/problem+json",headers);
            }
        }
    } else {
        Vec::new()
    };
    let has_header = header_token.is_some();
    let token = header_token.unwrap_or_else(|| {
        fields
            .iter()
            .filter(|(k, _)| k.eq_ignore_ascii_case("__RequestVerificationToken"))
            .map(|(_, v)| v.as_str())
            .collect::<Vec<_>>()
            .join(",")
    });
    if !has_header && !context.validate(headers, &token) {
        return reaction_problem(StatusCode::BAD_REQUEST, headers);
    }
    let forwarded = headers
        .get_all("X-Forwarded-For")
        .iter()
        .filter_map(|v| v.to_str().ok())
        .collect::<Vec<_>>()
        .join(",");
    let ip = forwarded
        .split(',')
        .map(str::trim)
        .rfind(|s| !s.is_empty())
        .unwrap_or(&peer)
        .to_owned();
    let now = Instant::now();
    let allowed = {
        let mut windows = state.reaction_windows.lock().unwrap();
        if windows.len() > 10_000 {
            windows.retain(|_, (start, _)| now.duration_since(*start) < Duration::from_secs(60));
        }
        let window = windows.entry(ip).or_insert((now, 0));
        if now.duration_since(window.0) >= Duration::from_secs(60) {
            *window = (now, 0)
        }
        window.1 = window.1.saturating_add(1);
        window.1 <= 30
    };
    if !allowed {
        return crate::http_format::json(
            StatusCode::TOO_MANY_REQUESTS,
            json!({"errors":"Too many reactions, try again in a minute"}),
            headers,
        );
    }
    let existing = visitor(headers);
    let fresh = existing.is_none();
    let visitor = match existing {
        Some(v) => v,
        None => {
            let mut random = [0u8; 16];
            if OsRng.try_fill_bytes(&mut random).is_err() {
                return empty(StatusCode::INTERNAL_SERVER_ERROR);
            }
            random
                .iter()
                .map(|b| format!("{b:02x}"))
                .collect::<String>()
        }
    };
    let mut response = match reaction_write(state, slug, kind, &visitor, headers, on).await {
        Ok(response) => response,
        Err(_) => empty(StatusCode::INTERNAL_SERVER_ERROR),
    };
    if fresh {
        response.headers_mut().append(header::SET_COOKIE,format!("passi_news_visitor={visitor}; max-age=31536000; path=/; secure; samesite=lax; httponly").parse().unwrap());
    }
    response
}
async fn reaction_form(
    headers: &HeaderMap,
    body: Body,
) -> Result<Vec<(String, String)>, &'static str> {
    use axum::extract::{DefaultBodyLimit, FromRequest, Multipart};
    let content_type = headers
        .get(header::CONTENT_TYPE)
        .and_then(|v| v.to_str().ok())
        .unwrap_or("");
    if content_type
        .split(';')
        .next()
        .is_some_and(|s| s.trim().eq_ignore_ascii_case("multipart/form-data"))
    {
        let parsed = mailparse::parse_content_type(content_type);
        let boundary = parsed
            .params
            .get("boundary")
            .filter(|v| !v.is_empty())
            .ok_or("Missing content-type boundary.")?;
        if boundary.encode_utf16().count() > 128 {
            return Err("Multipart boundary length limit 128 exceeded.");
        }
        let mut request = Request::new(body);
        *request.headers_mut() = headers.clone();
        DefaultBodyLimit::max(30_000_000).apply(&mut request);
        let mut multipart = Multipart::from_request(request, &())
            .await
            .map_err(|_| "Invalid multipart form.")?;
        let mut fields = Vec::new();
        let mut count = 0;
        while let Some(field) = multipart
            .next_field()
            .await
            .map_err(|_| "Invalid multipart form.")?
        {
            count += 1;
            if count > 1024 {
                return Err("Form value count limit 1024 exceeded.");
            }
            let disposition = field
                .headers()
                .get(header::CONTENT_DISPOSITION)
                .and_then(|v| v.to_str().ok())
                .map(mailparse::parse_content_disposition)
                .ok_or("Invalid multipart form.")?;
            if disposition.disposition != mailparse::DispositionType::FormData {
                continue;
            }
            if ["filename", "filename*"]
                .iter()
                .any(|k| disposition.params.get(*k).is_some_and(|v| !v.is_empty()))
            {
                continue;
            }
            let name = disposition
                .params
                .get("name")
                .cloned()
                .ok_or("Invalid multipart form.")?;
            let value = field.text().await.map_err(|_| "Invalid multipart form.")?;
            fields.push((name, value));
        }
        Ok(fields)
    } else {
        let bytes = axum::body::to_bytes(body, 30_000_000)
            .await
            .map_err(|_| "Invalid form body.")?;
        let fields: Vec<_> = url::form_urlencoded::parse(&bytes)
            .map(|(k, v)| (k.into_owned(), v.into_owned()))
            .collect();
        if fields.len() > 1024 {
            return Err("Form value count limit 1024 exceeded.");
        }
        if fields
            .iter()
            .any(|(k, v)| k.len() > 2048 || v.len() > 4_194_304)
        {
            return Err("Form field length limit exceeded.");
        }
        Ok(fields)
    }
}
async fn reaction_write(
    state: &NewsState,
    slug: &str,
    kind: &str,
    visitor: &str,
    headers: &HeaderMap,
    on: bool,
) -> Result<Response, tokio_postgres::Error> {
    let allowed = ["like", "love", "celebrate", "rocket", "eyes"];
    if !allowed.contains(&kind) {
        return Ok(crate::http_format::json(
            StatusCode::BAD_REQUEST,
            json!({"errors":format!("Unknown reaction '{kind}'")}),
            headers,
        ));
    }
    let Some(post) = state
        .database
        .query_opt(
            "SELECT \"Id\" FROM \"NewsPosts\" WHERE \"Slug\"=$1 AND \"PublishedAt\" IS NOT NULL",
            &[&slug],
        )
        .await?
    else {
        return Ok(reaction_problem(StatusCode::NOT_FOUND, headers));
    };
    let id: Uuid = post.get(0);
    if on {
        let now = Utc::now();
        state.database.execute("INSERT INTO \"NewsReactions\" (\"PostId\",\"VisitorId\",\"Reaction\",\"CreatedAt\") VALUES ($1,$2,$3,$4) ON CONFLICT (\"PostId\",\"VisitorId\",\"Reaction\") DO NOTHING",&[&id,&visitor,&kind,&now]).await?;
    } else {
        state.database.execute("DELETE FROM \"NewsReactions\" WHERE \"PostId\"=$1 AND \"VisitorId\"=$2 AND \"Reaction\"=$3", &[&id,&visitor,&kind]).await?;
    }
    let rows = state
        .database
        .query(
            "SELECT \"VisitorId\",\"Reaction\" FROM \"NewsReactions\" WHERE \"PostId\"=$1",
            &[&id],
        )
        .await?;
    let counts: Map<String, Value> = allowed
        .iter()
        .map(|kind| {
            (
                kind.to_string(),
                json!(
                    rows.iter()
                        .filter(|r| r.get::<_, String>(1) == *kind)
                        .count()
                ),
            )
        })
        .collect();
    let mine: Vec<String> = rows
        .iter()
        .filter(|r| r.get::<_, String>(0) == visitor)
        .map(|r| r.get(1))
        .collect();
    Ok(crate::http_format::json(
        StatusCode::OK,
        json!({"counts":counts,"mine":mine}),
        headers,
    ))
}
fn visitor(headers: &HeaderMap) -> Option<String> {
    headers
        .get_all(header::COOKIE)
        .iter()
        .filter_map(|v| v.to_str().ok())
        .flat_map(|v| v.split(';'))
        .filter_map(|v| v.trim().split_once('='))
        .rfind(|(k, _)| k.eq_ignore_ascii_case("passi_news_visitor"))
        .map(|(_, v)| v.trim_matches('"'))
        .filter(|v| hex32(v))
        .map(str::to_owned)
}
fn feed(base: &str, posts: &[Value]) -> String {
    let newline = if cfg!(windows) { "\r\n" } else { "\n" };
    let escape = |s: &str| {
        s.replace('&', "&amp;")
            .replace('<', "&lt;")
            .replace('>', "&gt;")
            .replace("\r\n", "\n")
            .replace('\r', "\n")
            .replace('\n', newline)
    };
    let mut lines=vec!["<rss version=\"2.0\">".into(),"  <channel>".into(),"    <title>Passi News</title>".into(),format!("    <link>{}/news</link>",escape(base)),"    <description>Updates and releases from Passi, passwordless login approved on your phone.</description>".into()];
    for p in posts {
        let url = escape(&format!("{base}/news/{}", p["slug"].as_str().unwrap()));
        let date = DateTime::parse_from_rfc3339(p["publishedAt"].as_str().unwrap())
            .unwrap()
            .format("%a, %d %b %Y %H:%M:%S GMT");
        lines.extend([
            "    <item>".into(),
            format!(
                "      <title>{}</title>",
                escape(p["title"].as_str().unwrap())
            ),
            format!("      <link>{url}</link>"),
            format!("      <guid isPermaLink=\"true\">{url}</guid>"),
            format!("      <pubDate>{date}</pubDate>"),
            format!(
                "      <description>{}</description>",
                escape(p["summary"].as_str().unwrap())
            ),
            "    </item>".into(),
        ]);
    }
    lines.extend(["  </channel>".into(), "</rss>".into()]);
    format!(
        "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n{}",
        lines.join(newline)
    )
}

fn utc_date(value: DateTime<Utc>) -> String {
    let full = value.format("%Y-%m-%dT%H:%M:%S%.9f").to_string();
    let trimmed = full.trim_end_matches('0').trim_end_matches('.');
    format!("{trimmed}Z")
}

// Body binding precedes the controller's AsAdmin check; antiforgery precedes both.
async fn admin_write(
    state: &NewsState,
    request: Request,
    create: bool,
    update_slug: Option<String>,
) -> Response {
    let (parts, body) = request.into_parts();
    let headers = &parts.headers;
    let context = state.context.as_ref().unwrap();
    let identity = context.admin_identity(headers);
    let values: Vec<_> = headers
        .get_all("RequestVerificationToken")
        .iter()
        .filter_map(|v| v.to_str().ok())
        .collect();
    let token = (!values.is_empty()).then(|| values.join(","));
    if token
        .as_ref()
        .is_some_and(|token| !context.validate(headers, token))
    {
        return reaction_problem(StatusCode::BAD_REQUEST, headers);
    }
    let media = headers
        .get(header::CONTENT_TYPE)
        .and_then(|v| v.to_str().ok())
        .unwrap_or("")
        .split(';')
        .next()
        .unwrap_or("")
        .trim()
        .to_ascii_lowercase();
    if token.is_none() {
        if media == "application/x-www-form-urlencoded" || media == "multipart/form-data" {
            let fields = match reaction_form(headers, body).await {
                Ok(fields) => fields,
                Err(_) => return reaction_problem(StatusCode::BAD_REQUEST, headers),
            };
            let token = fields
                .iter()
                .filter(|(k, _)| k.eq_ignore_ascii_case("__RequestVerificationToken"))
                .map(|(_, v)| v.as_str())
                .collect::<Vec<_>>()
                .join(",");
            if context.validate(headers, &token) {
                return preview_media_problem(headers);
            }
        }
        return reaction_problem(StatusCode::BAD_REQUEST, headers);
    }
    if media != "application/json"
        && media != "text/json"
        && !(media.starts_with("application/") && media.ends_with("+json"))
    {
        return preview_media_problem(headers);
    }
    let bytes = match axum::body::to_bytes(body, 30_000_000).await {
        Ok(bytes) => bytes,
        Err(_) => return reaction_problem(StatusCode::BAD_REQUEST, headers),
    };
    let fields = if create {
        &["title", "slug", "summary", "bodyMarkdown"][..]
    } else {
        &["bodyMarkdown"][..]
    };
    let target = if create {
        "WebApp.News.NewsPostInput"
    } else {
        "WebApp.Controllers.NewsAdminController+PreviewRequest"
    };
    let values = match admin_bind(&bytes, fields, target) {
        Ok(values) => values,
        Err((field, message)) => return crate::http_format::encoded(StatusCode::BAD_REQUEST,
            json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{field:[message]},"traceId":Uuid::new_v4().simple().to_string()}).to_string(),"application/problem+json",headers),
    };
    if let Some(response) = admin_denial_for(
        &parts.uri,
        headers,
        identity.as_ref().map(|(allowed, _)| *allowed),
    ) {
        return response;
    }
    if let Some(slug) = update_slug {
        return update_post(state, headers, &slug, values).await;
    }
    if create {
        return create_draft(
            state,
            headers,
            values,
            identity.and_then(|(_, email)| email),
        )
        .await;
    }
    crate::http_format::json(
        StatusCode::OK,
        json!({"html":crate::news_markdown::render(values[0].as_deref().unwrap_or(""))}),
        headers,
    )
}
fn preview_media_problem(headers: &HeaderMap) -> Response {
    crate::http_format::encoded(StatusCode::UNSUPPORTED_MEDIA_TYPE,
        json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.16","title":"Unsupported Media Type","status":415,"traceId":Uuid::new_v4().simple().to_string()}).to_string(),"application/problem+json",headers)
}
fn admin_bind(
    bytes: &[u8],
    fields: &[&str],
    target: &str,
) -> Result<Vec<Option<String>>, (String, String)> {
    use serde::de::{DeserializeSeed, IgnoredAny, MapAccess, Visitor};
    struct Input<'a> {
        path: &'a mut String,
        fields: &'a [&'a str],
    }
    impl<'de> DeserializeSeed<'de> for Input<'_> {
        type Value = Option<Vec<Option<String>>>;
        fn deserialize<D: serde::Deserializer<'de>>(
            self,
            deserializer: D,
        ) -> Result<Self::Value, D::Error> {
            deserializer.deserialize_any(self)
        }
    }
    impl<'de> Visitor<'de> for Input<'_> {
        type Value = Option<Vec<Option<String>>>;
        fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
            formatter.write_str("a preview object or null")
        }
        fn visit_unit<E: serde::de::Error>(self) -> Result<Self::Value, E> {
            Ok(None)
        }
        fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
            let mut values = vec![None; self.fields.len()];
            while let Some(key) = map.next_key::<String>()? {
                if let Some(index) = self
                    .fields
                    .iter()
                    .position(|field| key.eq_ignore_ascii_case(field))
                {
                    *self.path = format!("$.{key}");
                    values[index] = map.next_value::<Option<String>>()?;
                    *self.path = "$".into();
                } else {
                    map.next_value::<IgnoredAny>()?;
                }
            }
            Ok(Some(values))
        }
    }
    let missing = || {
        (
            String::new(),
            "A non-empty request body is required.".to_owned(),
        )
    };
    if bytes.is_empty() {
        return Err(missing());
    }
    // The .NET object converter rejects StartArray immediately; serde's visitor cleanup
    // can consume an empty array's closing bracket before attaching the error position.
    if let Some(offset) = bytes.iter().position(|byte| !byte.is_ascii_whitespace())
        && bytes[offset] == b'['
    {
        let line = bytes[..offset]
            .iter()
            .filter(|byte| **byte == b'\n')
            .count();
        let line_start = bytes[..offset]
            .iter()
            .rposition(|byte| *byte == b'\n')
            .map_or(0, |index| index + 1);
        return Err((
            "$".into(),
            format!(
                "The JSON value could not be converted to {target}. Path: $ | LineNumber: {line} | BytePositionInLine: {}.",
                offset + 1 - line_start
            ),
        ));
    }
    let mut path = "$".to_owned();
    let mut decoder = serde_json::Deserializer::from_slice(bytes);
    let result = Input {
        path: &mut path,
        fields,
    }
    .deserialize(&mut decoder)
    .and_then(|v| {
        decoder.end()?;
        Ok(v)
    });
    match result {
        Ok(Some(values)) => Ok(values),
        Ok(None) => Err(missing()),
        Err(error) => {
            let message = if error.is_data() {
                let target = if path == "$" { target } else { "System.String" };
                format!("The JSON value could not be converted to {target}.")
            } else if error.is_eof() && error.to_string().starts_with("EOF while parsing an object")
            {
                "Expected depth to be zero at the end of the JSON payload. There is an open JSON object or array that should be closed.".into()
            } else {
                // Other malformed JSON diagnostics remain outside the characterized binding slice.
                "Invalid JSON payload.".into()
            };
            let line_start = bytes
                .iter()
                .enumerate()
                .filter(|(_, byte)| **byte == b'\n')
                .take(error.line().saturating_sub(1))
                .last()
                .map_or(0, |(offset, _)| offset + 1);
            let mut column = error.column();
            // String conversion peeks at structural tokens without consuming them in
            // serde; Utf8JsonReader reports the position after StartArray/StartObject.
            if error.is_data() && matches!(bytes.get(line_start + column), Some(b'[' | b'{')) {
                column += 1;
            }
            let message = format!(
                "{message} Path: {path} | LineNumber: {} | BytePositionInLine: {}.",
                error.line().saturating_sub(1),
                column
            );
            Err((path, message))
        }
    }
}

async fn create_draft(
    state: &NewsState,
    headers: &HeaderMap,
    values: Vec<Option<String>>,
    author: Option<String>,
) -> Response {
    let title = values[0].as_deref().unwrap_or("").trim();
    let summary = values[2].as_deref().unwrap_or("").trim();
    let body = values[3].as_deref().unwrap_or("");
    let error = if title.is_empty() {
        Some("Title is required")
    } else if title.encode_utf16().count() > 200 {
        Some("Title must be at most 200 characters")
    } else if summary.encode_utf16().count() > 500 {
        Some("Summary must be at most 500 characters")
    } else if body.encode_utf16().count() > 100_000 {
        Some("Body must be at most 100000 characters")
    } else {
        None
    };
    if let Some(error) = error {
        return draft_error(headers, error);
    }
    let explicit = values[1].as_deref().unwrap_or("").trim();
    let mut slug;
    if explicit.is_empty() {
        let base = draft_slug(title);
        slug = base.clone();
        let mut suffix = 2_u64;
        loop {
            match state
                .database
                .query_one(
                    "SELECT EXISTS(SELECT 1 FROM \"NewsPosts\" WHERE \"Slug\"=$1)",
                    &[&slug],
                )
                .await
            {
                Ok(row) if row.get::<_, bool>(0) => {
                    slug = format!("{base}-{suffix}");
                    suffix += 1;
                }
                Ok(_) => break,
                Err(_) => return empty(StatusCode::INTERNAL_SERVER_ERROR),
            }
        }
    } else {
        if explicit.encode_utf16().count() > 80
            || explicit.split('-').any(|part| {
                part.is_empty()
                    || !part
                        .bytes()
                        .all(|c| c.is_ascii_lowercase() || c.is_ascii_digit())
            })
        {
            return draft_error(
                headers,
                "Slug must be lowercase letters, digits and single dashes (max 80 characters)",
            );
        }
        if ["context", "admin", "rss"].contains(&explicit) {
            return draft_error(headers, &format!("Slug '{explicit}' is reserved"));
        }
        match state
            .database
            .query_one(
                "SELECT EXISTS(SELECT 1 FROM \"NewsPosts\" WHERE \"Slug\"=$1)",
                &[&explicit],
            )
            .await
        {
            Ok(row) if row.get::<_, bool>(0) => {
                return draft_error(headers, &format!("Slug '{explicit}' is already used"));
            }
            Ok(_) => {}
            Err(_) => return empty(StatusCode::INTERNAL_SERVER_ERROR),
        }
        slug = explicit.to_owned();
    }
    let id = Uuid::new_v4();
    let now = Utc::now();
    let now = now.with_nanosecond(now.nanosecond() / 100 * 100).unwrap();
    if state.database.execute("INSERT INTO \"NewsPosts\" (\"Id\",\"Slug\",\"Title\",\"Summary\",\"BodyMarkdown\",\"PublishedAt\",\"CreatedAt\",\"UpdatedAt\",\"AuthorEmail\") VALUES ($1,$2,$3,$4,$5,NULL,$6,$6,$7)", &[&id,&slug,&title,&summary,&body,&now,&author]).await.is_err() {
        return empty(StatusCode::INTERNAL_SERVER_ERROR);
    }
    crate::http_format::json(
        StatusCode::OK,
        json!({"id":id,"slug":slug,"title":title,"summary":summary,"bodyMarkdown":body,"publishedAt":null,"createdAt":utc_date(now),"updatedAt":utc_date(now),"authorEmail":author}),
        headers,
    )
}
fn draft_error(headers: &HeaderMap, message: &str) -> Response {
    crate::http_format::json(StatusCode::BAD_REQUEST, json!({"errors":message}), headers)
}
fn draft_slug(title: &str) -> String {
    let mut slug = String::new();
    for character in title.trim().chars() {
        // Invariant lowercasing is a simple per-character mapping, not locale-sensitive folding.
        let mut lower = character.to_lowercase();
        let first = lower.next().unwrap();
        let c = if lower.next().is_none() {
            first
        } else {
            character
        };
        if c.is_ascii_lowercase() || c.is_ascii_digit() {
            slug.push(c);
        } else if !slug.is_empty() && !slug.ends_with('-') {
            slug.push('-');
        }
    }
    slug = slug.trim_matches('-').to_owned();
    if slug.len() > 76 {
        slug.truncate(76);
        slug = slug.trim_matches('-').to_owned();
    }
    if slug.is_empty() {
        "post".to_owned()
    } else if ["context", "admin", "rss"].contains(&slug.as_str()) {
        format!("post-{slug}")
    } else {
        slug
    }
}

async fn update_post(
    state: &NewsState,
    headers: &HeaderMap,
    current_slug: &str,
    values: Vec<Option<String>>,
) -> Response {
    let title = values[0].as_deref().unwrap_or("").trim();
    let summary = values[2].as_deref().unwrap_or("").trim();
    let body = values[3].as_deref().unwrap_or("");
    let error = if title.is_empty() {
        Some("Title is required")
    } else if title.encode_utf16().count() > 200 {
        Some("Title must be at most 200 characters")
    } else if summary.encode_utf16().count() > 500 {
        Some("Summary must be at most 500 characters")
    } else if body.encode_utf16().count() > 100_000 {
        Some("Body must be at most 100000 characters")
    } else {
        None
    };
    if let Some(error) = error {
        return draft_error(headers, error);
    }
    // Match tracked EF semantics: validate input, load the target, then validate a changed slug.
    let row=match state.database.query_opt("SELECT \"Id\",\"Slug\",\"CreatedAt\",\"PublishedAt\",\"AuthorEmail\",\"Title\",\"Summary\",\"BodyMarkdown\" FROM \"NewsPosts\" WHERE \"Slug\"=$1 LIMIT 1",&[&current_slug]).await {
        Ok(Some(row))=>row,
        Ok(None)=>return crate::http_format::json(StatusCode::NOT_FOUND,json!({"errors":format!("News post '{current_slug}' not found")}),headers),
        Err(_)=>return empty(StatusCode::INTERNAL_SERVER_ERROR),
    };
    let original_slug: String = row.get(1);
    let requested = values[1].as_deref().unwrap_or("").trim();
    let slug = if requested.is_empty() {
        original_slug.as_str()
    } else {
        requested
    };
    if slug != original_slug {
        if slug.encode_utf16().count() > 80
            || slug.split('-').any(|part| {
                part.is_empty()
                    || !part
                        .bytes()
                        .all(|c| c.is_ascii_lowercase() || c.is_ascii_digit())
            })
        {
            return draft_error(
                headers,
                "Slug must be lowercase letters, digits and single dashes (max 80 characters)",
            );
        }
        if ["context", "admin", "rss"].contains(&slug) {
            return draft_error(headers, &format!("Slug '{slug}' is reserved"));
        }
        match state
            .database
            .query_one(
                "SELECT EXISTS(SELECT 1 FROM \"NewsPosts\" WHERE \"Slug\"=$1)",
                &[&slug],
            )
            .await
        {
            Ok(row) if row.get::<_, bool>(0) => {
                return draft_error(headers, &format!("Slug '{slug}' is already used"));
            }
            Ok(_) => {}
            Err(_) => return empty(StatusCode::INTERNAL_SERVER_ERROR),
        }
    }
    let id: Uuid = row.get(0);
    let now = Utc::now();
    let now = now.with_nanosecond(now.nanosecond() / 100 * 100).unwrap();
    // EF writes only properties changed from the loaded entity. Do not overwrite an
    // overlapping writer's changes to fields this request left unchanged.
    let original_title: String = row.get(5);
    let original_summary: Option<String> = row.get(6);
    let original_body: String = row.get(7);
    let mut assignments = vec!["\"UpdatedAt\"=$1".to_owned()];
    let mut parameters: Vec<&(dyn tokio_postgres::types::ToSql + Sync)> = vec![&now, &id];
    for (column, changed, value) in [
        ("Slug", slug != original_slug, &slug),
        ("Title", title != original_title, &title),
        (
            "Summary",
            Some(summary) != original_summary.as_deref(),
            &summary,
        ),
        ("BodyMarkdown", body != original_body, &body),
    ] {
        if changed {
            parameters.push(value);
            assignments.push(format!("\"{column}\"=${}", parameters.len()));
        }
    }
    let query = format!(
        "UPDATE \"NewsPosts\" SET {} WHERE \"Id\"=$2",
        assignments.join(",")
    );
    match state.database.execute(&query, &parameters).await {
        Ok(1) => {}
        _ => return empty(StatusCode::INTERNAL_SERVER_ERROR),
    }
    crate::http_format::json(
        StatusCode::OK,
        json!({"id":id,"slug":slug,"title":title,"summary":summary,"bodyMarkdown":body,"publishedAt":row.get::<_,Option<DateTime<Utc>>>(3).map(utc_date),"createdAt":utc_date(row.get(2)),"updatedAt":utc_date(now),"authorEmail":row.get::<_,Option<String>>(4)}),
        headers,
    )
}

#[derive(Clone)]
struct BffUnhandledError;

fn bff_transcoding_failure() -> Response {
    let mut response = empty(StatusCode::INTERNAL_SERVER_ERROR);
    // The selected MVC host clears headers for unhandled decoder exceptions.
    response.extensions_mut().insert(BffUnhandledError);
    response
}

fn bff_json_diagnostic(bytes: &[u8], at: usize, message: &str) -> String {
    let at = at.min(bytes.len());
    let line = bytes[..at].iter().filter(|b| **b == b'\n').count();
    let column = bytes[..at]
        .iter()
        .rposition(|b| *b == b'\n')
        .map_or(at, |last| at - last - 1);
    format!("{message} Path: $ | LineNumber: {line} | BytePositionInLine: {column}.")
}

fn bff_json_depth_error(bytes: &[u8]) -> Option<String> {
    let mut depth = 0usize;
    let mut quoted = false;
    let mut escaped = false;
    for (at, byte) in bytes.iter().copied().enumerate() {
        if quoted {
            if escaped {
                escaped = false;
            } else if byte == b'\\' {
                escaped = true;
            } else if byte == b'"' {
                quoted = false;
            }
        } else {
            match byte {
                b'"' => quoted = true,
                b'{' | b'[' => {
                    depth += 1;
                    if depth > 32 {
                        let kind = if byte == b'{' { "object" } else { "array" };
                        return Some(bff_json_diagnostic(
                            bytes,
                            at,
                            &format!(
                                "The maximum configured depth of 32 has been exceeded. Cannot read next JSON {kind}."
                            ),
                        ));
                    }
                }
                b'}' | b']' => depth = depth.saturating_sub(1),
                _ => {}
            }
        }
    }
    None
}

fn bff_json_parse_error(bytes: &[u8], error: &serde_json::Error) -> String {
    let text = error.to_string();
    let mut line_start = 0;
    let mut line = 1;
    while line < error.line() {
        match bytes[line_start..].iter().position(|b| *b == b'\n') {
            Some(next) => {
                line_start += next + 1;
                line += 1;
            }
            None => break,
        }
    }
    let column = if error.is_eof() {
        error.column()
    } else {
        error.column().saturating_sub(1)
    };
    let at = (line_start + column).min(bytes.len());
    let byte = bytes.get(at).copied();
    let display = byte
        .map(|b| {
            if (0x20..0x7f).contains(&b) {
                char::from(b).to_string()
            } else {
                format!("0x{b:02X}")
            }
        })
        .unwrap_or_default();
    let message = if bytes
        .iter()
        .all(|b| matches!(b, b' ' | b'\t' | b'\r' | b'\n'))
    {
        "The input does not contain any JSON tokens. Expected the input to start with a valid JSON token, when isFinalBlock is true.".into()
    } else if text.starts_with("trailing comma")
        || (matches!(byte, Some(b'}' | b']'))
            && bytes[..at]
                .iter()
                .rev()
                .find(|b| !matches!(b, b' ' | b'\t' | b'\r' | b'\n'))
                == Some(&b','))
    {
        let kind = if byte == Some(b'}') {
            "object"
        } else {
            "array"
        };
        format!(
            "The JSON {kind} contains a trailing comma at the end which is not supported in this mode. Change the reader options."
        )
    } else if text.starts_with("trailing characters") {
        format!("'{display}' is invalid after a single JSON value. Expected end of data.")
    } else if text.starts_with("invalid escape") {
        format!(
            "'{display}' is an invalid escapable character within a JSON string. The string should be correctly escaped."
        )
    } else if text.starts_with("expected value") {
        format!("'{display}' is an invalid start of a value.")
    } else if text.starts_with("expected `,` or") {
        format!("'{display}' is invalid after a value. Expected either ',', '}}', or ']'.")
    } else if text.starts_with("invalid number")
        && at > 0
        && bytes[at - 1] == b'0'
        && byte.is_some_and(|b| b.is_ascii_digit())
    {
        format!("Invalid leading zero before '{display}'.")
    } else if error.is_eof() && text.starts_with("EOF while parsing an object") {
        "Expected depth to be zero at the end of the JSON payload. There is an open JSON object or array that should be closed.".into()
    } else {
        "Invalid JSON payload.".into()
    };
    bff_json_diagnostic(bytes, at, &message)
}

fn smart_home_bff_route(
    method: &Method,
    path: &str,
) -> Result<(String, bool, usize, bool), StatusCode> {
    let parts: Vec<_> = path.trim_end_matches('/').split('/').collect();
    let write = *method == Method::POST;
    if *method == Method::GET && parts.len() == 3 {
        return Ok((String::new(), false, 4096, false));
    }
    if *method == Method::GET
        && parts.len() == 4
        && (parts[3].eq_ignore_ascii_case("access") || parts[3].eq_ignore_ascii_case("csrf"))
    {
        return Ok((
            "access".to_owned(),
            false,
            4096,
            parts[3].eq_ignore_ascii_case("csrf"),
        ));
    }
    if write && parts.len() == 4 && parts[3].eq_ignore_ascii_case("homes") {
        return Ok(("homes".to_owned(), true, 4096, false));
    }
    if write
        && parts
            .get(3)
            .is_some_and(|s| s.eq_ignore_ascii_case("homes"))
    {
        let Some(home) = parts.get(4).and_then(|s| Uuid::parse_str(s).ok()) else {
            return Err(StatusCode::NOT_FOUND);
        };
        if parts.len() == 6
            && (parts[5].eq_ignore_ascii_case("enrollment")
                || parts[5].eq_ignore_ascii_case("revoke"))
        {
            return Ok((
                format!("homes/{home}/{}", parts[5].to_ascii_lowercase()),
                false,
                4096,
                false,
            ));
        }
        const COMPONENT: &percent_encoding::AsciiSet = &percent_encoding::NON_ALPHANUMERIC
            .remove(b'-')
            .remove(b'.')
            .remove(b'_')
            .remove(b'~');
        if parts.len() == 8
            && parts[5].eq_ignore_ascii_case("devices")
            && (parts[7].eq_ignore_ascii_case("power") || parts[7].eq_ignore_ascii_case("schedule"))
        {
            let Some(device) = bff_route_component(parts[6]) else {
                return Err(StatusCode::BAD_REQUEST);
            };
            let action = parts[7].to_ascii_lowercase();
            let limit = if action == "schedule" {
                64 * 1024
            } else {
                4096
            };
            return Ok((
                format!(
                    "homes/{home}/devices/{}/{action}",
                    percent_encoding::utf8_percent_encode(&device, COMPONENT)
                ),
                true,
                limit,
                false,
            ));
        }
        if parts.len() == 9
            && parts[5].eq_ignore_ascii_case("devices")
            && parts[7].eq_ignore_ascii_case("schedule")
            && parts[8].eq_ignore_ascii_case("resume")
        {
            let Some(device) = bff_route_component(parts[6]) else {
                return Err(StatusCode::BAD_REQUEST);
            };
            return Ok((
                format!(
                    "homes/{home}/devices/{}/schedule/resume",
                    percent_encoding::utf8_percent_encode(&device, COMPONENT)
                ),
                true,
                4096,
                false,
            ));
        }
    }
    Err(StatusCode::NOT_FOUND)
}

struct BffTokenSession {
    access_token: String,
    set_cookies: Vec<axum::http::HeaderValue>,
    refreshed: bool,
}

async fn resolve_bff_token(state: &NewsState, headers: &HeaderMap) -> Option<BffTokenSession> {
    let context = state.context.as_ref()?;
    let ticket = context.saved_auth_ticket(headers)?;
    if crate::web_login::access_token_needs_refresh(&ticket.access_token, Utc::now().timestamp())
        && let Some(login) = state.web_login.as_ref()
        && let Some((access_token, set_cookies)) =
            login.refresh_session(headers, context, &ticket).await
    {
        return Some(BffTokenSession {
            access_token,
            set_cookies,
            refreshed: true,
        });
    }
    Some(BffTokenSession {
        access_token: ticket.access_token,
        set_cookies: Vec::new(),
        refreshed: false,
    })
}

async fn refresh_bff_token_on_401(
    state: &NewsState,
    headers: &HeaderMap,
    session: &mut BffTokenSession,
) -> bool {
    if session.refreshed {
        return false;
    }
    let (Some(context), Some(login)) = (state.context.as_ref(), state.web_login.as_ref()) else {
        return false;
    };
    let Some(ticket) = context.saved_auth_ticket(headers) else {
        return false;
    };
    let Some((access_token, set_cookies)) = login.refresh_session(headers, context, &ticket).await
    else {
        return false;
    };
    session.access_token = access_token;
    session.set_cookies = set_cookies;
    session.refreshed = true;
    true
}

fn attach_set_cookies(response: &mut Response, set_cookies: &[axum::http::HeaderValue]) {
    for value in set_cookies {
        response
            .headers_mut()
            .append(header::SET_COOKIE, value.clone());
    }
}

async fn smart_home_bff_request(state: &NewsState, request: Request) -> Response {
    let write = request.method() == Method::POST;
    let (relative, bind_json, body_limit, csrf_endpoint) =
        match smart_home_bff_route(request.method(), request.uri().path()) {
            Ok(parsed) => parsed,
            Err(status) => return empty(status),
        };
    let (parts, body) = request.into_parts();
    let headers = &parts.headers;
    let context = state.context.as_ref().unwrap();
    let mut token_session = resolve_bff_token(state, headers).await;
    let mut body = Some(body);
    let media = headers
        .get(header::CONTENT_TYPE)
        .and_then(|v| v.to_str().ok())
        .unwrap_or("")
        .split(';')
        .next()
        .unwrap_or("")
        .trim()
        .to_ascii_lowercase();
    if write {
        let tokens: Vec<_> = headers
            .get_all("RequestVerificationToken")
            .iter()
            .filter_map(|v| v.to_str().ok())
            .collect();
        let token = if !tokens.is_empty() {
            Some(tokens.join(","))
        } else if media == "application/x-www-form-urlencoded" || media == "multipart/form-data" {
            match reaction_form(headers, body.take().unwrap()).await {
                Ok(fields) => Some(
                    fields
                        .iter()
                        .filter(|(k, _)| k.eq_ignore_ascii_case("__RequestVerificationToken"))
                        .map(|(_, v)| v.as_str())
                        .collect::<Vec<_>>()
                        .join(","),
                ),
                Err(_) => None,
            }
        } else {
            None
        };
        if !token.is_some_and(|token| context.validate(headers, &token)) {
            return reaction_problem(StatusCode::BAD_REQUEST, headers);
        }
    }
    let payload = if bind_json {
        if media != "application/json"
            && media != "text/json"
            && !(media.starts_with("application/") && media.ends_with("+json"))
        {
            return preview_media_problem(headers);
        }
        let charset = headers
            .get(header::CONTENT_TYPE)
            .and_then(|v| v.to_str().ok())
            .and_then(bff_charset);
        let charset = charset.as_deref().map(|s| {
            s.strip_prefix('"')
                .and_then(|s| s.strip_suffix('"'))
                .unwrap_or(s)
        });
        let utf16 = match charset {
            None | Some("utf-8") => false,
            Some("utf-16" | "unicode") => true,
            _ => return preview_media_problem(headers),
        };
        let bytes = match axum::body::to_bytes(body.take().unwrap(), body_limit).await {
            Ok(bytes) => bytes,
            Err(_) => {
                let mut response = empty(StatusCode::PAYLOAD_TOO_LARGE);
                response.extensions_mut().insert(BffUnhandledError);
                return response;
            }
        };
        let problem = |field: &str, message: String| {
            crate::http_format::encoded(StatusCode::BAD_REQUEST,
            json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{field:[message]},"traceId":Uuid::new_v4().simple().to_string()}).to_string(),"application/problem+json",headers)
        };
        if bytes.is_empty() {
            return problem("", "A non-empty request body is required.".into());
        }
        let decoded;
        let bytes: &[u8] = if utf16 {
            if bytes.len() % 2 != 0 {
                return bff_transcoding_failure();
            }
            let units = bytes
                .as_chunks::<2>()
                .0
                .iter()
                .map(|pair| u16::from_le_bytes([pair[0], pair[1]]));
            decoded = match char::decode_utf16(units).collect::<Result<String, _>>() {
                Ok(text) => text.into_bytes(),
                Err(_) => return bff_transcoding_failure(),
            };
            &decoded
        } else {
            &bytes
        };
        let bytes = bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(bytes);
        let raw: &serde_json::value::RawValue = match serde_json::from_slice(bytes) {
            Ok(raw) => raw,
            Err(error) => return problem("$", bff_json_parse_error(bytes, &error)),
        };
        if let Some(message) = bff_json_depth_error(bytes) {
            return problem("$", message);
        }
        Some(raw.get().to_owned())
    } else {
        None
    };
    let mut response = if let Some(session) = token_session.as_mut() {
        let mut result = state
            .smart_home_bff
            .as_ref()
            .unwrap()
            .send(
                parts.method.clone(),
                &relative,
                &session.access_token,
                payload.as_deref(),
            )
            .await;
        if matches!(result, Ok((StatusCode::UNAUTHORIZED, _)))
            && refresh_bff_token_on_401(state, headers, session).await
        {
            result = state
                .smart_home_bff
                .as_ref()
                .unwrap()
                .send(
                    parts.method,
                    &relative,
                    &session.access_token,
                    payload.as_deref(),
                )
                .await;
        }
        match result {
            Ok((StatusCode::OK, _)) if csrf_endpoint => {
                let mut resp = context
                    .smart_home_response(headers)
                    .unwrap_or_else(|_| empty(StatusCode::INTERNAL_SERVER_ERROR));
                attach_set_cookies(&mut resp, &session.set_cookies);
                return resp;
            }
            Ok((status, bytes)) if !status.is_redirection() => {
                // HttpContent.ReadAsStringAsync, not the legacy RestSharp decoder.
                // The shared corpus currently establishes UTF-8 responses only.
                let text = String::from_utf8_lossy(
                    bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(&bytes),
                )
                .into_owned();
                let mut response = Response::new(Body::from(if status == StatusCode::NO_CONTENT {
                    String::new()
                } else {
                    text
                }));
                *response.status_mut() = status;
                response
                    .headers_mut()
                    .insert(header::CONTENT_TYPE, "application/json".parse().unwrap());
                attach_set_cookies(&mut response, &session.set_cookies);
                response
            }
            _ => {
                let mut response = crate::http_format::json(
                    StatusCode::BAD_GATEWAY,
                    json!({"error":"home_service_unavailable"}),
                    headers,
                );
                attach_set_cookies(&mut response, &session.set_cookies);
                response
            }
        }
    } else {
        admin_denial_for(&parts.uri, headers, None).unwrap()
    };
    response
        .headers_mut()
        .insert(header::CACHE_CONTROL, "no-store".parse().unwrap());
    response
        .headers_mut()
        .insert(header::PRAGMA, "no-cache".parse().unwrap());
    response
}

// JsonElement binding validates JSON without normalizing its lexical representation.
async fn write_oauth_client(
    state: &NewsState,
    request: Request,
    update_id: Option<&str>,
) -> Response {
    let (parts, body) = request.into_parts();
    let headers = &parts.headers;
    let context = state.context.as_ref().unwrap();
    let mut token_session = resolve_bff_token(state, headers).await;
    let values: Vec<_> = headers
        .get_all("RequestVerificationToken")
        .iter()
        .filter_map(|v| v.to_str().ok())
        .collect();
    let token = (!values.is_empty()).then(|| values.join(","));
    if token
        .as_ref()
        .is_some_and(|token| !context.validate(headers, token))
    {
        return reaction_problem(StatusCode::BAD_REQUEST, headers);
    }
    let media = headers
        .get(header::CONTENT_TYPE)
        .and_then(|v| v.to_str().ok())
        .unwrap_or("")
        .split(';')
        .next()
        .unwrap_or("")
        .trim()
        .to_ascii_lowercase();
    if token.is_none() {
        if media == "application/x-www-form-urlencoded" || media == "multipart/form-data" {
            let fields = match reaction_form(headers, body).await {
                Ok(fields) => fields,
                Err(_) => return reaction_problem(StatusCode::BAD_REQUEST, headers),
            };
            let token = fields
                .iter()
                .filter(|(k, _)| k.eq_ignore_ascii_case("__RequestVerificationToken"))
                .map(|(_, v)| v.as_str())
                .collect::<Vec<_>>()
                .join(",");
            if context.validate(headers, &token) {
                return preview_media_problem(headers);
            }
        }
        return reaction_problem(StatusCode::BAD_REQUEST, headers);
    }
    if media != "application/json"
        && media != "text/json"
        && !(media.starts_with("application/") && media.ends_with("+json"))
    {
        return preview_media_problem(headers);
    }
    // MVC's request formatter accepts only UTF-8 and UTF-16LE. Unlike the
    // upstream response decoder, it unquotes charset and never lets a BOM
    // override an explicitly unsupported encoding.
    let charset = headers
        .get(header::CONTENT_TYPE)
        .and_then(|v| v.to_str().ok())
        .and_then(bff_charset);
    let charset = charset.as_deref().map(|value| {
        value
            .strip_prefix('"')
            .and_then(|v| v.strip_suffix('"'))
            .unwrap_or(value)
    });
    let utf16 = match charset {
        None | Some("utf-8") => false,
        Some("utf-16" | "unicode") => true,
        _ => return preview_media_problem(headers),
    };
    let bytes = match axum::body::to_bytes(body, 30_000_000).await {
        Ok(bytes) => bytes,
        Err(_) => return reaction_problem(StatusCode::BAD_REQUEST, headers),
    };
    let problem = |field: &str, message: String| {
        crate::http_format::encoded(StatusCode::BAD_REQUEST,
        json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{field:[message]},"traceId":Uuid::new_v4().simple().to_string()}).to_string(),"application/problem+json",headers)
    };
    if bytes.is_empty() {
        return problem("", "A non-empty request body is required.".into());
    }
    let decoded;
    let bytes: &[u8] = if utf16 {
        if bytes.len() % 2 != 0 {
            return bff_transcoding_failure();
        }
        let units = bytes
            .as_chunks::<2>()
            .0
            .iter()
            .map(|pair| u16::from_le_bytes([pair[0], pair[1]]));
        let text: Result<String, _> = char::decode_utf16(units).collect();
        decoded = match text {
            Ok(text) => text.into_bytes(),
            Err(_) => return bff_transcoding_failure(),
        };
        &decoded
    } else {
        &bytes
    };
    let bytes = bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(bytes);
    let raw: &serde_json::value::RawValue = match serde_json::from_slice(bytes) {
        Ok(raw) => raw,
        Err(error) => return problem("$", bff_json_parse_error(bytes, &error)),
    };
    if let Some(message) = bff_json_depth_error(bytes) {
        return problem("$", message);
    }
    // MVC string binding maps a whitespace-only route value to null. The Update
    // action evaluates EscapeDataString before calling its authorization helper.
    if update_id.is_some_and(|id| id.trim().is_empty()) {
        return empty(StatusCode::INTERNAL_SERVER_ERROR);
    }
    let Some(mut session) = token_session else {
        return admin_denial_for(&parts.uri, headers, None).unwrap();
    };
    const COMPONENT: &percent_encoding::AsciiSet = &percent_encoding::NON_ALPHANUMERIC
        .remove(b'-')
        .remove(b'.')
        .remove(b'_')
        .remove(b'~');
    let (method, path) = match update_id {
        Some(id) => (
            Method::PUT,
            format!("/{}", percent_encoding::utf8_percent_encode(id, COMPONENT)),
        ),
        None => (Method::POST, String::new()),
    };
    let mut resp = state
        .oauth_bff
        .as_ref()
        .unwrap()
        .forward_body(
            &session.access_token,
            headers,
            method.clone(),
            &path,
            Some(raw.get()),
        )
        .await;
    if resp.status() == StatusCode::UNAUTHORIZED
        && refresh_bff_token_on_401(state, headers, &mut session).await
    {
        resp = state
            .oauth_bff
            .as_ref()
            .unwrap()
            .forward_body(
                &session.access_token,
                headers,
                method,
                &path,
                Some(raw.get()),
            )
            .await;
    }
    attach_set_cookies(&mut resp, &session.set_cookies);
    resp
}

async fn bodyless_oauth_client(
    state: &NewsState,
    request: Request,
    client_id: &str,
    deletion: bool,
) -> Response {
    let (parts, body) = request.into_parts();
    let headers = &parts.headers;
    let header_values: Vec<_> = headers
        .get_all("RequestVerificationToken")
        .iter()
        .filter_map(|v| v.to_str().ok())
        .collect();
    let header_token = (!header_values.is_empty()).then(|| header_values.join(","));
    let context = state.context.as_ref().unwrap();
    let mut token_session = resolve_bff_token(state, headers).await;
    if header_token
        .as_ref()
        .is_some_and(|token| !context.validate(headers, token))
    {
        return reaction_problem(StatusCode::BAD_REQUEST, headers);
    }
    let media = headers
        .get(header::CONTENT_TYPE)
        .and_then(|v| v.to_str().ok())
        .unwrap_or("")
        .split(';')
        .next()
        .unwrap_or("")
        .trim();
    let has_form = media.eq_ignore_ascii_case("application/x-www-form-urlencoded")
        || media.eq_ignore_ascii_case("multipart/form-data");
    // Route parameters still cause MVC's form value provider to read a form after
    // a valid header has satisfied antiforgery. Preserve that validation stage.
    let fields = if has_form {
        match reaction_form(headers, body).await {
            Ok(fields) => fields,
            Err(message) => {
                if header_token.is_none() {
                    return reaction_problem(StatusCode::BAD_REQUEST, headers);
                }
                return crate::http_format::encoded(StatusCode::BAD_REQUEST,json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{"": [format!("Failed to read the request form. {message}")]},"traceId":Uuid::new_v4().simple().to_string()}).to_string(),"application/problem+json",headers);
            }
        }
    } else {
        Vec::new()
    };
    let has_header = header_token.is_some();
    let token = header_token.unwrap_or_else(|| {
        fields
            .iter()
            .filter(|(k, _)| k.eq_ignore_ascii_case("__RequestVerificationToken"))
            .map(|(_, v)| v.as_str())
            .collect::<Vec<_>>()
            .join(",")
    });
    if !has_header && !context.validate(headers, &token) {
        return reaction_problem(StatusCode::BAD_REQUEST, headers);
    }
    // MVC maps whitespace-only strings to null; EscapeDataString is evaluated
    // before Forward checks authentication or the saved access token.
    if client_id.trim().is_empty() {
        return empty(StatusCode::INTERNAL_SERVER_ERROR);
    }
    let Some(mut session) = token_session else {
        return admin_denial_for(&parts.uri, headers, None).unwrap();
    };
    const COMPONENT: &percent_encoding::AsciiSet = &percent_encoding::NON_ALPHANUMERIC
        .remove(b'-')
        .remove(b'.')
        .remove(b'_')
        .remove(b'~');
    let escaped = percent_encoding::utf8_percent_encode(client_id, COMPONENT);
    let method = if deletion {
        Method::DELETE
    } else {
        Method::POST
    };
    let path = if deletion {
        format!("/{escaped}")
    } else {
        format!("/{escaped}/secret")
    };
    let mut resp = state
        .oauth_bff
        .as_ref()
        .unwrap()
        .forward(&session.access_token, headers, method.clone(), &path)
        .await;
    if resp.status() == StatusCode::UNAUTHORIZED
        && refresh_bff_token_on_401(state, headers, &mut session).await
    {
        resp = state
            .oauth_bff
            .as_ref()
            .unwrap()
            .forward(&session.access_token, headers, method, &path)
            .await;
    }
    attach_set_cookies(&mut resp, &session.set_cookies);
    resp
}
async fn admin_delete(state: &NewsState, request: Request, slug: &str) -> Response {
    let (parts, body) = request.into_parts();
    let headers = &parts.headers;
    let header_values: Vec<_> = headers
        .get_all("RequestVerificationToken")
        .iter()
        .filter_map(|v| v.to_str().ok())
        .collect();
    let header_token = (!header_values.is_empty()).then(|| header_values.join(","));
    let context = state.context.as_ref().unwrap();
    let identity = context.admin_identity(headers);
    if header_token
        .as_ref()
        .is_some_and(|token| !context.validate(headers, token))
    {
        return reaction_problem(StatusCode::BAD_REQUEST, headers);
    }
    let media = headers
        .get(header::CONTENT_TYPE)
        .and_then(|v| v.to_str().ok())
        .unwrap_or("")
        .split(';')
        .next()
        .unwrap_or("")
        .trim();
    let has_form = media.eq_ignore_ascii_case("application/x-www-form-urlencoded")
        || media.eq_ignore_ascii_case("multipart/form-data");
    // Route parameters still cause MVC's form value provider to read a form after
    // a valid header has satisfied antiforgery. Preserve that validation stage.
    let fields = if has_form {
        match reaction_form(headers, body).await {
            Ok(fields) => fields,
            Err(message) => {
                if header_token.is_none() {
                    return reaction_problem(StatusCode::BAD_REQUEST, headers);
                }
                return crate::http_format::encoded(StatusCode::BAD_REQUEST,json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{"": [format!("Failed to read the request form. {message}")]},"traceId":Uuid::new_v4().simple().to_string()}).to_string(),"application/problem+json",headers);
            }
        }
    } else {
        Vec::new()
    };
    let has_header = header_token.is_some();
    let token = header_token.unwrap_or_else(|| {
        fields
            .iter()
            .filter(|(k, _)| k.eq_ignore_ascii_case("__RequestVerificationToken"))
            .map(|(_, v)| v.as_str())
            .collect::<Vec<_>>()
            .join(",")
    });
    if !has_header && !context.validate(headers, &token) {
        return reaction_problem(StatusCode::BAD_REQUEST, headers);
    }
    if let Some(response) =
        admin_denial_for(&parts.uri, headers, identity.map(|(allowed, _)| allowed))
    {
        return response;
    }
    let id: Uuid = match state
        .database
        .query_opt(
            "SELECT \"Id\" FROM \"NewsPosts\" WHERE \"Slug\"=$1 LIMIT 1",
            &[&slug],
        )
        .await
    {
        Ok(Some(row)) => row.get(0),
        Ok(None) => {
            return crate::http_format::json(
                StatusCode::NOT_FOUND,
                json!({"errors":format!("News post '{slug}' not found")}),
                headers,
            );
        }
        Err(_) => return empty(StatusCode::INTERNAL_SERVER_ERROR),
    };
    // One PostgreSQL statement keeps child and parent removal atomic.
    let removed = state.database.execute("WITH removed_reactions AS (DELETE FROM \"NewsReactions\" WHERE \"PostId\"=$1) DELETE FROM \"NewsPosts\" WHERE \"Id\"=$1", &[&id]).await;
    if !matches!(removed, Ok(1)) {
        return empty(StatusCode::INTERNAL_SERVER_ERROR);
    }
    empty(StatusCode::NO_CONTENT)
}

async fn publication_transition(
    state: &NewsState,
    request: Request,
    slug: &str,
    publish: bool,
) -> Response {
    let (parts, body) = request.into_parts();
    let headers = &parts.headers;
    let header_values: Vec<_> = headers
        .get_all("RequestVerificationToken")
        .iter()
        .filter_map(|v| v.to_str().ok())
        .collect();
    let header_token = (!header_values.is_empty()).then(|| header_values.join(","));
    let context = state.context.as_ref().unwrap();
    let identity = context.admin_identity(headers);
    if header_token
        .as_ref()
        .is_some_and(|token| !context.validate(headers, token))
    {
        return reaction_problem(StatusCode::BAD_REQUEST, headers);
    }
    let media = headers
        .get(header::CONTENT_TYPE)
        .and_then(|v| v.to_str().ok())
        .unwrap_or("")
        .split(';')
        .next()
        .unwrap_or("")
        .trim();
    let has_form = media.eq_ignore_ascii_case("application/x-www-form-urlencoded")
        || media.eq_ignore_ascii_case("multipart/form-data");
    // Route parameters still cause MVC's form value provider to read a form after
    // a valid header has satisfied antiforgery. Preserve that validation stage.
    let fields = if has_form {
        match reaction_form(headers, body).await {
            Ok(fields) => fields,
            Err(message) => {
                if header_token.is_none() {
                    return reaction_problem(StatusCode::BAD_REQUEST, headers);
                }
                return crate::http_format::encoded(StatusCode::BAD_REQUEST,json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{"": [format!("Failed to read the request form. {message}")]},"traceId":Uuid::new_v4().simple().to_string()}).to_string(),"application/problem+json",headers);
            }
        }
    } else {
        Vec::new()
    };
    let has_header = header_token.is_some();
    let token = header_token.unwrap_or_else(|| {
        fields
            .iter()
            .filter(|(k, _)| k.eq_ignore_ascii_case("__RequestVerificationToken"))
            .map(|(_, v)| v.as_str())
            .collect::<Vec<_>>()
            .join(",")
    });
    if !has_header && !context.validate(headers, &token) {
        return reaction_problem(StatusCode::BAD_REQUEST, headers);
    }
    if let Some(response) =
        admin_denial_for(&parts.uri, headers, identity.map(|(allowed, _)| allowed))
    {
        return response;
    }
    let row=match state.database.query_opt("SELECT \"Id\",\"Title\",\"Summary\",\"BodyMarkdown\",\"PublishedAt\",\"CreatedAt\",\"AuthorEmail\" FROM \"NewsPosts\" WHERE \"Slug\"=$1 LIMIT 1",&[&slug]).await {
        Ok(Some(row))=>row,
        Ok(None)=>return crate::http_format::json(StatusCode::NOT_FOUND,json!({"errors":format!("News post '{slug}' not found")}),headers),
        Err(_)=>return empty(StatusCode::INTERNAL_SERVER_ERROR),
    };
    let id: Uuid = row.get(0);
    let original: Option<DateTime<Utc>> = row.get(4);
    let published = if publish {
        original.or_else(|| {
            let now = Utc::now();
            Some(now.with_nanosecond(now.nanosecond() / 100 * 100).unwrap())
        })
    } else {
        None
    };
    // SetPublishedAsync samples publication and update clocks separately.
    let updated = Utc::now();
    let updated = updated
        .with_nanosecond(updated.nanosecond() / 100 * 100)
        .unwrap();
    let result = if published != original {
        state
            .database
            .execute(
                "UPDATE \"NewsPosts\" SET \"PublishedAt\"=$1,\"UpdatedAt\"=$2 WHERE \"Id\"=$3",
                &[&published, &updated, &id],
            )
            .await
    } else {
        state
            .database
            .execute(
                "UPDATE \"NewsPosts\" SET \"UpdatedAt\"=$1 WHERE \"Id\"=$2",
                &[&updated, &id],
            )
            .await
    };
    if !matches!(result, Ok(1)) {
        return empty(StatusCode::INTERNAL_SERVER_ERROR);
    }
    crate::http_format::json(
        StatusCode::OK,
        json!({"id":id,"slug":slug,"title":row.get::<_,String>(1),"summary":row.get::<_,Option<String>>(2),"bodyMarkdown":row.get::<_,String>(3),"publishedAt":published.map(utc_date),"createdAt":utc_date(row.get(5)),"updatedAt":utc_date(updated),"authorEmail":row.get::<_,Option<String>>(6)}),
        headers,
    )
}

#[cfg(test)]
mod production_config_tests {
    use super::{validate_production_base, validate_production_database};

    #[test]
    fn production_database_rejects_synthetic_identity() {
        assert!(
            validate_production_database("postgresql://passi:secret@database:5432/passi").is_ok()
        );
        assert!(
            validate_production_database("postgresql://passi:secret@127.0.0.1:15432/passi").is_ok()
        );
        assert!(
            validate_production_database(
                "postgresql://passi_contract:secret@127.0.0.1:15432/passi_news_contract_x"
            )
            .is_err()
        );
        for invalid in [
            "mysql://passi:secret@database:3306/passi",
            "postgresql://database/passi",
            "postgresql://passi@database:5432/passi",
            "postgresql://passi:secret@database:5432/",
            "postgresql://passi:secret@database:5432/passi?sslmode=disable",
        ] {
            assert!(validate_production_database(invalid).is_err(), "{invalid}");
        }
    }

    #[test]
    fn production_public_url_rejects_synthetic_hosts() {
        assert!(validate_production_base("https://passi.cloud").is_ok());
        assert!(validate_production_base("http://127.0.0.1:5002").is_ok());
        for invalid in [
            "https://passi.example.test",
            "ftp://passi.cloud",
            "https://user:secret@passi.cloud",
            "https://passi.cloud?x=1",
            "https://passi.cloud#fragment",
        ] {
            assert!(validate_production_base(invalid).is_err(), "{invalid}");
        }
    }

    #[test]
    fn smart_home_bff_routes_schedule_and_resume_with_expected_limits() {
        use axum::http::{Method, StatusCode};
        let home = "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee";
        let (rel, bind, limit, csrf) = super::smart_home_bff_route(
            &Method::POST,
            &format!("/api/smarthome/homes/{home}/devices/Plug.Main%3A01/schedule"),
        )
        .unwrap();
        assert_eq!(rel, format!("homes/{home}/devices/Plug.Main%3A01/schedule"));
        assert!(bind);
        assert_eq!(limit, 64 * 1024);
        assert!(!csrf);

        let (rel, bind, limit, csrf) = super::smart_home_bff_route(
            &Method::POST,
            &format!("/api/smarthome/homes/{home}/devices/Plug.Main%3A01/schedule/resume"),
        )
        .unwrap();
        assert_eq!(
            rel,
            format!("homes/{home}/devices/Plug.Main%3A01/schedule/resume")
        );
        assert!(bind);
        assert_eq!(limit, 4096);
        assert!(!csrf);

        assert_eq!(
            super::smart_home_bff_route(
                &Method::POST,
                "/api/smarthome/homes/not-a-guid/devices/plug/schedule"
            ),
            Err(StatusCode::NOT_FOUND)
        );
        assert_eq!(
            super::smart_home_bff_route(
                &Method::GET,
                &format!("/api/smarthome/homes/{home}/devices/plug/schedule")
            ),
            Err(StatusCode::NOT_FOUND)
        );
    }
}
