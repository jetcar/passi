use crate::http_format::text_error;
// HTTP surface for the characterized legacy anonymous session actions.
use crate::{
    postgres_store::PostgresStore,
    redis_store::RedisStore,
    sessions::{SessionError, SessionsRepository},
};
use axum::{
    http::{HeaderMap, StatusCode},
    response::{IntoResponse, Response},
};
use chrono::Utc;
use serde_json::json;
use std::{
    collections::HashMap,
    sync::{Arc, Mutex},
    time::Duration,
};
use tokio::sync::Notify;
use uuid::Uuid;

const WAITER_SHARDS: usize = 64;
const MAX_CHECK_WAIT_SECS: u64 = 25;

pub(crate) struct SessionWaiters {
    shards: Vec<Mutex<HashMap<Uuid, Arc<Notify>>>>,
}

impl SessionWaiters {
    fn new() -> Self {
        Self {
            shards: (0..WAITER_SHARDS)
                .map(|_| Mutex::new(HashMap::new()))
                .collect(),
        }
    }

    fn shard(&self, id: Uuid) -> &Mutex<HashMap<Uuid, Arc<Notify>>> {
        &self.shards[(id.as_u128() as usize) & (WAITER_SHARDS - 1)]
    }

    fn subscribe(&self, id: Uuid) -> Arc<Notify> {
        let mut map = self.shard(id).lock().expect("waiter shard poisoned");
        Arc::clone(map.entry(id).or_insert_with(|| Arc::new(Notify::new())))
    }

    fn cleanup_if_sole(&self, id: Uuid, notify: &Arc<Notify>) {
        let mut map = self.shard(id).lock().expect("waiter shard poisoned");
        if let Some(existing) = map.get(&id)
            && Arc::ptr_eq(existing, notify)
            && Arc::strong_count(existing) <= 2
        {
            map.remove(&id);
        }
    }

    pub(crate) fn notify(&self, id: Uuid) {
        let entry = self
            .shard(id)
            .lock()
            .expect("waiter shard poisoned")
            .remove(&id);
        if let Some(notify) = entry {
            notify.notify_waiters();
        }
    }
}

pub struct SessionHttpState {
    pub(crate) postgres: PostgresStore,
    pub(crate) redis: RedisStore,
    pub(crate) timeout: Duration,
    pub(crate) notification_directory: Option<std::path::PathBuf>,
    pub(crate) firebase: Option<Arc<crate::firebase_push::FirebaseNotifier>>,
    pub(crate) signup_email: Option<Arc<crate::signup_email::SmtpSignupSender>>,
    pub(crate) oauth_signup: Option<Arc<crate::http_signup_oauth::OAuthSignupConfig>>,
    pub(crate) api_base_url: Option<String>,
    pub(crate) transaction_config: Option<tokio_postgres::Config>,
    pub(crate) transaction_pool: Option<Arc<crate::pg_pool::LazyDbPool>>,
    pub(crate) do_not_send_mail: bool,
    pub(crate) waiters: Arc<SessionWaiters>,
}

impl SessionHttpState {
    pub fn new(
        postgres: PostgresStore,
        redis: RedisStore,
        timeout: Duration,
    ) -> Result<Self, SessionError> {
        SessionsRepository::new(&postgres, &redis, timeout, None)?;
        Ok(Self {
            postgres,
            redis,
            timeout,
            notification_directory: None,
            firebase: None,
            signup_email: None,
            oauth_signup: None,
            api_base_url: None,
            transaction_config: None,
            transaction_pool: None,
            do_not_send_mail: false,
            waiters: Arc::new(SessionWaiters::new()),
        })
    }

    pub(crate) fn notify_session(&self, id: Uuid) {
        self.waiters.notify(id);
    }

    /// Preserves the legacy signup-code lookup configuration; sends no mail.
    pub fn with_do_not_send_mail(mut self, enabled: bool) -> Self {
        self.do_not_send_mail = enabled;
        self
    }

    /// Pooled dedicated connections keep transactions isolated from shared reads
    /// without paying per-request TCP + SCRAM-SHA-256 connection setup.
    pub fn with_postgres_transactions(mut self, config: tokio_postgres::Config) -> Self {
        self.transaction_pool = Some(Arc::new(crate::pg_pool::LazyDbPool::new(
            config.clone(),
            crate::pg_pool::pool_size(),
        )));
        self.transaction_config = Some(config);
        self
    }

    pub(crate) async fn transaction_client(
        &self,
    ) -> Result<crate::pg_pool::LazyDbGuard, tokio_postgres::Error> {
        self.transaction_pool
            .as_ref()
            .expect("route gated")
            .acquire()
            .await
    }

    /// Enables the local contract recorder only after validating the isolated run.
    pub fn with_contract_notifications(
        mut self,
        recorder: crate::contract_notifications::ContractNotificationDirectory,
    ) -> Self {
        self.notification_directory = Some(recorder.into_path());
        self
    }

    /// Enables the production Firebase transport and the public API base used
    /// in device-unlink notification payloads.
    pub fn with_firebase(
        mut self,
        notifier: crate::firebase_push::FirebaseNotifier,
        api_base_url: String,
    ) -> Self {
        self.firebase = Some(Arc::new(notifier));
        self.api_base_url = Some(api_base_url);
        self
    }

    /// Enables the production SMTP signup delivery path.
    pub fn with_signup_email(mut self, sender: crate::signup_email::SmtpSignupSender) -> Self {
        self.signup_email = Some(Arc::new(sender));
        self
    }

    /// Enables OAuth social enrollment providers (Google, Facebook, Microsoft Azure).
    pub fn with_oauth_signup(
        mut self,
        config: crate::http_signup_oauth::OAuthSignupConfig,
    ) -> Self {
        self.oauth_signup = Some(Arc::new(config));
        self
    }
}

pub(crate) async fn endpoint(
    state: &SessionHttpState,
    query: Option<&str>,
    headers: &HeaderMap,
    cancel: bool,
) -> Response {
    let id = match bind_guid(query) {
        Ok(id) => id,
        Err((value, empty)) => return invalid_guid(&value, empty, cancel, headers),
    };
    let repository =
        match SessionsRepository::new(&state.postgres, &state.redis, state.timeout, None) {
            Ok(repository) => repository,
            Err(_) => return crate::http_format::internal_error(),
        };
    if cancel {
        return match crate::observability::trace_span("auth.cancel", repository.cancel(id)).await {
            Ok(()) => {
                state.notify_session(id);
                StatusCode::OK.into_response()
            }
            Err(_) => crate::http_format::internal_error(),
        };
    }
    let mut session =
        match crate::observability::trace_span("auth.check", repository.check(id)).await {
            Ok(Some(session)) => session,
            Ok(None) => return text_error("Session not found", headers),
            Err(_) => return crate::http_format::internal_error(),
        };
    if let Some(requested_wait) = bind_wait_duration(query)
        && is_session_pending(&session)
    {
        let notify = state.waiters.subscribe(id);
        let notified = notify.notified();
        tokio::pin!(notified);
        notified.as_mut().enable();
        // Re-check once after subscribing so a concurrent authorize/cancel cannot race past us.
        match repository.check(id).await {
            Ok(Some(current)) => session = current,
            Ok(None) => {
                state.waiters.cleanup_if_sole(id, &notify);
                return text_error("Session not found", headers);
            }
            Err(_) => {
                state.waiters.cleanup_if_sole(id, &notify);
                return crate::http_format::internal_error();
            }
        }
        if is_session_pending(&session) {
            let remaining = (session.expiration_time - Utc::now())
                .to_std()
                .unwrap_or(Duration::ZERO);
            let wait_for = requested_wait.min(remaining);
            if !wait_for.is_zero() {
                let _ = tokio::time::timeout(wait_for, notified).await;
                match crate::observability::trace_span("auth.check", repository.check(id)).await {
                    Ok(Some(updated)) => session = updated,
                    Ok(None) => {
                        state.waiters.cleanup_if_sole(id, &notify);
                        return text_error("Session not found", headers);
                    }
                    Err(_) => {
                        state.waiters.cleanup_if_sole(id, &notify);
                        return crate::http_format::internal_error();
                    }
                }
            }
        }
        state.waiters.cleanup_if_sole(id, &notify);
    }
    if session.status == Some(1) {
        return text_error("User canceled", headers);
    }
    if Utc::now() > session.expiration_time {
        return text_error("Request Expired", headers);
    }
    if session.status == Some(3) {
        return match session.error_message {
            Some(message) => text_error(&message, headers),
            None => StatusCode::BAD_REQUEST.into_response(),
        };
    }
    if session.status != Some(2) {
        return text_error("Waiting for response", headers);
    }
    crate::http_format::json(
        StatusCode::OK,
        json!({"publicCertThumbprint": session.public_cert_thumbprint, "username":session.email}),
        headers,
    )
}

fn form_decode(value: &str) -> String {
    percent_encoding::percent_decode_str(&value.replace('+', " "))
        .decode_utf8_lossy()
        .into_owned()
}

pub(crate) async fn sync_endpoint(
    state: &SessionHttpState,
    body: axum::body::Body,
    headers: &HeaderMap,
) -> Response {
    let input = match crate::http_input::json_body::<crate::http_input::SyncAccounts>(body, headers)
        .await
    {
        Ok(input) => input,
        Err(response) => return response,
    };
    let repository =
        match SessionsRepository::new(&state.postgres, &state.redis, state.timeout, None) {
            Ok(repository) => repository,
            Err(_) => return crate::http_format::internal_error(),
        };
    let guids: Vec<String> = input
        .guids
        .unwrap_or_default()
        .into_iter()
        .flatten()
        .collect();
    match crate::observability::trace_span(
        "auth.sync_accounts",
        repository.sync_accounts_for_query(&guids, input.device_id.as_deref()),
    )
    .await
    {
        Ok(accounts) => crate::http_format::json(
            StatusCode::OK,
            json!(
                accounts
                    .into_iter()
                    .map(|account| json!({"username":account.email_hash,"userGuid":account.guid}))
                    .collect::<Vec<_>>()
            ),
            headers,
        ),
        Err(_) => crate::http_format::internal_error(),
    }
}

pub(crate) async fn authorize_endpoint(
    state: &SessionHttpState,
    body: axum::body::Body,
    headers: &HeaderMap,
) -> Response {
    let input =
        match crate::http_input::json_body::<crate::http_input::Authorize>(body, headers).await {
            Ok(input) => input,
            Err(response) => return response,
        };
    let repository =
        match SessionsRepository::new(&state.postgres, &state.redis, state.timeout, None) {
            Ok(repository) => repository,
            Err(_) => return crate::http_format::internal_error(),
        };
    let session = match repository.check(input.session_id).await {
        Ok(Some(session)) => session,
        Ok(None) => return text_error("Session not found", headers),
        Err(_) => return crate::http_format::internal_error(),
    };
    let Some(signature) = input.signed_hash.as_deref().filter(|v| !v.is_empty()) else {
        return text_error("Invalid signature", headers);
    };
    let Some(thumbprint) = input
        .public_cert_thumbprint
        .as_deref()
        .filter(|v| !v.is_empty())
    else {
        return text_error("Invalid signature", headers);
    };
    let certificate = match repository
        .get_certificate_for_query(session.email.as_deref(), thumbprint)
        .await
    {
        Ok(Some(certificate)) => certificate,
        Ok(None) => return text_error("Invalid signature", headers),
        Err(_) => return crate::http_format::internal_error(),
    };
    match crate::signature::verify(
        session.random_string.as_deref(),
        signature,
        certificate.public_certificate.as_deref(),
    ) {
        Some(true) => (),
        Some(false) => return text_error("Invalid signature", headers),
        None => return crate::http_format::internal_error(),
    }
    if repository
        .verify(input.session_id, Some(signature), Some(thumbprint))
        .await
        .is_err()
    {
        return crate::http_format::internal_error();
    }
    state.notify_session(input.session_id);
    crate::http_format::json(
        StatusCode::OK,
        json!({"sessionId": input.session_id, "registeredDevices": []}),
        headers,
    )
}

fn is_session_pending(session: &crate::sessions::SessionTempRecord) -> bool {
    !matches!(session.status, Some(1..=3)) && Utc::now() <= session.expiration_time
}

fn bind_wait_duration(query: Option<&str>) -> Option<Duration> {
    let raw = bind_string(query, "wait")?;
    let secs: u64 = raw.trim().parse().ok()?;
    (secs > 0).then(|| Duration::from_secs(secs.min(MAX_CHECK_WAIT_SECS)))
}

pub(crate) async fn active_endpoint(
    state: &SessionHttpState,
    body: axum::body::Body,
    headers: &HeaderMap,
) -> Response {
    let input =
        match crate::http_input::json_body::<crate::http_input::ActiveSession>(body, headers).await
        {
            Ok(input) => input,
            Err(response) => return response,
        };
    let repository =
        match SessionsRepository::new(&state.postgres, &state.redis, state.timeout, None) {
            Ok(repository) => repository,
            Err(_) => return crate::http_format::internal_error(),
        };
    let session = match crate::observability::trace_span(
        "auth.get_active_session",
        repository.get_active_for_query(input.device_id.as_deref(), Utc::now()),
    )
    .await
    {
        Ok(Some(session)) => session,
        Ok(None) => return StatusCode::OK.into_response(),
        Err(_) => return crate::http_format::internal_error(),
    };
    let Some(color) = parse_color(session.check_color.as_deref()) else {
        return crate::http_format::internal_error();
    };
    #[derive(serde::Serialize)]
    #[serde(rename_all = "camelCase")]
    struct Notification {
        sender: Option<String>,
        confirmation_color: i32,
        confirmation_number: Option<i32>,
        session_id: Uuid,
        #[serde(with = "crate::sessions::dotnet_utc")]
        expiration_time: chrono::DateTime<Utc>,
        random_string: Option<String>,
        return_host: Option<String>,
        account_guid: Uuid,
    }
    let value = Notification {
        return_host: session.return_url.as_deref().map(return_host),
        sender: session.client_id,
        confirmation_color: color,
        confirmation_number: session.check_number,
        session_id: session.guid,
        expiration_time: session.expiration_time,
        random_string: session.random_string,
        account_guid: session.user_guid,
    };
    match serde_json::to_value(value) {
        Ok(value) => crate::http_format::json(StatusCode::OK, value, headers),
        Err(_) => crate::http_format::internal_error(),
    }
}

fn parse_color(value: Option<&str>) -> Option<i32> {
    let value = value?.trim();
    if let Ok(number) = value.parse::<i32>() {
        return Some(number);
    }
    // Enum.Parse accepts comma-separated names without a Flags attribute.
    value.split(',').try_fold(0, |result, name| {
        Some(
            result
                | match name.trim() {
                    "blue" => 1,
                    "red" => 2,
                    "green" => 3,
                    "yellow" => 4,
                    _ => return None,
                },
        )
    })
}

// System.Uri.Host differs from WHATWG for Unicode, mailto and file paths.
// Preserve the original value when construction fails, as the legacy action does.
pub(crate) fn return_host(original: &str) -> String {
    let value = original.trim();
    if value.len() >= 3
        && value.as_bytes()[0].is_ascii_alphabetic()
        && value.as_bytes()[1] == b':'
        && matches!(value.as_bytes()[2], b'/' | b'\\')
    {
        return String::new();
    }
    let normalized;
    let value = if value.starts_with("//") || value.starts_with("\\\\") {
        normalized = format!("file:{}", value.replace('\\', "/"));
        normalized.as_str()
    } else {
        value
    };
    let Some((scheme, rest)) = value.split_once(':') else {
        return original.to_owned();
    };
    let mailto = scheme.eq_ignore_ascii_case("mailto");
    let authority = if mailto {
        Some(rest)
    } else {
        rest.strip_prefix("//")
    };
    if matches!(
        scheme.to_ascii_lowercase().as_str(),
        "http" | "https" | "ftp"
    ) && authority.is_none()
    {
        return original.to_owned();
    }
    let Some(authority) = authority else {
        return match url::Url::parse(value) {
            Ok(_) => String::new(),
            Err(_) => original.to_owned(),
        };
    };
    let authority = authority.split(['/', '?', '#']).next().unwrap_or("");
    if authority.chars().any(|c| c == '\\' || c.is_control()) {
        return original.to_owned();
    }
    let host_port = authority.rsplit('@').next().unwrap_or("");
    let raw_host = if host_port.starts_with('[') {
        let Some(end) = host_port.find(']') else {
            return original.to_owned();
        };
        &host_port[..=end]
    } else {
        host_port.split(':').next().unwrap_or("")
    };
    if raw_host.starts_with('[') && raw_host.contains('%') {
        let address = raw_host[1..raw_host.len() - 1]
            .split('%')
            .next()
            .unwrap_or("");
        let Ok(address) = address.parse::<std::net::Ipv6Addr>() else {
            return original.to_owned();
        };
        let host = format!("[{address}]");
        // Validate the entire URI after removing only the IPv6 zone. An otherwise
        // invalid scheme or port must still return the original legacy value.
        let candidate = value.replacen(raw_host, &host, 1);
        return if url::Url::parse(&candidate).is_ok() {
            host
        } else {
            original.to_owned()
        };
    }
    if raw_host.contains('%') {
        return original.to_owned();
    }
    let candidate = if mailto {
        format!("http://{authority}")
    } else {
        value.to_owned()
    };
    let Ok(parsed) = url::Url::parse(&candidate) else {
        return original.to_owned();
    };
    match parsed.host() {
        Some(url::Host::Domain(_)) => raw_host.to_lowercase(),
        Some(_) => parsed.host_str().unwrap_or("").to_owned(),
        None => String::new(),
    }
}

pub(crate) async fn read_endpoint(
    state: &SessionHttpState,
    query: Option<&str>,
    headers: &HeaderMap,
) -> Response {
    let id = match bind_guid(query) {
        Ok(id) => id,
        Err((value, empty)) => return invalid_guid(&value, empty, false, headers),
    };
    let Some(thumbprint) = bind_string(query, "thumbprint") else {
        return text_error("Session not found", headers);
    };
    let username = bind_string(query, "username");
    let repository =
        match SessionsRepository::new(&state.postgres, &state.redis, state.timeout, None) {
            Ok(repository) => repository,
            Err(_) => return crate::http_format::internal_error(),
        };
    let (session, public_cert) = match repository
        .get_authorized_for_query(id, &thumbprint, username.as_deref())
        .await
    {
        Ok(Some(value)) => value,
        Ok(None) => return text_error("Session not found", headers),
        Err(_) => return crate::http_format::internal_error(),
    };
    // Preserve SQL ownership lookup before touching the cache, even if it is corrupt.
    let cached = match repository.check(id).await {
        Ok(value) => value,
        Err(_) => return crate::http_format::internal_error(),
    };
    #[derive(serde::Serialize)]
    #[serde(rename_all = "camelCase")]
    struct SessionResponse {
        signed_hash: Option<String>,
        public_cert: Option<String>,
        #[serde(with = "crate::sessions::dotnet_utc")]
        expiration_time: chrono::DateTime<Utc>,
        random_string: Option<String>,
    }
    let value = SessionResponse {
        signed_hash: session.signature,
        public_cert,
        expiration_time: session.expires_at,
        random_string: cached.and_then(|record| record.random_string),
    };
    match serde_json::to_value(value) {
        Ok(value) => crate::http_format::json(StatusCode::OK, value, headers),
        Err(_) => crate::http_format::internal_error(),
    }
}

pub(crate) fn bind_string(query: Option<&str>, name: &str) -> Option<String> {
    for pair in query.unwrap_or("").split('&') {
        let (key, value) = pair.split_once('=').unwrap_or((pair, ""));
        if form_decode(key).eq_ignore_ascii_case(name) {
            let value = form_decode(value);
            return (!value.trim().is_empty()).then_some(value);
        }
    }
    None
}

fn bind_guid(query: Option<&str>) -> Result<Uuid, (String, bool)> {
    let mut values = Vec::new();
    for pair in query.unwrap_or("").split('&') {
        let (key, value) = pair.split_once('=').unwrap_or((pair, ""));
        if form_decode(key).eq_ignore_ascii_case("sessionId") {
            values.push(form_decode(value));
        }
    }
    match values.first() {
        None => Ok(Uuid::nil()),
        Some(first) => parse_guid(first).ok_or_else(|| {
            (
                values
                    .iter()
                    .filter(|v| !v.is_empty())
                    .cloned()
                    .collect::<Vec<_>>()
                    .join(","),
                first.trim().is_empty(),
            )
        }),
    }
}

pub(crate) fn parse_guid(value: &str) -> Option<Uuid> {
    let value = value.trim();
    if value.starts_with('{') && value.contains(',') {
        // Guid's X form is a tuple of hexadecimal integers, not UUID URN syntax.
        let compact: String = value.chars().filter(|c| !c.is_whitespace()).collect();
        let inner = compact.strip_prefix('{')?.strip_suffix('}')?;
        let (prefix, bytes) = inner.split_once(",{")?;
        let bytes = bytes.strip_suffix('}')?;
        let fields: Vec<_> = prefix.split(',').chain(bytes.split(',')).collect();
        if fields.len() != 11 {
            return None;
        }
        let mut hex = String::new();
        for (index, field) in fields.iter().enumerate() {
            let digits = field
                .strip_prefix("0x")
                .or_else(|| field.strip_prefix("0X"))?;
            let width = match index {
                0 => 8,
                1 | 2 => 4,
                _ => 2,
            };
            if digits.is_empty()
                || digits.len() > width
                || !digits.bytes().all(|c| c.is_ascii_hexdigit())
            {
                return None;
            }
            hex.push_str(&format!("{:0>width$}", digits));
        }
        return Uuid::parse_str(&hex).ok();
    }
    let inner = if value.starts_with('(') {
        value.strip_prefix('(')?.strip_suffix(')')?
    } else if value.starts_with('{') {
        value.strip_prefix('{')?.strip_suffix('}')?
    } else {
        value
    };
    if (inner.len() == 32 && inner.len() == value.len()) || inner.len() == 36 {
        Uuid::parse_str(inner).ok()
    } else {
        None
    }
}

fn invalid_guid(value: &str, empty: bool, cancel: bool, headers: &HeaderMap) -> Response {
    let key = if cancel { "SessionId" } else { "sessionId" };
    let message = if empty {
        format!("The value '{value}' is invalid.")
    } else {
        format!("The value '{value}' is not valid.")
    };
    let trace_id = format!(
        "00-{}-{}-00",
        Uuid::new_v4().simple(),
        &Uuid::new_v4().simple().to_string()[..16]
    );
    crate::http_format::encoded(
        StatusCode::BAD_REQUEST,
        json!({
            "type":"https://tools.ietf.org/html/rfc9110#section-15.5.1",
            "title":"One or more validation errors occurred.", "status":400,
            "errors": {key:[message]}, "traceId":trace_id
        })
        .to_string(),
        "application/problem+json",
        headers,
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn bind_wait_duration_clamps_and_ignores_zero_or_invalid() {
        assert_eq!(bind_wait_duration(None), None);
        assert_eq!(bind_wait_duration(Some("sessionId=abc")), None);
        assert_eq!(bind_wait_duration(Some("sessionId=abc&wait=0")), None);
        assert_eq!(bind_wait_duration(Some("sessionId=abc&wait=-5")), None);
        assert_eq!(bind_wait_duration(Some("sessionId=abc&wait=abc")), None);
        assert_eq!(
            bind_wait_duration(Some("sessionId=abc&wait=8")),
            Some(Duration::from_secs(8))
        );
        assert_eq!(
            bind_wait_duration(Some("sessionId=abc&WAIT=120")),
            Some(Duration::from_secs(MAX_CHECK_WAIT_SECS))
        );
    }

    #[tokio::test]
    async fn session_waiters_wake_immediately_and_clean_up_shards() {
        let waiters = Arc::new(SessionWaiters::new());
        let id = Uuid::new_v4();
        let notify = waiters.subscribe(id);
        let notified = notify.notified();
        tokio::pin!(notified);
        notified.as_mut().enable();

        let waiters_bg = Arc::clone(&waiters);
        tokio::spawn(async move {
            tokio::time::sleep(Duration::from_millis(10)).await;
            waiters_bg.notify(id);
        });

        tokio::time::timeout(Duration::from_secs(1), notified)
            .await
            .expect("waiter should wake immediately on notify");
        waiters.cleanup_if_sole(id, &notify);
        assert!(waiters.shard(id).lock().unwrap().is_empty());
    }
}
