//! Start orchestration with an explicitly configured contract notification recorder.
//! This is not a production Firebase transport. Store writes retain legacy ordering.
use crate::os_rng::OsRng;
use crate::{
    http_format, http_input,
    http_sessions::{SessionHttpState, return_host},
    sessions::{BeginSession, SessionsRepository},
};
use axum::{
    body::Body,
    http::{HeaderMap, HeaderValue, StatusCode, header},
    response::{IntoResponse, Response},
};
use chrono::{Timelike, Utc};
use serde::Serialize;
use serde_json::json;
use sha2::{Digest, Sha256};
use std::{collections::HashSet, io::Write, path::PathBuf, sync::Arc, time::Duration};
use uuid::Uuid;

type Error = Box<dyn std::error::Error + Send + Sync>;

#[derive(Clone)]
enum NotificationTarget {
    Contract(PathBuf),
    Production(Arc<crate::firebase_push::FirebaseNotifier>),
}

struct Device {
    id: i64,
    identifier: Option<String>,
    token: Option<String>,
    link: Option<i64>,
}

const DEFAULT_EMAIL_BURST_LIMIT: u32 = 3;
const EMAIL_BURST_WINDOW: Duration = Duration::from_secs(10);
const DEFAULT_EMAIL_WINDOW_LIMIT: u32 = 15;
const EMAIL_LONG_WINDOW: Duration = Duration::from_secs(300);
const DEFAULT_IP_LIMIT: u32 = 30;
const IP_WINDOW: Duration = Duration::from_secs(60);
const UNKNOWN_USER_CACHE_TTL: Duration = Duration::from_secs(30);

fn rate_limit_setting(name: &str, default: u32) -> u32 {
    std::env::var(name)
        .ok()
        .and_then(|value| value.trim().parse::<u32>().ok())
        .unwrap_or(default)
}

fn client_ip_from_headers(headers: &HeaderMap) -> Option<String> {
    // HAProxy `option forwardfor` appends the real TCP peer IP at the end of X-Forwarded-For.
    // Reading the last entry prevents clients from spoofing the leading value.
    for value in headers.get_all("x-forwarded-for").iter().rev() {
        let Ok(text) = value.to_str() else { continue };
        for candidate in text.rsplit(',') {
            let trimmed = candidate.trim();
            if !trimmed.is_empty() {
                return Some(trimmed.to_owned());
            }
        }
    }
    None
}

fn rate_limited_response(retry: Duration, headers: &HeaderMap) -> Response {
    let retry_secs = retry.as_secs().max(1);
    let mut response = http_format::json(
        StatusCode::TOO_MANY_REQUESTS,
        json!({"errors": "Too many login attempts. Please try again later."}),
        headers,
    );
    if let Ok(value) = HeaderValue::from_str(&retry_secs.to_string()) {
        response.headers_mut().insert(header::RETRY_AFTER, value);
    }
    response
}

enum AdmissionDecision {
    Proceed,
    Denied(Response),
    CachedUnknownUser,
}

async fn check_start_admission_and_cache(
    state: &SessionHttpState,
    email_key_hash: &str,
    unknown_user_key: &str,
    headers: &HeaderMap,
) -> AdmissionDecision {
    let (ip_key, ip_limit) = match client_ip_from_headers(headers) {
        Some(ip) => (
            format!("passi_webapi.RateLimit.Start.Ip.{ip}"),
            rate_limit_setting("PASSI_START_IP_LIMIT", DEFAULT_IP_LIMIT),
        ),
        None => (String::new(), 0),
    };
    let burst_limit =
        rate_limit_setting("PASSI_START_EMAIL_BURST_LIMIT", DEFAULT_EMAIL_BURST_LIMIT);
    let burst_key = format!("passi_webapi.RateLimit.Start.EmailBurst.{email_key_hash}");
    let window_limit =
        rate_limit_setting("PASSI_START_EMAIL_WINDOW_LIMIT", DEFAULT_EMAIL_WINDOW_LIMIT);
    let window_key = format!("passi_webapi.RateLimit.Start.EmailWindow.{email_key_hash}");

    match state
        .redis
        .check_start_admission(
            &ip_key,
            ip_limit,
            IP_WINDOW,
            &burst_key,
            burst_limit,
            EMAIL_BURST_WINDOW,
            &window_key,
            window_limit,
            EMAIL_LONG_WINDOW,
            unknown_user_key,
        )
        .await
    {
        Ok(crate::redis_store::StartAdmission::RateLimited(retry)) => {
            AdmissionDecision::Denied(rate_limited_response(retry, headers))
        }
        Ok(crate::redis_store::StartAdmission::UnknownUserCached) => {
            AdmissionDecision::CachedUnknownUser
        }
        Ok(crate::redis_store::StartAdmission::Allowed) | Err(_) => AdmissionDecision::Proceed,
    }
}

async fn decoy_start_response(
    state: &SessionHttpState,
    input: &http_input::Start,
    headers: &HeaderMap,
) -> Result<Response, Error> {
    let guid = Uuid::new_v4();
    let now = Utc::now();
    let expiration_time = now
        .with_nanosecond(now.nanosecond() / 100 * 100)
        .ok_or("Invalid timestamp")?
        + chrono::Duration::from_std(state.timeout)?;
    let record = crate::sessions::SessionTempRecord {
        guid,
        user_id: 0,
        client_id: input.client_id.clone(),
        random_string: input.random_string.clone(),
        status: Some(0),
        public_cert_thumbprint: None,
        check_color: None,
        check_number: input.check_number,
        return_url: input.return_url.clone(),
        expiration_time,
        error_message: None,
        email: None,
        user_guid: Uuid::nil(),
    };
    let _ = state
        .redis
        .put(&crate::sessions::session_key(guid), &record, state.timeout)
        .await;
    Ok(http_format::json(
        StatusCode::OK,
        json!({"sessionId": guid, "registeredDevices": []}),
        headers,
    ))
}

fn blank(value: &str) -> bool {
    value.chars().all(char::is_whitespace)
}

pub(crate) async fn endpoint(
    state: &SessionHttpState,
    body: Body,
    headers: &HeaderMap,
) -> Response {
    let target = if let Some(directory) = state.notification_directory.as_ref() {
        NotificationTarget::Contract(directory.clone())
    } else if let Some(firebase) = state.firebase.as_ref() {
        NotificationTarget::Production(Arc::clone(firebase))
    } else {
        return StatusCode::NOT_FOUND.into_response();
    };
    let input = match http_input::json_body::<http_input::Start>(body, headers).await {
        Ok(input) => input,
        Err(response) => return response,
    };
    if let Some(response) = input.validate(headers) {
        return response;
    }
    match start(state, input, headers, target).await {
        Ok(response) => response,
        Err(_) => http_format::internal_error(),
    }
}

async fn start(
    state: &SessionHttpState,
    input: http_input::Start,
    headers: &HeaderMap,
    target: NotificationTarget,
) -> Result<Response, Error> {
    let username = input
        .username
        .as_deref()
        .ok_or("Missing validated username")?;
    let email_key_hash = upper_hex(&Sha256::digest(username.to_ascii_lowercase().as_bytes()));
    let unknown_user_key = format!("passi_webapi.AuthStart.UnknownUser.{email_key_hash}");
    match check_start_admission_and_cache(state, &email_key_hash, &unknown_user_key, headers).await
    {
        AdmissionDecision::Denied(response) => return Ok(response),
        AdmissionDecision::CachedUnknownUser => {
            return decoy_start_response(state, &input, headers).await;
        }
        AdmissionDecision::Proceed => {}
    }

    // Single pooled SQL query fetches user identity, certificate presence, linked devices,
    // and primary device together instead of 4 sequential round-trips.
    let rows = state
        .postgres
        .query(
            r#"WITH u AS (
                SELECT "Id", "Guid", "EmailHash", "DeviceId",
                       EXISTS(SELECT 1 FROM "Certificates" c WHERE c."UserId" = "Users"."Id") AS certificates
                FROM "Users"
                WHERE "EmailHash" = $1
                LIMIT 1
            )
            SELECT
                u."Id" AS user_id,
                u."Guid" AS user_guid,
                u."EmailHash" AS email_hash,
                u.certificates AS has_certificates,
                dev.kind AS row_kind,
                dev.link_id AS link_id,
                dev.device_pk AS device_pk,
                dev.device_identifier AS device_identifier,
                dev.notification_token AS notification_token
            FROM u
            LEFT JOIN LATERAL (
                SELECT 1::int AS kind, l."Id" AS link_id, d."Id" AS device_pk, d."DeviceId" AS device_identifier, d."NotificationToken" AS notification_token
                FROM "UserDevices" l
                JOIN "Devices" d ON d."Id" = l."DeviceId"
                WHERE l."UserId" = u."Id"
                UNION ALL
                SELECT 2::int AS kind, NULL::bigint AS link_id, p."Id" AS device_pk, p."DeviceId" AS device_identifier, p."NotificationToken" AS notification_token
                FROM "Devices" p
                WHERE u."DeviceId" IS NOT NULL AND p."Id" = u."DeviceId"
            ) dev ON TRUE
            ORDER BY dev.kind NULLS FIRST, dev.link_id NULLS LAST"#,
            &[&username],
        )
        .await?;

    let Some(first_row) = rows.first() else {
        let _ = state
            .redis
            .put(&unknown_user_key, &true, UNKNOWN_USER_CACHE_TTL)
            .await;
        return decoy_start_response(state, &input, headers).await;
    };
    let user_id: i64 = first_row.try_get("user_id")?;
    let account_guid: Uuid = first_row.try_get("user_guid")?;
    let email_hash: Option<String> = first_row.try_get("email_hash")?;
    let has_certificates: bool = first_row.try_get("has_certificates")?;

    let mut links = Vec::new();
    let mut raw_primary: Option<(i64, Option<String>, Option<String>)> = None;
    for row in &rows {
        match row.try_get::<_, Option<i32>>("row_kind")? {
            Some(1) => {
                links.push(Device {
                    id: row.try_get("device_pk")?,
                    identifier: row.try_get("device_identifier")?,
                    token: row.try_get("notification_token")?,
                    link: row.try_get("link_id")?,
                });
            }
            Some(2) => {
                raw_primary = Some((
                    row.try_get("device_pk")?,
                    row.try_get("device_identifier")?,
                    row.try_get("notification_token")?,
                ));
            }
            _ => {}
        }
    }
    let primary = raw_primary.map(|(pk, identifier, token)| {
        let link = links.iter().find(|d| d.id == pk).and_then(|d| d.link);
        Device {
            id: pk,
            identifier,
            token,
            link,
        }
    });

    let mut identifiers = HashSet::new();
    let mut registered: Vec<Device> = links
        .into_iter()
        .filter(|d| {
            d.identifier
                .as_deref()
                .is_some_and(|id| !blank(id) && identifiers.insert(id.to_owned()))
        })
        .collect();
    if let Some(device) = &primary
        && device
            .identifier
            .as_deref()
            .is_some_and(|id| !blank(id) && identifiers.insert(id.to_owned()))
    {
        registered.push(Device {
            id: device.id,
            identifier: device.identifier.clone(),
            token: device.token.clone(),
            link: device.link,
        });
    }
    if !has_certificates || registered.is_empty() {
        return decoy_start_response(state, &input, headers).await;
    }
    let color = match input.check_color {
        1 => "blue".to_owned(),
        2 => "red".to_owned(),
        3 => "green".to_owned(),
        4 => "yellow".to_owned(),
        other => other.to_string(),
    };
    let device_ids: Vec<&str> = registered
        .iter()
        .filter_map(|d| d.identifier.as_deref().filter(|id| !blank(id)))
        .collect();
    let repository = SessionsRepository::new(&state.postgres, &state.redis, state.timeout, None)?;
    let session = crate::observability::trace_span(
        "auth.start.begin_session",
        repository.begin_resolved(
            user_id,
            account_guid,
            email_hash,
            &BeginSession {
                username: username.to_owned(),
                client_id: input.client_id.clone(),
                random_string: input.random_string,
                color: Some(color),
                return_url: input.return_url.clone(),
                check_number: input.check_number,
            },
            &device_ids,
        ),
    )
    .await?;
    let host = input.return_url.as_deref().map(return_host);
    let api_base_url = match &target {
        NotificationTarget::Contract(_) => "https://contract.example/passiapi",
        NotificationTarget::Production(_) => state
            .api_base_url
            .as_deref()
            .ok_or("Missing notification API base URL")?,
    };
    let mut tokens = HashSet::new();
    let mut targets: Vec<_> = registered
        .iter()
        .filter(|d| {
            d.token
                .as_deref()
                .is_some_and(|t| !blank(t) && tokens.insert(t.to_owned()))
        })
        .collect();
    if targets.is_empty()
        && let Some(device) = &primary
        && device.token.as_deref().is_some_and(|t| !blank(t))
    {
        targets.push(device);
    }
    for device in targets {
        let mut random = [0_u8; 32];
        OsRng
            .try_fill_bytes(&mut random)
            .map_err(|_| "Random token generation failed")?;
        let token = upper_hex(&random);
        let hash = upper_hex(&Sha256::digest(token.as_bytes()));
        let now = Utc::now();
        let expires = now
            .with_nanosecond(now.nanosecond() / 100 * 100)
            .ok_or("Invalid timestamp")?
            + chrono::Duration::minutes(15);
        let mut expires_text = expires.format("%Y-%m-%dT%H:%M:%S").to_string();
        if expires.nanosecond() != 0 {
            expires_text.push('.');
            expires_text
                .push_str(format!("{:07}", expires.nanosecond() / 100).trim_end_matches('0'));
        }
        expires_text.push_str("+00:00");
        #[derive(Serialize)]
        #[serde(rename_all = "PascalCase")]
        struct Grant {
            user_id: i64,
            device_id: i64,
            user_device_id: Option<i64>,
            expires_at: String,
        }
        let grant = Grant {
            user_id,
            device_id: device.id,
            user_device_id: device.link,
            expires_at: expires_text,
        };
        state
            .redis
            .put(
                &format!("passi_webapi.DeviceSecurity.DeviceUnlinkGrant.{hash}"),
                &grant,
                Duration::from_secs(900),
            )
            .await?;
        let payload = serde_json::to_string(
            &json!({"Sender":input.client_id,"SessionId":session.guid,"ReturnHost":host,"AccountGuid":account_guid,"DeviceId":device.identifier,"UnlinkToken":token,"ApiBaseUrl":api_base_url}),
        )?;
        let device_token = device.token.as_deref().ok_or("Missing target")?;
        if device_token.starts_with("contract-fail-")
            && matches!(&target, NotificationTarget::Contract(_))
        {
            // Only the gated synthetic recorder exposes this fixed diagnostic.
            let mut response = Response::new(Body::from(
                json!({"Data":null,"Succeeded":false,"errors":"Synthetic notification failure"})
                    .to_string(),
            ));
            *response.status_mut() = StatusCode::INTERNAL_SERVER_ERROR;
            response.headers_mut().insert(
                axum::http::header::CONTENT_TYPE,
                axum::http::HeaderValue::from_static("application/json"),
            );
            return Ok(response);
        }
        match &target {
            NotificationTarget::Contract(directory) => {
                let record = serde_json::to_vec(
                    &json!({"token":device_token,"title":"Passi login","payload":payload,"host":host,"sessionId":session.guid}),
                )?;
                record_notification(directory.clone(), record).await?;
            }
            NotificationTarget::Production(notifier) => {
                let notifier = Arc::clone(notifier);
                let device_token = device_token.to_owned();
                let redis = state.redis.clone();
                let waiters = Arc::clone(&state.waiters);
                let timeout = state.timeout;
                let session = session.clone();
                tokio::spawn(async move {
                    // Match the legacy fire-and-forget dispatcher.
                    tokio::time::sleep(Duration::from_secs(3)).await;
                    if let Err(error) = notifier.send(&device_token, "Passi login", &payload).await
                    {
                        mark_session_error(redis, waiters, timeout, session, error).await;
                    }
                });
            }
        }
    }
    Ok(http_format::json(
        StatusCode::OK,
        json!({"sessionId": session.guid, "registeredDevices": []}),
        headers,
    ))
}

fn upper_hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02X}")).collect()
}

async fn record_notification(directory: PathBuf, record: Vec<u8>) -> Result<(), Error> {
    tokio::task::spawn_blocking(move || -> Result<(), std::io::Error> {
        let name = Uuid::new_v4().simple().to_string();
        let temporary = directory.join(format!("{name}.tmp"));
        let completed = directory.join(format!("{name}.json"));
        let mut file = std::fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)?;
        file.write_all(&record)?;
        file.sync_all()?;
        drop(file);
        std::fs::rename(temporary, completed)
    })
    .await??;
    Ok(())
}

async fn mark_session_error(
    redis: crate::redis_store::RedisStore,
    waiters: Arc<crate::http_sessions::SessionWaiters>,
    timeout: Duration,
    session: crate::sessions::SessionTempRecord,
    error: String,
) {
    let key = crate::sessions::session_key(session.guid);
    let Ok(Some(mut current)) = redis.get::<crate::sessions::SessionTempRecord>(&key).await else {
        return;
    };
    current.status = Some(3);
    current.error_message = Some(crate::firebase_push::truncate_error(&error));
    let _ = redis.put(&key, &current, timeout).await;
    waiters.notify(session.guid);
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn client_ip_reads_last_forwarded_entry() {
        let mut headers = HeaderMap::new();
        assert_eq!(client_ip_from_headers(&headers), None);

        headers.insert(
            "x-forwarded-for",
            HeaderValue::from_static("1.2.3.4, 203.0.113.42"),
        );
        assert_eq!(
            client_ip_from_headers(&headers).as_deref(),
            Some("203.0.113.42")
        );

        headers.append("x-forwarded-for", HeaderValue::from_static("198.51.100.7"));
        assert_eq!(
            client_ip_from_headers(&headers).as_deref(),
            Some("198.51.100.7")
        );
    }

    #[test]
    fn rate_limited_response_sets_429_and_retry_after() {
        let headers = HeaderMap::new();
        let response = rate_limited_response(Duration::from_secs(7), &headers);
        assert_eq!(response.status(), StatusCode::TOO_MANY_REQUESTS);
        assert_eq!(
            response
                .headers()
                .get(header::RETRY_AFTER)
                .and_then(|v| v.to_str().ok()),
            Some("7")
        );
    }
}
