//! Read-only legacy certificate lookup; no certificate parsing or update policy.
use crate::{
    http_format,
    http_sessions::{SessionHttpState, bind_string},
};
use axum::{
    http::{HeaderMap, StatusCode},
    response::Response,
};
use serde_json::json;

pub(crate) async fn public_endpoint(
    state: &SessionHttpState,
    query: Option<&str>,
    headers: &HeaderMap,
) -> Response {
    let username = bind_string(query, "username");
    let thumbprint = bind_string(query, "thumbprint");
    // Keep the database read even for missing thumbprints, as the reference does.
    // Project only the public value; stored private/parent/owner/audit fields are
    // not part of this action's response, despite the larger legacy response DTO.
    let result = state
        .postgres
        .client()
        .query_opt(
            r#"SELECT c."PublicCert" FROM "Certificates" c JOIN "Users" u ON u."Id"=c."UserId"
        WHERE u."EmailHash" IS NOT DISTINCT FROM $1 AND c."Thumbprint"=$2 LIMIT 1"#,
            &[&username, &thumbprint],
        )
        .await;
    let certificate =
        match result.and_then(|row| row.map(|r| r.try_get::<_, Option<String>>(0)).transpose()) {
            Ok(certificate) => certificate.flatten(),
            Err(_) => return http_format::internal_error(),
        };
    http_format::json(
        StatusCode::OK,
        json!({
            "thumbprint":null,"userId":0,"publicCert":certificate,
            "parentCertSignature":null,"parentCertId":null,
            // Default DateTime has Unspecified kind: no UTC suffix.
            "creationTime":"0001-01-01T00:00:00"
        }),
        headers,
    )
}
