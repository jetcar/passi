//! Read-only device list with the legacy account/certificate ownership boundary.
use crate::{http_format, http_input, http_sessions::SessionHttpState};
use axum::{
    body::Body,
    http::{HeaderMap, StatusCode, header},
    response::Response,
};
use chrono::{DateTime, Utc};
use serde::Serialize;

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct ManagedDevice {
    device_id: Option<String>,
    platform: Option<String>,
    #[serde(with = "crate::sessions::dotnet_utc")]
    creation_time: DateTime<Utc>,
    is_current: bool,
}

pub(crate) async fn endpoint(
    state: &SessionHttpState,
    body: Body,
    headers: &HeaderMap,
) -> Response {
    let input = match http_input::json_body::<http_input::ManageDevices>(body, headers).await {
        Ok(input) => input,
        Err(response) => return response,
    };
    match list(state, input, headers).await {
        Ok(response) => response,
        Err(_) => http_format::internal_error(),
    }
}

async fn list(
    state: &SessionHttpState,
    input: http_input::ManageDevices,
    headers: &HeaderMap,
) -> Result<Response, Box<dyn std::error::Error + Send + Sync>> {
    // One statement keeps ownership and eager-loaded membership in the same SQL
    // snapshot. A left-join sentinel distinguishes an owned empty account from an
    // ownership failure without a second check or a primary-device fallback.
    let rows = state.postgres.client().query(
        r#"SELECT d."Id",d."DeviceId",d."Platform",d."CreationTime"
        FROM (SELECT u."Id" FROM "Users" u WHERE u."Guid"=$1 AND EXISTS
            (SELECT 1 FROM "Certificates" c WHERE c."UserId"=u."Id" AND c."Thumbprint"=$2) LIMIT 1) u
        LEFT JOIN "UserDevices" l ON l."UserId"=u."Id"
        LEFT JOIN "Devices" d ON d."Id"=l."DeviceId"
        ORDER BY d."CreationTime" DESC,l."Id""#,
        &[&input.account_guid, &input.thumbprint],
    ).await?;
    if rows.is_empty() {
        // ClientException middleware bypasses Accept and charset negotiation.
        let mut response = Response::new(Body::from(
            r#"{"Data":null,"Succeeded":false,"errors":"Account not found"}"#,
        ));
        *response.status_mut() = StatusCode::BAD_REQUEST;
        response
            .headers_mut()
            .insert(header::CONTENT_TYPE, "application/json".parse()?);
        return Ok(response);
    }
    let mut devices = Vec::new();
    for row in rows {
        if row.try_get::<_, Option<i64>>("Id")?.is_none() {
            continue;
        }
        let device_id: Option<String> = row.try_get("DeviceId")?;
        devices.push(ManagedDevice {
            is_current: device_id == input.current_device_id,
            device_id,
            platform: row.try_get("Platform")?,
            creation_time: row.try_get("CreationTime")?,
        });
    }
    Ok(http_format::json(
        StatusCode::OK,
        serde_json::to_value(devices)?,
        headers,
    ))
}
