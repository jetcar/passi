//! Bounded isolated MCP read host, grounded in WebApp/News/NewsMcp.cs,
//! NewsMcpTools.cs and NewsAdmins.cs. Mutation descriptors are advertised as in
//! the source; mutation execution is deliberately not implemented in this slice.
use axum::{
    Router,
    body::{Body, to_bytes},
    extract::{Request, State},
    http::{Method, StatusCode, header},
    middleware::{self, Next},
    response::Response,
};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use chrono::{DateTime, Utc};
use rsa::{
    BigUint, Pkcs1v15Sign, RsaPublicKey,
    sha2::{Digest, Sha256},
};
use serde::Deserialize;
use serde_json::{Value, json};
use std::{net::SocketAddr, sync::Arc, time::Duration};
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Config {
    run: String,
    container: String,
    postgres_url: String,
    baseline_snapshot: String,
    mcp_read: Option<ReadConfig>,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ReadConfig {
    origin: String,
    issuer: String,
    client_id: String,
    scope: String,
    admin_emails: String,
}
struct Key {
    key: RsaPublicKey,
}
pub struct McpReadState {
    database: tokio_postgres::Client,
    client: reqwest::Client,
    origin: url::Url,
    issuer: String,
    audience: String,
    admins: Vec<String>,
    keys: tokio::sync::OnceCell<Vec<Key>>,
}
fn hex32(s: &str) -> bool {
    s.len() == 32
        && s.bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}
impl McpReadState {
    pub async fn from_environment(address: SocketAddr) -> Result<Option<Self>, &'static str> {
        let Some(path) = std::env::var_os("PASSI_CONTRACT_NEWS_CONFIG").filter(|s| !s.is_empty())
        else {
            return Ok(None);
        };
        if std::fs::metadata(&path)
            .map_err(|_| "Missing MCP config")?
            .len()
            > 1_048_576
        {
            return Err("Oversized MCP config");
        }
        let config: Config =
            serde_json::from_slice(&std::fs::read(path).map_err(|_| "Cannot read MCP config")?)
                .map_err(|_| "Invalid MCP config")?;
        let Some(read) = config.mcp_read else {
            return Ok(None);
        };
        let pg = url::Url::parse(&config.postgres_url).map_err(|_| "Invalid MCP database")?;
        if !address.ip().is_loopback()
            || !hex32(&config.run)
            || config.container != format!("passi-news-contract-{}", config.run)
            || std::env::var("PASSI_CONTRACT_NEWS_RUN_ID").ok().as_deref() != Some(&config.run)
            || std::env::var("PASSI_CONTRACT_NEWS_POSTGRES_URL")
                .ok()
                .as_deref()
                != Some(&config.postgres_url)
            || pg.scheme() != "postgresql"
            || pg.host_str() != Some("127.0.0.1")
            || !pg.port().is_some_and(|p| p > 1024 && p != 5432)
            || pg.path() != format!("/passi_news_contract_{}", config.run)
            || pg.username() != "passi_contract"
            || !pg.password().is_some_and(hex32)
            || pg.query().is_some()
            || pg.fragment().is_some()
            || config.baseline_snapshot.len() != 64
            || !config
                .baseline_snapshot
                .bytes()
                .all(|b| b.is_ascii_digit() || (b'A'..=b'F').contains(&b))
        {
            return Err("MCP requires isolated News manifest");
        }
        let origin = url::Url::parse(&read.origin).map_err(|_| "Invalid MCP peer")?;
        if origin.scheme() != "http"
            || origin.host_str() != Some("127.0.0.1")
            || !origin.port().is_some_and(|p| p > 1024)
            || origin.path() != "/"
            || !origin.username().is_empty()
            || origin.password().is_some()
            || origin.query().is_some()
            || origin.fragment().is_some()
            || read.scope != "selected-read-tools"
            || read.issuer != format!("{}openidc", origin)
            || read.client_id != format!("mcp-read-{}", config.run)
        {
            return Err("MCP requires owned issuer");
        }
        let client = reqwest::Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .timeout(Duration::from_secs(10))
            .build()
            .map_err(|_| "MCP HTTP client")?;
        let (database, connection) =
            tokio_postgres::connect(&config.postgres_url, tokio_postgres::NoTls)
                .await
                .map_err(|_| "MCP database connection")?;
        tokio::spawn(async move {
            let _ = connection.await;
        });
        Ok(Some(Self {
            database,
            client,
            origin,
            issuer: read.issuer,
            audience: read.client_id,
            admins: read
                .admin_emails
                .split([',', ';'])
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(str::to_owned)
                .collect(),
            keys: tokio::sync::OnceCell::new(),
        }))
    }
    async fn document(&self, url: url::Url) -> Result<Value, ()> {
        let response = self.client.get(url).send().await.map_err(|_| ())?;
        if !response.status().is_success() {
            return Err(());
        }
        let bytes = response.bytes().await.map_err(|_| ())?;
        if bytes.len() > 1_048_576 {
            return Err(());
        }
        serde_json::from_slice(&bytes).map_err(|_| ())
    }
    async fn load_keys(&self) -> Result<Vec<Key>, ()> {
        let metadata = self
            .document(
                self.origin
                    .join("openidc/.well-known/openid-configuration")
                    .map_err(|_| ())?,
            )
            .await?;
        if metadata["issuer"].as_str() != Some(&self.issuer) {
            return Err(());
        }
        let jwks = url::Url::parse(metadata["jwks_uri"].as_str().ok_or(())?).map_err(|_| ())?;
        if jwks.origin() != self.origin.origin()
            || jwks.path() != "/openidc/jwks"
            || !jwks.username().is_empty()
            || jwks.password().is_some()
            || jwks.query().is_some()
            || jwks.fragment().is_some()
        {
            return Err(());
        }
        let doc = self.document(jwks).await?;
        let mut keys = Vec::new();
        for key in doc["keys"].as_array().ok_or(())? {
            if key["kty"] != "RSA" {
                continue;
            }
            let n = URL_SAFE_NO_PAD
                .decode(key["n"].as_str().ok_or(())?)
                .map_err(|_| ())?;
            let e = URL_SAFE_NO_PAD
                .decode(key["e"].as_str().ok_or(())?)
                .map_err(|_| ())?;
            keys.push(Key {
                key: RsaPublicKey::new(BigUint::from_bytes_be(&n), BigUint::from_bytes_be(&e))
                    .map_err(|_| ())?,
            });
        }
        if keys.is_empty() || keys.len() > 32 {
            return Err(());
        }
        Ok(keys)
    }
    async fn authorize(&self, headers: &axum::http::HeaderMap) -> Result<(), StatusCode> {
        let values = headers
            .get_all(header::AUTHORIZATION)
            .iter()
            .map(|x| x.to_str().unwrap_or(""))
            .collect::<Vec<_>>()
            .join(",");
        if !values
            .get(..7)
            .is_some_and(|s| s.eq_ignore_ascii_case("Bearer "))
        {
            return Err(StatusCode::UNAUTHORIZED);
        }
        let token = values[7..].trim();
        let parts: Vec<_> = token.split('.').collect();
        if parts.len() != 3 {
            return Err(StatusCode::UNAUTHORIZED);
        }
        let decode = |s: &str| -> Result<Value, StatusCode> {
            serde_json::from_slice(
                &URL_SAFE_NO_PAD
                    .decode(s)
                    .map_err(|_| StatusCode::UNAUTHORIZED)?,
            )
            .map_err(|_| StatusCode::UNAUTHORIZED)
        };
        let head = decode(parts[0])?;
        let claims = decode(parts[1])?;
        if head["alg"] != "RS256" {
            return Err(StatusCode::UNAUTHORIZED);
        }
        let signature = URL_SAFE_NO_PAD
            .decode(parts[2])
            .map_err(|_| StatusCode::UNAUTHORIZED)?;
        let keys = self
            .keys
            .get_or_try_init(|| self.load_keys())
            .await
            .map_err(|_| StatusCode::UNAUTHORIZED)?;
        let digest = Sha256::digest(format!("{}.{}", parts[0], parts[1]).as_bytes());
        if !keys.iter().any(|key| {
            key.key
                .verify(Pkcs1v15Sign::new::<Sha256>(), &digest, &signature)
                .is_ok()
        }) {
            return Err(StatusCode::UNAUTHORIZED);
        }
        let now = Utc::now().timestamp();
        let exp = claims["exp"].as_i64().ok_or(StatusCode::UNAUTHORIZED)?;
        let nbf = claims
            .get("nbf")
            .map(|v| v.as_i64().ok_or(StatusCode::UNAUTHORIZED))
            .transpose()?;
        let aud = &claims["aud"];
        let valid_aud = aud.as_str() == Some(&self.audience)
            || aud
                .as_array()
                .is_some_and(|a| a.iter().any(|v| v.as_str() == Some(&self.audience)));
        if claims["iss"].as_str() != Some(&self.issuer)
            || !valid_aud
            || exp < now - 300
            || nbf.is_some_and(|n| n > now + 300 || n > exp)
        {
            return Err(StatusCode::UNAUTHORIZED);
        }
        let email = claims
            .get("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress")
            .or_else(|| claims.get("email"))
            .and_then(Value::as_str);
        if !email.is_some_and(|e| self.admins.iter().any(|a| e.eq_ignore_ascii_case(a))) {
            return Err(StatusCode::FORBIDDEN);
        }
        Ok(())
    }
    async fn posts(&self, slug: Option<&str>) -> Result<Value, ()> {
        let columns = "SELECT \"Slug\",\"Title\",\"Summary\",\"BodyMarkdown\",\"PublishedAt\",\"UpdatedAt\" FROM \"NewsPosts\"";
        let rows=if let Some(slug)=slug{self.database.query(&format!("{columns} WHERE \"Slug\"=$1 LIMIT 1"),&[&slug]).await}else{self.database.query(&format!("{columns} ORDER BY (\"PublishedAt\" IS NULL) DESC,\"PublishedAt\" DESC,\"CreatedAt\" DESC"),&[]).await}.map_err(|_|())?;
        let mut posts = Vec::new();
        for row in rows {
            let name: String = row.get(0);
            let published: Option<DateTime<Utc>> = row.get(4);
            let updated: DateTime<Utc> = row.get(5);
            let mut post = json!({"slug":name,"title":row.get::<_,String>(1),"published":published.is_some(),"updatedAt":date(updated),"url":format!("/news/{name}")});
            if let Some(summary) = row.get::<_, Option<String>>(2) {
                post["summary"] = json!(summary)
            }
            if slug.is_some() {
                post["bodyMarkdown"] = json!(row.get::<_, String>(3));
            }
            if let Some(value) = published {
                post["publishedAt"] = json!(date(value));
            }
            posts.push(post);
        }
        Ok(if slug.is_some() {
            posts.into_iter().next().unwrap_or(Value::Null)
        } else {
            Value::Array(posts)
        })
    }
}
fn date(value: DateTime<Utc>) -> String {
    let mut s = value.format("%Y-%m-%dT%H:%M:%S").to_string();
    let fraction = value.timestamp_subsec_nanos();
    if fraction != 0 {
        s.push('.');
        s.push_str(format!("{fraction:09}").trim_end_matches('0'));
    }
    s.push('Z');
    s
}
fn empty(status: StatusCode) -> Response {
    Response::builder()
        .status(status)
        .body(Body::empty())
        .expect("fixed response")
}
pub fn with_mcp_read(router: Router, state: McpReadState) -> Router {
    router.layer(middleware::from_fn_with_state(Arc::new(state), dispatch))
}
async fn dispatch(
    State(state): State<Arc<McpReadState>>,
    request: Request,
    next: Next,
) -> Response {
    if request.uri().path() != "/mcp" {
        return next.run(request).await;
    }
    if let Err(status) = state.authorize(request.headers()).await {
        let mut response = empty(status);
        if status == StatusCode::UNAUTHORIZED {
            response.headers_mut().insert(
                header::WWW_AUTHENTICATE,
                axum::http::HeaderValue::from_static("Bearer"),
            );
        }
        return response;
    }
    if request.method() != Method::POST {
        return empty(StatusCode::METHOD_NOT_ALLOWED);
    }
    let bytes = match to_bytes(request.into_body(), 1_048_576).await {
        Ok(v) => v,
        Err(_) => return empty(StatusCode::BAD_REQUEST),
    };
    let rpc: Value = match serde_json::from_slice(&bytes) {
        Ok(v) => v,
        Err(_) => return empty(StatusCode::BAD_REQUEST),
    };
    let id = rpc.get("id").cloned().unwrap_or(Value::Null);
    let result = match rpc["method"].as_str() {
        Some("notifications/initialized") => return empty(StatusCode::ACCEPTED),
        Some("initialize") => {
            json!({"protocolVersion":"2025-03-26","capabilities":{"tools":{"listChanged":false}},"serverInfo":{"name":"passi-news","title":"Passi News","version":"1.0.0"},"instructions":"Manage news posts shown on https://passi.cloud (home page and /news). Posts are Markdown. create_post makes a draft unless publish is true; published posts are public immediately."})
        }
        Some("tools/list") => descriptors(),
        Some("tools/call") => {
            let name = rpc["params"]["name"].as_str().unwrap_or("");
            let value = match name {
                "list_posts" => state.posts(None).await,
                "get_post" => match rpc["params"]["arguments"]["slug"].as_str() {
                    Some(slug) => state.posts(Some(slug)).await,
                    None => return empty(StatusCode::BAD_REQUEST),
                },
                _ => return empty(StatusCode::NOT_IMPLEMENTED),
            };
            match value {
                Ok(Value::Null) => {
                    json!({"isError":true,"content":[{"type":"text","text":format!("An error occurred invoking 'get_post': News post '{}' not found",rpc["params"]["arguments"]["slug"].as_str().unwrap_or(""))}]})
                }
                Ok(value) => json!({"content":[{"type":"text","text":value.to_string()}]}),
                Err(_) => return empty(StatusCode::INTERNAL_SERVER_ERROR),
            }
        }
        _ => return empty(StatusCode::NOT_IMPLEMENTED),
    };
    let text = format!(
        "event: message\ndata: {}\n\n",
        json!({"jsonrpc":"2.0","id":id,"result":result})
    );
    Response::builder()
        .status(StatusCode::OK)
        .header(header::CONTENT_TYPE, "text/event-stream")
        .body(Body::from(text))
        .expect("fixed SSE response")
}
fn descriptors() -> Value {
    let string = |description: &str, optional: bool| {
        let mut v = json!({"description":description,"type":"string"});
        if optional {
            v["default"] = Value::Null;
        }
        v
    };
    let tool = |name: &str,
                title: &str,
                description: &str,
                properties: Value,
                required: Vec<&str>,
                hint: Option<&str>| {
        let mut schema = json!({"type":"object","properties":properties});
        if !required.is_empty() {
            schema["required"] = json!(required)
        }
        let mut annotations = json!({"title":title});
        if let Some(hint) = hint {
            annotations[hint] = json!(true)
        }
        json!({"name":name,"title":title,"description":description,"inputSchema":schema,"annotations":annotations})
    };
    json!({"tools":[
 tool("list_posts","List news posts","Lists all news posts, drafts first, then published newest first. Returns slug, title, summary and publish state.",json!({}),vec![],Some("readOnlyHint")),
 tool("get_post","Get news post","Gets one news post by slug, including its Markdown body.",json!({"slug":string("The post slug",false)}),vec!["slug"],Some("readOnlyHint")),
 tool("create_post","Create news post","Creates a news post. It stays a draft unless publish is true. The slug is generated from the title when omitted.",json!({"title":string("Post title (max 200 characters)",false),"body_markdown":string("Post body in Markdown. Raw HTML is not rendered.",false),"summary":string("One or two sentences shown on the home page and in the news list (max 500 characters)",true),"slug":string("Optional URL slug: lowercase letters, digits and dashes",true),"publish":{"description":"Publish immediately instead of saving a draft","type":"boolean","default":false}}),vec!["title","body_markdown"],None),
 tool("update_post","Update news post","Updates a news post. Only the fields you pass are changed. Does not change publish state.",json!({"slug":string("Slug of the post to update",false),"title":string("New title",true),"summary":string("New summary",true),"body_markdown":string("New Markdown body",true),"new_slug":string("New slug; changes the post URL",true)}),vec!["slug"],Some("idempotentHint")),
 tool("publish_post","Publish news post","Publishes a draft so it appears on the home page and /news. Keeps the original publish date if already published.",json!({"slug":string("The post slug",false)}),vec!["slug"],Some("idempotentHint")),
 tool("unpublish_post","Unpublish news post","Turns a published post back into a draft, hiding it from the public.",json!({"slug":string("The post slug",false)}),vec!["slug"],Some("idempotentHint")),
 tool("delete_post","Delete news post","Permanently deletes a news post and its reactions.",json!({"slug":string("The post slug",false)}),vec!["slug"],Some("destructiveHint"))]})
}
