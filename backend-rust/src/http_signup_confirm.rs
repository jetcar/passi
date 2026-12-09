//! Legacy invitation confirmation, including transaction rollback and audit behavior.
use crate::{
    certificate_renewal::{self, Failure},
    http_format,
    http_input::SignupConfirm,
    http_sessions::{SessionHttpState, parse_guid},
};
use axum::{
    body::Body,
    http::{HeaderMap, StatusCode, header},
    response::Response,
};
use serde_json::json;
use uuid::Uuid;

pub(crate) async fn endpoint(
    state: &SessionHttpState,
    body: Body,
    headers: &HeaderMap,
) -> Response {
    let input: SignupConfirm = match crate::http_input::json_body(body, headers).await {
        Ok(input) => input,
        Err(response) => return response,
    };
    if let Some(response) = input.validate(headers) {
        return response;
    }
    match confirm(state, &input).await {
        Ok(guid) => http_format::json(
            StatusCode::OK,
            json!({"accountGuid":guid.to_string()}),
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

async fn confirm(state: &SessionHttpState, input: &SignupConfirm) -> Result<Uuid, Failure> {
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
    match in_transaction(&tx, input).await {
        Ok(guid) => {
            tx.commit().await?;
            Ok(guid)
        }
        Err(error) => {
            let _ = tx.rollback().await;
            Err(error)
        }
    }
}

async fn in_transaction(
    tx: &tokio_postgres::Transaction<'_>,
    input: &SignupConfirm,
) -> Result<Uuid, Failure> {
    let email = input.email.as_deref().expect("validated").trim();
    let code = input.code.as_deref().expect("validated");
    let public = input.public_cert.as_deref().expect("validated");
    let device_name = input.device_id.as_deref().expect("validated");
    let eligible = tx
        .query_opt(
            r#"SELECT i."TryCount" FROM "Invitations" i JOIN "Users" u ON u."Id"=i."UserId"
        WHERE u."EmailHash"=$1 AND i."Code"=$2 AND i."IsConfirmed"=FALSE LIMIT 1"#,
            &[&email, &code],
        )
        .await?;
    let attempts = eligible
        .map(|r| r.try_get::<_, Option<i32>>(0))
        .transpose()?
        .flatten();
    if !attempts.is_some_and(|count| count < 10) {
        // The reference saves these changes then throws inside the transaction.
        // Preserve the writes/locking and rollback; nullable increments stay null.
        tx.execute(r#"UPDATE "Invitations" i SET "TryCount"=CASE WHEN i."TryCount"=2147483647 THEN -2147483648 ELSE i."TryCount"+1 END,
            "ModifiedTime"=$2,"ModifiedById"=NULL FROM "Users" u
            WHERE u."Id"=i."UserId" AND u."EmailHash"=$1 AND i."TryCount" IS NOT NULL"#, &[&email, &chrono::Utc::now()]).await?;
        return Err(Failure::BadRequest("Code not found"));
    }
    let thumbprint = certificate_renewal::validate_email(public, email)?;
    // Deliberately omit the confirmed filter on this second repository lookup.
    let invitation = tx
        .query_opt(
            r#"SELECT i."Id",i."UserId",i."IsConfirmed",u."Guid",u."DeviceId"
        FROM "Invitations" i JOIN "Users" u ON u."Id"=i."UserId"
        WHERE u."EmailHash"=$1 AND i."Code"=$2 LIMIT 1"#,
            &[&email, &code],
        )
        .await?;
    let Some(invitation) = invitation else {
        return Ok(Uuid::nil());
    };
    let invitation_id: i64 = invitation.try_get(0)?;
    let user_id: i64 = invitation.try_get(1)?;
    let confirmed: bool = invitation.try_get(2)?;
    let old_guid: Uuid = invitation.try_get(3)?;
    let old_device: Option<i64> = invitation.try_get(4)?;
    // EF loads the link collection BEFORE acquiring the per-device advisory lock.
    let links: Vec<i64> = tx
        .query(
            r#"SELECT "DeviceId" FROM "UserDevices" WHERE "UserId"=$1"#,
            &[&user_id],
        )
        .await?
        .iter()
        .map(|r| r.try_get(0))
        .collect::<Result<_, _>>()?;
    tx.query_one(
        "SELECT pg_advisory_xact_lock(hashtext($1)::bigint)",
        &[&device_name],
    )
    .await?;
    let device = tx
        .query_opt(
            r#"SELECT "Id" FROM "Devices" WHERE "DeviceId"=$1 LIMIT 1"#,
            &[&device_name],
        )
        .await?;
    // Guid.Parse is conditional: even malformed client text is ignored for established accounts.
    let guid = if old_guid.is_nil() {
        parse_guid(input.guid.as_deref().expect("validated")).ok_or(Failure::Internal)?
    } else {
        old_guid
    };
    let device_id: i64 = match device {
        Some(row) => row.try_get(0)?,
        None => tx.query_one(r#"INSERT INTO "Devices" ("DeviceId","Platform","NotificationToken","ModifiedTime","CreationTime","ModifiedById")
            VALUES ($1,NULL,NULL,$2,$2,NULL) RETURNING "Id""#, &[&device_name, &chrono::Utc::now()]).await?.try_get(0)?,
    };
    if !confirmed {
        tx.execute(r#"UPDATE "Invitations" SET "IsConfirmed"=TRUE,"ModifiedTime"=$2,"ModifiedById"=NULL WHERE "Id"=$1"#, &[&invitation_id, &chrono::Utc::now()]).await?;
    }
    if old_device != Some(device_id) && old_guid != guid {
        tx.execute(r#"UPDATE "Users" SET "DeviceId"=$1,"Guid"=$2,"ModifiedTime"=$4,"ModifiedById"=NULL WHERE "Id"=$3"#, &[&device_id, &guid, &user_id, &chrono::Utc::now()]).await?;
    } else if old_device != Some(device_id) {
        tx.execute(r#"UPDATE "Users" SET "DeviceId"=$1,"ModifiedTime"=$3,"ModifiedById"=NULL WHERE "Id"=$2"#, &[&device_id, &user_id, &chrono::Utc::now()]).await?;
    } else if old_guid != guid {
        tx.execute(
            r#"UPDATE "Users" SET "Guid"=$1,"ModifiedTime"=$3,"ModifiedById"=NULL WHERE "Id"=$2"#,
            &[&guid, &user_id, &chrono::Utc::now()],
        )
        .await?;
    }
    if !links.contains(&device_id) {
        // No conflict suppression: stale legacy collections may fail their unique constraint.
        tx.execute(r#"INSERT INTO "UserDevices" ("UserId","DeviceId","ModifiedTime","CreationTime","ModifiedById")
            VALUES ($1,$2,$3,$3,NULL)"#, &[&user_id, &device_id, &chrono::Utc::now()]).await?;
    }
    tx.execute(r#"INSERT INTO "Certificates" ("Thumbprint","PublicCert","UserId","ParentCertId","PrivateCert","ParentCertSignature","ModifiedTime","CreationTime","ModifiedById")
        VALUES ($1,$2,$3,NULL,NULL,NULL,$4,$4,NULL)"#, &[&thumbprint, &public, &user_id, &chrono::Utc::now()]).await?;
    Ok(guid)
}
