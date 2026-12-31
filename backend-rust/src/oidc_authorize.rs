//! OIDC `/openidc/api/authorize` preflight validation and single-use login token / session binding.
//! Matches `OpenIDC/Controllers/ApiController.cs` and `OpenIDC/Services/LoginStartTokenService.cs`.

use crate::oidc_check::CheckBackend;
use crate::os_rng::OsRng;
use axum::{
    http::{HeaderMap, StatusCode, header},
    response::Response,
};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value, json};
use sha2::{Digest, Sha256};
use std::{fmt::Write, time::Duration};
use subtle::ConstantTimeEq;

const BROWSER_COOKIE_NAME: &str = "Passi-Login-Session";
const KEY_PREFIX: &str = "openidc:login-start:";
const SESSION_KEY_PREFIX: &str = "openidc:login-session:";
const DEFAULT_ALLOWED_RESOURCE: &str = "https://finance.passi.cloud/mcp";
const LOGIN_TOKEN_TTL: Duration = Duration::from_secs(300);
const LOGIN_SESSION_TTL: Duration = Duration::from_secs(600);
const AUTHORIZE_RATE_LIMIT: u32 = 60;
const AUTHORIZE_RATE_WINDOW: Duration = Duration::from_secs(60);

const AUTH_PARAM_NAMES: [&str; 10] = [
    "client_id",
    "redirect_uri",
    "response_type",
    "scope",
    "state",
    "nonce",
    "login_hint",
    "code_challenge",
    "code_challenge_method",
    "resource",
];

#[derive(Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
struct LoginStartTokenRecord {
    browser_session_hash: String,
    authorization_request_hash: String,
}

pub(crate) struct AuthParams {
    pub client_id: Option<String>,
    pub redirect_uri: Option<String>,
    pub response_type: Option<String>,
    pub scope: Option<String>,
    pub scope_present: bool,
    pub state: Option<String>,
    pub nonce: Option<String>,
    pub login_hint: Option<String>,
    pub code_challenge: Option<String>,
    pub code_challenge_method: Option<String>,
    pub resource: Option<String>,
    pub resource_present: bool,
}

impl AuthParams {
    fn from_query(query: Option<&str>) -> Result<Self, String> {
        let mut counts = [0usize; 10];
        let mut values: [Option<String>; 10] = Default::default();
        let mut presents = [false; 10];
        for (raw_k, raw_v) in url::form_urlencoded::parse(query.unwrap_or("").as_bytes()) {
            let k = raw_k.as_ref();
            if let Some(idx) = AUTH_PARAM_NAMES
                .iter()
                .position(|name| name.eq_ignore_ascii_case(k))
            {
                counts[idx] += 1;
                presents[idx] = true;
                values[idx] = Some(raw_v.into_owned());
            }
        }
        if counts.iter().any(|&c| c > 1) {
            let state = values[4].clone();
            return Err(state.unwrap_or_default());
        }
        Ok(Self {
            client_id: values[0].take(),
            redirect_uri: values[1].take(),
            response_type: values[2].take(),
            scope: values[3].take(),
            scope_present: presents[3],
            state: values[4].take(),
            nonce: values[5].take(),
            login_hint: values[6].take(),
            code_challenge: values[7].take(),
            code_challenge_method: values[8].take(),
            resource: values[9].take(),
            resource_present: presents[9],
        })
    }

    fn request_hash(&self, effective_scope: Option<&str>) -> String {
        let mut canonical = String::new();
        append_field(&mut canonical, self.client_id.as_deref());
        append_field(&mut canonical, self.redirect_uri.as_deref());
        append_field(&mut canonical, self.response_type.as_deref());
        append_field(&mut canonical, effective_scope);
        append_field(&mut canonical, self.state.as_deref());
        append_field(&mut canonical, self.nonce.as_deref());
        append_field(&mut canonical, self.login_hint.as_deref());
        append_field(&mut canonical, self.code_challenge.as_deref());
        append_field(&mut canonical, self.code_challenge_method.as_deref());
        if let Some(resource) = self.resource.as_deref() {
            append_field(&mut canonical, Some(resource));
        }
        sha256_hex_upper(canonical.as_bytes())
    }
}

fn append_field(buf: &mut String, value: Option<&str>) {
    match value {
        None => buf.push_str("-1:"),
        Some(v) => {
            let _ = write!(buf, "{}:{}", v.len(), v);
        }
    }
}

pub(crate) fn sha256_hex_upper(bytes: &[u8]) -> String {
    Sha256::digest(bytes)
        .iter()
        .map(|b| format!("{b:02X}"))
        .collect()
}

pub(crate) fn random_token() -> Result<String, ()> {
    let mut bytes = [0u8; 32];
    OsRng.try_fill_bytes(&mut bytes).map_err(|_| ())?;
    Ok(URL_SAFE_NO_PAD.encode(bytes))
}

fn browser_cookie(headers: &HeaderMap) -> Option<String> {
    headers
        .get_all(header::COOKIE)
        .iter()
        .filter_map(|v| v.to_str().ok())
        .flat_map(|v| v.split(';'))
        .filter_map(|v| v.trim().split_once('='))
        .rfind(|(k, _)| k.eq_ignore_ascii_case(BROWSER_COOKIE_NAME))
        .map(|(_, v)| v.trim_matches('"').to_owned())
        .filter(|v| !v.is_empty())
}

fn header_str<'a>(headers: &'a HeaderMap, name: &str) -> Option<&'a str> {
    headers
        .get(name)
        .and_then(|v| v.to_str().ok())
        .map(str::trim)
        .filter(|v| !v.is_empty())
}

fn is_same_origin(headers: &HeaderMap, production: bool) -> bool {
    if let Some(fetch_site) = header_str(headers, "Sec-Fetch-Site") {
        return fetch_site.eq_ignore_ascii_case("same-origin");
    }
    let Some(host) = header_str(headers, "Host") else {
        return false;
    };
    let scheme = header_str(headers, "X-Forwarded-Proto")
        .filter(|s| s.eq_ignore_ascii_case("http") || s.eq_ignore_ascii_case("https"))
        .unwrap_or(if production { "https" } else { "http" });
    let expected = format!(
        "{}://{}",
        scheme.to_ascii_lowercase(),
        host.to_ascii_lowercase()
    );
    if let Some(origin) = header_str(headers, "Origin").map(|v| v.trim_end_matches('/')) {
        return origin.eq_ignore_ascii_case(&expected);
    }
    if let Some(referer) = header_str(headers, "Referer")
        && let Ok(parsed) = url::Url::parse(referer)
        && let Some(r_host) = parsed.host_str()
    {
        let authority = match parsed.port() {
            Some(p) => format!("{}://{r_host}:{p}", parsed.scheme()),
            None => format!("{}://{r_host}", parsed.scheme()),
        };
        return authority.eq_ignore_ascii_case(&expected);
    }
    false
}

fn allowed_resources() -> Vec<String> {
    let raw = std::env::var("PASSI_OIDC_ALLOWED_RESOURCES")
        .ok()
        .filter(|v| !v.trim().is_empty())
        .unwrap_or_else(|| DEFAULT_ALLOWED_RESOURCE.to_owned());
    raw.split_ascii_whitespace().map(str::to_owned).collect()
}

fn is_resource_allowed(resource: Option<&str>) -> bool {
    match resource {
        None => true,
        Some(r) => {
            crate::user_access::service_id(Some(r)).is_some()
                || allowed_resources().iter().any(|allowed| allowed == r)
        }
    }
}

fn is_s256_challenge(challenge: &str, method: Option<&str>) -> bool {
    if method != Some("S256") || challenge.len() != 43 {
        return false;
    }
    URL_SAFE_NO_PAD
        .decode(challenge)
        .is_ok_and(|bytes| bytes.len() == 32)
}

pub(crate) fn escape(value: &str) -> String {
    value
        .bytes()
        .map(|b| {
            if b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.' | b'~') {
                (b as char).to_string()
            } else {
                format!("%{b:02X}")
            }
        })
        .collect()
}

pub(crate) fn build_error_redirect(
    redirect_uri: &str,
    error: &str,
    description: &str,
    state: Option<&str>,
) -> String {
    let sep = if redirect_uri.contains('?') { "&" } else { "?" };
    let mut url = format!(
        "{redirect_uri}{sep}error={}&error_description={}",
        escape(error),
        escape(description)
    );
    if let Some(state) = state.filter(|s| !s.is_empty()) {
        url.push_str("&state=");
        url.push_str(&escape(state));
    }
    url
}

fn auth_error(
    headers: &HeaderMap,
    status: StatusCode,
    error: &str,
    description: &str,
    redirect_uri: Option<&str>,
    state: Option<&str>,
) -> Response {
    let redirect_url = redirect_uri
        .filter(|u| !u.is_empty())
        .map(|u| build_error_redirect(u, error, description, state));
    crate::http_format::json(
        status,
        json!({
            "error": error,
            "error_description": description,
            "errors": description,
            "redirect_url": redirect_url,
        }),
        headers,
    )
}

pub(crate) fn no_store(mut response: Response) -> Response {
    let headers = response.headers_mut();
    headers.insert(header::CACHE_CONTROL, "no-store".parse().unwrap());
    headers.insert(header::PRAGMA, "no-cache".parse().unwrap());
    response
}

fn fixed_time_eq(left: &str, right: &str) -> bool {
    left.len() == right.len() && bool::from(left.as_bytes().ct_eq(right.as_bytes()))
}

pub(crate) struct ValidatedClient {
    pub(crate) display_name: String,
    pub(crate) allowed_scopes: Vec<String>,
    pub(crate) effective_scope: String,
    pub(crate) is_dynamic: bool,
}

pub(crate) async fn validate_request(
    check: &CheckBackend,
    query: Option<&str>,
    headers: &HeaderMap,
) -> Result<(AuthParams, ValidatedClient), Response> {
    let params = match AuthParams::from_query(query) {
        Ok(p) => p,
        Err(state) => {
            return Err(auth_error(
                headers,
                StatusCode::BAD_REQUEST,
                "invalid_request",
                "Authorization parameters must not be repeated.",
                None,
                (!state.is_empty()).then_some(state.as_str()),
            ));
        }
    };
    let state = params.state.as_deref();
    let Some(client_id) = params.client_id.as_deref().filter(|s| !s.trim().is_empty()) else {
        return Err(auth_error(
            headers,
            StatusCode::BAD_REQUEST,
            "invalid_request",
            "client_id is required",
            None,
            state,
        ));
    };
    let client: Map<String, Value> = match check.resolve_client(client_id).await {
        Ok(Some(c)) => c,
        Ok(None) => {
            return Err(auth_error(
                headers,
                StatusCode::BAD_REQUEST,
                "invalid_request",
                "Invalid client_id",
                None,
                state,
            ));
        }
        Err(status) => {
            return Err(auth_error(
                headers,
                if status == StatusCode::INTERNAL_SERVER_ERROR {
                    StatusCode::SERVICE_UNAVAILABLE
                } else {
                    status
                },
                "temporarily_unavailable",
                "Login is temporarily unavailable.",
                None,
                state,
            ));
        }
    };

    let is_dynamic = client
        .get("IsDynamic")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let is_public = client
        .get("IsPublicClient")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let requires_pkce = client
        .get("RequiresPkce")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let display_name = client
        .get("DisplayName")
        .and_then(Value::as_str)
        .filter(|s| !s.is_empty())
        .unwrap_or(client_id)
        .to_owned();
    let allowed_scopes: Vec<String> = client
        .get("AllowedScopes")
        .and_then(Value::as_array)
        .map(|arr| {
            arr.iter()
                .filter_map(Value::as_str)
                .map(str::to_owned)
                .collect()
        })
        .unwrap_or_else(|| vec!["openid".into(), "profile".into(), "email".into()]);

    if !CheckBackend::is_redirect_allowed(params.redirect_uri.as_deref(), &client) {
        return Err(auth_error(
            headers,
            StatusCode::BAD_REQUEST,
            "invalid_request",
            "Invalid redirect_uri",
            None,
            state,
        ));
    }
    let redirect_uri = params.redirect_uri.as_deref();

    let Some(response_type) = params
        .response_type
        .as_deref()
        .filter(|s| !s.trim().is_empty())
    else {
        return Err(auth_error(
            headers,
            StatusCode::BAD_REQUEST,
            "invalid_request",
            "response_type is required",
            redirect_uri,
            state,
        ));
    };
    if response_type != "code" {
        return Err(auth_error(
            headers,
            StatusCode::BAD_REQUEST,
            "unsupported_response_type",
            "response_type must be code",
            redirect_uri,
            state,
        ));
    }

    let effective_scope = if params.scope_present {
        params.scope.as_deref().unwrap_or("").to_owned()
    } else if is_dynamic {
        allowed_scopes.join(" ")
    } else {
        params.scope.as_deref().unwrap_or("").to_owned()
    };

    let requested_scopes: Vec<&str> = effective_scope.split_ascii_whitespace().collect();
    if !is_dynamic
        && params.resource.is_none()
        && (requested_scopes.is_empty() || !requested_scopes.contains(&"openid"))
    {
        return Err(auth_error(
            headers,
            StatusCode::BAD_REQUEST,
            "invalid_scope",
            "scope must include openid",
            redirect_uri,
            state,
        ));
    }
    if let Some(bad_scope) = requested_scopes
        .iter()
        .find(|s| !allowed_scopes.iter().any(|a| a == *s))
    {
        return Err(auth_error(
            headers,
            StatusCode::BAD_REQUEST,
            "invalid_scope",
            &format!("Unsupported scope: {bad_scope}"),
            redirect_uri,
            state,
        ));
    }

    if (params.resource_present
        && params
            .resource
            .as_deref()
            .is_none_or(|r| r.trim().is_empty()))
        || !is_resource_allowed(params.resource.as_deref())
    {
        return Err(auth_error(
            headers,
            StatusCode::BAD_REQUEST,
            "invalid_target",
            "Unknown resource",
            redirect_uri,
            state,
        ));
    }

    let challenge = params.code_challenge.as_deref().unwrap_or("").trim();
    let method = params
        .code_challenge_method
        .as_deref()
        .map(str::trim)
        .filter(|s| !s.is_empty());
    let pkce_required = requires_pkce || is_public || is_dynamic || params.resource.is_some();
    if pkce_required && challenge.is_empty() {
        return Err(auth_error(
            headers,
            StatusCode::BAD_REQUEST,
            "invalid_request",
            "PKCE code_challenge is required",
            redirect_uri,
            state,
        ));
    }
    if challenge.is_empty() && method.is_some() {
        return Err(auth_error(
            headers,
            StatusCode::BAD_REQUEST,
            "invalid_request",
            "code_challenge_method requires code_challenge",
            redirect_uri,
            state,
        ));
    }
    if !challenge.is_empty() && !is_s256_challenge(challenge, method) {
        return Err(auth_error(
            headers,
            StatusCode::BAD_REQUEST,
            "invalid_request",
            "A valid PKCE S256 code_challenge and method are required",
            redirect_uri,
            state,
        ));
    }

    Ok((
        params,
        ValidatedClient {
            display_name,
            allowed_scopes,
            effective_scope,
            is_dynamic,
        },
    ))
}

pub(crate) async fn authorize(
    check: &CheckBackend,
    query: Option<&str>,
    headers: &HeaderMap,
) -> Response {
    if !is_same_origin(headers, check.is_production()) {
        return no_store(crate::http_format::json(
            StatusCode::FORBIDDEN,
            json!({"errors": "Cross-site login requests are not allowed."}),
            headers,
        ));
    }

    let (params, client) = match validate_request(check, query, headers).await {
        Ok(valid) => valid,
        Err(response) => return no_store(response),
    };

    let (browser_session, is_new_cookie) = match browser_cookie(headers) {
        Some(existing) => (existing, false),
        None => match random_token() {
            Ok(generated) => (generated, true),
            Err(()) => {
                return no_store(auth_error(
                    headers,
                    StatusCode::SERVICE_UNAVAILABLE,
                    "temporarily_unavailable",
                    "Login is temporarily unavailable.",
                    params.redirect_uri.as_deref(),
                    params.state.as_deref(),
                ));
            }
        },
    };
    let browser_session_hash = sha256_hex_upper(browser_session.as_bytes());
    let rate_key = format!("openidc:authorize-rate:{browser_session_hash}");
    match check
        .redis()
        .try_acquire_fixed_window(&rate_key, AUTHORIZE_RATE_LIMIT, AUTHORIZE_RATE_WINDOW)
        .await
    {
        Ok((true, _)) => {}
        Ok((false, retry_after)) => {
            let secs = retry_after.as_secs().max(1);
            let mut resp = auth_error(
                headers,
                StatusCode::TOO_MANY_REQUESTS,
                "temporarily_unavailable",
                "Too many login requests. Please try again later.",
                params.redirect_uri.as_deref(),
                params.state.as_deref(),
            );
            resp.headers_mut()
                .insert(header::RETRY_AFTER, secs.to_string().parse().unwrap());
            return no_store(resp);
        }
        Err(_) => {
            return no_store(auth_error(
                headers,
                StatusCode::SERVICE_UNAVAILABLE,
                "temporarily_unavailable",
                "Login is temporarily unavailable.",
                params.redirect_uri.as_deref(),
                params.state.as_deref(),
            ));
        }
    }

    let Ok(token) = random_token() else {
        return no_store(auth_error(
            headers,
            StatusCode::SERVICE_UNAVAILABLE,
            "temporarily_unavailable",
            "Login is temporarily unavailable.",
            params.redirect_uri.as_deref(),
            params.state.as_deref(),
        ));
    };
    let authorization_request_hash = params.request_hash(Some(&client.effective_scope));
    let key = format!(
        "{KEY_PREFIX}{}",
        sha256_hex_upper(
            format!("{token}{browser_session_hash}{authorization_request_hash}").as_bytes()
        )
    );
    let record = LoginStartTokenRecord {
        browser_session_hash,
        authorization_request_hash,
    };
    if check
        .redis()
        .put(&key, &record, LOGIN_TOKEN_TTL)
        .await
        .is_err()
    {
        return no_store(auth_error(
            headers,
            StatusCode::SERVICE_UNAVAILABLE,
            "temporarily_unavailable",
            "Login is temporarily unavailable.",
            params.redirect_uri.as_deref(),
            params.state.as_deref(),
        ));
    }

    let scopes: Vec<&str> = client.effective_scope.split_ascii_whitespace().collect();
    let consent_required = client.is_dynamic || params.resource.is_some();
    let mut response = crate::http_format::json(
        StatusCode::OK,
        json!({
            "valid": true,
            "login_token": token,
            "consent_required": consent_required,
            "client_name": client.display_name,
            "redirect_uri": params.redirect_uri,
            "resource": params.resource,
            "scopes": scopes,
        }),
        headers,
    );
    if is_new_cookie {
        let secure = if check.is_production() {
            "; Secure"
        } else {
            ""
        };
        let cookie = format!(
            "{BROWSER_COOKIE_NAME}={browser_session}; Path=/; Max-Age=3600; HttpOnly; SameSite=Lax{secure}"
        );
        if let Ok(value) = cookie.parse() {
            response.headers_mut().append(header::SET_COOKIE, value);
        }
    }
    let _ = client.allowed_scopes;
    no_store(response)
}

pub(crate) async fn verify_and_consume_login_token(
    check: &CheckBackend,
    query: Option<&str>,
    headers: &HeaderMap,
) -> Result<(), Response> {
    let (params, client) = validate_request(check, query, headers).await?;
    let token = header_str(headers, "X-Passi-Login-Token");
    let browser_session = browser_cookie(headers);
    let (Some(token), Some(browser_session)) = (token, browser_session) else {
        return Err(auth_error(
            headers,
            StatusCode::BAD_REQUEST,
            "invalid_request",
            "Login token is missing, expired, or invalid.",
            None,
            params.state.as_deref(),
        ));
    };
    let browser_session_hash = sha256_hex_upper(browser_session.as_bytes());
    let authorization_request_hash = params.request_hash(Some(&client.effective_scope));
    let key = format!(
        "{KEY_PREFIX}{}",
        sha256_hex_upper(
            format!("{token}{browser_session_hash}{authorization_request_hash}").as_bytes()
        )
    );
    match check.redis().consume::<LoginStartTokenRecord>(&key).await {
        Ok(Some(record))
            if fixed_time_eq(&record.browser_session_hash, &browser_session_hash)
                && fixed_time_eq(
                    &record.authorization_request_hash,
                    &authorization_request_hash,
                ) =>
        {
            Ok(())
        }
        Ok(_) => Err(auth_error(
            headers,
            StatusCode::BAD_REQUEST,
            "invalid_request",
            "Login token is missing, expired, or invalid.",
            None,
            params.state.as_deref(),
        )),
        Err(_) => Err(auth_error(
            headers,
            StatusCode::SERVICE_UNAVAILABLE,
            "temporarily_unavailable",
            "Login is temporarily unavailable.",
            None,
            params.state.as_deref(),
        )),
    }
}

pub(crate) async fn bind_login_session(
    check: &CheckBackend,
    session_id: &str,
    query: Option<&str>,
    headers: &HeaderMap,
) -> Result<(), ()> {
    if session_id.trim().is_empty() {
        return Err(());
    }
    let browser_session = browser_cookie(headers).ok_or(())?;
    let params = AuthParams::from_query(query).map_err(|_| ())?;
    let client_id = params.client_id.as_deref().ok_or(())?;
    let client = check
        .resolve_client(client_id)
        .await
        .map_err(|_| ())?
        .ok_or(())?;
    let is_dynamic = client
        .get("IsDynamic")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let effective_scope = if params.scope_present {
        params.scope.as_deref().unwrap_or("").to_owned()
    } else if is_dynamic {
        client
            .get("AllowedScopes")
            .and_then(Value::as_array)
            .map(|arr| {
                arr.iter()
                    .filter_map(Value::as_str)
                    .collect::<Vec<_>>()
                    .join(" ")
            })
            .unwrap_or_default()
    } else {
        params.scope.as_deref().unwrap_or("").to_owned()
    };
    let browser_session_hash = sha256_hex_upper(browser_session.as_bytes());
    let authorization_request_hash = params.request_hash(Some(&effective_scope));
    let key = format!(
        "{SESSION_KEY_PREFIX}{}",
        sha256_hex_upper(
            format!("{session_id}{browser_session_hash}{authorization_request_hash}").as_bytes()
        )
    );
    let record = LoginStartTokenRecord {
        browser_session_hash,
        authorization_request_hash,
    };
    check
        .redis()
        .put(&key, &record, LOGIN_SESSION_TTL)
        .await
        .map_err(|_| ())
}

pub(crate) async fn is_session_bound(
    check: &CheckBackend,
    session_id: &str,
    query: Option<&str>,
    headers: &HeaderMap,
) -> Result<bool, ()> {
    let Some(browser_session) = browser_cookie(headers) else {
        return Ok(false);
    };
    if session_id.trim().is_empty() {
        return Ok(false);
    }
    let Ok(params) = AuthParams::from_query(query) else {
        return Ok(false);
    };
    let Some(client_id) = params.client_id.as_deref() else {
        return Ok(false);
    };
    let client = check.resolve_client(client_id).await.map_err(|_| ())?;
    let is_dynamic = client
        .as_ref()
        .and_then(|c| c.get("IsDynamic"))
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let effective_scope = if params.scope_present {
        params.scope.as_deref().unwrap_or("").to_owned()
    } else if is_dynamic {
        client
            .as_ref()
            .and_then(|c| c.get("AllowedScopes"))
            .and_then(Value::as_array)
            .map(|arr| {
                arr.iter()
                    .filter_map(Value::as_str)
                    .collect::<Vec<_>>()
                    .join(" ")
            })
            .unwrap_or_default()
    } else {
        params.scope.as_deref().unwrap_or("").to_owned()
    };
    let browser_session_hash = sha256_hex_upper(browser_session.as_bytes());
    let authorization_request_hash = params.request_hash(Some(&effective_scope));
    let key = format!(
        "{SESSION_KEY_PREFIX}{}",
        sha256_hex_upper(
            format!("{session_id}{browser_session_hash}{authorization_request_hash}").as_bytes()
        )
    );
    let record: Option<LoginStartTokenRecord> = check.redis().get(&key).await.map_err(|_| ())?;
    Ok(record.is_some_and(|r| {
        fixed_time_eq(&r.browser_session_hash, &browser_session_hash)
            && fixed_time_eq(&r.authorization_request_hash, &authorization_request_hash)
    }))
}

pub(crate) async fn consume_login_session(
    check: &CheckBackend,
    session_id: &str,
    query: Option<&str>,
    headers: &HeaderMap,
) {
    let Some(browser_session) = browser_cookie(headers) else {
        return;
    };
    let Ok(params) = AuthParams::from_query(query) else {
        return;
    };
    let Some(client_id) = params.client_id.as_deref() else {
        return;
    };
    let Ok(Some(client)) = check.resolve_client(client_id).await else {
        return;
    };
    let is_dynamic = client
        .get("IsDynamic")
        .and_then(Value::as_bool)
        .unwrap_or(false);
    let effective_scope = if params.scope_present {
        params.scope.as_deref().unwrap_or("").to_owned()
    } else if is_dynamic {
        client
            .get("AllowedScopes")
            .and_then(Value::as_array)
            .map(|arr| {
                arr.iter()
                    .filter_map(Value::as_str)
                    .collect::<Vec<_>>()
                    .join(" ")
            })
            .unwrap_or_default()
    } else {
        params.scope.as_deref().unwrap_or("").to_owned()
    };
    let browser_session_hash = sha256_hex_upper(browser_session.as_bytes());
    let authorization_request_hash = params.request_hash(Some(&effective_scope));
    let key = format!(
        "{SESSION_KEY_PREFIX}{}",
        sha256_hex_upper(
            format!("{session_id}{browser_session_hash}{authorization_request_hash}").as_bytes()
        )
    );
    let _ = check.redis().consume::<LoginStartTokenRecord>(&key).await;
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn same_origin_check_uses_fetch_site_or_origin_or_referer() {
        let mut h = HeaderMap::new();
        assert!(!is_same_origin(&h, true));
        h.insert("Sec-Fetch-Site", "same-origin".parse().unwrap());
        assert!(is_same_origin(&h, true));
        h.insert("Sec-Fetch-Site", "cross-site".parse().unwrap());
        assert!(!is_same_origin(&h, true));

        let mut origin_headers = HeaderMap::new();
        origin_headers.insert("Host", "passi.cloud".parse().unwrap());
        origin_headers.insert("X-Forwarded-Proto", "https".parse().unwrap());
        origin_headers.insert("Origin", "https://passi.cloud".parse().unwrap());
        assert!(is_same_origin(&origin_headers, true));
        origin_headers.insert("Origin", "https://evil.example".parse().unwrap());
        assert!(!is_same_origin(&origin_headers, true));

        let mut referer_headers = HeaderMap::new();
        referer_headers.insert("Host", "passi.cloud".parse().unwrap());
        referer_headers.insert(
            "Referer",
            "https://passi.cloud/openidc/login?client_id=SampleApp"
                .parse()
                .unwrap(),
        );
        assert!(is_same_origin(&referer_headers, true));
    }

    #[test]
    fn rejects_repeated_query_parameters() {
        assert!(AuthParams::from_query(Some("client_id=a&client_id=b&state=s")).is_err());
        let ok = AuthParams::from_query(Some(
            "client_id=SampleApp&redirect_uri=https%3A%2F%2Fpassi.cloud%2Fcallback%2Flogin%2Flocal&response_type=code&scope=openid+profile&state=st&nonce=nn&code_challenge=abc&code_challenge_method=S256",
        ))
        .unwrap();
        assert_eq!(ok.client_id.as_deref(), Some("SampleApp"));
        assert_eq!(ok.response_type.as_deref(), Some("code"));
    }

    #[test]
    fn validates_s256_pkce_challenge() {
        let digest = Sha256::digest(b"test-verifier");
        let challenge = URL_SAFE_NO_PAD.encode(digest);
        assert!(is_s256_challenge(&challenge, Some("S256")));
        assert!(!is_s256_challenge(&challenge, Some("plain")));
        assert!(!is_s256_challenge("too-short", Some("S256")));
    }

    #[test]
    fn canonical_request_hash_is_length_prefixed() {
        let a = AuthParams::from_query(Some("client_id=ab&state=c")).unwrap();
        let b = AuthParams::from_query(Some("client_id=a&state=bc")).unwrap();
        assert_ne!(
            a.request_hash(Some("openid")),
            b.request_hash(Some("openid"))
        );
    }

    #[test]
    fn allows_builtin_service_resources_and_rejects_unknown() {
        assert!(is_resource_allowed(None));
        for resource in [
            crate::user_access::FINANCE_RESOURCE,
            crate::user_access::MAILER_RESOURCE,
            crate::user_access::GIT_RESOURCE,
            crate::user_access::SECRETS_RESOURCE,
            crate::user_access::ANALYTICS_RESOURCE,
            crate::user_access::RDC_RESOURCE,
            crate::user_access::MONITOR_RESOURCE,
        ] {
            assert!(
                is_resource_allowed(Some(resource)),
                "expected built-in resource {resource} to be allowed"
            );
        }
        for unknown in [
            "https://evil.example",
            "https://git.passi.cloud/",
            "https://secrets.passi.cloud/admin",
            "https://monitor.passi.cloud/admin",
        ] {
            assert!(
                !is_resource_allowed(Some(unknown)),
                "expected unknown resource {unknown} to be rejected"
            );
        }
    }
}
