use crate::{
    certificate_renewal::{self, Failure},
    http_format,
    http_input::CertificateUpdate,
    http_sessions::SessionHttpState,
};
use axum::{
    body::Body,
    http::{HeaderMap, StatusCode, header},
    response::Response,
};
use serde_json::json;

pub(crate) async fn endpoint(
    state: &SessionHttpState,
    body: Body,
    headers: &HeaderMap,
) -> Response {
    let input: CertificateUpdate = match crate::http_input::json_body(body, headers).await {
        Ok(input) => input,
        Err(response) => return response,
    };
    if let Some(response) = input.validate(headers) {
        return response;
    }
    match update(state, &input).await {
        Ok(public) => http_format::json(
            StatusCode::OK,
            json!({"publicCert":public,
            "parentCertThumbprint":null,"parentCertHashSignature":null,"deviceId":null}),
            headers,
        ),
        Err(Failure::Internal) => http_format::internal_error(),
        Err(Failure::BadRequest(message)) => {
            let mut response = Response::new(Body::from(
                json!({"Data":null,"Succeeded":false,"errors":message}).to_string(),
            ));
            *response.status_mut() = StatusCode::BAD_REQUEST;
            response
                .headers_mut()
                .insert(header::CONTENT_TYPE, "application/json".parse().unwrap());
            response
        }
    }
}

async fn update(
    state: &SessionHttpState,
    input: &CertificateUpdate,
) -> Result<Option<String>, Failure> {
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
    let result = update_in_transaction(&tx, input).await;
    match result {
        Ok(value) => {
            tx.commit().await?;
            Ok(value)
        }
        Err(error) => {
            let _ = tx.rollback().await;
            Err(error)
        }
    }
}

async fn update_in_transaction(
    tx: &tokio_postgres::Transaction<'_>,
    input: &CertificateUpdate,
) -> Result<Option<String>, Failure> {
    let public = input.public_cert.as_deref().expect("validated");
    let parent_id = input.parent_cert_thumbprint.as_deref().expect("validated");
    let device_id = input.device_id.as_deref().expect("validated");
    let parent = tx
        .query_opt(
            r#"SELECT "PublicCert" FROM "Certificates" WHERE "Thumbprint"=$1 LIMIT 1"#,
            &[&parent_id],
        )
        .await?
        .ok_or(Failure::Internal)?;
    let parent_public: Option<String> = parent.try_get(0)?;
    let thumbprint = certificate_renewal::validate(
        public,
        input
            .parent_cert_hash_signature
            .as_deref()
            .expect("validated"),
        parent_public.as_deref().ok_or(Failure::Internal)?,
    )?;
    tx.query_one(
        "SELECT pg_advisory_xact_lock(hashtext($1)::bigint)",
        &[&device_id],
    )
    .await?;
    let device = tx
        .query_opt(
            r#"SELECT "Id" FROM "Devices" WHERE "DeviceId"=$1 LIMIT 1"#,
            &[&device_id],
        )
        .await?;
    let parent = tx.query_opt(r#"SELECT c."UserId",u."DeviceId" FROM "Certificates" c JOIN "Users" u ON u."Id"=c."UserId" WHERE c."Thumbprint"=$1 LIMIT 1"#, &[&parent_id]).await?;
    // The reference's second lookup can miss a concurrently removed parent;
    // its unsaved tracked device is then discarded and the response is null.
    let Some(parent) = parent else {
        return Ok(None);
    };
    let user_id: i64 = parent.try_get(0)?;
    let old_device: Option<i64> = parent.try_get(1)?;
    let id: i64 = match device {
        Some(row) => row.try_get(0)?,
        None => tx.query_one(r#"INSERT INTO "Devices" ("DeviceId","Platform","NotificationToken","ModifiedTime","CreationTime","ModifiedById") VALUES ($1,NULL,NULL,$2,$2,NULL) RETURNING "Id""#, &[&device_id,&chrono::Utc::now()]).await?.try_get(0)?,
    };
    if old_device != Some(id) {
        tx.execute(r#"UPDATE "Users" SET "DeviceId"=$1,"ModifiedTime"=$3,"ModifiedById"=NULL WHERE "Id"=$2"#, &[&id,&user_id,&chrono::Utc::now()]).await?;
    }
    tx.execute(r#"INSERT INTO "Certificates" ("Thumbprint","PublicCert","UserId","ParentCertId","PrivateCert","ParentCertSignature","ModifiedTime","CreationTime","ModifiedById") VALUES ($1,$2,$3,$4,NULL,NULL,$5,$5,NULL)"#, &[&thumbprint,&public,&user_id,&parent_id,&chrono::Utc::now()]).await?;
    Ok(Some(public.to_owned()))
}
