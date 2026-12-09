//! Legacy account-owned device deletion. Link/primary changes commit before
//! separate physical-device cleanup; this is deliberately not one transaction.
use crate::{http_format, http_input, http_sessions::SessionHttpState};
use axum::{
    body::Body,
    http::{HeaderMap, StatusCode, header},
    response::{IntoResponse, Response},
};
use serde::{
    Deserialize, Deserializer,
    de::{Error as _, MapAccess, Visitor},
};
use uuid::Uuid;

#[derive(Default)]
struct DeleteDevice {
    account_guid: Uuid,
    thumbprint: Option<String>,
    device_id: Option<String>,
    current_device_id: Option<String>,
}

// Match the existing MVC JSON GUID adapter, not the broader query GUID binder.
struct JsonGuid(Uuid);
impl<'de> Deserialize<'de> for JsonGuid {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let value = String::deserialize(deserializer)?;
        if value.len() != 36 {
            return Err(D::Error::custom("Invalid GUID."));
        }
        Uuid::parse_str(&value).map(Self).map_err(D::Error::custom)
    }
}

// Private copy of http_input's unknown-property depth gate: preserve eager
// validation and duplicate order without exposing unrelated parser internals.
struct BoundedIgnored;
impl<'de> Deserialize<'de> for BoundedIgnored {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let raw = <&'de serde_json::value::RawValue>::deserialize(deserializer)?;
        let (mut depth, mut quoted, mut escaped) = (1_u32, false, false);
        for byte in raw.get().bytes() {
            if quoted {
                if escaped {
                    escaped = false;
                } else if byte == b'\\' {
                    escaped = true;
                } else if byte == b'"' {
                    quoted = false;
                }
            } else {
                match byte {
                    b'"' => quoted = true,
                    b'[' | b'{' => {
                        depth += 1;
                        if depth > 32 {
                            return Err(D::Error::custom("Maximum JSON depth exceeded."));
                        }
                    }
                    b']' | b'}' => depth -= 1,
                    _ => {}
                }
            }
        }
        Ok(Self)
    }
}

impl<'de> Deserialize<'de> for DeleteDevice {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = DeleteDevice;
            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("a device deletion request")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = DeleteDevice::default();
                while let Some(key) = map.next_key::<String>()? {
                    match key.to_ascii_lowercase().as_str() {
                        "accountguid" => value.account_guid = map.next_value::<JsonGuid>()?.0,
                        "thumbprint" => value.thumbprint = map.next_value()?,
                        "deviceid" => value.device_id = map.next_value()?,
                        "currentdeviceid" => value.current_device_id = map.next_value()?,
                        _ => {
                            map.next_value::<BoundedIgnored>()?;
                        }
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

pub(crate) async fn endpoint(
    state: &SessionHttpState,
    body: Body,
    headers: &HeaderMap,
) -> Response {
    let input = match http_input::json_body::<DeleteDevice>(body, headers).await {
        Ok(value) => value,
        Err(response) => return response,
    };
    // C# string equality also makes null == null true, before any account query.
    if input.device_id == input.current_device_id {
        return client_error("Current device cannot be removed");
    }
    let Some(config) = state.transaction_config.as_ref() else {
        return http_format::internal_error();
    };
    match remove(config, &input).await {
        Ok(Some(message)) => client_error(message),
        Ok(None) => StatusCode::OK.into_response(),
        Err(RemoveError::Concurrency) => {
            let mut response = client_error(
                "The database operation was expected to affect 1 row(s), but actually affected 0 row(s); data may have been modified or deleted since entities were loaded. See https://go.microsoft.com/fwlink/?LinkId=527962 for information on understanding and handling optimistic concurrency exceptions.",
            );
            *response.status_mut() = StatusCode::INTERNAL_SERVER_ERROR;
            response
        }
        Err(RemoveError::Database) => http_format::internal_error(),
    }
}

enum RemoveError {
    Database,
    Concurrency,
}
impl From<tokio_postgres::Error> for RemoveError {
    fn from(_: tokio_postgres::Error) -> Self {
        Self::Database
    }
}

fn client_error(message: &str) -> Response {
    let mut response = Response::new(Body::from(
        serde_json::json!({
            "Data": null, "Succeeded": false, "errors": message
        })
        .to_string(),
    ));
    *response.status_mut() = StatusCode::BAD_REQUEST;
    response.headers_mut().insert(
        header::CONTENT_TYPE,
        axum::http::HeaderValue::from_static("application/json"),
    );
    response
}

async fn remove(
    config: &tokio_postgres::Config,
    input: &DeleteDevice,
) -> Result<Option<&'static str>, RemoveError> {
    // A dedicated request connection prevents transaction interleaving with
    // the shared client's concurrent queries. The initial eager read is outside
    // SaveChanges, as in UserRepository.GetUserByAccount.
    let (mut client, connection) = config.connect(tokio_postgres::NoTls).await?;
    tokio::spawn(async move {
        let _ = connection.await;
    });
    let rows = client.query(r#"SELECT u."Id" AS owner_id,u."DeviceId" AS primary_id,
        l."Id" AS link_id,l."DeviceId" AS physical_id,l."CreationTime",d."DeviceId" AS device_text
        FROM (SELECT "Id","DeviceId" FROM "Users" u WHERE "Guid"=$1 AND EXISTS
          (SELECT 1 FROM "Certificates" c WHERE c."UserId"=u."Id" AND c."Thumbprint" IS NOT DISTINCT FROM $2) LIMIT 1) u
        LEFT JOIN "UserDevices" l ON l."UserId"=u."Id"
        LEFT JOIN "Devices" d ON d."Id"=l."DeviceId" ORDER BY l."Id""#,
        &[&input.account_guid, &input.thumbprint]).await?;
    let Some(owner) = rows.first() else {
        return Ok(Some("Account not found"));
    };
    let mut target = None;
    for row in &rows {
        if let Some(link_id) = row.try_get::<_, Option<i64>>("link_id")? {
            let text: Option<String> = row.try_get("device_text")?;
            if text == input.device_id {
                target = Some((link_id, row.try_get::<_, i64>("physical_id")?));
                break;
            }
        }
    }
    let Some((link_id, physical_id)) = target else {
        return Ok(Some("Device not found"));
    };
    let owner_id: i64 = owner.try_get("owner_id")?;
    let primary_id: Option<i64> = owner.try_get("primary_id")?;
    let mut replacement: Option<(chrono::DateTime<chrono::Utc>, i64)> = None;
    if primary_id == Some(physical_id) {
        for row in &rows {
            let id: Option<i64> = row.try_get("link_id")?;
            if id.is_some() && id != Some(link_id) {
                let created: chrono::DateTime<chrono::Utc> = row.try_get("CreationTime")?;
                if replacement.as_ref().is_none_or(|(time, _)| created > *time) {
                    replacement = Some((created, row.try_get("physical_id")?));
                }
            }
        }
    }
    let tx = client.transaction().await?;
    let affected = tx
        .execute(r#"DELETE FROM "UserDevices" WHERE "Id"=$1"#, &[&link_id])
        .await?;
    if affected != 1 {
        // EF tracks the selected link and requires exactly one affected row.
        // A competing deletion must not be reported as a successful no-op.
        tx.rollback().await?;
        return Err(RemoveError::Concurrency);
    }
    if primary_id == Some(physical_id) {
        let next = replacement.map(|(_, id)| id);
        tx.execute(r#"UPDATE "Users" SET "DeviceId"=$1,"ModifiedTime"=$2,"ModifiedById"=NULL WHERE "Id"=$3"#,
            &[&next, &chrono::Utc::now(), &owner_id]).await?;
    }
    tx.commit().await?;
    // Cleanup is intentionally after commit. Its failure cannot roll back the
    // removed link/changed primary; do not silently make this lifecycle atomic.
    let linked: bool = client
        .query_one(
            r#"SELECT EXISTS(SELECT 1 FROM "UserDevices" WHERE "DeviceId"=$1)"#,
            &[&physical_id],
        )
        .await?
        .try_get(0)?;
    if !linked {
        let primary: bool = client
            .query_one(
                r#"SELECT EXISTS(SELECT 1 FROM "Users" WHERE "DeviceId"=$1)"#,
                &[&physical_id],
            )
            .await?
            .try_get(0)?;
        if !primary {
            client
                .execute(r#"DELETE FROM "Devices" WHERE "Id"=$1"#, &[&physical_id])
                .await?;
        }
    }
    Ok(None)
}
