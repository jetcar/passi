//! Legacy deletion-code and confirmation actions, with isolated local delivery.
use crate::{http_format, http_input, http_sessions::SessionHttpState};
use axum::{
    body::Body,
    http::{HeaderMap, StatusCode, header},
    response::{IntoResponse, Response},
};
use chrono::Utc;
use rsa::rand_core::{OsRng, RngCore};
use serde::{
    Deserialize, Deserializer,
    de::{MapAccess, Visitor},
};
use serde_json::json;
use uuid::Uuid;
type Error = Box<dyn std::error::Error + Send + Sync>;

#[derive(Default)]
struct DeleteRequest {
    email: Option<String>,
}
impl<'de> Deserialize<'de> for DeleteRequest {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = DeleteRequest;
            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("a deletion request")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = DeleteRequest::default();
                while let Some(key) = map.next_key::<String>()? {
                    if key.eq_ignore_ascii_case("email") {
                        value.email = map.next_value()?;
                    } else {
                        map.next_value::<serde::de::IgnoredAny>()?;
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}
pub(crate) async fn request_code(
    state: &SessionHttpState,
    body: Body,
    headers: &HeaderMap,
) -> Response {
    let input: DeleteRequest = match http_input::json_body(body, headers).await {
        Ok(v) => v,
        Err(r) => return r,
    };
    let Some(email) = input
        .email
        .as_deref()
        .map(str::trim)
        .filter(|v| !v.is_empty())
    else {
        return http_format::encoded(StatusCode::BAD_REQUEST,json!({"type":"https://tools.ietf.org/html/rfc9110#section-15.5.1","title":"One or more validation errors occurred.","status":400,"errors":{"Email":["The Email field is required."]},"traceId":Uuid::new_v4().to_string()}).to_string(),"application/problem+json",headers);
    };
    match prepare(state, email).await {
        Ok(Some(code)) => {
            if state.notification_directory.is_some() && crate::contract_delete_email::enabled() {
                match crate::contract_delete_email::record(state, email, &code).await {
                    Ok(()) => StatusCode::OK.into_response(),
                    Err(error) => failure(&error.to_string()),
                }
            } else if state.do_not_send_mail {
                StatusCode::OK.into_response()
            } else if let Some(sender) = state.signup_email.as_ref() {
                match sender.send(email, &code).await {
                    Ok(()) => StatusCode::OK.into_response(),
                    Err(error) => failure(&error),
                }
            } else {
                StatusCode::NOT_FOUND.into_response()
            }
        }
        Ok(None) => StatusCode::OK.into_response(),
        Err(_) => http_format::internal_error(),
    }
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
async fn prepare(state: &SessionHttpState, email: &str) -> Result<Option<String>, Error> {
    let (mut client, connection) = state
        .transaction_config
        .as_ref()
        .expect("route gated")
        .connect(tokio_postgres::NoTls)
        .await?;
    tokio::spawn(async move {
        let _ = connection.await;
    });
    let tx = client.transaction().await?;
    let exists: bool = tx
        .query_one(
            r#"SELECT EXISTS(SELECT 1 FROM "Users" WHERE "EmailHash"=$1)"#,
            &[&email],
        )
        .await?
        .get(0);
    if !exists {
        tx.commit().await?;
        return Ok(None);
    }
    let id: i64 = tx
        .query_one(
            r#"SELECT "Id" FROM "Users" WHERE "EmailHash"=$1 LIMIT 1"#,
            &[&email],
        )
        .await?
        .try_get(0)?;
    let code = random_code()?;
    let old = tx
        .query(
            r#"SELECT "Id" FROM "Invitations" WHERE "UserId"=$1"#,
            &[&id],
        )
        .await?;
    for row in old {
        let invitation: i64 = row.try_get(0)?;
        if tx
            .execute(r#"DELETE FROM "Invitations" WHERE "Id"=$1"#, &[&invitation])
            .await?
            != 1
        {
            return Err("Invitation changed during deletion request".into());
        }
    }
    tx.execute(r#"INSERT INTO "Invitations" ("UserId","Code","IsConfirmed","TryCount","Delete","ModifiedTime","CreationTime","ModifiedById") VALUES ($1,$2,FALSE,0,TRUE,$3,$3,NULL)"#,&[&id,&code,&Utc::now()]).await?;
    tx.commit().await?;
    Ok(Some(code))
}
fn random_code() -> Result<String, Error> {
    const WIDTH: u32 = 900_000;
    const LIMIT: u32 = (u32::MAX / WIDTH) * WIDTH;
    loop {
        let mut bytes = [0; 4];
        OsRng
            .try_fill_bytes(&mut bytes)
            .map_err(|_| "Random source unavailable")?;
        let value = u32::from_le_bytes(bytes);
        if value < LIMIT {
            return Ok((100_000 + value % WIDTH).to_string());
        }
    }
}
pub(crate) async fn confirm(state: &SessionHttpState, body: Body, headers: &HeaderMap) -> Response {
    let input: http_input::SignupCheck = match http_input::json_body(body, headers).await {
        Ok(v) => v,
        Err(r) => return r,
    };
    if let Some(r) = input.validate(headers) {
        return r;
    }
    let username = input.username.as_deref().expect("validated");
    let code = input.code.as_deref().expect("validated");
    match confirmation(state, username, code).await {
        Ok(true) => StatusCode::OK.into_response(),
        Ok(false) => {
            let mut r = Response::new(Body::from(
                r#"{"Data":null,"Succeeded":false,"errors":"Code not found"}"#,
            ));
            *r.status_mut() = StatusCode::BAD_REQUEST;
            r.headers_mut()
                .insert(header::CONTENT_TYPE, "application/json".parse().unwrap());
            r
        }
        Err(_) => http_format::internal_error(),
    }
}
async fn confirmation(state: &SessionHttpState, username: &str, code: &str) -> Result<bool, Error> {
    // Validation precedes the transaction and does not check purpose or age.
    let row=state.postgres.client().query_opt(r#"SELECT i."TryCount" FROM "Invitations" i JOIN "Users" u ON u."Id"=i."UserId" WHERE u."EmailHash"=$1 AND i."Code"=$2 AND i."IsConfirmed"=FALSE LIMIT 1"#,&[&username,&code]).await?;
    let count = row
        .map(|r| r.try_get::<_, Option<i32>>(0))
        .transpose()?
        .flatten();
    if !count.is_some_and(|v| v < 10) {
        return Ok(false);
    }
    let (mut client, connection) = state
        .transaction_config
        .as_ref()
        .expect("route gated")
        .connect(tokio_postgres::NoTls)
        .await?;
    tokio::spawn(async move {
        let _ = connection.await;
    });
    let tx = client.transaction().await?;
    let row = tx
        .query_one(
            r#"SELECT "Guid" FROM "Users" WHERE "EmailHash"=$1 LIMIT 1"#,
            &[&username],
        )
        .await?;
    let guid: Uuid = row.try_get(0)?;
    if let Some(owner) = tx
        .query_opt(
            r#"SELECT "Id" FROM "Users" WHERE "Guid"=$1 LIMIT 1"#,
            &[&guid],
        )
        .await?
    {
        crate::http_account_delete::delete_user(&tx, owner.try_get(0)?).await?;
    }
    tx.commit().await?;
    Ok(true)
}
