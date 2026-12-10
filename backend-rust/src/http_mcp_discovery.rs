//! Isolated selected-host MCP discovery middleware, not MCP authorization/tools.
//! Reference: WebApp/News/NewsMcp.cs UseNewsMcpDiscovery and
//! AuthorizationServerMetadataProxy. The explicit fixture scope has an empty418
//! downstream; this is not the production SPA fallback.
//! Redirects are disabled to retain the owned peer boundary. Redirect/retry,
//! arbitrary charset and framework path-decoding parity remain outside22 cases.
use axum::{
    Router,
    body::Body,
    extract::{Request, State},
    http::{Method, StatusCode, header},
    middleware::{self, Next},
    response::Response,
};
use serde::Deserialize;
use std::{net::SocketAddr, sync::Arc, time::Duration};

const PATHS: [&str; 5] = [
    "/.well-known/oauth-authorization-server",
    "/.well-known/oauth-authorization-server/mcp",
    "/.well-known/openid-configuration/mcp",
    "/mcp/.well-known/oauth-authorization-server",
    "/mcp/.well-known/openid-configuration",
];

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Config {
    run: String,
    container: String,
    postgres_url: String,
    baseline_snapshot: String,
    mcp_discovery: Option<DiscoveryConfig>,
}
#[derive(Deserialize)]
struct DiscoveryConfig {
    origin: String,
    scope: String,
}

pub struct McpDiscoveryState {
    client: reqwest::Client,
    endpoint: url::Url,
    passthrough: bool,
}

fn hex32(value: &str) -> bool {
    value.len() == 32
        && value
            .bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}

impl McpDiscoveryState {
    pub async fn from_environment(address: SocketAddr) -> Result<Option<Self>, &'static str> {
        if let Some(loaded) = crate::mcp_production::load()? {
            let client = reqwest::Client::builder()
                .no_proxy()
                .redirect(reqwest::redirect::Policy::none())
                .timeout(Duration::from_secs(10))
                .build()
                .map_err(|_| "Cannot build MCP discovery client")?;
            let endpoint = loaded
                .origin
                .join("openidc/.well-known/openid-configuration")
                .map_err(|_| "Invalid MCP discovery endpoint")?;
            return Ok(Some(Self {
                client,
                endpoint,
                passthrough: true,
            }));
        }
        let Some(path) =
            std::env::var_os("PASSI_CONTRACT_NEWS_CONFIG").filter(|value| !value.is_empty())
        else {
            return Ok(None);
        };
        if std::fs::metadata(&path)
            .map_err(|_| "Cannot inspect MCP discovery config")?
            .len()
            > 1_048_576
        {
            return Err("Oversized MCP discovery config");
        }
        let config: Config = serde_json::from_slice(
            &std::fs::read(path).map_err(|_| "Cannot read MCP discovery config")?,
        )
        .map_err(|_| "Invalid MCP discovery config")?;
        let Some(discovery) = config.mcp_discovery else {
            return Ok(None);
        };
        let database = url::Url::parse(&config.postgres_url)
            .map_err(|_| "Invalid MCP discovery News database")?;
        if !address.ip().is_loopback()
            || !hex32(&config.run)
            || config.container != format!("passi-news-contract-{}", config.run)
            || std::env::var("PASSI_CONTRACT_NEWS_RUN_ID").ok().as_deref()
                != Some(config.run.as_str())
            || std::env::var("PASSI_CONTRACT_NEWS_POSTGRES_URL")
                .ok()
                .as_deref()
                != Some(config.postgres_url.as_str())
            || database.scheme() != "postgresql"
            || database.host_str() != Some("127.0.0.1")
            || !database.port().is_some_and(|p| p > 1024 && p != 5432)
            || database.path() != format!("/passi_news_contract_{}", config.run)
            || database.username() != "passi_contract"
            || !database.password().is_some_and(hex32)
            || database.query().is_some()
            || database.fragment().is_some()
            || config.baseline_snapshot.len() != 64
            || !config
                .baseline_snapshot
                .bytes()
                .all(|b| b.is_ascii_digit() || (b'A'..=b'F').contains(&b))
            || discovery.scope != "selected-discovery-middleware"
        {
            return Err("MCP discovery requires matching isolated News manifest");
        }
        let origin =
            url::Url::parse(&discovery.origin).map_err(|_| "Invalid MCP discovery peer")?;
        if origin.scheme() != "http"
            || origin.host_str() != Some("127.0.0.1")
            || !origin.port().is_some_and(|p| p > 1024)
            || origin.path() != "/"
            || !origin.username().is_empty()
            || origin.password().is_some()
            || origin.query().is_some()
            || origin.fragment().is_some()
        {
            return Err("MCP discovery requires owned high-port loopback peer");
        }
        let client = reqwest::Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .timeout(Duration::from_secs(10))
            .build()
            .map_err(|_| "Cannot build MCP discovery client")?;
        let endpoint = origin
            .join("openidc/.well-known/openid-configuration")
            .map_err(|_| "Invalid MCP discovery endpoint")?;
        Ok(Some(Self {
            client,
            endpoint,
            passthrough: false,
        }))
    }

    async fn metadata(&self) -> Result<String, StatusCode> {
        let request = self.client.get(self.endpoint.clone());
        let response =
            crate::observability::send_traced(&self.client, "GET /openidc/.well-known", request)
                .await
                .map_err(|_| StatusCode::BAD_GATEWAY)?;
        if !response.status().is_success() {
            return Err(StatusCode::BAD_GATEWAY);
        }
        let content_type = response
            .headers()
            .get(header::CONTENT_TYPE)
            .and_then(|v| v.to_str().ok())
            .unwrap_or("")
            .to_owned();
        let bytes = response
            .bytes()
            .await
            .map_err(|_| StatusCode::BAD_GATEWAY)?;
        decode_text(&content_type, &bytes).ok_or(StatusCode::INTERNAL_SERVER_ERROR)
    }
}

fn decode_text(content_type: &str, bytes: &[u8]) -> Option<String> {
    let charset = content_type.split(';').skip(1).find_map(|part| {
        let (key, value) = part.trim().split_once('=')?;
        key.trim()
            .eq_ignore_ascii_case("charset")
            .then(|| value.trim().trim_matches('"').to_ascii_lowercase())
    });
    let utf16 = |data: &[u8], big: bool| {
        let mut words: Vec<u16> = data
            .as_chunks::<2>()
            .0
            .iter()
            .map(|p| {
                if big {
                    u16::from_be_bytes([p[0], p[1]])
                } else {
                    u16::from_le_bytes([p[0], p[1]])
                }
            })
            .collect();
        if !data.len().is_multiple_of(2) {
            words.push(0xfffd);
        }
        String::from_utf16_lossy(&words)
    };
    match charset.as_deref() {
        Some("utf-16" | "utf-16le" | "unicode") => Some(utf16(
            bytes.strip_prefix(&[0xff, 0xfe]).unwrap_or(bytes),
            false,
        )),
        Some("utf-16be" | "unicodefffe") => Some(utf16(
            bytes.strip_prefix(&[0xfe, 0xff]).unwrap_or(bytes),
            true,
        )),
        None if bytes.starts_with(&[0xff, 0xfe]) => Some(utf16(&bytes[2..], false)),
        None if bytes.starts_with(&[0xfe, 0xff]) => Some(utf16(&bytes[2..], true)),
        None | Some("utf-8" | "utf8") => Some(
            String::from_utf8_lossy(bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(bytes))
                .into_owned(),
        ),
        _ => None,
    }
}

pub fn with_mcp_discovery(router: Router, state: McpDiscoveryState) -> Router {
    router.layer(middleware::from_fn_with_state(Arc::new(state), dispatch))
}

async fn dispatch(
    State(state): State<Arc<McpDiscoveryState>>,
    request: Request,
    next: Next,
) -> Response {
    let is_head = request.method() == Method::HEAD;
    if request.method() == Method::GET || is_head {
        let path = request.uri().path();
        if PATHS.iter().any(|known| path.eq_ignore_ascii_case(known)) {
            return match state.metadata().await {
                Ok(text) => Response::builder()
                    .status(StatusCode::OK)
                    .header(header::CONTENT_TYPE, "application/json")
                    .body(if is_head {
                        Body::empty()
                    } else {
                        Body::from(text)
                    })
                    .expect("fixed discovery response"),
                Err(status) => empty(status),
            };
        }
        let root = "/mcp/.well-known";
        if path
            .get(..root.len())
            .is_some_and(|p| p.eq_ignore_ascii_case(root))
            && (path.len() == root.len() || path.as_bytes().get(root.len()) == Some(&b'/'))
        {
            return empty(StatusCode::NOT_FOUND);
        }
    }
    // Isolated contract hosts reject everything else; production passes through to
    // the rest of the WebApp routes.
    if state.passthrough {
        next.run(request).await
    } else {
        empty(StatusCode::IM_A_TEAPOT)
    }
}

fn empty(status: StatusCode) -> Response {
    Response::builder()
        .status(status)
        .body(Body::empty())
        .expect("fixed status")
}
