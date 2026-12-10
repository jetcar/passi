//! Isolated Mailler account contracts using real database-backed cookie authentication.
//! Cookie renewal, startup/provider integration and other Mail operations remain separate gates.
use crate::admin_cookie::{AdminCookieKeys, CookieTicket, KeyRing};
use crate::pg_pool::{DbPool, pool_size};
use axum::{
    Router,
    body::to_bytes,
    extract::{Request, State},
    http::{HeaderMap, Method, StatusCode, header},
    middleware::{self, Next},
    response::{
        IntoResponse, Response,
        sse::{Event, Sse},
    },
};
use chrono::{NaiveDateTime, Timelike, Utc};
use futures_util::{StreamExt, stream};
use mailparse::{MailHeaderMap, ParsedMail};
use serde::{
    Deserialize, Deserializer,
    de::{MapAccess, Visitor},
};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{
    collections::HashMap,
    convert::Infallible,
    future::Future,
    net::SocketAddr,
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    },
};
use tokio::sync::{Mutex, broadcast, watch};
use tokio_postgres::{Client, Row};
#[path = "mailler_imap.rs"]
mod imap;
#[path = "mailler_inbound.rs"]
mod inbound;
#[path = "mailler_smtp.rs"]
pub(crate) mod smtp;

pub struct MaillerState {
    database: DbPool,
    keys: Arc<KeyRing>,
    smtp: Option<smtp::Transport>,
    sessions: Mutex<HashMap<String, Arc<ImportSession>>>,
}

const KEYS_QUERY: &str = "SELECT CASE WHEN octet_length(xml)<=16384 THEN xml END FROM data_protection_keys ORDER BY id DESC LIMIT 32";

struct ImportSession {
    user_id: i32,
    running: AtomicBool,
    cancel: watch::Sender<bool>,
    events: broadcast::Sender<Value>,
}

impl ImportSession {
    fn new(user_id: i32) -> Self {
        let (cancel, _) = watch::channel(false);
        let (events, _) = broadcast::channel(1024);
        Self {
            user_id,
            running: AtomicBool::new(false),
            cancel,
            events,
        }
    }

    fn emit(&self, event: Value) {
        let _ = self.events.send(event);
    }
}
const PURPOSES: [&str; 4] = [
    "Mailler.Api",
    "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware",
    "Cookies",
    "v2",
];
fn hex32(value: &str) -> bool {
    value.len() == 32
        && value
            .bytes()
            .all(|c| c.is_ascii_digit() || (b'a'..=b'f').contains(&c))
}
fn validate_production_database(raw: &str) -> Result<(), &'static str> {
    let uri = url::Url::parse(raw).map_err(|_| "Invalid Mail production database")?;
    let database = uri.path().trim_start_matches('/');
    if uri.scheme() != "postgresql"
        || uri.host_str().is_none_or(str::is_empty)
        || database.is_empty()
        || uri.username().is_empty()
        || uri.password().is_none_or(str::is_empty)
        || uri.query().is_some()
        || uri.fragment().is_some()
    {
        return Err("Invalid Mail production database");
    }
    if uri.username() == "passi_contract" || database.starts_with("passi_mailler_contract_") {
        return Err("Mail production config cannot use synthetic database");
    }
    Ok(())
}

fn validate_production_config(config: &Value) -> Result<(), &'static str> {
    if config.get("run").is_some_and(|value| !value.is_null())
        || config["applicationName"].as_str() != Some("Mailler.Api")
        || config["basePath"].as_str() != Some("")
        || config["cookieName"].as_str() != Some(".AspNetCore.Cookies")
    {
        return Err("Invalid Mail config identity");
    }
    Ok(())
}

impl MaillerState {
    pub async fn from_environment(address: SocketAddr) -> Result<Option<Self>, &'static str> {
        let contract_run = std::env::var("PASSI_CONTRACT_MAILLER_RUN_ID").ok();
        let production_url = std::env::var("PASSI_MAILLER_POSTGRES_URL").ok();
        if production_url.is_some() {
            for name in [
                "PASSI_CONTRACT_MAILLER_RUN_ID",
                "PASSI_CONTRACT_MAILLER_POSTGRES_URL",
                "PASSI_CONTRACT_MAILLER_CONFIG",
                "PASSI_CONTRACT_MAILLER_CONFIG_SHA256",
                "PASSI_CONTRACT_MAILLER_SEND_CONFIG",
                "PASSI_CONTRACT_MAILLER_SEND_CONFIG_SHA256",
                "PASSI_CONTRACT_MAILLER_SMTP_PORT",
            ] {
                if std::env::var_os(name).is_some() {
                    return Err("Both Mail contract and production config are set");
                }
            }
        } else if std::env::var_os("PASSI_MAILLER_CONFIG").is_some() {
            return Err("Mail production config requires database");
        }
        match (contract_run, production_url) {
            (Some(_), Some(_)) => Err("Both Mail contract and production config are set"),
            (Some(run), None) => Self::from_contract(address, run).await,
            (None, Some(raw)) => Self::from_production(raw).await,
            (None, None) => Ok(None),
        }
    }

    async fn from_contract(address: SocketAddr, run: String) -> Result<Option<Self>, &'static str> {
        if !hex32(&run)
            || !address.ip().is_loopback()
            || (address.port() != 0 && address.port() <= 1024)
        {
            return Err("Invalid isolated Mail listener");
        }
        let raw = std::env::var("PASSI_CONTRACT_MAILLER_POSTGRES_URL")
            .map_err(|_| "Missing Mail database")?;
        let uri = url::Url::parse(&raw).map_err(|_| "Invalid Mail database")?;
        if uri.scheme() != "postgresql"
            || uri.host_str() != Some("127.0.0.1")
            || uri.port().is_none_or(|p| p <= 1024 || p == 5432)
            || uri.username() != "passi_contract"
            || !uri.password().is_some_and(hex32)
            || uri.path() != format!("/passi_mailler_contract_{run}")
            || uri.query().is_some()
            || uri.fragment().is_some()
        {
            return Err("Unsafe Mail database");
        }
        let path =
            std::env::var("PASSI_CONTRACT_MAILLER_CONFIG").map_err(|_| "Missing Mail config")?;
        if !std::path::Path::new(&path).is_absolute() {
            return Err("Mail config must be absolute");
        }
        let metadata = std::fs::metadata(&path).map_err(|_| "Missing Mail config")?;
        if !metadata.is_file() || metadata.len() > 4 * 1024 * 1024 {
            return Err("Invalid Mail config size");
        }
        let bytes = std::fs::read(&path).map_err(|_| "Cannot read Mail config")?;
        let hash = std::env::var("PASSI_CONTRACT_MAILLER_CONFIG_SHA256")
            .map_err(|_| "Missing Mail config hash")?;
        if Sha256::digest(&bytes)
            .iter()
            .map(|b| format!("{b:02X}"))
            .collect::<String>()
            != hash
        {
            return Err("Mail config changed");
        }
        let config: Value =
            serde_json::from_slice(&bytes).map_err(|_| "Invalid Mail config JSON")?;
        if config["run"].as_str() != Some(run.as_str())
            || config["applicationName"].as_str() != Some("Mailler.Api")
            || config["basePath"].as_str() != Some("")
            || config["cookieName"].as_str() != Some(".AspNetCore.Cookies")
        {
            return Err("Invalid Mail config identity");
        }
        let smtp = match std::env::var("PASSI_CONTRACT_MAILLER_SEND_CONFIG") {
            Err(_) => None,
            Ok(send_path) => {
                let base = std::fs::canonicalize(&path).map_err(|_| "Invalid Mail config path")?;
                let send = std::fs::canonicalize(&send_path)
                    .map_err(|_| "Invalid Mail send config path")?;
                if send.parent() != base.parent()
                    || send.file_name().and_then(|n| n.to_str()) != Some("synthetic-mail-send.json")
                {
                    return Err("Unowned Mail send config");
                }
                let metadata = std::fs::metadata(&send).map_err(|_| "Missing Mail send config")?;
                if !metadata.is_file() || metadata.len() > 4 * 1024 * 1024 {
                    return Err("Invalid Mail send config size");
                }
                let bytes = std::fs::read(&send).map_err(|_| "Cannot read Mail send config")?;
                let hash = std::env::var("PASSI_CONTRACT_MAILLER_SEND_CONFIG_SHA256")
                    .map_err(|_| "Missing Mail send hash")?;
                if Sha256::digest(&bytes)
                    .iter()
                    .map(|b| format!("{b:02X}"))
                    .collect::<String>()
                    != hash
                {
                    return Err("Mail send config changed");
                }
                let send: Value =
                    serde_json::from_slice(&bytes).map_err(|_| "Invalid Mail send JSON")?;
                let port = send["smtpPort"]
                    .as_u64()
                    .and_then(|p| u16::try_from(p).ok())
                    .filter(|p| *p > 1024)
                    .ok_or("Invalid owned SMTP port")?;
                if send["run"].as_str() != Some(run.as_str())
                    || std::env::var("PASSI_CONTRACT_MAILLER_SMTP_PORT")
                        .ok()
                        .and_then(|p| p.parse::<u16>().ok())
                        != Some(port)
                {
                    return Err("Owned SMTP configuration mismatch");
                }
                Some(smtp::Transport::contract(port))
            }
        };
        let database = DbPool::connect(&raw, pool_size())
            .await
            .map_err(|_| "Cannot connect isolated Mail database")?;
        let client = database.lock().await;
        client
            .batch_execute("SET statement_timeout = '30s'")
            .await
            .map_err(|_| "Cannot configure Mail database")?;
        let rows=client.query("SELECT CASE WHEN octet_length(xml)<=16384 THEN xml END FROM data_protection_keys ORDER BY id DESC LIMIT 32",&[]).await.map_err(|_|"Cannot load Mail keys")?;
        let records = rows
            .iter()
            .map(|r| r.get::<_, Option<String>>(0).ok_or("Oversized Mail key"))
            .collect::<Result<Vec<_>, _>>()?;
        let keys = KeyRing::new(AdminCookieKeys::from_database_records(
            &records,
            Utc::now(),
        )?);
        drop(client);
        Ok(Some(Self {
            database,
            keys,
            smtp,
            sessions: Mutex::new(HashMap::new()),
        }))
    }

    async fn from_production(raw: String) -> Result<Option<Self>, &'static str> {
        validate_production_database(&raw)?;
        let path = std::env::var("PASSI_MAILLER_CONFIG").map_err(|_| "Missing Mail config")?;
        let path = std::path::Path::new(&path);
        if !path.is_absolute() {
            return Err("Mail config must be absolute");
        }
        let metadata = std::fs::metadata(path).map_err(|_| "Missing Mail config")?;
        if !metadata.is_file() || metadata.len() > 4 * 1024 * 1024 {
            return Err("Invalid Mail config size");
        }
        let bytes = std::fs::read(path).map_err(|_| "Cannot read Mail config")?;
        let bytes = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(&bytes);
        let config: Value =
            serde_json::from_slice(bytes).map_err(|_| "Invalid Mail config JSON")?;
        validate_production_config(&config)?;
        let smtp = smtp::Transport::from_config(&config)?;
        let inbound = inbound::ReceiveConfig::from_config(&config)?;
        let database = DbPool::connect(&raw, pool_size())
            .await
            .map_err(|_| "Cannot connect Mail database")?;
        let client = database.lock().await;
        client
            .batch_execute("SET statement_timeout = '30s'")
            .await
            .map_err(|_| "Cannot configure Mail database")?;
        let rows = client.query("SELECT CASE WHEN octet_length(xml)<=16384 THEN xml END FROM data_protection_keys ORDER BY id DESC LIMIT 32", &[]).await.map_err(|_| "Cannot load Mail keys")?;
        let records = rows
            .iter()
            .map(|r| r.get::<_, Option<String>>(0).ok_or("Oversized Mail key"))
            .collect::<Result<Vec<_>, _>>()?;
        let keys = KeyRing::new(AdminCookieKeys::from_database_records(
            &records,
            Utc::now(),
        )?);
        drop(client);
        crate::admin_cookie::spawn_refresh(raw.clone(), KEYS_QUERY, Arc::clone(&keys));
        if let Some(inbound) = inbound {
            inbound::start(raw, inbound).await?;
        }
        Ok(Some(Self {
            database,
            keys,
            smtp,
            sessions: Mutex::new(HashMap::new()),
        }))
    }

    fn ticket(&self, headers: &HeaderMap) -> Option<CookieTicket> {
        let value = cookie_value(headers, ".AspNetCore.Cookies")?;
        let keys = self.keys.current();
        let ticket = keys.authenticate_with_purposes(&value, &PURPOSES, Utc::now())?;
        ticket
            .identities
            .first()
            .filter(|i| !i.authentication_type.is_empty())?;
        Some(ticket)
    }
}

fn cookie_value(headers: &HeaderMap, name: &str) -> Option<String> {
    let raw = |name: &str| {
        headers
            .get_all(header::COOKIE)
            .iter()
            .filter_map(|value| value.to_str().ok())
            .flat_map(|value| value.split(';'))
            .filter_map(|value| value.trim().split_once('='))
            .rfind(|(key, _)| key.eq_ignore_ascii_case(name))
            .map(|(_, value)| value.trim_matches('"').to_owned())
    };
    let value = raw(name)?;
    if name == ".AspNetCore.Cookies"
        && let Some(count) = value
            .strip_prefix("chunks-")
            .and_then(|value| value.parse::<usize>().ok())
        && count > 0
        && count <= 100
    {
        let mut joined = String::new();
        for index in 1..=count {
            let chunk = raw(&format!("{name}C{index}"))?;
            if chunk.is_empty() {
                return None;
            }
            joined.push_str(&chunk);
        }
        return Some(joined);
    }
    Some(value)
}

#[cfg(test)]
mod cookie_tests {
    use super::cookie_value;
    use axum::http::{HeaderMap, HeaderValue};

    #[test]
    fn reads_plain_and_chunked_cookies() {
        let mut headers = HeaderMap::new();
        headers.insert(
            axum::http::header::COOKIE,
            HeaderValue::from_static(".AspNetCore.Cookies=plain"),
        );
        assert_eq!(
            cookie_value(&headers, ".AspNetCore.Cookies").as_deref(),
            Some("plain")
        );

        let mut headers = HeaderMap::new();
        headers.insert(
            axum::http::header::COOKIE,
            HeaderValue::from_static(
                ".AspNetCore.Cookies=chunks-3; .AspNetCore.CookiesC1=abc; .AspNetCore.CookiesC2=def; .AspNetCore.CookiesC3=ghi",
            ),
        );
        assert_eq!(
            cookie_value(&headers, ".AspNetCore.Cookies").as_deref(),
            Some("abcdefghi")
        );
    }
}

pub fn with_mailler(router: Router, state: MaillerState) -> Router {
    router.layer(middleware::from_fn_with_state(Arc::new(state), dispatch))
}
fn empty(status: StatusCode) -> Response {
    status.into_response()
}
fn response(status: StatusCode, value: Value) -> Response {
    (
        status,
        [(header::CONTENT_TYPE, "application/json; charset=utf-8")],
        value.to_string(),
    )
        .into_response()
}
fn error(status: StatusCode, message: &str) -> Response {
    response(status, json!({"error":message}))
}
fn date(value: NaiveDateTime) -> String {
    let raw = value.format("%Y-%m-%dT%H:%M:%S%.f").to_string();
    if raw.contains('.') {
        raw.trim_end_matches('0').trim_end_matches('.').to_owned()
    } else {
        raw
    }
}
fn clock() -> NaiveDateTime {
    let now = Utc::now().naive_utc();
    now.with_nanosecond(now.nanosecond() / 100 * 100)
        .unwrap_or(now)
}
fn project(row: &Row) -> Value {
    json!({"id":row.get::<_,i32>("id"),"user_id":row.get::<_,i32>("user_id"),"email_address":row.get::<_,String>("email_address"),"is_default":row.get::<_,bool>("is_default"),"created_at":date(row.get("created_at")),"updated_at":date(row.get("updated_at"))})
}
fn whitespace(c: char) -> bool {
    c.is_whitespace()
}
#[derive(Default)]
struct Upsert {
    email: Option<String>,
    preferred: bool,
}
impl<'de> Deserialize<'de> for Upsert {
    fn deserialize<D: Deserializer<'de>>(d: D) -> Result<Self, D::Error> {
        struct Fields;
        impl<'de> Visitor<'de> for Fields {
            type Value = Upsert;
            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("an account object")
            }
            fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<Upsert, A::Error> {
                let mut out = Upsert::default();
                while let Some(key) = map.next_key::<String>()? {
                    if key.eq_ignore_ascii_case("email_address") {
                        out.email = map.next_value()?;
                    } else if key.eq_ignore_ascii_case("is_default") {
                        out.preferred = map.next_value()?;
                    } else {
                        map.next_value::<serde::de::IgnoredAny>()?;
                    }
                }
                Ok(out)
            }
        }
        d.deserialize_map(Fields)
    }
}
fn binding_error(path: &str) -> Response {
    let body = json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{path:["The JSON value could not be converted to the expected property type."]},"traceId":uuid::Uuid::new_v4().simple().to_string()});
    (
        StatusCode::BAD_REQUEST,
        [(
            header::CONTENT_TYPE,
            "application/problem+json; charset=utf-8",
        )],
        body.to_string(),
    )
        .into_response()
}
async fn dispatch(
    State(state): State<Arc<MaillerState>>,
    request: Request,
    next: Next,
) -> Response {
    let path = request.uri().path().trim_end_matches('/');
    if path.eq_ignore_ascii_case("/api/messages/send") {
        return send_mail(&state, request).await;
    }
    if path.eq_ignore_ascii_case("/health") {
        return if request.method() == Method::GET {
            response(
                StatusCode::OK,
                json!({"status":"ok","timestamp":Utc::now().to_rfc3339()}),
            )
        } else {
            empty(StatusCode::METHOD_NOT_ALLOWED)
        };
    }
    if path.eq_ignore_ascii_case("/auth/me")
        || path.eq_ignore_ascii_case("/auth/login")
        || path.eq_ignore_ascii_case("/auth/logout")
        || path.eq_ignore_ascii_case("/api/messages")
        || path.to_ascii_lowercase().starts_with("/api/messages/")
    {
        return mail_routes(state.clone(), request).await;
    }
    let pieces: Vec<_> = path.split('/').collect();
    if pieces.len() < 3
        || !pieces[1].eq_ignore_ascii_case("api")
        || !pieces[2].eq_ignore_ascii_case("accounts")
    {
        return next.run(request).await;
    }
    let id = if pieces.len() == 4 {
        match pieces[3].parse::<i32>() {
            Ok(n) => Some(n),
            Err(_) => return empty(StatusCode::NOT_FOUND),
        }
    } else if pieces.len() == 3 {
        None
    } else {
        return empty(StatusCode::NOT_FOUND);
    };
    let method = request.method().clone();
    let allowed = if id.is_some() {
        method == Method::GET || method == Method::PUT || method == Method::DELETE
    } else {
        method == Method::GET || method == Method::POST
    };
    if !allowed {
        return empty(StatusCode::METHOD_NOT_ALLOWED);
    }
    let Some(ticket) = state.ticket(request.headers()) else {
        return empty(StatusCode::UNAUTHORIZED);
    };
    let input = if method == Method::POST || method == Method::PUT {
        let bytes = match to_bytes(request.into_body(), 1024 * 1024).await {
            Ok(bytes) => bytes,
            Err(_) => return empty(StatusCode::PAYLOAD_TOO_LARGE),
        };
        let mut de = serde_json::Deserializer::from_slice(&bytes);
        match serde_path_to_error::deserialize::<_, Upsert>(&mut de) {
            Ok(input) => {
                if de.end().is_err() {
                    return binding_error("$");
                }
                Some(input)
            }
            Err(e) => {
                let p = e.path().to_string();
                return binding_error(&if p == "." {
                    "$".to_owned()
                } else {
                    format!("$.{p}")
                });
            }
        }
    } else {
        None
    };
    match accounts(&state, &ticket, &method, id, input).await {
        Ok(response) => response,
        Err(_) => empty(StatusCode::INTERNAL_SERVER_ERROR),
    }
}
async fn accounts(
    state: &MaillerState,
    ticket: &CookieTicket,
    method: &Method,
    id: Option<i32>,
    input: Option<Upsert>,
) -> Result<Response, tokio_postgres::Error> {
    let claim = |name: &str| {
        ticket
            .identities
            .iter()
            .flat_map(|i| &i.claims)
            .find(|(k, _)| k.eq_ignore_ascii_case(name))
            .map(|(_, v)| v.as_str())
    };
    let mut database = state.database.lock().await;
    let user = if let Some(local) =
        claim("local_user_id").and_then(|v| v.trim().parse::<i32>().ok())
    {
        database
            .query_opt("SELECT id FROM users WHERE id=$1", &[&local])
            .await?
    } else if let Some(subject) = claim("sub")
        .or_else(|| claim("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier"))
        .filter(|v| !v.trim_matches(whitespace).is_empty())
    {
        database
            .query_opt("SELECT id FROM users WHERE oidc_sub=$1", &[&subject])
            .await?
    } else {
        None
    };
    let Some(user) = user else {
        return Ok(error(StatusCode::UNAUTHORIZED, "Authentication required"));
    };
    let user: i32 = user.get(0);
    if method == Method::GET {
        return if let Some(id) = id {
            Ok(
                match database
                    .query_opt(
                        "SELECT * FROM email_accounts WHERE id=$1 AND user_id=$2",
                        &[&id, &user],
                    )
                    .await?
                {
                    Some(row) => response(StatusCode::OK, json!({"account":project(&row)})),
                    None => error(StatusCode::NOT_FOUND, "Resource not found"),
                },
            )
        } else {
            let rows=database.query("SELECT * FROM email_accounts WHERE user_id=$1 ORDER BY is_default DESC,email_address",&[&user]).await?;
            Ok(response(
                StatusCode::OK,
                json!({"accounts":rows.iter().map(project).collect::<Vec<_>>()}),
            ))
        };
    }
    let tx = database.transaction().await?;
    let prior = if let Some(id) = id {
        match tx
            .query_opt(
                "SELECT * FROM email_accounts WHERE id=$1 AND user_id=$2",
                &[&id, &user],
            )
            .await?
        {
            Some(row) => Some(row),
            None => return Ok(error(StatusCode::NOT_FOUND, "Resource not found")),
        }
    } else {
        None
    };
    if method == Method::DELETE {
        let id = id.expect("routed account ID");
        tx.execute(
            "DELETE FROM email_accounts WHERE id=$1 AND user_id=$2",
            &[&id, &user],
        )
        .await?;
        tx.commit().await?;
        return Ok(response(
            StatusCode::OK,
            json!({"message":"Account deleted successfully"}),
        ));
    }
    let input = input.unwrap_or_default();
    let email = input
        .email
        .as_deref()
        .map(|s| s.trim_matches(whitespace))
        .filter(|s| !s.is_empty());
    if method == Method::POST && email.is_none() {
        return Ok(error(StatusCode::BAD_REQUEST, "Email address is required"));
    }
    if input.preferred {
        let defaults=tx.query("SELECT id FROM email_accounts WHERE user_id=$1 AND is_default AND ($2::integer IS NULL OR id<>$2)",&[&user,&id]).await?;
        for row in defaults {
            let old: i32 = row.get(0);
            let now = clock();
            tx.execute(
                "UPDATE email_accounts SET is_default=false,updated_at=$1 WHERE id=$2",
                &[&now, &old],
            )
            .await?;
        }
    }
    let account = if let Some(prior) = prior {
        let id: i32 = prior.get("id");
        let email = email.unwrap_or(prior.get::<_, &str>("email_address"));
        let updated = clock();
        tx.execute(
            "UPDATE email_accounts SET email_address=$1,is_default=$2,updated_at=$3 WHERE id=$4",
            &[&email, &input.preferred, &updated, &id],
        )
        .await?;
        let mut result = project(&prior);
        result["email_address"] = json!(email);
        result["is_default"] = json!(input.preferred);
        result["updated_at"] = json!(format!("{}Z", date(updated)));
        result
    } else {
        let email = email.unwrap_or_default();
        let created = clock();
        let updated = clock();
        let row=tx.query_one("INSERT INTO email_accounts(user_id,email_address,is_default,created_at,updated_at) VALUES($1,$2,$3,$4,$5) RETURNING id",&[&user,&email,&input.preferred,&created,&updated]).await?;
        json!({"id":row.get::<_,i32>(0),"user_id":user,"email_address":email,"is_default":input.preferred,"created_at":format!("{}Z",date(created)),"updated_at":format!("{}Z",date(updated))})
    };
    tx.commit().await?;
    Ok(response(
        if method == Method::POST {
            StatusCode::CREATED
        } else {
            StatusCode::OK
        },
        json!({"account":account}),
    ))
}

#[derive(Default)]
struct MessageInput {
    account: Option<i32>,
    read: Option<bool>,
    starred: Option<bool>,
    folder: Option<String>,
}
impl<'de> Deserialize<'de> for MessageInput {
    fn deserialize<D: Deserializer<'de>>(d: D) -> Result<Self, D::Error> {
        struct Fields;
        impl<'de> Visitor<'de> for Fields {
            type Value = MessageInput;
            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("a message request")
            }
            fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<MessageInput, A::Error> {
                let mut out = MessageInput::default();
                while let Some(key) = map.next_key::<String>()? {
                    if key.eq_ignore_ascii_case("is_read") {
                        out.read = map.next_value()?;
                    } else if key.eq_ignore_ascii_case("is_starred") {
                        out.starred = map.next_value()?;
                    } else if key.eq_ignore_ascii_case("folder") {
                        out.folder = map.next_value()?;
                    } else {
                        map.next_value::<serde::de::IgnoredAny>()?;
                    }
                }
                Ok(out)
            }
        }
        d.deserialize_map(Fields)
    }
}
async fn current_user(
    database: &Client,
    ticket: Option<&CookieTicket>,
) -> Result<Option<Row>, tokio_postgres::Error> {
    let Some(ticket) = ticket else {
        return Ok(None);
    };
    let claim = |name: &str| {
        ticket
            .identities
            .iter()
            .flat_map(|i| &i.claims)
            .find(|(k, _)| k.eq_ignore_ascii_case(name))
            .map(|(_, v)| v.as_str())
    };
    if let Some(id) = claim("local_user_id").and_then(|v| v.trim().parse::<i32>().ok()) {
        database
            .query_opt(
                "SELECT id,email,display_name FROM users WHERE id=$1",
                &[&id],
            )
            .await
    } else if let Some(subject) = claim("sub")
        .or_else(|| claim("http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier"))
        .filter(|v| !v.trim_matches(whitespace).is_empty())
    {
        database
            .query_opt(
                "SELECT id,email,display_name FROM users WHERE oidc_sub=$1",
                &[&subject],
            )
            .await
    } else {
        Ok(None)
    }
}
fn message_projection(row: &Row, account_mode: u8) -> Value {
    let mut result = json!({"id":row.get::<_,i32>("id"),"message_id":row.get::<_,Option<String>>("message_id"),"from_address":row.get::<_,Option<String>>("from_address"),"to_addresses":row.get::<_,Option<String>>("to_addresses"),"cc_addresses":row.get::<_,Option<String>>("cc_addresses"),"subject":row.get::<_,Option<String>>("subject"),"body_text":row.get::<_,Option<String>>("body_text"),"body_html":row.get::<_,Option<String>>("body_html"),"received_date":row.get::<_,Option<NaiveDateTime>>("received_date").map(date),"is_read":row.get::<_,bool>("is_read"),"is_starred":row.get::<_,bool>("is_starred"),"folder":row.get::<_,String>("folder")});
    if account_mode != 0 {
        result["account"] = json!({"email_address":row.get::<_,String>("account_email")});
        if account_mode == 2 {
            result["account"]["user_id"] = json!(row.get::<_, i32>("account_user"));
        }
    }
    result
}
async fn mail_routes(state: Arc<MaillerState>, request: Request) -> Response {
    let raw_path = request.uri().path().trim_end_matches('/').to_owned();
    let path = raw_path.to_ascii_lowercase();
    let method = request.method().clone();
    let query = request.uri().query().map(str::to_owned);
    if path == "/api/messages/import/folders" {
        return import_folders(&state, request).await;
    }
    if path == "/api/messages/import/multi" {
        return import_multi(state.clone(), request).await;
    }
    if let Some(session) = raw_path.strip_prefix("/api/messages/import/progress/") {
        if session.is_empty() {
            return empty(StatusCode::NOT_FOUND);
        }
        return import_progress(state.clone(), request, session.to_owned()).await;
    }
    if let Some(session) = raw_path.strip_prefix("/api/messages/import/stop/") {
        if session.is_empty() {
            return empty(StatusCode::NOT_FOUND);
        }
        return import_stop(&state, request, session.to_owned()).await;
    }
    if path.starts_with("/auth/") {
        if method != Method::GET {
            return empty(StatusCode::METHOD_NOT_ALLOWED);
        }
        if path == "/auth/login" {
            if let Some(remember) =
                crate::http_sessions::bind_string(query.as_deref(), "rememberFor30Days")
                && !remember.trim().eq_ignore_ascii_case("true")
                && !remember.trim().eq_ignore_ascii_case("false")
            {
                return binding_error("rememberFor30Days");
            }
            return error(StatusCode::SERVICE_UNAVAILABLE, "OIDC is not configured");
        }
        if path == "/auth/logout" {
            let mut out = response(StatusCode::OK, json!({"message":"Logged out successfully"}));
            out.headers_mut().insert(header::SET_COOKIE,axum::http::HeaderValue::from_static(".AspNetCore.Cookies=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/; samesite=lax; httponly"));
            return out;
        }
        let ticket = state.ticket(request.headers());
        let database = state.database.lock().await;
        return match current_user(&database, ticket.as_ref()).await {
            Ok(Some(row)) => response(
                StatusCode::OK,
                json!({"authenticated":true,"user":{"id":row.get::<_,i32>("id"),"email":row.get::<_,String>("email"),"display_name":row.get::<_,Option<String>>("display_name")}}),
            ),
            Ok(None) => response(StatusCode::UNAUTHORIZED, json!({"authenticated":false})),
            Err(_) => empty(StatusCode::INTERNAL_SERVER_ERROR),
        };
    }
    let sync = path == "/api/messages/sync";
    let id = if path == "/api/messages" || sync {
        None
    } else {
        match path
            .strip_prefix("/api/messages/")
            .and_then(|s| s.parse::<i32>().ok())
        {
            Some(id) => Some(id),
            None => return empty(StatusCode::NOT_FOUND),
        }
    };
    let allowed = if sync {
        method == Method::POST
    } else if id.is_some() {
        method == Method::GET || method == Method::PATCH || method == Method::DELETE
    } else {
        method == Method::GET
    };
    if !allowed {
        return empty(StatusCode::METHOD_NOT_ALLOWED);
    }
    let Some(ticket) = state.ticket(request.headers()) else {
        return empty(StatusCode::UNAUTHORIZED);
    };
    let mut input = MessageInput::default();
    if sync || method == Method::PATCH {
        let bytes = match to_bytes(request.into_body(), 1024 * 1024).await {
            Ok(bytes) => bytes,
            Err(_) => return empty(StatusCode::PAYLOAD_TOO_LARGE),
        };
        let mut de = serde_json::Deserializer::from_slice(&bytes);
        input = if sync {
            match serde_path_to_error::deserialize::<_, SyncInput>(&mut de) {
                Ok(value) => MessageInput {
                    account: value.0,
                    ..MessageInput::default()
                },
                Err(e) => return binding_error(&format!("$.{}", e.path())),
            }
        } else {
            match serde_path_to_error::deserialize::<_, MessageInput>(&mut de) {
                Ok(value) => value,
                Err(e) => return binding_error(&format!("$.{}", e.path())),
            }
        };
        if de.end().is_err() {
            return binding_error("$");
        }
    }
    let parse_integer = |name: &str, default: i32| -> Result<i32, ()> {
        crate::http_sessions::bind_string(query.as_deref(), name)
            .map_or(Ok(default), |v| v.trim().parse().map_err(|_| ()))
    };
    let (limit, offset) = if id.is_none() && !sync {
        let limit = match parse_integer("limit", 1000) {
            Ok(v) => v,
            Err(_) => return binding_error("limit"),
        };
        let offset = match parse_integer("offset", 0) {
            Ok(v) => v,
            Err(_) => return binding_error("offset"),
        };
        (limit, offset)
    } else {
        (1000, 0)
    };
    let folder = crate::http_sessions::bind_string(query.as_deref(), "folder")
        .filter(|v| !v.eq_ignore_ascii_case("All"));
    let search =
        crate::http_sessions::bind_string(query.as_deref(), "search").map(|v| format!("%{v}%"));
    match messages(
        &state, &ticket, &method, id, sync, input, limit, offset, folder, search,
    )
    .await
    {
        Ok(r) => r,
        Err(_) => empty(StatusCode::INTERNAL_SERVER_ERROR),
    }
}
#[allow(clippy::too_many_arguments)]
async fn messages(
    state: &MaillerState,
    ticket: &CookieTicket,
    method: &Method,
    id: Option<i32>,
    sync: bool,
    input: MessageInput,
    limit: i32,
    offset: i32,
    folder: Option<String>,
    search: Option<String>,
) -> Result<Response, tokio_postgres::Error> {
    let mut database = state.database.lock().await;
    let Some(user) = current_user(&database, Some(ticket)).await? else {
        return Ok(error(StatusCode::UNAUTHORIZED, "Authentication required"));
    };
    let user: i32 = user.get("id");
    if sync {
        let Some(account) = input.account else {
            return Ok(error(StatusCode::BAD_REQUEST, "account_id required"));
        };
        if database
            .query_opt(
                "SELECT id FROM email_accounts WHERE id=$1 AND user_id=$2",
                &[&account, &user],
            )
            .await?
            .is_none()
        {
            return Ok(error(StatusCode::FORBIDDEN, "Invalid account"));
        }
        let total: i64 = database
            .query_one(
                "SELECT count(*) FROM messages WHERE account_id=$1",
                &[&account],
            )
            .await?
            .get(0);
        return Ok(response(
            StatusCode::OK,
            json!({"message":"Sync completed","synced":0,"total":total}),
        ));
    }
    let Some(id) = id else {
        let filter = " FROM messages m JOIN email_accounts a ON a.id=m.account_id WHERE a.user_id=$1 AND ($2::text IS NULL OR m.folder=$2) AND ($3::text IS NULL OR COALESCE(m.subject,'') ILIKE $3 OR COALESCE(m.from_address,'') ILIKE $3 OR COALESCE(m.body_text,'') ILIKE $3)";
        let total: i64 = database
            .query_one(
                &format!("SELECT count(*){filter}"),
                &[&user, &folder, &search],
            )
            .await?
            .get(0);
        let rows=database.query(&format!("SELECT m.*,a.email_address account_email{filter} ORDER BY m.received_date DESC LIMIT $4 OFFSET $5"),&[&user,&folder,&search,&i64::from(limit),&i64::from(offset)]).await?;
        return Ok(response(
            StatusCode::OK,
            json!({"messages":rows.iter().map(|r|message_projection(r,1)).collect::<Vec<_>>(),"total":total,"limit":limit,"offset":offset}),
        ));
    };
    let tx = database.transaction().await?;
    let Some(row)=tx.query_opt("SELECT m.*,a.email_address account_email,a.user_id account_user FROM messages m JOIN email_accounts a ON a.id=m.account_id WHERE m.id=$1 AND a.user_id=$2",&[&id,&user]).await? else{return Ok(error(StatusCode::NOT_FOUND,"Message not found"))};
    if method == Method::DELETE {
        let changed = tx
            .execute("DELETE FROM messages WHERE id=$1", &[&id])
            .await?;
        if changed != 1 {
            return Ok(empty(StatusCode::INTERNAL_SERVER_ERROR));
        }
        tx.commit().await?;
        return Ok(response(
            StatusCode::OK,
            json!({"message":"Message deleted successfully"}),
        ));
    }
    let mut out = message_projection(&row, if method == Method::GET { 2 } else { 0 });
    if method == Method::GET {
        if !row.get::<_, bool>("is_read") {
            tx.execute("UPDATE messages SET is_read=true WHERE id=$1", &[&id])
                .await?;
            out["is_read"] = json!(true);
        }
    } else {
        // EF persists only changed tracked properties; do not overwrite unrelated fields.
        let read = input.read.filter(|v| *v != row.get::<_, bool>("is_read"));
        let starred = input
            .starred
            .filter(|v| *v != row.get::<_, bool>("is_starred"));
        let folder = input
            .folder
            .as_deref()
            .map(|v| v.trim_matches(whitespace))
            .filter(|v| !v.is_empty() && *v != row.get::<_, &str>("folder"));
        if read.is_some() || starred.is_some() || folder.is_some() {
            // Single statement makes length failures atomic across every requested field.
            let mut sets = Vec::new();
            let mut args: Vec<&(dyn tokio_postgres::types::ToSql + Sync)> = vec![&id];
            if let Some(ref value) = read {
                args.push(value);
                sets.push(format!("is_read=${}", args.len()));
                out["is_read"] = json!(value);
            }
            if let Some(ref value) = starred {
                args.push(value);
                sets.push(format!("is_starred=${}", args.len()));
                out["is_starred"] = json!(value);
            }
            if let Some(ref value) = folder {
                args.push(value);
                sets.push(format!("folder=${}", args.len()));
                out["folder"] = json!(value);
            }
            let changed = tx
                .execute(
                    &format!("UPDATE messages SET {} WHERE id=$1", sets.join(",")),
                    &args,
                )
                .await?;
            if changed != 1 {
                return Ok(empty(StatusCode::INTERNAL_SERVER_ERROR));
            }
        }
    }
    tx.commit().await?;
    Ok(response(StatusCode::OK, json!({"message":out})))
}

struct SyncInput(Option<i32>);
impl<'de> Deserialize<'de> for SyncInput {
    fn deserialize<D: Deserializer<'de>>(d: D) -> Result<Self, D::Error> {
        struct Fields;
        impl<'de> Visitor<'de> for Fields {
            type Value = SyncInput;
            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("a sync request")
            }
            fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<SyncInput, A::Error> {
                let mut account = None;
                while let Some(key) = map.next_key::<String>()? {
                    if key.eq_ignore_ascii_case("account_id") {
                        account = map.next_value()?;
                    } else {
                        map.next_value::<serde::de::IgnoredAny>()?;
                    }
                }
                Ok(SyncInput(account))
            }
        }
        d.deserialize_map(Fields)
    }
}

#[derive(Default)]
struct SendInput {
    account: Option<i32>,
    to: Option<String>,
    cc: Option<String>,
    bcc: Option<String>,
    subject: Option<String>,
    text: Option<String>,
    html: Option<String>,
}
impl<'de> Deserialize<'de> for SendInput {
    fn deserialize<D: Deserializer<'de>>(d: D) -> Result<Self, D::Error> {
        struct Fields;
        impl<'de> Visitor<'de> for Fields {
            type Value = SendInput;
            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("a send request")
            }
            fn visit_map<A: MapAccess<'de>>(self, mut map: A) -> Result<SendInput, A::Error> {
                let mut out = SendInput::default();
                while let Some(key) = map.next_key::<String>()? {
                    match key.to_ascii_lowercase().as_str() {
                        "account_id" => out.account = map.next_value()?,
                        "to" => out.to = map.next_value()?,
                        "cc" => out.cc = map.next_value()?,
                        "bcc" => out.bcc = map.next_value()?,
                        "subject" => out.subject = map.next_value()?,
                        "text" => out.text = map.next_value()?,
                        "html" => out.html = map.next_value()?,
                        _ => {
                            map.next_value::<serde::de::IgnoredAny>()?;
                        }
                    }
                }
                Ok(out)
            }
        }
        d.deserialize_map(Fields)
    }
}
async fn send_mail(state: &MaillerState, request: Request) -> Response {
    if request.method() != Method::POST {
        return empty(StatusCode::METHOD_NOT_ALLOWED);
    }
    let Some(ticket) = state.ticket(request.headers()) else {
        return empty(StatusCode::UNAUTHORIZED);
    };
    if state.smtp.is_none() {
        return error(
            StatusCode::SERVICE_UNAVAILABLE,
            "Mail sending is not configured",
        );
    }
    let bytes = match to_bytes(request.into_body(), 1024 * 1024).await {
        Ok(v) => v,
        Err(_) => return empty(StatusCode::PAYLOAD_TOO_LARGE),
    };
    let mut de = serde_json::Deserializer::from_slice(&bytes);
    let input: SendInput = match serde_path_to_error::deserialize(&mut de) {
        Ok(v) => v,
        Err(e) => return binding_error(&format!("$.{}", e.path())),
    };
    if de.end().is_err() {
        return binding_error("$");
    }
    send_message(state, &ticket, input)
        .await
        .unwrap_or_else(|_| empty(StatusCode::INTERNAL_SERVER_ERROR))
}
async fn send_message(
    state: &MaillerState,
    ticket: &CookieTicket,
    input: SendInput,
) -> Result<Response, ()> {
    let transport = state.smtp.as_ref().ok_or(())?;
    let database = state.database.lock().await;
    let Some(user) = current_user(&database, Some(ticket))
        .await
        .map_err(|_| ())?
    else {
        return Ok(error(StatusCode::UNAUTHORIZED, "Authentication required"));
    };
    let to = input.to.as_deref().unwrap_or("");
    let subject = input.subject.as_deref().unwrap_or("");
    if input.account.is_none()
        || to.trim_matches(whitespace).is_empty()
        || subject.trim_matches(whitespace).is_empty()
    {
        return Ok(error(
            StatusCode::BAD_REQUEST,
            "Missing required fields: account_id, to, subject",
        ));
    }
    let account = input.account.expect("checked account");
    let user: i32 = user.get("id");
    let Some(row) = database
        .query_opt(
            "SELECT email_address FROM email_accounts WHERE id=$1 AND user_id=$2",
            &[&account, &user],
        )
        .await
        .map_err(|_| ())?
    else {
        return Ok(error(StatusCode::FORBIDDEN, "Invalid account"));
    };
    let from: String = row.get(0);
    let senders = smtp::mailboxes(&from)?;
    if senders.len() != 1 {
        return Err(());
    }
    let tos = smtp::mailboxes(to)?;
    let cc = input.cc.as_deref().unwrap_or("");
    let ccs = if cc.is_empty() {
        Vec::new()
    } else {
        smtp::mailboxes(cc)?
    };
    let bcc = input.bcc.as_deref().unwrap_or("");
    let bccs = if bcc.is_empty() {
        Vec::new()
    } else {
        smtp::mailboxes(bcc)?
    };
    let mut recipients = Vec::new();
    for mailbox in tos.iter().chain(&ccs).chain(&bccs) {
        if !recipients.contains(&mailbox.addr) {
            recipients.push(mailbox.addr.clone());
        }
    }
    if !transport.production() {
        let local = database
            .query(
                "SELECT email_address FROM email_accounts WHERE email_address=ANY($1)",
                &[&recipients],
            )
            .await
            .map_err(|_| ())?;
        if recipients
            .iter()
            .any(|address| !local.iter().any(|row| row.get::<_, String>(0) == *address))
        {
            return Err(());
        }
    }
    let domain = if transport.production() {
        senders[0]
            .addr
            .split('@')
            .nth(1)
            .filter(|value| !value.is_empty())
            .unwrap_or("localhost")
    } else {
        "localhost"
    };
    let id = format!("{}@{domain}", uuid::Uuid::new_v4());
    let data = smtp::Message {
        from: &senders[0],
        to: &tos,
        cc: &ccs,
        subject,
        text: input.text.as_deref(),
        html: input.html.as_deref(),
        id: &id,
    }
    .render()?;
    transport
        .deliver(&senders[0].addr, &recipients, &data)
        .await?;
    let now = Utc::now();
    let received = now
        .with_nanosecond(now.nanosecond() / 100 * 100)
        .ok_or(())?
        .naive_utc();
    let now = Utc::now();
    let created = now
        .with_nanosecond(now.nanosecond() / 100 * 100)
        .ok_or(())?
        .naive_utc();
    let text = input.text.as_deref().unwrap_or("");
    let html = input.html.as_deref().unwrap_or("");
    database.execute("INSERT INTO messages(account_id,message_id,from_address,to_addresses,cc_addresses,subject,body_text,body_html,received_date,folder,is_read,is_starred,created_at,raw_headers) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,'SENT',true,false,$10,'{}'::jsonb)",&[&account,&id,&from,&to,&cc,&subject,&text,&html,&received,&created]).await.map_err(|_|())?;
    Ok(response(
        StatusCode::OK,
        json!({"message":"Email sent successfully","message_id":id}),
    ))
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "snake_case")]
struct ImportFoldersInput {
    imap_host: Option<String>,
    imap_port: Option<i32>,
    imap_username: Option<String>,
    imap_password: Option<String>,
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "snake_case")]
struct ImportMultiInput {
    account_id: Option<i32>,
    imap_host: Option<String>,
    imap_port: Option<i32>,
    imap_username: Option<String>,
    imap_password: Option<String>,
    folders: Option<Vec<String>>,
    session_id: Option<String>,
}

enum ImportAuth {
    Missing,
    Unresolved,
    User(i32),
    Error,
}

enum ImportFailure {
    Cancelled,
    Message(String),
}

struct FolderResult {
    name: String,
    imported: i64,
    skipped: i64,
    error: Option<String>,
    cancelled: bool,
}

struct ImportedMessage {
    message_id: String,
    from: String,
    to: String,
    cc: String,
    subject: String,
    text: String,
    html: String,
    received: NaiveDateTime,
}

async fn resolve_import_user(state: &MaillerState, headers: &HeaderMap) -> ImportAuth {
    let Some(ticket) = state.ticket(headers) else {
        return ImportAuth::Missing;
    };
    let database = state.database.lock().await;
    match current_user(&database, Some(&ticket)).await {
        Ok(Some(row)) => ImportAuth::User(row.get("id")),
        Ok(None) => ImportAuth::Unresolved,
        Err(_) => ImportAuth::Error,
    }
}

async fn import_auth(
    state: &MaillerState,
    headers: &HeaderMap,
    error_body: bool,
) -> Result<i32, Response> {
    match resolve_import_user(state, headers).await {
        ImportAuth::User(user) => Ok(user),
        ImportAuth::Missing => Err(empty(StatusCode::UNAUTHORIZED)),
        ImportAuth::Unresolved if error_body => {
            Err(error(StatusCode::UNAUTHORIZED, "Authentication required"))
        }
        ImportAuth::Unresolved => Err(empty(StatusCode::UNAUTHORIZED)),
        ImportAuth::Error => Err(empty(StatusCode::INTERNAL_SERVER_ERROR)),
    }
}

async fn import_body<T: serde::de::DeserializeOwned>(request: Request) -> Result<T, Response> {
    let bytes = match to_bytes(request.into_body(), 1024 * 1024).await {
        Ok(bytes) => bytes,
        Err(_) => return Err(empty(StatusCode::PAYLOAD_TOO_LARGE)),
    };
    let mut de = serde_json::Deserializer::from_slice(&bytes);
    let value = serde_path_to_error::deserialize(&mut de)
        .map_err(|error| binding_error(&format!("$.{}", error.path())))?;
    if de.end().is_err() {
        return Err(binding_error("$"));
    }
    Ok(value)
}

fn import_port(value: Option<i32>) -> Result<u16, Response> {
    let port = value.unwrap_or(993);
    u16::try_from(port)
        .ok()
        .filter(|value| *value > 0)
        .ok_or_else(|| error(StatusCode::BAD_REQUEST, "Invalid IMAP port"))
}

async fn import_folders(state: &MaillerState, request: Request) -> Response {
    if request.method() != Method::POST {
        return empty(StatusCode::METHOD_NOT_ALLOWED);
    }
    if let Err(response) = import_auth(state, request.headers(), true).await {
        return response;
    }
    let input: ImportFoldersInput = match import_body(request).await {
        Ok(value) => value,
        Err(response) => return response,
    };
    let host = input.imap_host.unwrap_or_default();
    let username = input.imap_username.unwrap_or_default();
    let password = input.imap_password.unwrap_or_default();
    if host.trim_matches(whitespace).is_empty()
        || username.trim_matches(whitespace).is_empty()
        || password.trim_matches(whitespace).is_empty()
    {
        return error(
            StatusCode::BAD_REQUEST,
            "Missing required fields: imap_host, imap_username, imap_password",
        );
    }
    let port = match import_port(input.imap_port) {
        Ok(port) => port,
        Err(response) => return response,
    };
    let mut connection =
        match imap::ImapConnection::connect(&host, port, &username, &password).await {
            Ok(connection) => connection,
            Err(message) => return error(StatusCode::BAD_REQUEST, &message),
        };
    let folders = connection.list_folders().await;
    connection.logout().await;
    match folders {
        Ok(folders) => response(
            StatusCode::OK,
            json!({"folders":folders.iter().map(|folder| json!({"name":folder.name,"display_name":folder.display_name,"has_children":folder.has_children})).collect::<Vec<_>>() }),
        ),
        Err(message) => error(StatusCode::BAD_REQUEST, &message),
    }
}

async fn import_progress(
    state: Arc<MaillerState>,
    request: Request,
    session_id: String,
) -> Response {
    if request.method() != Method::GET {
        return empty(StatusCode::METHOD_NOT_ALLOWED);
    }
    let user = match import_auth(&state, request.headers(), false).await {
        Ok(user) => user,
        Err(response) => return response,
    };
    let session = {
        let mut sessions = state.sessions.lock().await;
        match sessions.get(&session_id) {
            Some(existing) if existing.user_id != user => {
                return empty(StatusCode::INTERNAL_SERVER_ERROR);
            }
            Some(existing) => existing.clone(),
            None => {
                let session = Arc::new(ImportSession::new(user));
                sessions.insert(session_id.clone(), session.clone());
                session
            }
        }
    };
    let receiver = session.events.subscribe();
    let connected = json!({"type":"connected","session_id":session_id});
    let first =
        stream::once(
            async move { Ok::<_, Infallible>(Event::default().data(connected.to_string())) },
        );
    let rest = stream::unfold(receiver, |mut receiver| async move {
        loop {
            match receiver.recv().await {
                Ok(event) => {
                    return Some((
                        Ok::<_, Infallible>(Event::default().data(event.to_string())),
                        receiver,
                    ));
                }
                Err(broadcast::error::RecvError::Lagged(_)) => continue,
                Err(broadcast::error::RecvError::Closed) => return None,
            }
        }
    });
    Sse::new(first.chain(rest)).into_response()
}

async fn import_multi(state: Arc<MaillerState>, request: Request) -> Response {
    if request.method() != Method::POST {
        return empty(StatusCode::METHOD_NOT_ALLOWED);
    }
    let user = match import_auth(&state, request.headers(), true).await {
        Ok(user) => user,
        Err(response) => return response,
    };
    let input: ImportMultiInput = match import_body(request).await {
        Ok(value) => value,
        Err(response) => return response,
    };
    let host = input.imap_host.unwrap_or_default();
    let username = input.imap_username.unwrap_or_default();
    let password = input.imap_password.unwrap_or_default();
    let folders = input.folders.unwrap_or_default();
    let session_id = input.session_id.unwrap_or_default();
    if input.account_id.is_none()
        || host.trim_matches(whitespace).is_empty()
        || username.trim_matches(whitespace).is_empty()
        || password.trim_matches(whitespace).is_empty()
        || folders.is_empty()
        || session_id.trim_matches(whitespace).is_empty()
    {
        return error(
            StatusCode::BAD_REQUEST,
            "Missing required fields: account_id, imap_host, imap_username, imap_password, folders (array)",
        );
    }
    let account = input.account_id.expect("checked account");
    let port = match import_port(input.imap_port) {
        Ok(port) => port,
        Err(response) => return response,
    };
    let account_exists = {
        let database = state.database.lock().await;
        match database
            .query_opt(
                "SELECT id FROM email_accounts WHERE id=$1 AND user_id=$2",
                &[&account, &user],
            )
            .await
        {
            Ok(row) => row.is_some(),
            Err(_) => return empty(StatusCode::INTERNAL_SERVER_ERROR),
        }
    };
    if !account_exists {
        return error(StatusCode::FORBIDDEN, "Invalid account");
    }
    let session = {
        let mut sessions = state.sessions.lock().await;
        match sessions.get(&session_id) {
            Some(existing) if existing.user_id != user => {
                return error(
                    StatusCode::BAD_REQUEST,
                    "Import session belongs to another user.",
                );
            }
            Some(existing) if existing.running.load(Ordering::SeqCst) => {
                return error(
                    StatusCode::BAD_REQUEST,
                    "An import is already running for this session.",
                );
            }
            Some(existing) => existing.clone(),
            None => {
                let session = Arc::new(ImportSession::new(user));
                sessions.insert(session_id.clone(), session.clone());
                session
            }
        }
    };
    session.running.store(true, Ordering::SeqCst);
    let count = folders.len();
    let task_session = session.clone();
    let task_session_id = session_id.clone();
    let task_state = state.clone();
    tokio::spawn(async move {
        run_import(
            task_state,
            task_session,
            user,
            account,
            host,
            port,
            username,
            password,
            folders,
            task_session_id,
        )
        .await;
    });
    response(
        StatusCode::ACCEPTED,
        json!({"message":"Import started","session_id":session_id,"folders":count}),
    )
}

async fn import_stop(state: &MaillerState, request: Request, session_id: String) -> Response {
    if request.method() != Method::POST {
        return empty(StatusCode::METHOD_NOT_ALLOWED);
    }
    let user = match import_auth(state, request.headers(), true).await {
        Ok(user) => user,
        Err(response) => return response,
    };
    let session = {
        let sessions = state.sessions.lock().await;
        sessions
            .get(&session_id)
            .filter(|session| session.user_id == user && session.running.load(Ordering::SeqCst))
            .cloned()
    };
    let Some(session) = session else {
        return response(
            StatusCode::NOT_FOUND,
            json!({"success":false,"message":"No active import found with this session ID"}),
        );
    };
    session.emit(import_log(
        &session_id,
        "warning",
        "Stop requested, finishing current batch...",
    ));
    let _ = session.cancel.send(true);
    response(
        StatusCode::OK,
        json!({"success":true,"message":"Stop request sent. Import will stop after current batch."}),
    )
}

#[allow(clippy::too_many_arguments)]
async fn run_import(
    state: Arc<MaillerState>,
    session: Arc<ImportSession>,
    user: i32,
    account: i32,
    host: String,
    port: u16,
    username: String,
    password: String,
    folders: Vec<String>,
    session_id: String,
) {
    let mut cancel = session.cancel.subscribe();
    let total_folders = folders.len();
    session.emit(import_log(
        &session_id,
        "info",
        &format!("Starting import from {total_folders} folders (processing in batches of 10)"),
    ));
    let mut total_imported = 0;
    let mut total_skipped = 0;
    let mut results = Vec::new();
    let mut cancelled = false;
    for (index, folder) in folders.iter().enumerate() {
        if *cancel.borrow() {
            cancelled = true;
            session.emit(import_log(&session_id, "warning", "Import stopped by user"));
            break;
        }
        session.emit(import_log(
            &session_id,
            "info",
            &format!(
                "[{}/{}] Processing folder: {}",
                index + 1,
                total_folders,
                folder
            ),
        ));
        match import_one_folder(
            &state,
            &session,
            &session_id,
            user,
            account,
            &host,
            port,
            &username,
            &password,
            folder,
            &mut cancel,
        )
        .await
        {
            Ok(result) => {
                total_imported += result.imported;
                total_skipped += result.skipped;
                session.emit(import_log(
                    &session_id,
                    "success",
                    &format!(
                        "{}: {} imported, {} skipped",
                        result.name, result.imported, result.skipped
                    ),
                ));
                results.push(result);
            }
            Err(ImportFailure::Cancelled) => {
                cancelled = true;
                session.emit(import_log(&session_id, "warning", "Import stopped by user"));
                break;
            }
            Err(ImportFailure::Message(message)) => {
                session.emit(import_log(
                    &session_id,
                    "error",
                    &format!("{folder}: {message}"),
                ));
                results.push(FolderResult {
                    name: folder.clone(),
                    imported: 0,
                    skipped: 0,
                    error: Some(message),
                    cancelled: false,
                });
            }
        }
    }
    if cancelled {
        session.emit(import_log(
            &session_id,
            "warning",
            &format!(
                "Import stopped. Processed: {total_imported} imported, {total_skipped} skipped"
            ),
        ));
    } else {
        session.emit(import_log(
            &session_id,
            "success",
            &format!("Import complete! Total: {total_imported} imported, {total_skipped} skipped"),
        ));
    }
    let folder_results = results
        .iter()
        .map(|result| {
            json!({
                "name": result.name,
                "imported": result.imported,
                "skipped": result.skipped,
                "error": result.error,
                "cancelled": result.cancelled,
            })
        })
        .collect::<Vec<_>>();
    session.emit(import_complete(
        &session_id,
        json!({
            "total_imported": total_imported,
            "total_skipped": total_skipped,
            "folders": folder_results,
            "cancelled": cancelled,
        }),
    ));
    session.running.store(false, Ordering::SeqCst);
    state.sessions.lock().await.remove(&session_id);
}

#[allow(clippy::too_many_arguments)]
async fn import_one_folder(
    state: &MaillerState,
    session: &ImportSession,
    session_id: &str,
    user: i32,
    account: i32,
    host: &str,
    port: u16,
    username: &str,
    password: &str,
    folder: &str,
    cancel: &mut watch::Receiver<bool>,
) -> Result<FolderResult, ImportFailure> {
    let account_exists = {
        let database = state.database.lock().await;
        match database
            .query_opt(
                "SELECT id FROM email_accounts WHERE id=$1 AND user_id=$2",
                &[&account, &user],
            )
            .await
        {
            Ok(row) => row.is_some(),
            Err(error) => return Err(ImportFailure::Message(error.to_string())),
        }
    };
    if !account_exists {
        return Err(ImportFailure::Message("Invalid account".into()));
    }
    session.emit(import_log(
        session_id,
        "info",
        &format!("Connecting to {host}..."),
    ));
    let mut connection = cancelable(
        cancel,
        imap::ImapConnection::connect(host, port, username, password),
    )
    .await?;
    session.emit(import_log(
        session_id,
        "info",
        &format!("Connected! Opening folder: {folder}"),
    ));
    cancelable(cancel, connection.select(folder)).await?;
    session.emit(import_log(
        session_id,
        "info",
        &format!("Searching for emails in {folder}..."),
    ));
    let uids = cancelable(cancel, connection.search_all()).await?;
    session.emit(import_log(
        session_id,
        "info",
        &format!(
            "Found {} messages, will download and process in batches of 10...",
            uids.len()
        ),
    ));
    let mut imported = 0;
    let mut skipped = 0;
    for uid in uids {
        let raw = match cancelable(cancel, connection.fetch(uid)).await {
            Ok(raw) => raw,
            Err(ImportFailure::Cancelled) => return Err(ImportFailure::Cancelled),
            Err(ImportFailure::Message(_)) => {
                skipped += 1;
                continue;
            }
        };
        match store_imported_message(state, account, folder, host, uid, &raw).await {
            Ok(true) => imported += 1,
            Ok(false) => skipped += 1,
            Err(message) => {
                let _ = connection.logout().await;
                return Err(ImportFailure::Message(message));
            }
        }
    }
    connection.logout().await;
    Ok(FolderResult {
        name: folder.to_owned(),
        imported,
        skipped,
        error: None,
        cancelled: false,
    })
}

async fn cancelable<T, F>(cancel: &mut watch::Receiver<bool>, future: F) -> Result<T, ImportFailure>
where
    F: Future<Output = Result<T, String>>,
{
    if *cancel.borrow() {
        return Err(ImportFailure::Cancelled);
    }
    tokio::select! {
        changed = cancel.changed() => {
            let _ = changed;
            Err(ImportFailure::Cancelled)
        }
        result = future => result.map_err(ImportFailure::Message),
    }
}

async fn store_imported_message(
    state: &MaillerState,
    account: i32,
    folder: &str,
    host: &str,
    uid: u32,
    raw: &[u8],
) -> Result<bool, String> {
    let Some(message) = parse_imported_message(raw, uid, host) else {
        return Ok(false);
    };
    let database = state.database.lock().await;
    if database
        .query_opt(
            "SELECT 1 FROM messages WHERE account_id=$1 AND message_id=$2",
            &[&account, &message.message_id],
        )
        .await
        .map_err(|error| error.to_string())?
        .is_some()
    {
        return Ok(false);
    }
    let created = clock();
    database
        .execute(
            "INSERT INTO messages(account_id,message_id,from_address,to_addresses,cc_addresses,subject,body_text,body_html,received_date,folder,is_read,is_starred,created_at,raw_headers) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,false,false,$11,'{}'::jsonb)",
            &[
                &account,
                &message.message_id,
                &message.from,
                &message.to,
                &message.cc,
                &message.subject,
                &message.text,
                &message.html,
                &message.received,
                &folder,
                &created,
            ],
        )
        .await
        .map_err(|error| error.to_string())?;
    Ok(true)
}

fn parse_imported_message(raw: &[u8], uid: u32, host: &str) -> Option<ImportedMessage> {
    let mail = mailparse::parse_mail(raw).ok()?;
    let headers = mail.get_headers();
    let message_id = headers
        .get_first_value("Message-Id")
        .map(|value| {
            value
                .trim()
                .trim_start_matches('<')
                .trim_end_matches('>')
                .trim()
                .to_owned()
        })
        .filter(|value| !value.is_empty())
        .unwrap_or_else(|| format!("imported-{}-{}@{host}", Utc::now().timestamp_millis(), uid));
    let from = address(headers.get_first_value("From"));
    let to = address(headers.get_first_value("To"));
    let cc = address(headers.get_first_value("Cc"));
    let subject = headers
        .get_first_value("Subject")
        .filter(|value| !value.trim().is_empty())
        .unwrap_or_else(|| "(no subject)".into());
    let received = headers
        .get_first_value("Date")
        .and_then(|value| mailparse::dateparse(&value).ok())
        .and_then(|timestamp| chrono::DateTime::from_timestamp(timestamp, 0))
        .map_or_else(clock, |value| value.naive_utc());
    let (text, html) = mail_bodies(&mail);
    Some(ImportedMessage {
        message_id,
        from,
        to,
        cc,
        subject,
        text,
        html,
        received,
    })
}

fn address(value: Option<String>) -> String {
    value
        .and_then(|value| mailparse::addrparse(&value).ok())
        .map_or_else(String::new, |value| value.to_string())
}

fn mail_bodies(mail: &ParsedMail<'_>) -> (String, String) {
    if mail.ctype.mimetype.starts_with("multipart/") {
        let mut text = None;
        let mut html = None;
        for part in &mail.subparts {
            let (part_text, part_html) = mail_bodies(part);
            if text.is_none() && !part_text.is_empty() {
                text = Some(part_text);
            }
            if html.is_none() && !part_html.is_empty() {
                html = Some(part_html);
            }
        }
        (text.unwrap_or_default(), html.unwrap_or_default())
    } else {
        let body = mail.get_body().unwrap_or_default();
        if mail.ctype.mimetype.eq_ignore_ascii_case("text/plain") {
            (body, String::new())
        } else if mail.ctype.mimetype.eq_ignore_ascii_case("text/html") {
            (String::new(), body)
        } else {
            (String::new(), String::new())
        }
    }
}

fn import_log(session_id: &str, level: &str, message: &str) -> Value {
    json!({
        "session_id": session_id,
        "type": "log",
        "level": level,
        "message": message,
        "timestamp": Utc::now().to_rfc3339(),
        "results": Value::Null,
        "error": Value::Null,
    })
}

fn import_complete(session_id: &str, results: Value) -> Value {
    json!({
        "session_id": session_id,
        "type": "complete",
        "level": Value::Null,
        "message": Value::Null,
        "timestamp": Utc::now().to_rfc3339(),
        "results": results,
        "error": Value::Null,
    })
}

#[cfg(test)]
mod tests {
    use super::{validate_production_config, validate_production_database};
    use serde_json::json;

    #[test]
    fn production_database_accepts_external_postgres() {
        assert!(
            validate_production_database("postgresql://passi:secret@db.internal:5432/mailler")
                .is_ok()
        );
    }

    #[test]
    fn production_database_rejects_synthetic_query_and_fragment() {
        for url in [
            "postgresql://passi_contract:secret@db.internal:5432/mailler",
            "postgresql://passi:secret@db.internal:5432/passi_mailler_contract_0123456789abcdef0123456789abcdef",
            "postgresql://passi:secret@db.internal:5432/mailler?sslmode=require",
            "postgresql://passi:secret@db.internal:5432/mailler#fragment",
        ] {
            assert!(validate_production_database(url).is_err(), "{url}");
        }
    }

    #[test]
    fn production_config_accepts_fixed_identity_without_run() {
        let config = json!({
            "applicationName": "Mailler.Api",
            "basePath": "",
            "cookieName": ".AspNetCore.Cookies",
        });
        assert!(validate_production_config(&config).is_ok());
    }

    #[test]
    fn production_config_rejects_run_and_identity_drift() {
        let with_run = json!({
            "run": "0123456789abcdef0123456789abcdef",
            "applicationName": "Mailler.Api",
            "basePath": "",
            "cookieName": ".AspNetCore.Cookies",
        });
        assert!(validate_production_config(&with_run).is_err());
        let wrong_cookie = json!({
            "applicationName": "Mailler.Api",
            "basePath": "",
            "cookieName": ".Other.Cookies",
        });
        assert!(validate_production_config(&wrong_cookie).is_err());
    }
}
