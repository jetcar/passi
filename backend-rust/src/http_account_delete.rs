//! Legacy account deletion: direct HTTP executes four independent bulk writes;
//! confirmation can reuse the same operations inside its existing transaction.
use crate::{
    http_format,
    http_sessions::{SessionHttpState, bind_string, parse_guid},
};
use axum::{
    http::{HeaderMap, StatusCode},
    response::{IntoResponse, Response},
};
use tokio_postgres::GenericClient;
use uuid::Uuid;

pub(crate) async fn endpoint(
    state: &SessionHttpState,
    query: Option<&str>,
    headers: &HeaderMap,
) -> Response {
    let account = match bind_account(query) {
        Ok(value) => value,
        Err((value, empty)) => return invalid_account(&value, empty, headers),
    };
    let thumbprint = bind_string(query, "thumbprint");
    let client = state.postgres.client().read().await;
    let result = async {
        let owner = client
            .query_opt(
                r#"SELECT u."Id" FROM "Users" u WHERE u."Guid"=$1 AND EXISTS
                (SELECT 1 FROM "Certificates" c WHERE c."UserId"=u."Id"
                 AND c."Thumbprint" IS NOT DISTINCT FROM $2) LIMIT 1"#,
                &[&account, &thumbprint],
            )
            .await?;
        if let Some(owner) = owner {
            delete_user(&*client, owner.try_get("Id")?).await?;
        }
        Ok::<(), tokio_postgres::Error>(())
    }
    .await;
    match result {
        Ok(()) => StatusCode::OK.into_response(),
        Err(_) => http_format::internal_error(),
    }
}

/// Preserve UserRepository.DeleteAccount statement order. This helper neither
/// begins nor commits a transaction. The schema handles UserDevices references;
/// shared Devices and Redis entries are intentionally untouched.
pub(crate) async fn delete_user<C: GenericClient + Sync>(
    client: &C,
    id: i64,
) -> Result<(), tokio_postgres::Error> {
    client
        .execute(r#"DELETE FROM "Sessions" WHERE "UserId"=$1"#, &[&id])
        .await?;
    client
        .execute(r#"DELETE FROM "Certificates" WHERE "UserId"=$1"#, &[&id])
        .await?;
    client
        .execute(r#"DELETE FROM "Invitations" WHERE "UserId"=$1"#, &[&id])
        .await?;
    client
        .execute(r#"DELETE FROM "Users" WHERE "Id"=$1"#, &[&id])
        .await?;
    Ok(())
}

fn bind_account(query: Option<&str>) -> Result<Uuid, (String, bool)> {
    let decode = |value: &str| {
        percent_encoding::percent_decode_str(&value.replace('+', " "))
            .decode_utf8_lossy()
            .into_owned()
    };
    let mut values = Vec::new();
    for pair in query.unwrap_or("").split('&') {
        let (key, value) = pair.split_once('=').unwrap_or((pair, ""));
        if decode(key).eq_ignore_ascii_case("accountGuid") {
            values.push(decode(value));
        }
    }
    match values.first() {
        None => Ok(Uuid::nil()),
        Some(first) => parse_guid(first).ok_or_else(|| {
            (
                values
                    .iter()
                    .filter(|value| !value.is_empty())
                    .cloned()
                    .collect::<Vec<_>>()
                    .join(","),
                first.trim().is_empty(),
            )
        }),
    }
}

fn invalid_account(value: &str, empty: bool, headers: &HeaderMap) -> Response {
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
    http_format::encoded(
        StatusCode::BAD_REQUEST,
        serde_json::json!({
            "type":"https://tools.ietf.org/html/rfc9110#section-15.5.1",
            "title":"One or more validation errors occurred.",
            "status":400,"errors":{"accountGuid":[message]},"traceId":trace_id
        })
        .to_string(),
        "application/problem+json",
        headers,
    )
}
