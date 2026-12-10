//! Admin reads and request-cookie logout under an isolated synthetic capability.
use crate::admin_cookie::{AdminCookieKeys, CookieTicket, KeyRing, RenewedCookie};
use axum::{
    Router,
    body::Body,
    extract::{Request, State},
    http::{HeaderMap, Method, StatusCode, header},
    middleware::{self, Next},
    response::{IntoResponse, Response},
};
use chrono::{DateTime, SecondsFormat, Utc};
use serde::Deserialize;
use serde_json::{Value, json};
use std::{net::SocketAddr, sync::Arc};
use tokio::sync::Mutex;

pub struct AdminState {
    database: tokio_postgres::Client,
    key_database: tokio_postgres::Client,
    keys: Arc<KeyRing>,
    refresh_gate: Mutex<()>,
    auto_refresh_until: DateTime<Utc>,
}
#[derive(Clone, Copy, PartialEq, Eq)]
enum Mode {
    Contract,
    Production,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct Config {
    #[serde(default)]
    run: Option<String>,
    postgres_url: String,
    application_name: String,
    scheme: String,
    cookie_name: String,
    key_source: String,
}

fn validate_config(config: &Config, mode: Mode) -> Result<(), &'static str> {
    let url = url::Url::parse(&config.postgres_url).map_err(|_| "Invalid Admin PostgreSQL URL")?;
    match mode {
        Mode::Contract => {
            let Some(run) = config.run.as_deref() else {
                return Err("Admin requires isolated synthetic configuration");
            };
            let hex32 = |s: &str| {
                s.len() == 32
                    && s.bytes()
                        .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
            };
            if !hex32(run)
                || config.application_name != "PassiApp"
                || config.scheme != "Cookies"
                || config.cookie_name != ".AspNetCore.Cookies"
                || config.key_source != "database"
                || url.scheme() != "postgresql"
                || url.host_str() != Some("127.0.0.1")
                || !url.port().is_some_and(|p| p > 1024 && p != 5432)
                || url.path() != format!("/passi_admin_contract_{run}")
                || url.username() != "passi_contract"
                || !url.password().is_some_and(hex32)
                || url.query().is_some()
                || url.fragment().is_some()
            {
                return Err("Admin requires isolated synthetic configuration");
            }
        }
        Mode::Production => {
            if config.run.is_some() {
                return Err("Admin production config must omit run");
            }
            if config.application_name != "PassiApp"
                || config.scheme != "Cookies"
                || config.cookie_name != ".AspNetCore.Cookies"
                || config.key_source != "database"
            {
                return Err("Admin production identity is invalid");
            }
            let database = url.path().trim_start_matches('/');
            if url.scheme() != "postgresql"
                || url.host_str().is_none_or(str::is_empty)
                || database.is_empty()
                || url.username().is_empty()
                || url.password().is_none_or(str::is_empty)
                || url.query().is_some()
                || url.fragment().is_some()
            {
                return Err("Admin production PostgreSQL URL is invalid");
            }
            if url.username() == "passi_contract" || database.starts_with("passi_admin_contract_") {
                return Err("Admin production config cannot use synthetic database");
            }
        }
    }
    Ok(())
}

fn load_config(path: &std::path::Path, mode: Mode) -> Result<Config, &'static str> {
    if std::fs::metadata(path)
        .map_err(|_| "Cannot read Admin config")?
        .len()
        > 1_048_576
    {
        return Err("Admin config too large");
    }
    let bytes = std::fs::read(path).map_err(|_| "Cannot read Admin config")?;
    let bytes = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]).unwrap_or(&bytes);
    let config: Config = serde_json::from_slice(bytes).map_err(|_| "Invalid Admin config")?;
    validate_config(&config, mode)?;
    Ok(config)
}

impl AdminState {
    pub async fn from_environment(address: SocketAddr) -> Result<Option<Self>, &'static str> {
        let contract = std::env::var_os("PASSI_CONTRACT_ADMIN_CONFIG");
        let production = std::env::var_os("PASSI_ADMIN_CONFIG");
        let (path, mode) = match (contract, production) {
            (Some(_), Some(_)) => {
                return Err("Both Admin contract and production config are set");
            }
            (Some(path), None) => (path, Mode::Contract),
            (None, Some(path)) => (path, Mode::Production),
            (None, None) => return Ok(None),
        };
        if mode == Mode::Contract && !address.ip().is_loopback() {
            return Err("Admin contract host must bind loopback");
        }
        let config = load_config(std::path::Path::new(&path), mode)?;
        let (database, connection) =
            tokio_postgres::connect(&config.postgres_url, tokio_postgres::NoTls)
                .await
                .map_err(|_| match mode {
                    Mode::Contract => "Cannot connect isolated Admin database",
                    Mode::Production => "Cannot connect Admin database",
                })?;
        tokio::spawn(async move {
            let _ = connection.await;
        });
        // Key discovery must progress independently of a blocked endpoint query.
        let (mut key_database, key_connection) =
            tokio_postgres::connect(&config.postgres_url, tokio_postgres::NoTls)
                .await
                .map_err(|_| match mode {
                    Mode::Contract => "Cannot connect isolated Admin key repository",
                    Mode::Production => "Cannot connect Admin key repository",
                })?;
        tokio::spawn(async move {
            let _ = key_connection.await;
        });
        if mode == Mode::Production
            && crate::admin_cookie::ensure_active_key(&mut key_database, Utc::now()).await?
        {
            crate::observability::event(
                "dataprotection_key_rotated",
                serde_json::json!({"scope": "admin_startup"}),
            );
        }
        let auto_refresh_until = Utc::now() + chrono::Duration::minutes(2);
        let keys = KeyRing::new(Self::load_keys(&key_database).await?);
        if mode == Mode::Production {
            const KEYS_QUERY: &str = "SELECT CASE WHEN octet_length(\"Xml\") <= 16384 THEN \"Xml\" END FROM \"DataProtectionKeys\" ORDER BY \"Id\" DESC LIMIT 32";
            crate::admin_cookie::spawn_refresh_with_rotation(
                config.postgres_url.clone(),
                KEYS_QUERY,
                Arc::clone(&keys),
                true,
            );
        }
        Ok(Some(Self {
            database,
            key_database,
            keys,
            refresh_gate: Mutex::new(()),
            auto_refresh_until,
        }))
    }

    async fn load_keys(database: &tokio_postgres::Client) -> Result<AdminCookieKeys, &'static str> {
        let rows = database.query("SELECT CASE WHEN octet_length(\"Xml\") <= 16384 THEN \"Xml\" END FROM \"DataProtectionKeys\" ORDER BY \"Id\" DESC LIMIT 32", &[])
            .await.map_err(|_| "Cannot read isolated cookie key repository")?;
        if rows.is_empty() || rows.len() > 32 {
            return Err("Unsupported cookie repository size");
        }
        let records = rows
            .iter()
            .map(|row| {
                row.get::<_, Option<String>>(0)
                    .ok_or("Missing or oversized cookie key XML")
            })
            .collect::<Result<Vec<_>, _>>()?;
        AdminCookieKeys::from_database_records(&records, Utc::now())
    }

    async fn keys_for_cookie(&self, cookie: &str) -> Option<Arc<AdminCookieKeys>> {
        let id = AdminCookieKeys::envelope_key_id(cookie)?;
        let keys = self.keys.current();
        if keys.contains_key(id) || Utc::now() >= self.auto_refresh_until {
            return Some(keys);
        }
        // Known-key requests can keep using the cached snapshot while a reload
        // runs. Racing requests discovering the same new key share its result.
        let _refresh = self.refresh_gate.lock().await;
        let keys = self.keys.current();
        if keys.contains_key(id) {
            return Some(keys);
        }
        // Failed refresh is an authentication failure for this request, without
        // losing the last complete keyring or extending the startup window.
        let refreshed = Self::load_keys(&self.key_database).await.ok()?;
        self.keys.replace(refreshed);
        Some(self.keys.current())
    }
}

pub fn with_admin(router: Router, state: AdminState) -> Router {
    router.layer(middleware::from_fn_with_state(Arc::new(state), dispatch))
}

async fn dispatch(State(state): State<Arc<AdminState>>, request: Request, next: Next) -> Response {
    let path = request.uri().path().trim_end_matches('/');
    let logout = path.eq_ignore_ascii_case("/passiapi/api/Admin/Logout");
    if !logout && !path.eq_ignore_ascii_case("/passiapi/api/Admin/GetUsers") {
        return next.run(request).await;
    }
    // Authentication and sliding renewal precede endpoint selection and policy.
    let cookie = cookie(request.headers());
    let keys = match cookie.as_deref() {
        Some(cookie) => state.keys_for_cookie(cookie).await,
        None => None,
    };
    // Repository discovery can await I/O. Cookie expiry is checked only after
    // unprotect/key discovery, matching CookieAuthenticationHandler.
    let now = Utc::now();
    let ticket = keys
        .as_ref()
        .and_then(|keys| keys.authenticate(cookie.as_deref().expect("keys require a cookie"), now));
    let renewal = ticket
        .as_ref()
        .map(|ticket| ticket.prepare_renewal(now))
        .transpose();
    let renewal = match renewal {
        Ok(renewal) => renewal.flatten(),
        Err(message) => {
            let mut response = failure(message);
            response.headers_mut().insert(
                "X-Correlation-Id",
                crate::http::correlation_id(request.headers()),
            );
            return response;
        }
    };
    let mut response = if request.method() != Method::GET {
        let mut response = StatusCode::METHOD_NOT_ALLOWED.into_response();
        response
            .headers_mut()
            .insert(header::ALLOW, "GET".parse().unwrap());
        response
    } else if logout {
        logout_response(request.headers())
    } else {
        users(
            &state,
            request.headers(),
            request.uri().path(),
            request.uri().query(),
            ticket.as_ref(),
        )
        .await
    };
    if let Some(renewal) = renewal {
        // RequestRefresh captures timestamps during authentication; FinishResponse
        // protects with the current ring, even if the original key was revoked
        // while the already-authenticated endpoint was running.
        let current_keys = state.keys.current();
        response = match current_keys.protect_renewal(renewal, Utc::now()) {
            Ok(cookie) => apply_renewal(response, cookie),
            Err(message) => failure(message),
        };
    }
    let correlation = crate::http::correlation_id(request.headers());
    response
        .headers_mut()
        .insert("X-Correlation-Id", correlation);
    response
}

fn logout_response(headers: &HeaderMap) -> Response {
    let mut response = StatusCode::FOUND.into_response();
    response
        .headers_mut()
        .insert(header::LOCATION, "/".parse().unwrap());
    // Request.Cookies is case-insensitive; preserve the first spelling of each
    // parsed key. Deleting these browser cookies does not revoke the ticket.
    let mut names: Vec<&str> = Vec::new();
    for value in headers.get_all(header::COOKIE) {
        let Ok(value) = value.to_str() else { continue };
        for pair in value.split(';') {
            let Some((name, _)) = pair.trim().split_once('=') else {
                continue;
            };
            if name.is_empty()
                || !name
                    .bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b"!#$%&'*+-.^_`|~".contains(&b))
                || names
                    .iter()
                    .any(|existing| existing.eq_ignore_ascii_case(name))
            {
                continue;
            }
            names.push(name);
            let value = format!("{name}=; expires=Thu, 01 Jan 1970 00:00:00 GMT; path=/; secure");
            response.headers_mut().append(
                header::SET_COOKIE,
                value.parse().expect("validated cookie name"),
            );
        }
    }
    response
}

fn apply_renewal(mut response: Response, renewal: RenewedCookie) -> Response {
    let mut attributes = String::new();
    if let Some(expires) = renewal.expires {
        attributes.push_str(&format!(
            "; expires={}",
            expires.format("%a, %d %b %Y %H:%M:%S GMT")
        ));
    }
    attributes.push_str("; path=/passiapi; samesite=lax; httponly");
    let name = ".AspNetCore.Cookies";
    let template_len = name.len() + 1 + attributes.len();
    let mut cookies = Vec::new();
    if template_len + renewal.value.len() < 4050 {
        cookies.push(format!("{name}={}{attributes}", renewal.value));
    } else {
        let chunk_size = 4050 - template_len - 3;
        let count = renewal.value.len().div_ceil(chunk_size);
        cookies.push(format!("{name}=chunks-{count}{attributes}"));
        for (index, chunk) in renewal.value.as_bytes().chunks(chunk_size).enumerate() {
            let value = std::str::from_utf8(chunk).expect("base64 cookie is ASCII");
            cookies.push(format!("{name}C{}={value}{attributes}", index + 1));
        }
    }
    for cookie in cookies {
        let Ok(value) = cookie.parse() else {
            return failure("Invalid renewal cookie header");
        };
        response.headers_mut().append(header::SET_COOKIE, value);
    }
    response
        .headers_mut()
        .insert(header::CACHE_CONTROL, "no-cache,no-store".parse().unwrap());
    response
        .headers_mut()
        .insert(header::PRAGMA, "no-cache".parse().unwrap());
    response.headers_mut().insert(
        header::EXPIRES,
        "Thu, 01 Jan 1970 00:00:00 GMT".parse().unwrap(),
    );
    response
}

fn cookie(headers: &HeaderMap) -> Option<String> {
    let mut values = std::collections::BTreeMap::new();
    for header in headers.get_all(header::COOKIE) {
        for pair in header.to_str().ok()?.split(';') {
            if let Some((key, value)) = pair.trim().split_once('=') {
                values.insert(key.to_ascii_lowercase(), value.trim_matches('"'));
            }
        }
    }
    let value = *values.get(".aspnetcore.cookies")?;
    if let Some(count) = value.strip_prefix("chunks-") {
        let count = count.parse::<usize>().ok()?;
        if !(1..=64).contains(&count) {
            return None;
        }
        let mut result = String::new();
        for index in 1..=count {
            result.push_str(values.get(format!(".aspnetcore.cookiesc{index}").as_str())?);
            if result.len() > 131_072 {
                return None;
            }
        }
        Some(result)
    } else {
        Some(value.to_owned())
    }
}

fn challenge(headers: &HeaderMap, path: &str, query: Option<&str>, forbidden: bool) -> Response {
    let mut response = if forbidden {
        StatusCode::FORBIDDEN
    } else {
        StatusCode::UNAUTHORIZED
    }
    .into_response();
    let Some(host) = headers.get(header::HOST).and_then(|h| h.to_str().ok()) else {
        return response;
    };
    let return_url = match query {
        Some(query) => format!("{path}?{query}"),
        None => path.to_owned(),
    };
    let escaped: String = return_url
        .bytes()
        .map(|b| {
            if b.is_ascii_alphanumeric() || matches!(b, b'-' | b'.' | b'_' | b'~') {
                (b as char).to_string()
            } else {
                format!("%{b:02X}")
            }
        })
        .collect();
    let target = if forbidden {
        "Home/Error"
    } else {
        "Account/Login"
    };
    if let Ok(location) = format!("http://{host}/passiapi/{target}?ReturnUrl={escaped}").parse() {
        response.headers_mut().insert(header::LOCATION, location);
    }
    response
}

fn unauthorized(headers: &HeaderMap) -> Response {
    crate::http_format::encoded(StatusCode::UNAUTHORIZED,
        json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.2","title":"Unauthorized","status":401,"traceId":uuid::Uuid::new_v4().to_string()}).to_string(),
        "application/problem+json",headers)
}

async fn users(
    state: &AdminState,
    headers: &HeaderMap,
    path: &str,
    query: Option<&str>,
    ticket: Option<&CookieTicket>,
) -> Response {
    let Some(ticket) = ticket else {
        return challenge(headers, path, query, false);
    };
    if !ticket.is_authenticated() {
        return challenge(headers, path, query, true);
    }
    let Some(name) = ticket.name_identifier() else {
        return unauthorized(headers);
    };
    match state
        .database
        .query_one(
            "SELECT EXISTS(SELECT 1 FROM \"Admins\" WHERE \"Email\"=$1)",
            &[&name],
        )
        .await
    {
        Ok(row) if row.get::<_, bool>(0) => (),
        Ok(_) => return unauthorized(headers),
        Err(_) => return failure("Admin database operation failed"),
    }
    let raw = url::form_urlencoded::parse(query.unwrap_or("").as_bytes())
        .find(|(k, _)| k.eq_ignore_ascii_case("page"))
        .map(|(_, v)| v.into_owned());
    let page = match raw.as_ref().map(|v| v.trim().parse::<i32>()) {
        None => 0,
        Some(Ok(page)) => page,
        Some(Err(_)) => {
            let raw = raw.unwrap();
            let wording = if raw.is_empty() {
                "invalid"
            } else {
                "not valid"
            };
            let body = json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{"page":[format!("The value '{raw}' is {wording}.")]},"traceId":uuid::Uuid::new_v4().to_string()});
            return crate::http_format::encoded(
                StatusCode::BAD_REQUEST,
                body.to_string(),
                "application/problem+json",
                headers,
            );
        }
    };
    let offset = i64::from(page.wrapping_mul(100));
    let rows = match state.database.query(QUERY, &[&offset]).await {
        Ok(rows) => rows,
        Err(error) if error.code().is_some_and(|c| c.code() == "2201X") => {
            return failure("2201X: OFFSET must not be negative");
        }
        Err(_) => return failure("Admin database operation failed"),
    };
    let mut result = Vec::new();
    for row in rows {
        let text: String = row.get(0);
        let Ok(value) = serde_json::from_str::<Value>(&text) else {
            return failure("Admin projection failed");
        };
        result.push(project_user(&value));
    }
    crate::http_format::json(StatusCode::OK, json!(result), headers)
}

fn failure(message: &str) -> Response {
    let mut response = Response::new(Body::from(
        json!({"Data":null,"Succeeded":false,"errors":message}).to_string(),
    ));
    *response.status_mut() = StatusCode::INTERNAL_SERVER_ERROR;
    response
        .headers_mut()
        .insert(header::CONTENT_TYPE, "application/json".parse().unwrap());
    response
}

// Every selected entity is projected through an allowlist matching ObjectMapper.
// PrivateCert and mutable audit fields can never enter the response.
fn project(value: &Value, fields: &[(&str, &str)]) -> Value {
    if value.is_null() {
        return Value::Null;
    }
    let mut output = serde_json::Map::new();
    for (from, to) in fields {
        let mut field = value.get(*from).cloned().unwrap_or(Value::Null);
        if (*from == "CreationTime" || *from == "ExpirationTime")
            && let Some(s) = field.as_str()
            && let Ok(time) = DateTime::parse_from_rfc3339(s)
        {
            let formatted = time
                .with_timezone(&Utc)
                .to_rfc3339_opts(SecondsFormat::AutoSi, true);
            // System.Text.Json trims fractional trailing zeros, unlike AutoSi.
            field = Value::String(if formatted.contains('.') {
                format!(
                    "{}Z",
                    formatted
                        .trim_end_matches('Z')
                        .trim_end_matches('0')
                        .trim_end_matches('.')
                )
            } else {
                formatted
            });
        }
        output.insert((*to).to_owned(), field);
    }
    Value::Object(output)
}
fn one(value: &Value, fields: &[(&str, &str)]) -> Value {
    if value.is_null() {
        json!([])
    } else {
        json!([project(value, fields)])
    }
}
fn project_user(value: &Value) -> Value {
    let mut user = project(
        &value["user"],
        &[
            ("CreationTime", "creationTime"),
            ("Id", "id"),
            ("EmailHash", "emailHash"),
            ("Guid", "guid"),
            ("DeviceId", "deviceId"),
        ],
    );
    user["device"] = project(
        &value["device"],
        &[
            ("Id", "id"),
            ("DeviceId", "deviceId"),
            ("NotificationToken", "notificationToken"),
            ("Platform", "platform"),
            ("CreationTime", "creationTime"),
        ],
    );
    user["certificates"] = one(
        &value["certificate"],
        &[
            ("Thumbprint", "thumbprint"),
            ("UserId", "userId"),
            ("PublicCert", "publicCert"),
            ("ParentCertSignature", "parentCertSignature"),
            ("ParentCertId", "parentCertId"),
            ("CreationTime", "creationTime"),
        ],
    );
    user["invitations"] = one(
        &value["invitation"],
        &[
            ("CreationTime", "creationTime"),
            ("Id", "id"),
            ("UserId", "userId"),
            ("Code", "code"),
            ("IsConfirmed", "isConfirmed"),
        ],
    );
    let mut sessions = one(
        &value["session"],
        &[
            ("CreationTime", "creationTime"),
            ("Guid", "guid"),
            ("UserId", "userId"),
            ("Status", "status"),
            ("SignedHashNew", "signedHash"),
            ("ExpirationTime", "expirationTime"),
        ],
    );
    if let Some(session) = sessions.as_array_mut().and_then(|a| a.first_mut()) {
        for name in [
            "clientId",
            "randomString",
            "publicCertThumbprint",
            "checkColor",
            "returnUrl",
            "errorMessage",
        ] {
            session[name] = Value::Null;
        }
    }
    user["sessionUsers"] = sessions;
    user
}

const QUERY: &str = r#"
SELECT jsonb_build_object('user',to_jsonb(u),'device',to_jsonb(d),
 'certificate',(SELECT to_jsonb(c) FROM "Certificates" c WHERE c."UserId"=u."Id" ORDER BY c."CreationTime" DESC LIMIT 1),
 'invitation',(SELECT to_jsonb(i) FROM "Invitations" i WHERE i."UserId"=u."Id" ORDER BY i."CreationTime" DESC LIMIT 1),
 'session',(SELECT to_jsonb(s) FROM "Sessions" s WHERE s."UserId"=u."Id" ORDER BY s."CreationTime" DESC LIMIT 1))::text
FROM (SELECT * FROM "Users" ORDER BY "CreationTime" DESC LIMIT 100 OFFSET $1) u
LEFT JOIN "Devices" d ON d."Id"=u."DeviceId" ORDER BY u."CreationTime" DESC
"#;

#[cfg(test)]
mod tests {
    use super::{Config, Mode, load_config, validate_config};

    const RUN: &str = "0123456789abcdef0123456789abcdef";

    fn config(run: Option<&str>, postgres_url: &str) -> Config {
        Config {
            run: run.map(str::to_owned),
            postgres_url: postgres_url.to_owned(),
            application_name: "PassiApp".to_owned(),
            scheme: "Cookies".to_owned(),
            cookie_name: ".AspNetCore.Cookies".to_owned(),
            key_source: "database".to_owned(),
        }
    }

    fn contract_url() -> String {
        format!("postgresql://passi_contract:{RUN}@127.0.0.1:15432/passi_admin_contract_{RUN}")
    }

    #[test]
    fn contract_config_accepts_synthetic_database() {
        assert!(validate_config(&config(Some(RUN), &contract_url()), Mode::Contract).is_ok());
    }

    #[test]
    fn contract_config_requires_run() {
        assert!(validate_config(&config(None, &contract_url()), Mode::Contract).is_err());
    }

    #[test]
    fn production_config_accepts_external_database() {
        let config = config(None, "postgresql://passi:secret@db.internal:5432/passi");
        assert!(validate_config(&config, Mode::Production).is_ok());
    }

    #[test]
    fn production_config_rejects_run_identity() {
        let config = config(
            Some(RUN),
            "postgresql://passi:secret@db.internal:5432/passi",
        );
        assert!(validate_config(&config, Mode::Production).is_err());
    }

    #[test]
    fn production_config_rejects_synthetic_database_identity() {
        for url in [
            "postgresql://passi_contract:secret@db.internal:5432/passi".to_owned(),
            format!("postgresql://passi:secret@db.internal:5432/passi_admin_contract_{RUN}"),
        ] {
            assert!(validate_config(&config(None, &url), Mode::Production).is_err());
        }
    }

    #[test]
    fn production_config_rejects_query_and_fragment() {
        for suffix in ["?sslmode=require", "#fragment"] {
            let url = format!("postgresql://passi:secret@db.internal:5432/passi{suffix}");
            assert!(validate_config(&config(None, &url), Mode::Production).is_err());
        }
    }

    #[test]
    fn production_config_rejects_identity_drift() {
        let mut config = config(None, "postgresql://passi:secret@db.internal:5432/passi");
        config.cookie_name = ".Other.Cookies".to_owned();
        assert!(validate_config(&config, Mode::Production).is_err());
    }

    #[test]
    fn load_config_accepts_utf8_bom() {
        let path = std::env::temp_dir().join(format!(
            "passi-admin-production-config-{}.json",
            std::process::id()
        ));
        let mut bytes = vec![0xEF, 0xBB, 0xBF];
        bytes.extend_from_slice(
            br#"{"postgresUrl":"postgresql://passi:secret@db.internal:5432/passi","applicationName":"PassiApp","scheme":"Cookies","cookieName":".AspNetCore.Cookies","keySource":"database"}"#,
        );
        std::fs::write(&path, bytes).unwrap();
        let result = load_config(&path, Mode::Production);
        let _ = std::fs::remove_file(&path);
        assert!(result.is_ok());
    }
}
