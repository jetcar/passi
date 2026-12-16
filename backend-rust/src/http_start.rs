//! Start orchestration with an explicitly configured contract notification recorder.
//! This is not a production Firebase transport. Store writes retain legacy ordering.
use crate::{
    http_format, http_input,
    http_sessions::{SessionHttpState, return_host},
    sessions::{BeginSession, SessionsRepository},
};
use axum::{
    body::Body,
    http::{HeaderMap, StatusCode},
    response::{IntoResponse, Response},
};
use chrono::{Timelike, Utc};
use crate::os_rng::OsRng;
use serde::Serialize;
use serde_json::json;
use sha2::{Digest, Sha256};
use std::{collections::HashSet, io::Write, path::PathBuf, sync::Arc, time::Duration};
use tokio_postgres::Row;
use uuid::Uuid;

type Error = Box<dyn std::error::Error + Send + Sync>;

#[derive(Clone)]
enum NotificationTarget {
    Contract(PathBuf),
    Production(Arc<crate::firebase_push::FirebaseNotifier>),
}

#[derive(Clone)]
struct Device {
    id: i64,
    identifier: Option<String>,
    platform: Option<String>,
    token: Option<String>,
    link: Option<i64>,
}

impl Device {
    fn from_row(row: Row, link: Option<i64>) -> Result<Self, Error> {
        Ok(Self {
            id: row.try_get("Id")?,
            identifier: row.try_get("DeviceId")?,
            platform: row.try_get("Platform")?,
            token: row.try_get("NotificationToken")?,
            link,
        })
    }

    fn display(&self) -> String {
        let identifier = self.identifier.as_deref().unwrap_or_default();
        let units: Vec<_> = identifier.encode_utf16().collect();
        let short = if units.len() <= 10 {
            identifier.to_owned()
        } else {
            String::from_utf16_lossy(&units[..8])
        };
        let platform = self
            .platform
            .as_deref()
            .filter(|v| !blank(v))
            .unwrap_or("Registered device");
        format!("{platform} ({short})")
    }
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
    let client = state.postgres.client();
    let user = client.query_opt(r#"SELECT u."Id",u."Guid",u."DeviceId",EXISTS(SELECT 1 FROM "Certificates" c WHERE c."UserId"=u."Id") AS certificates FROM "Users" u WHERE u."EmailHash"=$1 LIMIT 1"#, &[&username]).await?;
    let Some(user) = user else {
        return Ok(http_format::text_error("username not found", headers));
    };
    let user_id: i64 = user.try_get("Id")?;
    let account_guid: Uuid = user.try_get("Guid")?;
    let primary_id: Option<i64> = user.try_get("DeviceId")?;
    // Keep a deterministic link-key order; duplicate selection is covered by the HTTP contract.
    let rows = client.query(r#"SELECT d.*,l."Id" AS link_id FROM "UserDevices" l JOIN "Devices" d ON d."Id"=l."DeviceId" WHERE l."UserId"=$1 ORDER BY l."Id""#, &[&user_id]).await?;
    let mut links = Vec::new();
    for row in rows {
        let link = row.try_get("link_id")?;
        links.push(Device::from_row(row, Some(link))?);
    }
    let primary = if let Some(id) = primary_id {
        let row = client
            .query_opt(r#"SELECT * FROM "Devices" WHERE "Id"=$1"#, &[&id])
            .await?;
        row.map(|row| Device::from_row(row, links.iter().find(|d| d.id == id).and_then(|d| d.link)))
            .transpose()?
    } else {
        None
    };
    let mut identifiers = HashSet::new();
    let mut registered: Vec<_> = links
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
        registered.push(device.clone());
    }
    if !user.try_get::<_, bool>("certificates")? || registered.is_empty() {
        return Ok(http_format::text_error(
            "No registered devices available for login approval",
            headers,
        ));
    }
    let color = match input.check_color {
        1 => "blue".to_owned(),
        2 => "red".to_owned(),
        3 => "green".to_owned(),
        4 => "yellow".to_owned(),
        other => other.to_string(),
    };
    let repository = SessionsRepository::new(&state.postgres, &state.redis, state.timeout, None)?;
    let session = crate::observability::trace_span(
        "auth.start.begin_session",
        repository.begin(&BeginSession {
            username: username.to_owned(),
            client_id: input.client_id.clone(),
            random_string: input.random_string,
            color: Some(color),
            return_url: input.return_url.clone(),
            check_number: input.check_number,
        }),
    )
    .await?;
    let device_ids: Vec<&str> = registered
        .iter()
        .filter_map(|d| d.identifier.as_deref().filter(|id| !blank(id)))
        .collect();
    let _ = repository
        .cache_active_for_devices(&device_ids, session.guid)
        .await;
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
                let timeout = state.timeout;
                let session = session.clone();
                tokio::spawn(async move {
                    // Match the legacy fire-and-forget dispatcher.
                    tokio::time::sleep(Duration::from_secs(3)).await;
                    if let Err(error) = notifier.send(&device_token, "Passi login", &payload).await
                    {
                        mark_session_error(redis, timeout, session, error).await;
                    }
                });
            }
        }
    }
    Ok(http_format::json(
        StatusCode::OK,
        json!({"sessionId":session.guid,"registeredDevices":registered.iter().map(Device::display).collect::<Vec<_>>()}),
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
}
