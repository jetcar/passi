//! Legacy signup, exposed only with the isolated local email recorder capability.
use crate::{http_format, http_input::SignupCode, http_sessions::SessionHttpState};
use axum::{
    body::Body,
    http::{HeaderMap, StatusCode},
    response::{IntoResponse, Response},
};
use chrono::Utc;
use rsa::rand_core::{OsRng, RngCore};
use std::{io::Write, path::PathBuf, sync::Arc};
use uuid::Uuid;

type Error = Box<dyn std::error::Error + Send + Sync>;

#[derive(Clone)]
enum Delivery {
    Contract(PathBuf),
    Production(Arc<crate::signup_email::SmtpSignupSender>),
    Disabled,
}

pub(crate) async fn endpoint(
    state: &SessionHttpState,
    body: Body,
    headers: &HeaderMap,
) -> Response {
    let delivery = if let Some(directory) = state.notification_directory.as_ref() {
        Delivery::Contract(directory.clone())
    } else if state.do_not_send_mail {
        Delivery::Disabled
    } else if let Some(sender) = state.signup_email.as_ref() {
        Delivery::Production(Arc::clone(sender))
    } else {
        return StatusCode::NOT_FOUND.into_response();
    };
    let input: SignupCode = match crate::http_input::json_body(body, headers).await {
        Ok(input) => input,
        Err(response) => return response,
    };
    if let Some(response) = input.validate(headers) {
        return response;
    }
    // EmailAddress permits null; the controller's subsequent Trim throws.
    let Some(email) = input.email.as_deref().map(str::trim) else {
        return http_format::internal_error();
    };
    let code = match signup(state, &input, email).await {
        Ok(code) => code,
        Err(_) => return http_format::internal_error(),
    };
    let email = email.to_owned();
    // Match Task.Run after commit: delivery failure cannot roll back SQL or change HTTP.
    match delivery {
        Delivery::Contract(directory) => {
            tokio::task::spawn_blocking(move || {
                if record_email(directory, &email, &code).is_err() {
                    eprintln!("Contract signup email delivery failed");
                }
            });
        }
        Delivery::Production(sender) => {
            tokio::spawn(async move {
                if let Err(error) = sender.send(&email, &code).await {
                    eprintln!(
                        "Signup email delivery failed: {}",
                        crate::firebase_push::truncate_error(&error)
                    );
                }
            });
        }
        Delivery::Disabled => {}
    }
    StatusCode::OK.into_response()
}

async fn signup(
    state: &SessionHttpState,
    input: &SignupCode,
    email: &str,
) -> Result<String, Error> {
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
    match in_transaction(&tx, input, email).await {
        Ok(code) => {
            tx.commit().await?;
            Ok(code)
        }
        Err(error) => {
            let _ = tx.rollback().await;
            Err(error)
        }
    }
}

async fn in_transaction(
    tx: &tokio_postgres::Transaction<'_>,
    input: &SignupCode,
    email: &str,
) -> Result<String, Error> {
    let exists: bool = tx
        .query_one(
            r#"SELECT EXISTS(SELECT 1 FROM "Users" WHERE "EmailHash"=$1)"#,
            &[&email],
        )
        .await?
        .get(0);
    let user_id: i64;
    let code: String;
    if exists {
        // Keep the separate First lookup; deletion between reads must fail, not create a user.
        user_id = tx
            .query_one(
                r#"SELECT "Id" FROM "Users" WHERE "EmailHash"=$1 LIMIT 1"#,
                &[&email],
            )
            .await?
            .try_get(0)?;
        code = invitation_code()?;
        // EF materializes invitations and deletes those IDs, rather than a later predicate.
        // Tests currently exercise this only for owners with zero prior invitations.
        let invitations = tx
            .query(
                r#"SELECT "Id" FROM "Invitations" WHERE "UserId"=$1"#,
                &[&user_id],
            )
            .await?;
        for row in invitations {
            let id: i64 = row.try_get(0)?;
            if tx
                .execute(r#"DELETE FROM "Invitations" WHERE "Id"=$1"#, &[&id])
                .await?
                != 1
            {
                return Err("Invitation changed during signup".into());
            }
        }
    } else {
        code = invitation_code()?;
        let name = input.device_id.as_deref().expect("validated");
        tx.query_one(
            "SELECT pg_advisory_xact_lock(hashtext($1)::bigint)",
            &[&name],
        )
        .await?;
        let device = tx
            .query_opt(
                r#"SELECT "Id" FROM "Devices" WHERE "DeviceId"=$1 LIMIT 1"#,
                &[&name],
            )
            .await?;
        let device_id: i64 = match device {
            Some(row) => row.try_get(0)?,
            None => tx.query_one(r#"INSERT INTO "Devices" ("DeviceId","Platform","NotificationToken","ModifiedTime","CreationTime","ModifiedById") VALUES ($1,NULL,NULL,$2,$2,NULL) RETURNING "Id""#, &[&name,&Utc::now()]).await?.try_get(0)?,
        };
        let guid = input.user_guid.expect("validated");
        user_id = tx.query_one(r#"INSERT INTO "Users" ("EmailHash","Guid","DeviceId","ModifiedTime","CreationTime","ModifiedById") VALUES ($1,$2,$3,$4,$4,NULL) RETURNING "Id""#, &[&email, &guid, &device_id,&Utc::now()]).await?.try_get(0)?;
        tx.execute(r#"INSERT INTO "UserDevices" ("UserId","DeviceId","ModifiedTime","CreationTime","ModifiedById") VALUES ($1,$2,$3,$3,NULL)"#, &[&user_id, &device_id,&Utc::now()]).await?;
        let has_service_access: bool = tx
            .query_one(
                r#"SELECT to_regclass('public."UserServiceAccess"') IS NOT NULL"#,
                &[],
            )
            .await?
            .try_get(0)?;
        if has_service_access {
            let access_time = Utc::now();
            for (service, enabled) in [
                ("passi", true),
                ("mailer", false),
                ("smarthome", false),
                ("finance", false),
            ] {
                tx.execute(
                    r#"INSERT INTO "UserServiceAccess" ("UserId","ServiceId","IsEnabled","ModifiedAt","ModifiedBy") VALUES ($1,$2,$3,$4,'system:signup')"#,
                    &[&user_id, &service, &enabled, &access_time],
                )
                .await?;
            }
        }
    }
    tx.execute(r#"INSERT INTO "Invitations" ("UserId","Code","IsConfirmed","TryCount","Delete","ModifiedTime","CreationTime","ModifiedById") VALUES ($1,$2,FALSE,0,NULL,$3,$3,NULL)"#, &[&user_id, &code,&Utc::now()]).await?;
    Ok(code)
}

fn invitation_code() -> Result<String, Error> {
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

fn record_email(directory: PathBuf, email: &str, code: &str) -> Result<(), Error> {
    let directory = directory.join("emails");
    std::fs::create_dir_all(&directory)?;
    let failed = email.starts_with("contract-fail-");
    let record = serde_json::to_vec(
        &serde_json::json!({"method":"invitation","email":email,"code":code,"failed":failed}),
    )?;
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
    std::fs::rename(temporary, completed)?;
    if failed {
        return Err("Synthetic email failure".into());
    }
    Ok(())
}
