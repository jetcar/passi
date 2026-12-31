//! Admin reads and request-cookie logout under an isolated synthetic capability.
use crate::admin_cookie::{AdminCookieKeys, CookieTicket, KeyRing, RenewedCookie};
use axum::{
    Router,
    body::{Body, to_bytes},
    extract::{Request, State},
    http::{HeaderMap, Method, StatusCode, header},
    middleware::{self, Next},
    response::{IntoResponse, Response},
};
use chrono::{DateTime, SecondsFormat, Utc};
use serde::Deserialize;
use serde_json::{Value, json};
use std::{net::SocketAddr, sync::Arc};
use subtle::ConstantTimeEq;
use tokio::sync::Mutex;

pub struct AdminState {
    database: crate::pg_pool::ReconnectingClient,
    key_database: crate::pg_pool::ReconnectingClient,
    keys: Arc<KeyRing>,
    web_keys: Option<Arc<KeyRing>>,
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
    #[serde(default)]
    web_key_postgres_url: Option<String>,
    application_name: String,
    scheme: String,
    cookie_name: String,
    key_source: String,
}

fn validate_production_postgres_url(raw: &str) -> Result<(), &'static str> {
    let url = url::Url::parse(raw).map_err(|_| "Invalid Admin PostgreSQL URL")?;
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
    Ok(())
}

fn validate_config(config: &Config, mode: Mode) -> Result<(), &'static str> {
    let url = url::Url::parse(&config.postgres_url).map_err(|_| "Invalid Admin PostgreSQL URL")?;
    match mode {
        Mode::Contract => {
            if config.web_key_postgres_url.is_some() {
                return Err("Admin contract config cannot set webKeyPostgresUrl");
            }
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
            validate_production_postgres_url(&config.postgres_url)?;
            if let Some(web_url) = config.web_key_postgres_url.as_deref() {
                validate_production_postgres_url(web_url)?;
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
            crate::pg_pool::connect(&config.postgres_url, tokio_postgres::NoTls)
                .await
                .map_err(|_| match mode {
                    Mode::Contract => "Cannot connect isolated Admin database",
                    Mode::Production => "Cannot connect Admin database",
                })?;
        tokio::spawn(async move {
            let _ = connection.await;
        });
        // Key discovery must progress independently of a blocked endpoint query.
        let (key_database, key_connection) =
            crate::pg_pool::connect(&config.postgres_url, tokio_postgres::NoTls)
                .await
                .map_err(|_| match mode {
                    Mode::Contract => "Cannot connect isolated Admin key repository",
                    Mode::Production => "Cannot connect Admin key repository",
                })?;
        tokio::spawn(async move {
            let _ = key_connection.await;
        });
        let rotated = if mode == Mode::Production {
            let mut key_database = key_database.write().await;
            crate::admin_cookie::ensure_active_key(&mut key_database, Utc::now()).await?
        } else {
            false
        };
        if rotated {
            crate::observability::event(
                "dataprotection_key_rotated",
                serde_json::json!({"scope": "admin_startup"}),
            );
        }
        let auto_refresh_until = Utc::now() + chrono::Duration::minutes(2);
        let keys = KeyRing::new(Self::load_keys(&key_database).await?);
        const KEYS_QUERY: &str = "SELECT CASE WHEN octet_length(\"Xml\") <= 16384 THEN \"Xml\" END FROM \"DataProtectionKeys\" ORDER BY \"Id\" DESC LIMIT 32";
        if mode == Mode::Production {
            crate::admin_cookie::spawn_refresh_with_rotation(
                config.postgres_url.clone(),
                KEYS_QUERY,
                Arc::clone(&keys),
                true,
            );
        }
        let web_keys = if let Some(web_url) = config.web_key_postgres_url.clone() {
            let (web_db, web_conn) = crate::pg_pool::connect(&web_url, tokio_postgres::NoTls)
                .await
                .map_err(|_| "Cannot connect WebApp cookie key repository")?;
            tokio::spawn(async move {
                let _ = web_conn.await;
            });
            let ring = KeyRing::new(Self::load_keys(&web_db).await?);
            if mode == Mode::Production {
                crate::admin_cookie::spawn_refresh_with_rotation(
                    web_url,
                    KEYS_QUERY,
                    Arc::clone(&ring),
                    false,
                );
            }
            Some(ring)
        } else {
            None
        };
        Ok(Some(Self {
            database,
            key_database,
            keys,
            web_keys,
            refresh_gate: Mutex::new(()),
            auto_refresh_until,
        }))
    }

    async fn load_keys(
        database: &crate::pg_pool::ReconnectingClient,
    ) -> Result<AdminCookieKeys, &'static str> {
        let database = database.read().await;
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
    let correlation_id = crate::http::correlation_id(request.headers());
    let path = request.uri().path().trim_end_matches('/');
    let logout = path.eq_ignore_ascii_case("/passiapi/api/Admin/Logout");
    let users_legacy = path.eq_ignore_ascii_case("/passiapi/api/Admin/GetUsers");
    let users_api = path.eq_ignore_ascii_case("/passiapi/api/Admin/Users")
        || path
            .to_ascii_lowercase()
            .starts_with("/passiapi/api/admin/users/");
    let self_service_api = path
        .to_ascii_lowercase()
        .starts_with("/passiapi/api/useraccess/services/");
    if !logout && !users_legacy && !users_api && !self_service_api {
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
            response
                .headers_mut()
                .insert("X-Correlation-Id", correlation_id);
            return response;
        }
    };
    let allowed_method =
        request.method() == Method::GET || (users_api && request.method() == Method::PUT);
    let mut response = if !allowed_method {
        let mut response = StatusCode::METHOD_NOT_ALLOWED.into_response();
        response.headers_mut().insert(
            header::ALLOW,
            if users_api { "GET, PUT" } else { "GET" }.parse().unwrap(),
        );
        response
    } else if logout {
        logout_response(request.headers())
    } else if self_service_api {
        self_service_access(&state, request.headers(), request.uri().path()).await
    } else if users_api {
        manage_users(&state, request).await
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
    response
        .headers_mut()
        .insert("X-Correlation-Id", correlation_id);
    response
}

const SERVICE_IDS: [&str; 9] = crate::user_access::ALL_SERVICE_IDS;
const ADMIN_USERS_PATH: &str = "/passiapi/api/Admin/Users";
const CSRF_COOKIE: &str = "PassiAdminCsrf";
const WEB_AUTH_PURPOSES: [&str; 4] = [
    "WebApp",
    "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware",
    "Cookies",
    "v2",
];

fn admin_actor(ticket: &CookieTicket) -> Option<&str> {
    ticket
        .identities
        .iter()
        .flat_map(|identity| &identity.claims)
        .find(|(kind, value)| {
            !value.trim().is_empty()
                && (kind.eq_ignore_ascii_case(
                    "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress",
                ) || kind.eq_ignore_ascii_case("email"))
        })
        .map(|(_, value)| value.as_str())
        .or_else(|| ticket.name_identifier())
        .or_else(|| {
            ticket
                .identities
                .iter()
                .flat_map(|identity| &identity.claims)
                .find(|(kind, value)| !value.trim().is_empty() && kind.eq_ignore_ascii_case("sub"))
                .map(|(_, value)| value.as_str())
        })
}

async fn authenticate_session_actor(state: &AdminState, headers: &HeaderMap) -> Option<String> {
    let session_cookie = cookie(headers)?;
    let keys = state.keys_for_cookie(&session_cookie).await;
    let now = Utc::now();
    let ticket = keys
        .as_ref()
        .and_then(|keys| {
            keys.authenticate(&session_cookie, now).or_else(|| {
                keys.authenticate_with_purposes(&session_cookie, &WEB_AUTH_PURPOSES, now)
            })
        })
        .or_else(|| {
            let web_keys = state.web_keys.as_ref()?.current();
            web_keys.authenticate_with_purposes(&session_cookie, &WEB_AUTH_PURPOSES, now)
        });
    let ticket = ticket.as_ref().filter(|ticket| ticket.is_authenticated())?;
    admin_actor(ticket).map(str::to_owned)
}

fn parse_self_service_target(path: &str) -> Result<&'static str, StatusCode> {
    let segments = path.trim_end_matches('/').split('/').collect::<Vec<_>>();
    if segments.len() != 6
        || !segments[1].eq_ignore_ascii_case("passiapi")
        || !segments[2].eq_ignore_ascii_case("api")
        || !segments[3].eq_ignore_ascii_case("UserAccess")
        || !segments[4].eq_ignore_ascii_case("services")
    {
        return Err(StatusCode::NOT_FOUND);
    }
    SERVICE_IDS
        .iter()
        .copied()
        .find(|known| *known == segments[5])
        .ok_or(StatusCode::NOT_FOUND)
}

async fn self_service_access(state: &AdminState, headers: &HeaderMap, path: &str) -> Response {
    let service = match parse_self_service_target(path) {
        Ok(service) => service,
        Err(status) => {
            return crate::http_format::json(status, json!({"error":"not_found"}), headers);
        }
    };
    let Some(actor) = authenticate_session_actor(state, headers).await else {
        return unauthorized(headers);
    };
    let default_enabled = crate::user_access::default_service_enabled(service);
    let allowed = match state
        .database
        .query_one(
            r#"SELECT COALESCE(COUNT(DISTINCT u."Id") = 1 AND BOOL_AND(
                NOT COALESCE(a."IsSuspended", false)
                AND COALESCE((SELECT i."IsConfirmed" FROM "Invitations" i
                    WHERE i."UserId"=u."Id" ORDER BY i."CreationTime" DESC, i."Id" DESC LIMIT 1), true)
                AND COALESCE(g."IsEnabled", $3)
            ), false)
            FROM "Users" u
            LEFT JOIN "UserAccountAccess" a ON a."UserId"=u."Id"
            LEFT JOIN "UserServiceAccess" g ON g."UserId"=u."Id" AND g."ServiceId"=$2
            WHERE lower(u."EmailHash")=lower($1)"#,
            &[&actor, &service, &default_enabled],
        )
        .await
    {
        Ok(row) => row.get::<_, bool>(0),
        Err(_) => return failure("User access database operation failed"),
    };
    let mut response = crate::http_format::json(
        StatusCode::OK,
        json!({"allowed": allowed, "service": service, "email": actor}),
        headers,
    );
    response
        .headers_mut()
        .insert(header::CACHE_CONTROL, "no-store".parse().unwrap());
    response
}

async fn manage_users(state: &AdminState, request: Request) -> Response {
    let method = request.method().clone();
    let uri = request.uri().clone();
    let headers = request.headers().clone();
    let cookie_value = cookie_named(&headers, CSRF_COOKIE);
    let cookie_value = cookie_value.and_then(|v| v.parse::<String>().ok());
    let Some(actor) = authenticate_session_actor(state, &headers).await else {
        return unauthorized(&headers);
    };
    match state
        .database
        .query_one(
            "SELECT EXISTS(SELECT 1 FROM \"Admins\" WHERE lower(\"Email\")=lower($1))",
            &[&actor],
        )
        .await
    {
        Ok(row) if row.get::<_, bool>(0) => (),
        Ok(_) => return unauthorized(&headers),
        Err(_) => return failure("Admin database operation failed"),
    }

    let mut response =
        if method == Method::GET && uri.path().trim_end_matches('/') == ADMIN_USERS_PATH {
            list_managed_users(state, &headers, uri.query()).await
        } else if method == Method::PUT {
            if !is_same_origin(&headers) || !csrf_matches(&headers, cookie_value.as_deref()) {
                crate::http_format::json(
                    StatusCode::FORBIDDEN,
                    json!({"error":"csrf_validation_failed"}),
                    &headers,
                )
            } else {
                update_user_access(state, request.into_body(), uri.path(), &actor, &headers).await
            }
        } else {
            crate::http_format::json(
                StatusCode::NOT_FOUND,
                json!({"error":"not_found"}),
                &headers,
            )
        };
    if method == Method::GET && response.status() == StatusCode::OK {
        let token = cookie_value
            .filter(|value| valid_csrf_token(value))
            .unwrap_or_else(|| uuid::Uuid::new_v4().simple().to_string());
        response
            .headers_mut()
            .insert("X-Passi-Admin-CSRF", token.parse().unwrap());
        let secure = forwarded_scheme(&headers).eq_ignore_ascii_case("https");
        let attributes = if secure { "; Secure" } else { "" };
        response.headers_mut().append(
            header::SET_COOKIE,
            format!("{CSRF_COOKIE}={token}; Path={ADMIN_USERS_PATH}; SameSite=Strict{attributes}")
                .parse()
                .unwrap(),
        );
    }
    response
        .headers_mut()
        .insert(header::CACHE_CONTROL, "no-store".parse().unwrap());
    response
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum UserStatusFilter {
    All,
    Active,
    PendingConfirmation,
    Suspended,
}

impl UserStatusFilter {
    fn parse(raw: Option<&str>) -> Result<Self, ()> {
        match raw.map(str::trim).filter(|s| !s.is_empty()) {
            None | Some("all") => Ok(Self::All),
            Some("active") => Ok(Self::Active),
            Some("pending_confirmation") => Ok(Self::PendingConfirmation),
            Some("suspended") => Ok(Self::Suspended),
            Some(_) => Err(()),
        }
    }
}

fn parse_managed_users_limit(raw: Option<&str>) -> Result<i64, ()> {
    match raw.map(str::trim).filter(|s| !s.is_empty()) {
        None | Some("100") => Ok(100),
        Some("0") => Ok(0),
        Some(_) => Err(()),
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum UserSortField {
    Created,
    Email,
    LastSession,
}

impl UserSortField {
    fn parse(raw: Option<&str>) -> Result<Self, ()> {
        match raw.map(str::trim).filter(|s| !s.is_empty()) {
            None | Some("created") => Ok(Self::Created),
            Some("email") => Ok(Self::Email),
            Some("last_session") => Ok(Self::LastSession),
            Some(_) => Err(()),
        }
    }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum SortDir {
    Asc,
    Desc,
}

impl SortDir {
    fn parse(raw: Option<&str>, field: UserSortField) -> Result<Self, ()> {
        match raw.map(str::trim).filter(|s| !s.is_empty()) {
            None => Ok(match field {
                UserSortField::Email => Self::Asc,
                UserSortField::Created | UserSortField::LastSession => Self::Desc,
            }),
            Some("asc") => Ok(Self::Asc),
            Some("desc") => Ok(Self::Desc),
            Some(_) => Err(()),
        }
    }
}

fn managed_users_order_by(field: UserSortField, dir: SortDir) -> &'static str {
    match (field, dir) {
        (UserSortField::Created, SortDir::Asc) => r#"u."CreationTime" ASC, u."Id" ASC"#,
        (UserSortField::Created, SortDir::Desc) => r#"u."CreationTime" DESC, u."Id" DESC"#,
        (UserSortField::Email, SortDir::Asc) => r#"lower(u."EmailHash") ASC, u."Id" ASC"#,
        (UserSortField::Email, SortDir::Desc) => r#"lower(u."EmailHash") DESC, u."Id" DESC"#,
        (UserSortField::LastSession, SortDir::Asc) => {
            r#"s."CreationTime" ASC NULLS LAST, u."Id" ASC"#
        }
        (UserSortField::LastSession, SortDir::Desc) => {
            r#"s."CreationTime" DESC NULLS LAST, u."Id" DESC"#
        }
    }
}

fn managed_users_outer_order_by(field: UserSortField, dir: SortDir) -> &'static str {
    match (field, dir) {
        (UserSortField::Created, SortDir::Asc) => r#"p."CreationTime" ASC, p."Id" ASC"#,
        (UserSortField::Created, SortDir::Desc) => r#"p."CreationTime" DESC, p."Id" DESC"#,
        (UserSortField::Email, SortDir::Asc) => r#"lower(p."EmailHash") ASC, p."Id" ASC"#,
        (UserSortField::Email, SortDir::Desc) => r#"lower(p."EmailHash") DESC, p."Id" DESC"#,
        (UserSortField::LastSession, SortDir::Asc) => {
            r#"s."CreationTime" ASC NULLS LAST, p."Id" ASC"#
        }
        (UserSortField::LastSession, SortDir::Desc) => {
            r#"s."CreationTime" DESC NULLS LAST, p."Id" DESC"#
        }
    }
}

fn build_managed_users_sql(
    has_search: bool,
    status_filter: UserStatusFilter,
    sort_field: UserSortField,
    sort_dir: SortDir,
) -> String {
    let mut inner_joins = Vec::new();
    let mut where_clauses = Vec::new();

    match status_filter {
        UserStatusFilter::All => {}
        UserStatusFilter::Suspended => {
            inner_joins.push(
                r#"JOIN "UserAccountAccess" a ON a."UserId"=u."Id" AND a."IsSuspended" IS TRUE"#,
            );
        }
        UserStatusFilter::PendingConfirmation => {
            inner_joins.push(r#"LEFT JOIN "UserAccountAccess" a ON a."UserId"=u."Id""#);
            inner_joins.push(
                r#"JOIN LATERAL (SELECT "IsConfirmed" FROM "Invitations" WHERE "UserId"=u."Id" ORDER BY "CreationTime" DESC,"Id" DESC LIMIT 1) i ON i."IsConfirmed" IS FALSE"#,
            );
            where_clauses.push(r#"COALESCE(a."IsSuspended",false) IS FALSE"#);
            where_clauses.push(
                r#"EXISTS (SELECT 1 FROM "Invitations" iu WHERE iu."UserId"=u."Id" AND iu."IsConfirmed" IS FALSE)"#,
            );
        }
        UserStatusFilter::Active => {
            inner_joins.push(r#"LEFT JOIN "UserAccountAccess" a ON a."UserId"=u."Id""#);
            inner_joins.push(
                r#"LEFT JOIN LATERAL (SELECT "IsConfirmed" FROM "Invitations" WHERE "UserId"=u."Id" ORDER BY "CreationTime" DESC,"Id" DESC LIMIT 1) i ON true"#,
            );
            where_clauses.push(r#"COALESCE(a."IsSuspended",false) IS FALSE"#);
            where_clauses.push(r#"i."IsConfirmed" IS NOT FALSE"#);
        }
    }

    if sort_field == UserSortField::LastSession {
        inner_joins.push(
            r#"LEFT JOIN LATERAL (SELECT "CreationTime" FROM "Sessions" WHERE "UserId"=u."Id" ORDER BY "CreationTime" DESC,"Guid" DESC LIMIT 1) s ON true"#,
        );
    }

    if has_search {
        where_clauses
            .push(r#"(lower(u."EmailHash") LIKE lower($2::text) OR u."Id"::text LIKE $2::text)"#);
    }

    let inner_joins_sql = if inner_joins.is_empty() {
        String::new()
    } else {
        format!("\n  {}", inner_joins.join("\n  "))
    };
    let where_sql = if where_clauses.is_empty() {
        String::new()
    } else {
        format!("\n  WHERE {}", where_clauses.join(" AND "))
    };
    let inner_order_by = managed_users_order_by(sort_field, sort_dir);
    let outer_order_by = managed_users_outer_order_by(sort_field, sort_dir);

    format!(
        r#"WITH page_users AS MATERIALIZED (
  SELECT u."Id", u."EmailHash", u."CreationTime", u."DeviceId"
  FROM "Users" u{inner_joins_sql}{where_sql}
  ORDER BY {inner_order_by}
  LIMIT 100 OFFSET $1
)
SELECT jsonb_build_object(
  'id',p."Id", 'email',p."EmailHash", 'createdAt',p."CreationTime",
  'pendingConfirmation',i."IsConfirmed" IS FALSE,
  'status',CASE WHEN COALESCE(a."IsSuspended",false) THEN 'suspended'
    WHEN i."IsConfirmed" IS FALSE THEN 'pending_confirmation' ELSE 'active' END,
  'services',jsonb_build_object(
    'passi',COALESCE(g.passi,true),
    'mailer',COALESCE(g.mailer,false),
    'smarthome',COALESCE(g.smarthome,false),
    'finance',COALESCE(g.finance,true),
    'git',COALESCE(g.git,false),
    'secrets',COALESCE(g.secrets,false),
    'analytics',COALESCE(g.analytics,false),
    'rdc',COALESCE(g.rdc,false),
    'monitor',COALESCE(g.monitor,false)),
  'deviceId',p."DeviceId", 'device',CASE WHEN d."Id" IS NULL THEN NULL ELSE jsonb_build_object('id',d."Id",'platform',d."Platform",'createdAt',d."CreationTime") END,
  'lastSession',CASE WHEN s."Guid" IS NULL THEN NULL ELSE jsonb_build_object('createdAt',s."CreationTime",'expiresAt',s."ExpirationTime",'status',s."Status") END)::text
FROM page_users p
LEFT JOIN "UserAccountAccess" a ON a."UserId"=p."Id"
LEFT JOIN LATERAL (SELECT "IsConfirmed" FROM "Invitations" WHERE "UserId"=p."Id" ORDER BY "CreationTime" DESC,"Id" DESC LIMIT 1) i ON true
LEFT JOIN "Devices" d ON d."Id"=p."DeviceId"
LEFT JOIN LATERAL (SELECT "Guid","CreationTime","ExpirationTime","Status" FROM "Sessions" WHERE "UserId"=p."Id" ORDER BY "CreationTime" DESC,"Guid" DESC LIMIT 1) s ON true
LEFT JOIN LATERAL (
  SELECT
    bool_or("IsEnabled") FILTER (WHERE "ServiceId"='passi') AS passi,
    bool_or("IsEnabled") FILTER (WHERE "ServiceId"='mailer') AS mailer,
    bool_or("IsEnabled") FILTER (WHERE "ServiceId"='smarthome') AS smarthome,
    bool_or("IsEnabled") FILTER (WHERE "ServiceId"='finance') AS finance,
    bool_or("IsEnabled") FILTER (WHERE "ServiceId"='git') AS git,
    bool_or("IsEnabled") FILTER (WHERE "ServiceId"='secrets') AS secrets,
    bool_or("IsEnabled") FILTER (WHERE "ServiceId"='analytics') AS analytics,
    bool_or("IsEnabled") FILTER (WHERE "ServiceId"='rdc') AS rdc,
    bool_or("IsEnabled") FILTER (WHERE "ServiceId"='monitor') AS monitor
  FROM "UserServiceAccess"
  WHERE "UserId"=p."Id"
) g ON true
ORDER BY {outer_order_by}"#
    )
}

async fn list_managed_users(
    state: &AdminState,
    headers: &HeaderMap,
    query: Option<&str>,
) -> Response {
    let params = url::form_urlencoded::parse(query.unwrap_or("").as_bytes())
        .into_owned()
        .collect::<std::collections::HashMap<_, _>>();
    let page = match params.get("page").map(|v| v.parse::<i64>()) {
        None => 0,
        Some(Ok(page)) if (0..=100_000).contains(&page) => page,
        Some(_) => {
            return crate::http_format::json(
                StatusCode::BAD_REQUEST,
                json!({"error":"invalid_page"}),
                headers,
            );
        }
    };
    let Ok(limit) = parse_managed_users_limit(params.get("limit").map(String::as_str)) else {
        return crate::http_format::json(
            StatusCode::BAD_REQUEST,
            json!({"error":"invalid_limit"}),
            headers,
        );
    };
    let search = params
        .get("search")
        .map(|s| s.trim())
        .filter(|s| !s.is_empty());
    if search.is_some_and(|s| s.len() > 128) {
        return crate::http_format::json(
            StatusCode::BAD_REQUEST,
            json!({"error":"search_too_long"}),
            headers,
        );
    }
    let Ok(status_filter) = UserStatusFilter::parse(params.get("status").map(String::as_str))
    else {
        return crate::http_format::json(
            StatusCode::BAD_REQUEST,
            json!({"error":"invalid_status"}),
            headers,
        );
    };
    let Ok(sort_field) = UserSortField::parse(params.get("sort").map(String::as_str)) else {
        return crate::http_format::json(
            StatusCode::BAD_REQUEST,
            json!({"error":"invalid_sort"}),
            headers,
        );
    };
    let Ok(sort_dir) = SortDir::parse(params.get("dir").map(String::as_str), sort_field) else {
        return crate::http_format::json(
            StatusCode::BAD_REQUEST,
            json!({"error":"invalid_dir"}),
            headers,
        );
    };
    if limit == 0 {
        return crate::http_format::json(
            StatusCode::OK,
            json!({"items":[],"page":page,"pageSize":0}),
            headers,
        );
    }
    let search = search.map(|s| format!("%{s}%"));
    let offset = page * 100;
    let sql = build_managed_users_sql(search.is_some(), status_filter, sort_field, sort_dir);
    let rows = match search {
        Some(ref pattern) => state.database.query(&sql, &[&offset, pattern]).await,
        None => state.database.query(&sql, &[&offset]).await,
    };
    let rows = match rows {
        Ok(rows) => rows,
        Err(_) => return failure("Admin database operation failed"),
    };
    let users = rows
        .iter()
        .map(|row| {
            let text: String = row.get(0);
            serde_json::from_str::<Value>(&text).unwrap_or(Value::Null)
        })
        .collect::<Vec<_>>();
    crate::http_format::json(
        StatusCode::OK,
        json!({"items":users,"page":page,"pageSize":100}),
        headers,
    )
}

async fn update_user_access(
    state: &AdminState,
    body: Body,
    path: &str,
    actor: &str,
    headers: &HeaderMap,
) -> Response {
    let (user_id, target) = match parse_access_target(path) {
        Ok(parsed) => parsed,
        Err(status) => {
            return crate::http_format::json(status, json!({"error":"not_found"}), headers);
        }
    };
    let bytes = match to_bytes(body, 16_384).await {
        Ok(bytes) => bytes,
        Err(_) => {
            return crate::http_format::json(
                StatusCode::BAD_REQUEST,
                json!({"error":"invalid_body"}),
                headers,
            );
        }
    };
    let value: Value = match serde_json::from_slice(&bytes) {
        Ok(value) => value,
        Err(_) => {
            return crate::http_format::json(
                StatusCode::BAD_REQUEST,
                json!({"error":"invalid_body"}),
                headers,
            );
        }
    };
    let bool_key = match &target {
        AccessTarget::Suspended => "suspended",
        AccessTarget::Service(_) => "enabled",
    };
    let Some(enabled) = value.get(bool_key).and_then(Value::as_bool) else {
        return crate::http_format::json(
            StatusCode::BAD_REQUEST,
            json!({"error":"invalid_body","field":bool_key}),
            headers,
        );
    };
    persist_access_change(state, user_id, target, enabled, actor, headers)
        .await
        .unwrap_or_else(|status| {
            crate::http_format::json(
                status,
                json!({"error":"user_access_update_failed"}),
                headers,
            )
        })
}

enum AccessTarget {
    Suspended,
    Service(String),
}

fn parse_access_target(path: &str) -> Result<(i64, AccessTarget), StatusCode> {
    let segments = path.trim_end_matches('/').split('/').collect::<Vec<_>>();
    if !(segments.len() == 7 || segments.len() == 8) || !segments[4].eq_ignore_ascii_case("Users") {
        return Err(StatusCode::NOT_FOUND);
    }
    let user_id = segments[5]
        .parse::<i64>()
        .ok()
        .filter(|id| *id > 0)
        .ok_or(StatusCode::NOT_FOUND)?;
    let target = match (segments[6].to_ascii_lowercase().as_str(), segments.get(7)) {
        ("status", None) => AccessTarget::Suspended,
        ("services", Some(service)) if SERVICE_IDS.contains(service) => {
            AccessTarget::Service((*service).to_owned())
        }
        _ => return Err(StatusCode::NOT_FOUND),
    };
    Ok((user_id, target))
}

async fn persist_access_change(
    state: &AdminState,
    user_id: i64,
    target: AccessTarget,
    value: bool,
    actor: &str,
    headers: &HeaderMap,
) -> Result<Response, StatusCode> {
    let mut client = state.database.write().await;
    let tx = client
        .transaction()
        .await
        .map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?;
    if tx
        .query_opt("SELECT 1 FROM \"Users\" WHERE \"Id\"=$1", &[&user_id])
        .await
        .map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?
        .is_none()
    {
        return Err(StatusCode::NOT_FOUND);
    }
    let (change_type, service_id, previous) = match &target {
        AccessTarget::Suspended => {
            let row = tx
                .query_opt(
                    "SELECT \"IsSuspended\" FROM \"UserAccountAccess\" WHERE \"UserId\"=$1",
                    &[&user_id],
                )
                .await
                .map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?;
            (
                "status",
                None,
                row.map(|r| r.get::<_, bool>(0)).unwrap_or(false),
            )
        }
        AccessTarget::Service(service) => {
            let row = tx
                .query_opt(
                    "SELECT \"IsEnabled\" FROM \"UserServiceAccess\" WHERE \"UserId\"=$1 AND \"ServiceId\"=$2",
                    &[&user_id, service],
                )
                .await
                .map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?;
            (
                "service",
                Some(service.clone()),
                row.map(|r| r.get::<_, bool>(0))
                    .unwrap_or_else(|| crate::user_access::default_service_enabled(service)),
            )
        }
    };
    if previous != value {
        let now = Utc::now();
        match &target {
            AccessTarget::Suspended => {
                tx.execute(
                    "INSERT INTO \"UserAccountAccess\" (\"UserId\",\"IsSuspended\",\"ModifiedAt\",\"ModifiedBy\") VALUES ($1,$2,$3,$4) ON CONFLICT (\"UserId\") DO UPDATE SET \"IsSuspended\"=EXCLUDED.\"IsSuspended\",\"ModifiedAt\"=EXCLUDED.\"ModifiedAt\",\"ModifiedBy\"=EXCLUDED.\"ModifiedBy\"",
                    &[&user_id, &value, &now, &actor],
                )
                .await
                .map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?;
            }
            AccessTarget::Service(service) => {
                tx.execute(
                    "INSERT INTO \"UserServiceAccess\" (\"UserId\",\"ServiceId\",\"IsEnabled\",\"ModifiedAt\",\"ModifiedBy\") VALUES ($1,$2,$3,$4,$5) ON CONFLICT (\"UserId\",\"ServiceId\") DO UPDATE SET \"IsEnabled\"=EXCLUDED.\"IsEnabled\",\"ModifiedAt\"=EXCLUDED.\"ModifiedAt\",\"ModifiedBy\"=EXCLUDED.\"ModifiedBy\"",
                    &[&user_id, service, &value, &now, &actor],
                )
                .await
                .map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?;
            }
        }
        let old_json = serde_json::to_string(&json!(previous))
            .map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?;
        let new_json =
            serde_json::to_string(&json!(value)).map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?;
        tx.execute(
            "INSERT INTO \"UserAccessAudit\" (\"UserId\",\"Actor\",\"ChangeType\",\"ServiceId\",\"PreviousValue\",\"NewValue\",\"CreatedAt\") VALUES ($1,$2,$3,$4,$5::text::jsonb,$6::text::jsonb,$7)",
            &[&user_id, &actor, &change_type, &service_id, &old_json, &new_json, &now],
        )
        .await
        .map_err(|err| {
            crate::observability::event(
                "admin_access_audit_error",
                json!({"error": err.to_string()}),
            );
            StatusCode::INTERNAL_SERVER_ERROR
        })?;
    }
    tx.commit()
        .await
        .map_err(|_| StatusCode::INTERNAL_SERVER_ERROR)?;
    let result = match target {
        AccessTarget::Suspended => json!({"userId":user_id,"suspended":value}),
        AccessTarget::Service(service) => {
            json!({"userId":user_id,"service":{"id":service,"enabled":value}})
        }
    };
    Ok(crate::http_format::json(StatusCode::OK, result, headers))
}

fn is_same_origin(headers: &HeaderMap) -> bool {
    let Some(origin) = header_value(headers, "origin") else {
        return false;
    };
    let Some(host) = header_value(headers, "host") else {
        return false;
    };
    if header_value(headers, "sec-fetch-site")
        .is_some_and(|site| !site.eq_ignore_ascii_case("same-origin"))
    {
        return false;
    }
    let scheme = forwarded_scheme(headers);
    format!(
        "{}://{}",
        scheme.to_ascii_lowercase(),
        host.to_ascii_lowercase()
    )
    .eq_ignore_ascii_case(origin.trim_end_matches('/'))
}

fn forwarded_scheme(headers: &HeaderMap) -> &str {
    header_value(headers, "x-forwarded-proto")
        .filter(|v| v.eq_ignore_ascii_case("http") || v.eq_ignore_ascii_case("https"))
        .unwrap_or("https")
}

fn header_value<'a>(headers: &'a HeaderMap, name: &str) -> Option<&'a str> {
    headers
        .get(name)
        .and_then(|v| v.to_str().ok())
        .map(str::trim)
        .filter(|v| !v.is_empty())
}

fn cookie_named<'a>(headers: &'a HeaderMap, name: &str) -> Option<&'a str> {
    headers
        .get_all(header::COOKIE)
        .iter()
        .filter_map(|v| v.to_str().ok())
        .flat_map(|v| v.split(';'))
        .filter_map(|v| v.trim().split_once('='))
        .find(|(key, _)| key.eq_ignore_ascii_case(name))
        .map(|(_, value)| value.trim_matches('"'))
}

fn csrf_matches(headers: &HeaderMap, cookie: Option<&str>) -> bool {
    let Some(cookie) = cookie.filter(|value| valid_csrf_token(value)) else {
        return false;
    };
    header_value(headers, "x-passi-admin-csrf").is_some_and(|header| {
        valid_csrf_token(header) && bool::from(cookie.as_bytes().ct_eq(header.as_bytes()))
    })
}

fn valid_csrf_token(value: &str) -> bool {
    value.len() == 32 && value.bytes().all(|byte| byte.is_ascii_hexdigit())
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
    let cookies = crate::admin_cookie::auth_cookie_headers(
        &renewal.value,
        renewal.expires,
        "; path=/passiapi; samesite=lax; httponly",
        0,
        |_| false,
    );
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
 'certificate',(SELECT to_jsonb(c) FROM "Certificates" c WHERE c."UserId"=u."Id" ORDER BY c."CreationTime" DESC,c."Thumbprint" DESC LIMIT 1),
 'invitation',(SELECT to_jsonb(i) FROM "Invitations" i WHERE i."UserId"=u."Id" ORDER BY i."CreationTime" DESC,i."Id" DESC LIMIT 1),
 'session',(SELECT to_jsonb(s) FROM "Sessions" s WHERE s."UserId"=u."Id" ORDER BY s."CreationTime" DESC,s."Guid" DESC LIMIT 1))::text
FROM (SELECT * FROM "Users" ORDER BY "CreationTime" DESC LIMIT 100 OFFSET $1) u
LEFT JOIN "Devices" d ON d."Id"=u."DeviceId" ORDER BY u."CreationTime" DESC
"#;

#[cfg(test)]
mod tests {
    use super::{
        AccessTarget, Config, Mode, SortDir, UserSortField, UserStatusFilter,
        build_managed_users_sql, csrf_matches, is_same_origin, load_config, managed_users_order_by,
        parse_access_target, parse_managed_users_limit, parse_self_service_target, validate_config,
    };
    use axum::http::{HeaderMap, HeaderValue};

    const RUN: &str = "0123456789abcdef0123456789abcdef";

    fn config(run: Option<&str>, postgres_url: &str) -> Config {
        Config {
            run: run.map(str::to_owned),
            postgres_url: postgres_url.to_owned(),
            web_key_postgres_url: None,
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
    fn managed_service_routes_accept_only_known_services_and_positive_ids() {
        for service in [
            "passi",
            "mailer",
            "smarthome",
            "finance",
            "git",
            "secrets",
            "analytics",
            "rdc",
            "monitor",
        ] {
            let path = format!("/passiapi/api/Admin/Users/42/services/{service}");
            assert!(
                matches!(
                    parse_access_target(&path),
                    Ok((42, AccessTarget::Service(ref actual))) if actual == service
                ),
                "rejected {path}"
            );
            let self_path = format!("/passiapi/api/UserAccess/services/{service}");
            assert_eq!(parse_self_service_target(&self_path), Ok(service));
        }
        assert!(matches!(
            parse_access_target("/passiapi/api/Admin/Users/42/status"),
            Ok((42, AccessTarget::Suspended))
        ));
        for path in [
            "/passiapi/api/Admin/Users/0/status",
            "/passiapi/api/Admin/Users/-1/status",
            "/passiapi/api/Admin/Users/42/services/unknown",
            "/passiapi/api/Admin/Users/42/services/Mailer",
            "/passiapi/api/Admin/Users/42/services/mailer/extra",
            "/passiapi/api/Admin/Users/42/role",
        ] {
            assert!(parse_access_target(path).is_err(), "accepted {path}");
        }
        for bad_self in [
            "/passiapi/api/UserAccess/services/unknown",
            "/passiapi/api/UserAccess/services/Git",
            "/passiapi/api/UserAccess/services/git/extra",
            "/passiapi/api/UserAccess/services/",
        ] {
            assert!(
                parse_self_service_target(bad_self).is_err(),
                "accepted {bad_self}"
            );
        }
    }

    #[test]
    fn admin_mutations_require_same_origin_and_matching_csrf_cookie_header() {
        let token = "0123456789abcdef0123456789abcdef";
        let mut headers = HeaderMap::new();
        headers.insert("host", HeaderValue::from_static("passi.example.test"));
        headers.insert(
            "origin",
            HeaderValue::from_static("https://passi.example.test"),
        );
        headers.insert("sec-fetch-site", HeaderValue::from_static("same-origin"));
        headers.insert(
            "cookie",
            HeaderValue::from_static("PassiAdminCsrf=0123456789abcdef0123456789abcdef"),
        );
        headers.insert(
            "x-passi-admin-csrf",
            HeaderValue::from_static("0123456789abcdef0123456789abcdef"),
        );
        assert!(is_same_origin(&headers));
        assert!(csrf_matches(&headers, Some(token)));
        headers.insert(
            "origin",
            HeaderValue::from_static("https://attacker.example.test"),
        );
        assert!(!is_same_origin(&headers));
        headers.insert(
            "origin",
            HeaderValue::from_static("https://passi.example.test"),
        );
        headers.insert(
            "x-passi-admin-csrf",
            HeaderValue::from_static("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"),
        );
        assert!(!csrf_matches(&headers, Some(token)));
        assert!(!csrf_matches(&headers, None));
    }

    #[test]
    fn contract_config_requires_run() {
        assert!(validate_config(&config(None, &contract_url()), Mode::Contract).is_err());
    }

    #[test]
    fn production_config_accepts_external_database() {
        let mut config = config(None, "postgresql://passi:secret@db.internal:5432/passi");
        assert!(validate_config(&config, Mode::Production).is_ok());
        config.web_key_postgres_url =
            Some("postgresql://passi:secret@db.internal:5432/WebApp".to_owned());
        assert!(validate_config(&config, Mode::Production).is_ok());
        config.web_key_postgres_url =
            Some("postgresql://passi:secret@db.internal:5432/WebApp?sslmode=disable".to_owned());
        assert!(validate_config(&config, Mode::Production).is_err());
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
    fn managed_users_filter_and_sort_reject_unknown_values() {
        assert_eq!(UserStatusFilter::parse(None), Ok(UserStatusFilter::All));
        assert_eq!(
            UserStatusFilter::parse(Some("all")),
            Ok(UserStatusFilter::All)
        );
        assert_eq!(
            UserStatusFilter::parse(Some("active")),
            Ok(UserStatusFilter::Active)
        );
        assert_eq!(
            UserStatusFilter::parse(Some("pending_confirmation")),
            Ok(UserStatusFilter::PendingConfirmation)
        );
        assert_eq!(
            UserStatusFilter::parse(Some("suspended")),
            Ok(UserStatusFilter::Suspended)
        );
        assert!(UserStatusFilter::parse(Some("deleted")).is_err());

        assert_eq!(UserSortField::parse(None), Ok(UserSortField::Created));
        assert_eq!(
            UserSortField::parse(Some("email")),
            Ok(UserSortField::Email)
        );
        assert_eq!(
            UserSortField::parse(Some("last_session")),
            Ok(UserSortField::LastSession)
        );
        assert!(UserSortField::parse(Some("password")).is_err());

        assert_eq!(SortDir::parse(None, UserSortField::Email), Ok(SortDir::Asc));
        assert_eq!(
            SortDir::parse(None, UserSortField::LastSession),
            Ok(SortDir::Desc)
        );
        assert!(SortDir::parse(Some("sideways"), UserSortField::Email).is_err());
        assert!(
            managed_users_order_by(UserSortField::LastSession, SortDir::Desc)
                .contains("NULLS LAST")
        );
    }

    #[test]
    fn managed_users_limit_accepts_only_zero_or_hundred() {
        assert_eq!(parse_managed_users_limit(None), Ok(100));
        assert_eq!(parse_managed_users_limit(Some("")), Ok(100));
        assert_eq!(parse_managed_users_limit(Some("100")), Ok(100));
        assert_eq!(parse_managed_users_limit(Some("0")), Ok(0));
        for bad in ["-1", "1", "50", "101", "abc"] {
            assert!(
                parse_managed_users_limit(Some(bad)).is_err(),
                "accepted {bad}"
            );
        }
    }

    #[test]
    fn managed_users_sql_paginates_before_enrichment() {
        let default_sql = build_managed_users_sql(
            false,
            UserStatusFilter::All,
            UserSortField::Created,
            SortDir::Desc,
        );
        let (cte, outer) = default_sql
            .split_once("\nSELECT jsonb_build_object(")
            .expect("CTE followed by outer SELECT");
        assert!(cte.starts_with("WITH page_users AS MATERIALIZED ("));
        assert!(cte.contains("LIMIT 100 OFFSET $1"));
        assert!(!cte.contains("$2"));
        assert!(!cte.contains("IS NULL OR"));
        for deferred in [
            "\"Sessions\"",
            "\"Invitations\"",
            "\"Devices\"",
            "\"UserAccountAccess\"",
            "\"UserServiceAccess\"",
        ] {
            assert!(
                !cte.contains(deferred),
                "default CTE must not join {deferred}"
            );
        }
        assert!(outer.contains(r#"bool_or("IsEnabled") FILTER (WHERE "ServiceId"='passi')"#));
        for service in ["git", "secrets", "analytics", "rdc", "monitor"] {
            assert!(
                outer.contains(&format!(
                    r#"bool_or("IsEnabled") FILTER (WHERE "ServiceId"='{service}') AS {service}"#
                )),
                "missing outer projection for {service}"
            );
            assert!(
                outer.contains(&format!("'{service}',COALESCE(g.{service},false)")),
                "missing jsonb field for {service}"
            );
        }
        assert!(outer.ends_with(r#"ORDER BY p."CreationTime" DESC, p."Id" DESC"#));

        let search_sql = build_managed_users_sql(
            true,
            UserStatusFilter::All,
            UserSortField::Email,
            SortDir::Asc,
        );
        let (search_cte, _) = search_sql
            .split_once("\nSELECT jsonb_build_object(")
            .unwrap();
        assert!(search_cte.contains("lower($2::text)"));
        assert!(search_cte.contains(r#"u."Id"::text LIKE $2::text"#));

        let suspended_sql = build_managed_users_sql(
            false,
            UserStatusFilter::Suspended,
            UserSortField::Created,
            SortDir::Desc,
        );
        let (suspended_cte, _) = suspended_sql
            .split_once("\nSELECT jsonb_build_object(")
            .unwrap();
        assert!(suspended_cte.contains(r#"a."IsSuspended" IS TRUE"#));
        assert!(!suspended_cte.contains("\"Invitations\""));

        let pending_sql = build_managed_users_sql(
            false,
            UserStatusFilter::PendingConfirmation,
            UserSortField::Created,
            SortDir::Desc,
        );
        let (pending_cte, _) = pending_sql
            .split_once("\nSELECT jsonb_build_object(")
            .unwrap();
        assert!(pending_cte.contains(r#"EXISTS (SELECT 1 FROM "Invitations" iu"#));
        assert!(pending_cte.contains(r#"i."IsConfirmed" IS FALSE"#));
        assert!(pending_cte.contains(r#"COALESCE(a."IsSuspended",false) IS FALSE"#));

        let active_sql = build_managed_users_sql(
            false,
            UserStatusFilter::Active,
            UserSortField::Created,
            SortDir::Desc,
        );
        let (active_cte, _) = active_sql
            .split_once("\nSELECT jsonb_build_object(")
            .unwrap();
        assert!(active_cte.contains(r#"COALESCE(a."IsSuspended",false) IS FALSE"#));
        assert!(active_cte.contains(r#"i."IsConfirmed" IS NOT FALSE"#));

        let session_sort_sql = build_managed_users_sql(
            false,
            UserStatusFilter::All,
            UserSortField::LastSession,
            SortDir::Desc,
        );
        let (session_cte, session_outer) = session_sort_sql
            .split_once("\nSELECT jsonb_build_object(")
            .unwrap();
        assert!(session_cte.contains(r#"SELECT "CreationTime" FROM "Sessions""#));
        assert!(!session_cte.contains("\"ExpirationTime\""));
        assert!(!session_cte.contains("\"Status\""));
        assert!(session_cte.contains(r#"ORDER BY s."CreationTime" DESC NULLS LAST, u."Id" DESC"#));
        assert!(
            session_outer.ends_with(r#"ORDER BY s."CreationTime" DESC NULLS LAST, p."Id" DESC"#)
        );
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
