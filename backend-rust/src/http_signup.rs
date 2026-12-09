//! Read-only legacy signup invitation check; no signup or email dispatch.
use crate::{http_format, http_input::SignupCheck, http_sessions::SessionHttpState};
use axum::{
    body::Body,
    http::{HeaderMap, StatusCode, header},
    response::{IntoResponse, Response},
};

pub(crate) async fn code_endpoint(
    state: &SessionHttpState,
    body: Body,
    headers: &HeaderMap,
) -> Response {
    let input: crate::http_input::SignupCode =
        match crate::http_input::json_body(body, headers).await {
            Ok(input) => input,
            Err(response) => return response,
        };
    if let Some(response) = input.validate(headers) {
        return response;
    }
    if !state.do_not_send_mail {
        return http_format::text(StatusCode::OK, "test", headers);
    }
    let Some(email) = input.email else {
        return http_format::internal_error();
    };
    let email = email.trim();
    let row = state
        .postgres
        .client()
        .query_opt(
            r#"SELECT i."Code" FROM "Invitations" i JOIN "Users" u ON u."Id"=i."UserId"
        WHERE u."EmailHash"=$1 AND i."IsConfirmed"=FALSE AND i."TryCount"<10
        ORDER BY i."Id" DESC LIMIT 1"#,
            &[&email],
        )
        .await;
    match row.and_then(|row| row.map(|r| r.try_get::<_, Option<String>>(0)).transpose()) {
        Ok(Some(Some(code))) => http_format::text(StatusCode::OK, &code, headers),
        Ok(_) => StatusCode::NO_CONTENT.into_response(),
        Err(_) => http_format::internal_error(),
    }
}

pub(crate) async fn check_endpoint(
    state: &SessionHttpState,
    body: Body,
    headers: &HeaderMap,
) -> Response {
    let input: SignupCheck = match crate::http_input::json_body(body, headers).await {
        Ok(input) => input,
        Err(response) => return response,
    };
    if let Some(response) = input.validate(headers) {
        return response;
    }
    let username = input.username.as_deref().expect("validated").trim();
    let code = input.code.as_deref().expect("validated");
    // Apply the attempt limit AFTER selecting the first match, as EF does.
    // Filtering TryCount in SQL would incorrectly choose a later eligible row.
    let row = state
        .postgres
        .client()
        .query_opt(
            r#"SELECT i."TryCount" FROM "Invitations" i JOIN "Users" u ON u."Id"=i."UserId"
        WHERE u."EmailHash"=$1 AND i."Code"=$2 AND i."IsConfirmed"=FALSE LIMIT 1"#,
            &[&username, &code],
        )
        .await;
    let count = match row.and_then(|row| row.map(|r| r.try_get::<_, Option<i32>>(0)).transpose()) {
        Ok(count) => count.flatten(),
        Err(_) => return http_format::internal_error(),
    };
    if count.is_some_and(|count| count < 10) {
        return StatusCode::OK.into_response();
    }
    let mut response = Response::new(Body::from(
        r#"{"Data":null,"Succeeded":false,"errors":"Code not found"}"#,
    ));
    *response.status_mut() = StatusCode::BAD_REQUEST;
    response
        .headers_mut()
        .insert(header::CONTENT_TYPE, "application/json".parse().unwrap());
    response
}
