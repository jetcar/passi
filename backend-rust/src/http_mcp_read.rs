//! Bounded isolated MCP host, grounded in WebApp/News/NewsMcp.cs, NewsMcpTools.cs
//! and NewsAdmins.cs. Serves protected-resource metadata and the seven read and
//! mutation tools with NewsService-compatible semantics.
use axum::{
    Router,
    body::{Body, to_bytes},
    extract::{Request, State},
    http::{Method, StatusCode, header},
    middleware::{self, Next},
    response::Response,
};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use chrono::{DateTime, Timelike, Utc};
use rsa::{
    BoxedUint, Pkcs1v15Sign, RsaPublicKey,
    sha2::{Digest, Sha256},
};
use serde::Deserialize;
use serde_json::{Value, json};
use std::{net::SocketAddr, sync::Arc, time::Duration};
use uuid::Uuid;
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
    #[serde(alias = "clientId")]
    client_ids: String,
    scope: String,
    admin_emails: String,
}
struct Key {
    kid: String,
    key: RsaPublicKey,
}
pub struct McpReadState {
    database: crate::pg_pool::DbPool,
    client: reqwest::Client,
    origin: url::Url,
    issuer: String,
    audiences: Vec<String>,
    admins: Vec<String>,
    resource_metadata: String,
    keys: crate::signing_keys::SigningKeys<Key>,
}

const PROTECTED_RESOURCE: &str = "/.well-known/oauth-protected-resource";

fn protected_resource_metadata(origin: &str, issuer: &str) -> String {
    json!({
        "resource": format!("{}/mcp", origin.trim_end_matches('/')),
        "authorization_servers": [issuer.trim_end_matches('/')],
        "bearer_methods_supported": ["header"],
        "scopes_supported": ["openid", "profile", "email"],
        "resource_name": "Passi News"
    })
    .to_string()
}
fn hex32(s: &str) -> bool {
    s.len() == 32
        && s.bytes()
            .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
}
impl McpReadState {
    pub async fn from_environment(address: SocketAddr) -> Result<Option<Self>, &'static str> {
        if let Some(loaded) = crate::mcp_production::load()? {
            let client = reqwest::Client::builder()
                .no_proxy()
                .redirect(reqwest::redirect::Policy::none())
                .timeout(Duration::from_secs(10))
                .build()
                .map_err(|_| "MCP HTTP client")?;
            let database = crate::pg_pool::DbPool::connect(
                &loaded.config.postgres_url,
                crate::pg_pool::pool_size(),
            )
            .await
            .map_err(|_| "MCP database connection")?;
            let resource_metadata =
                protected_resource_metadata(loaded.origin.as_str(), &loaded.issuer);
            return Ok(Some(Self {
                database,
                client,
                origin: loaded.origin,
                issuer: loaded.issuer,
                audiences: loaded.audiences,
                admins: loaded
                    .config
                    .admin_emails
                    .split([',', ';'])
                    .map(str::trim)
                    .filter(|s| !s.is_empty())
                    .map(str::to_owned)
                    .collect(),
                resource_metadata,
                keys: crate::signing_keys::SigningKeys::default(),
            }));
        }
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
            || !crate::mcp_production::split_list(&read.client_ids)
                .iter()
                .any(|id| id == &format!("mcp-read-{}", config.run))
        {
            return Err("MCP requires owned issuer");
        }
        let client = reqwest::Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .timeout(Duration::from_secs(10))
            .build()
            .map_err(|_| "MCP HTTP client")?;
        let database = crate::pg_pool::DbPool::connect(&config.postgres_url, 1)
            .await
            .map_err(|_| "MCP database connection")?;
        let resource_metadata = protected_resource_metadata(origin.as_str(), &read.issuer);
        Ok(Some(Self {
            database,
            client,
            origin,
            issuer: read.issuer,
            audiences: crate::mcp_production::split_list(&read.client_ids),
            admins: read
                .admin_emails
                .split([',', ';'])
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(str::to_owned)
                .collect(),
            resource_metadata,
            keys: crate::signing_keys::SigningKeys::default(),
        }))
    }
    async fn document(&self, url: url::Url) -> Result<Value, ()> {
        let span_name = format!("GET {}", url.path());
        let request = self.client.get(url);
        let mut response = crate::observability::send_traced(&self.client, &span_name, request)
            .await
            .map_err(|_| ())?;
        if !response.status().is_success() {
            return Err(());
        }
        if response.content_length().is_some_and(|n| n > 1_048_576) {
            return Err(());
        }
        let mut bytes = Vec::new();
        while let Some(chunk) = response.chunk().await.map_err(|_| ())? {
            if bytes.len() + chunk.len() > 1_048_576 {
                return Err(());
            }
            bytes.extend_from_slice(&chunk);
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
            || !matches!(jwks.path(), "/openidc/jwks" | "/openidc/.well-known/jwks")
            || !jwks.username().is_empty()
            || jwks.password().is_some()
            || jwks.query().is_some()
            || jwks.fragment().is_some()
        {
            return Err(());
        }
        let doc = self.document(jwks).await?;
        let mut keys = Vec::new();
        let list = doc["keys"].as_array().ok_or(())?;
        if list.len() > 32 {
            return Err(());
        }
        for key in list {
            if key["kty"] != "RSA"
                || key.get("use").is_some_and(|v| v.as_str() != Some("sig"))
                || key.get("alg").is_some_and(|v| v.as_str() != Some("RS256"))
            {
                continue;
            }
            let n = URL_SAFE_NO_PAD
                .decode(key["n"].as_str().ok_or(())?)
                .map_err(|_| ())?;
            let e = URL_SAFE_NO_PAD
                .decode(key["e"].as_str().ok_or(())?)
                .map_err(|_| ())?;
            keys.push(Key {
                kid: key
                    .get("kid")
                    .and_then(Value::as_str)
                    .unwrap_or("")
                    .to_owned(),
                key: RsaPublicKey::new(
                    BoxedUint::from_be_slice_vartime(&n),
                    BoxedUint::from_be_slice_vartime(&e),
                )
                    .map_err(|_| ())?,
            });
        }
        if keys.len() > 32 {
            return Err(());
        }
        Ok(keys)
    }
    async fn authorize(&self, headers: &axum::http::HeaderMap) -> Result<String, StatusCode> {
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
        let kid = head.get("kid").and_then(Value::as_str);
        let keys = self
            .keys
            .get(
                |key| kid.is_none_or(|id| id == key.kid),
                || self.load_keys(),
            )
            .await
            .map_err(|_| StatusCode::UNAUTHORIZED)?;
        let digest = Sha256::digest(format!("{}.{}", parts[0], parts[1]).as_bytes());
        if !keys
            .iter()
            .filter(|key| kid.is_none_or(|id| id == key.kid))
            .any(|key| {
                key.key
                    .verify(Pkcs1v15Sign::new::<Sha256>(), &digest, &signature)
                    .is_ok()
            })
        {
            return Err(StatusCode::UNAUTHORIZED);
        }
        let now = Utc::now().timestamp();
        let exp = claims["exp"].as_i64().ok_or(StatusCode::UNAUTHORIZED)?;
        let nbf = claims
            .get("nbf")
            .map(|v| v.as_i64().ok_or(StatusCode::UNAUTHORIZED))
            .transpose()?;
        let aud = &claims["aud"];
        let valid_aud = aud
            .as_str()
            .is_some_and(|aud| self.audiences.iter().any(|allowed| allowed == aud))
            || aud.as_array().is_some_and(|list| {
                list.iter()
                    .filter_map(Value::as_str)
                    .any(|aud| self.audiences.iter().any(|allowed| allowed == aud))
            });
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
        Ok(email.unwrap_or_default().to_owned())
    }
    async fn posts(&self, slug: Option<&str>) -> Result<Value, ()> {
        let columns = "SELECT \"Slug\",\"Title\",\"Summary\",\"BodyMarkdown\",\"PublishedAt\",\"UpdatedAt\" FROM \"NewsPosts\"";
        let database = self.database.lock().await;
        let rows=if let Some(slug)=slug{database.query(&format!("{columns} WHERE \"Slug\"=$1 LIMIT 1"),&[&slug]).await}else{database.query(&format!("{columns} ORDER BY (\"PublishedAt\" IS NULL) DESC,\"PublishedAt\" DESC,\"CreatedAt\" DESC"),&[]).await}.map_err(|_|())?;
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
    async fn fetch_post(&self, slug: &str) -> Result<Option<PostRow>, CallError> {
        let row = self
            .database
            .query_opt(
                "SELECT \"Id\",\"Slug\",\"Title\",\"Summary\",\"BodyMarkdown\",\"PublishedAt\",\"UpdatedAt\" FROM \"NewsPosts\" WHERE \"Slug\"=$1 LIMIT 1",
                &[&slug],
            )
            .await
            .map_err(|_| CallError::Internal)?;
        Ok(row.map(|row| PostRow {
            id: row.get(0),
            slug: row.get(1),
            title: row.get(2),
            summary: row.get::<_, Option<String>>(3).unwrap_or_default(),
            body: row.get(4),
            published_at: row.get(5),
            updated_at: row.get(6),
        }))
    }
    async fn slug_exists(&self, slug: &str) -> Result<bool, CallError> {
        let row = self
            .database
            .query_one(
                "SELECT EXISTS(SELECT 1 FROM \"NewsPosts\" WHERE \"Slug\"=$1)",
                &[&slug],
            )
            .await
            .map_err(|_| CallError::Internal)?;
        Ok(row.get(0))
    }
    async fn create_post(&self, args: &Value, author: &str) -> Result<Value, CallError> {
        let title = args
            .get("title")
            .and_then(Value::as_str)
            .unwrap_or("")
            .trim()
            .to_owned();
        let summary = args
            .get("summary")
            .and_then(Value::as_str)
            .unwrap_or("")
            .trim()
            .to_owned();
        let body = args
            .get("body_markdown")
            .and_then(Value::as_str)
            .unwrap_or("")
            .to_owned();
        validate_post(&title, &summary, &body)?;
        let explicit = args
            .get("slug")
            .and_then(Value::as_str)
            .unwrap_or("")
            .trim()
            .to_owned();
        let slug = if explicit.is_empty() {
            let base = slugify(&title);
            let mut slug = base.clone();
            let mut suffix = 2_u64;
            while self.slug_exists(&slug).await? {
                slug = format!("{base}-{suffix}");
                suffix += 1;
            }
            slug
        } else {
            if let Some(message) = validate_slug(&explicit) {
                return Err(CallError::Tool(message));
            }
            if self.slug_exists(&explicit).await? {
                return Err(CallError::Tool(format!(
                    "Slug '{explicit}' is already used"
                )));
            }
            explicit
        };
        let id = Uuid::new_v4();
        let created = now_100ns();
        self.database
            .execute(
                "INSERT INTO \"NewsPosts\" (\"Id\",\"Slug\",\"Title\",\"Summary\",\"BodyMarkdown\",\"PublishedAt\",\"CreatedAt\",\"UpdatedAt\",\"AuthorEmail\") VALUES ($1,$2,$3,$4,$5,NULL,$6,$6,$7)",
                &[&id, &slug, &title, &summary, &body, &created, &author],
            )
            .await
            .map_err(|_| CallError::Internal)?;
        let mut row = self.fetch_post(&slug).await?.ok_or(CallError::Internal)?;
        if args
            .get("publish")
            .and_then(Value::as_bool)
            .unwrap_or(false)
        {
            let published = now_100ns();
            let updated = now_100ns();
            self.database
                .execute(
                    "UPDATE \"NewsPosts\" SET \"PublishedAt\"=$1,\"UpdatedAt\"=$2 WHERE \"Id\"=$3",
                    &[&Some(published), &updated, &id],
                )
                .await
                .map_err(|_| CallError::Internal)?;
            row.published_at = Some(published);
            row.updated_at = updated;
        }
        Ok(post_info(&row, true))
    }
    async fn update_post(&self, args: &Value) -> Result<Value, CallError> {
        let slug = args.get("slug").and_then(Value::as_str).unwrap_or("");
        let mut row = self
            .fetch_post(slug)
            .await?
            .ok_or_else(|| CallError::Tool(format!("News post '{slug}' not found")))?;
        let title = args
            .get("title")
            .and_then(Value::as_str)
            .map(str::to_owned)
            .unwrap_or_else(|| row.title.clone());
        let summary = args
            .get("summary")
            .and_then(Value::as_str)
            .map(str::to_owned)
            .unwrap_or_else(|| row.summary.clone());
        let body = args
            .get("body_markdown")
            .and_then(Value::as_str)
            .map(str::to_owned)
            .unwrap_or_else(|| row.body.clone());
        let title = title.trim().to_owned();
        let summary = summary.trim().to_owned();
        validate_post(&title, &summary, &body)?;
        let requested = args
            .get("new_slug")
            .and_then(Value::as_str)
            .map(str::trim)
            .filter(|value| !value.is_empty());
        if let Some(requested) = requested
            && requested != row.slug
        {
            if let Some(message) = validate_slug(requested) {
                return Err(CallError::Tool(message));
            }
            if self.slug_exists(requested).await? {
                return Err(CallError::Tool(format!(
                    "Slug '{requested}' is already used"
                )));
            }
            row.slug = requested.to_owned();
        }
        let updated = now_100ns();
        self.database
            .execute(
                "UPDATE \"NewsPosts\" SET \"Slug\"=$1,\"Title\"=$2,\"Summary\"=$3,\"BodyMarkdown\"=$4,\"UpdatedAt\"=$5 WHERE \"Id\"=$6",
                &[&row.slug, &title, &summary, &body, &updated, &row.id],
            )
            .await
            .map_err(|_| CallError::Internal)?;
        row.title = title;
        row.summary = summary;
        row.body = body;
        row.updated_at = updated;
        Ok(post_info(&row, true))
    }
    async fn set_published(&self, args: &Value, publish: bool) -> Result<Value, CallError> {
        let slug = args.get("slug").and_then(Value::as_str).unwrap_or("");
        let mut row = self
            .fetch_post(slug)
            .await?
            .ok_or_else(|| CallError::Tool(format!("News post '{slug}' not found")))?;
        let published = if publish {
            row.published_at.or_else(|| Some(now_100ns()))
        } else {
            None
        };
        let updated = now_100ns();
        let result = if published != row.published_at {
            self.database
                .execute(
                    "UPDATE \"NewsPosts\" SET \"PublishedAt\"=$1,\"UpdatedAt\"=$2 WHERE \"Id\"=$3",
                    &[&published, &updated, &row.id],
                )
                .await
        } else {
            self.database
                .execute(
                    "UPDATE \"NewsPosts\" SET \"UpdatedAt\"=$1 WHERE \"Id\"=$2",
                    &[&updated, &row.id],
                )
                .await
        };
        result.map_err(|_| CallError::Internal)?;
        row.published_at = published;
        row.updated_at = updated;
        Ok(post_info(&row, false))
    }
    async fn delete_post(&self, args: &Value) -> Result<String, CallError> {
        let slug = args.get("slug").and_then(Value::as_str).unwrap_or("");
        let row = self
            .fetch_post(slug)
            .await?
            .ok_or_else(|| CallError::Tool(format!("News post '{slug}' not found")))?;
        let removed = self
            .database
            .execute(
                "WITH removed_reactions AS (DELETE FROM \"NewsReactions\" WHERE \"PostId\"=$1) DELETE FROM \"NewsPosts\" WHERE \"Id\"=$1",
                &[&row.id],
            )
            .await
            .map_err(|_| CallError::Internal)?;
        if removed != 1 {
            return Err(CallError::Internal);
        }
        Ok(format!("Deleted '{slug}'"))
    }
}
enum CallError {
    Binding,
    Tool(String),
    Internal,
}
enum ToolResult {
    Json(Value),
    Text(String),
}
struct PostRow {
    id: Uuid,
    slug: String,
    title: String,
    summary: String,
    body: String,
    published_at: Option<DateTime<Utc>>,
    updated_at: DateTime<Utc>,
}
fn post_info(row: &PostRow, include_body: bool) -> Value {
    let mut post = json!({
        "slug": row.slug,
        "title": row.title,
        "summary": row.summary,
        "published": row.published_at.is_some(),
        "updatedAt": date(row.updated_at),
        "url": format!("/news/{}", row.slug)
    });
    if include_body {
        post["bodyMarkdown"] = json!(row.body);
    }
    if let Some(value) = row.published_at {
        post["publishedAt"] = json!(date(value));
    }
    post
}
fn now_100ns() -> DateTime<Utc> {
    let now = Utc::now();
    now.with_nanosecond(now.nanosecond() / 100 * 100)
        .unwrap_or(now)
}
fn validate_post(title: &str, summary: &str, body: &str) -> Result<(), CallError> {
    if title.trim().is_empty() {
        Err(CallError::Tool("Title is required".into()))
    } else if title.trim().encode_utf16().count() > 200 {
        Err(CallError::Tool(
            "Title must be at most 200 characters".into(),
        ))
    } else if summary.trim().encode_utf16().count() > 500 {
        Err(CallError::Tool(
            "Summary must be at most 500 characters".into(),
        ))
    } else if body.encode_utf16().count() > 100_000 {
        Err(CallError::Tool(
            "Body must be at most 100000 characters".into(),
        ))
    } else {
        Ok(())
    }
}
fn validate_slug(slug: &str) -> Option<String> {
    let slug = slug.trim();
    if slug.encode_utf16().count() > 80
        || slug.split('-').any(|part| {
            part.is_empty()
                || !part
                    .bytes()
                    .all(|c| c.is_ascii_lowercase() || c.is_ascii_digit())
        })
    {
        return Some(
            "Slug must be lowercase letters, digits and single dashes (max 80 characters)".into(),
        );
    }
    if ["context", "admin", "rss"].contains(&slug) {
        return Some(format!("Slug '{slug}' is reserved"));
    }
    None
}
fn slugify(title: &str) -> String {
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
    let path = request.uri().path();
    let is_head = request.method() == Method::HEAD;
    if request.method() == Method::GET || is_head {
        let protected = path
            .get(..PROTECTED_RESOURCE.len())
            .is_some_and(|prefix| prefix.eq_ignore_ascii_case(PROTECTED_RESOURCE))
            && (path.len() == PROTECTED_RESOURCE.len()
                || path.as_bytes().get(PROTECTED_RESOURCE.len()) == Some(&b'/'));
        if protected {
            return Response::builder()
                .status(StatusCode::OK)
                .header(header::CONTENT_TYPE, "application/json; charset=utf-8")
                .body(if is_head {
                    Body::empty()
                } else {
                    Body::from(state.resource_metadata.clone())
                })
                .expect("fixed protected resource response");
        }
    }
    if path != "/mcp" {
        return next.run(request).await;
    }
    let email = match state.authorize(request.headers()).await {
        Ok(email) => email,
        Err(status) => {
            let mut response = empty(status);
            if status == StatusCode::UNAUTHORIZED {
                let metadata = format!(
                    "Bearer resource_metadata=\"{}/.well-known/oauth-protected-resource/mcp\"",
                    state.origin.as_str().trim_end_matches('/')
                );
                if let Ok(value) = axum::http::HeaderValue::from_str(&metadata) {
                    response
                        .headers_mut()
                        .insert(header::WWW_AUTHENTICATE, value);
                }
            }
            return response;
        }
    };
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
            let args = &rpc["params"]["arguments"];
            let outcome: Result<ToolResult, CallError> = if !valid_tool_arguments(name, args) {
                Err(CallError::Binding)
            } else {
                match name {
                    "list_posts" => state
                        .posts(None)
                        .await
                        .map(ToolResult::Json)
                        .map_err(|_| CallError::Internal),
                    "get_post" => match args["slug"].as_str() {
                        Some(slug) => match state.posts(Some(slug)).await {
                            Ok(Value::Null) => {
                                Err(CallError::Tool(format!("News post '{slug}' not found")))
                            }
                            Ok(value) => Ok(ToolResult::Json(value)),
                            Err(_) => Err(CallError::Internal),
                        },
                        None => return empty(StatusCode::BAD_REQUEST),
                    },
                    "create_post" => state.create_post(args, &email).await.map(ToolResult::Json),
                    "update_post" => state.update_post(args).await.map(ToolResult::Json),
                    "publish_post" => state.set_published(args, true).await.map(ToolResult::Json),
                    "unpublish_post" => {
                        state.set_published(args, false).await.map(ToolResult::Json)
                    }
                    "delete_post" => state.delete_post(args).await.map(ToolResult::Text),
                    _ => return empty(StatusCode::NOT_IMPLEMENTED),
                }
            };
            match outcome {
                Ok(ToolResult::Json(value)) => {
                    json!({"content":[{"type":"text","text":value.to_string()}]})
                }
                Ok(ToolResult::Text(text)) => {
                    json!({"content":[{"type":"text","text":text}]})
                }
                Err(CallError::Tool(message)) => {
                    json!({"content":[{"type":"text","text":format!("An error occurred invoking '{name}': {message}")}],"isError":true})
                }
                Err(CallError::Binding) => {
                    json!({"content":[{"type":"text","text":format!("An error occurred invoking '{name}'.")}],"isError":true})
                }
                Err(CallError::Internal) => return empty(StatusCode::INTERNAL_SERVER_ERROR),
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
fn valid_tool_arguments(name: &str, args: &Value) -> bool {
    let (required, optional): (&[&str], &[&str]) = match name {
        "create_post" => (&["title", "body_markdown"], &["summary", "slug"]),
        "update_post" => (
            &["slug"],
            &["title", "summary", "body_markdown", "new_slug"],
        ),
        "get_post" | "publish_post" | "unpublish_post" | "delete_post" => (&["slug"], &[]),
        _ => return true,
    };
    if !args.is_object() || required.iter().any(|key| args.get(*key).is_none()) {
        return false;
    }
    if required.iter().chain(optional).any(|key| {
        args.get(*key)
            .is_some_and(|v| !v.is_null() && !v.is_string())
    }) {
        return false;
    }
    name != "create_post" || args.get("publish").is_none_or(Value::is_boolean)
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

#[cfg(test)]
mod signing_key_tests {
    use super::*;
    use crate::signing_keys::test_support::{Issuer, permit_refresh};
    #[test]
    fn mcp_binding_rejects_missing_and_wrong_types_before_dispatch() {
        for (name, args) in [
            ("create_post", json!({"title":"test","body_markdown":42})),
            ("create_post", json!({"title":"test"})),
            (
                "create_post",
                json!({"title":"test","body_markdown":"body","publish":"yes"}),
            ),
            (
                "create_post",
                json!({"title":"test","body_markdown":"body","summary":{}}),
            ),
            ("update_post", json!({"slug":"test","body_markdown":[]})),
            ("delete_post", json!({"slug":42})),
            ("get_post", json!({})),
            ("get_post", json!({"slug":{}})),
        ] {
            assert!(!valid_tool_arguments(name, &args));
        }
        assert!(valid_tool_arguments(
            "create_post",
            &json!({"title":"test","body_markdown":"body","publish":true})
        ));
        assert!(valid_tool_arguments(
            "update_post",
            &json!({"slug":"test","summary":null})
        ));
    }
    #[tokio::test]
    #[ignore = "requires PASSI_TEST_RECOVERY_POSTGRES isolated PostgreSQL"]
    async fn mcp_authentication_observes_rotated_revoked_and_unavailable_keys() {
        let peer = Issuer::start().await;
        let database = crate::pg_pool::DbPool::connect(
            &std::env::var("PASSI_TEST_RECOVERY_POSTGRES").unwrap(),
            1,
        )
        .await
        .unwrap();
        let state = McpReadState {
            database,
            client: reqwest::Client::builder().no_proxy().build().unwrap(),
            origin: peer.origin.parse().unwrap(),
            issuer: format!("{}openidc", peer.origin),
            audiences: vec!["test-client".into()],
            admins: vec!["admin@example.test".into()],
            resource_metadata: String::new(),
            keys: Default::default(),
        };
        let headers = |kid: &str| {
            let mut h = axum::http::HeaderMap::new();
            h.insert(
                header::AUTHORIZATION,
                format!("Bearer {}", peer.token(kid)).parse().unwrap(),
            );
            h
        };
        assert!(state.authorize(&headers("old")).await.is_ok());
        peer.rotate("new").await;
        assert!(state.authorize(&headers("new")).await.is_err());
        assert_eq!(peer.count(), 1);
        permit_refresh(&state.keys, false).await;
        assert!(state.authorize(&headers("new")).await.is_ok());
        assert!(state.authorize(&headers("old")).await.is_err());
        assert_eq!(peer.count(), 2);
        *peer.document.lock().await = json!({"keys":[]});
        permit_refresh(&state.keys, true).await;
        assert!(state.authorize(&headers("new")).await.is_err());
        peer.rotate("new").await;
        permit_refresh(&state.keys, false).await;
        assert!(state.authorize(&headers("new")).await.is_ok());
        peer.server.abort();
        permit_refresh(&state.keys, true).await;
        assert!(state.authorize(&headers("new")).await.is_err());
    }
}
