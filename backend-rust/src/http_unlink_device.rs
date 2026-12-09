//! Anonymous single-use unlink grant consumption against the existing stores.
use crate::{http_format, http_input, http_sessions::SessionHttpState};
use axum::{
    body::Body,
    http::{HeaderMap, StatusCode},
    response::{IntoResponse, Response},
};
use chrono::{DateTime, Utc};
use serde::{
    Deserialize, Deserializer,
    de::{MapAccess, Visitor},
};
use serde_json::json;
use sha2::{Digest, Sha256};
use uuid::Uuid;

#[derive(Default)]
struct Input {
    token: Option<String>,
}
impl<'de> Deserialize<'de> for Input {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = Input;
            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("an unlink request")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Input, M::Error> {
                let mut input = Input::default();
                while let Some(key) = map.next_key::<String>()? {
                    if key.eq_ignore_ascii_case("unlinkToken") {
                        input.token = map.next_value()?;
                    } else {
                        map.next_value::<serde::de::IgnoredAny>()?;
                    }
                }
                Ok(input)
            }
        }
        deserializer.deserialize_map(Object)
    }
}
#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
struct Grant {
    user_id: i64,
    device_id: i64,
    user_device_id: Option<i64>,
    #[serde(with = "crate::sessions::dotnet_utc")]
    expires_at: DateTime<Utc>,
}

pub(crate) async fn endpoint(
    state: &SessionHttpState,
    body: Body,
    headers: &HeaderMap,
) -> Response {
    let input = match http_input::json_body::<Input>(body, headers).await {
        Ok(v) => v,
        Err(r) => return r,
    };
    let mut errors = Vec::new();
    if input.token.as_deref().is_none_or(|v| v.trim().is_empty()) {
        errors.push("The UnlinkToken field is required.");
    }
    if input
        .token
        .as_ref()
        .is_some_and(|v| v.encode_utf16().count() != 64)
    {
        errors.push("The field UnlinkToken must be a string with a minimum length of 64 and a maximum length of 64.");
    }
    if !errors.is_empty() {
        return http_format::encoded(StatusCode::BAD_REQUEST,json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{"UnlinkToken":errors},"traceId":Uuid::new_v4().to_string()}).to_string(),"application/problem+json",headers);
    }
    let token = input.token.unwrap_or_default();
    if token.len() != 64 || !token.bytes().all(|v| v.is_ascii_hexdigit()) {
        return invalid(headers);
    }
    match consume(state, &token).await {
        Ok(true) => StatusCode::OK.into_response(),
        Ok(false) => invalid(headers),
        Err(_) => http_format::internal_error(),
    }
}
fn invalid(headers: &HeaderMap) -> Response {
    http_format::text_error("Invalid or expired unlink token", headers)
}

async fn consume(
    state: &SessionHttpState,
    token: &str,
) -> Result<bool, Box<dyn std::error::Error + Send + Sync>> {
    let hash = Sha256::digest(token.as_bytes())
        .iter()
        .map(|b| format!("{b:02X}"))
        .collect::<String>();
    let key = format!("passi_webapi.DeviceSecurity.DeviceUnlinkGrant.{hash}");
    let Some(value) = state.redis.consume::<serde_json::Value>(&key).await? else {
        return Ok(false);
    };
    if value.is_null() {
        return Ok(false);
    }
    // Newtonsoft resolves property names case-insensitively. Keep the original
    // payload intact for best-effort restoration if the later SQL write fails.
    let mut typed = value.clone();
    if let Some(fields) = typed.as_object_mut() {
        let original = std::mem::take(fields);
        for (name, value) in original {
            let canonical = ["UserId", "DeviceId", "UserDeviceId", "ExpiresAt"]
                .into_iter()
                .find(|candidate| candidate.eq_ignore_ascii_case(&name));
            fields.insert(canonical.map_or(name.clone(), str::to_owned), value);
        }
    }
    let grant: Grant = serde_json::from_value(typed)?;
    if grant.expires_at <= Utc::now() {
        return Ok(false);
    }
    if let Err(error) = unlink(state, &grant).await {
        if let Ok(remaining) = (grant.expires_at - Utc::now()).to_std() {
            let _ = state.redis.put(&key, &value, remaining).await;
        }
        return Err(error);
    }
    Ok(true)
}
async fn unlink(
    state: &SessionHttpState,
    grant: &Grant,
) -> Result<(), Box<dyn std::error::Error + Send + Sync>> {
    let config = state
        .transaction_config
        .as_ref()
        .ok_or("Missing transaction configuration")?;
    let (mut client, connection) = config.connect(tokio_postgres::NoTls).await?;
    tokio::spawn(async move {
        let _ = connection.await;
    });
    let tx = client.transaction().await?;
    let user = tx
        .query_opt(
            r#"SELECT "DeviceId" FROM "Users" WHERE "Id"=$1 FOR UPDATE"#,
            &[&grant.user_id],
        )
        .await?;
    if let Some(user) = user {
        let primary: Option<i64> = user.try_get(0)?;
        let links=tx.query(r#"SELECT "Id","DeviceId" FROM "UserDevices" WHERE "UserId"=$1 ORDER BY "CreationTime" DESC"#,&[&grant.user_id]).await?;
        let selected = links.iter().find(|row| {
            row.get::<_, i64>(1) == grant.device_id
                && grant
                    .user_device_id
                    .is_none_or(|id| row.get::<_, i64>(0) == id)
        });
        if !(grant.user_device_id.is_some() && selected.is_none())
            && (selected.is_some() || primary == Some(grant.device_id))
        {
            let selected_id = selected.map(|row| row.get::<_, i64>(0));
            if let Some(id) = selected_id {
                tx.execute(
                    r#"DELETE FROM "UserDevices" WHERE "Id"=$1 AND "UserId"=$2"#,
                    &[&id, &grant.user_id],
                )
                .await?;
            }
            if primary == Some(grant.device_id) {
                let replacement = links
                    .iter()
                    .find(|row| Some(row.get::<_, i64>(0)) != selected_id)
                    .map(|row| row.get::<_, i64>(1));
                tx.execute(r#"UPDATE "Users" SET "DeviceId"=$1,"ModifiedTime"=$2,"ModifiedById"=NULL WHERE "Id"=$3"#,&[&replacement,&Utc::now(),&grant.user_id]).await?;
            }
        }
    }
    tx.commit().await?;
    Ok(())
}
