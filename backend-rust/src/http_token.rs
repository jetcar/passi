//! Legacy anonymous device token registration; no notification delivery.
use crate::{http_input::TokenUpdate, http_sessions::SessionHttpState};
use axum::{
    body::Body,
    http::{HeaderMap, StatusCode},
    response::{IntoResponse, Response},
};
use tokio_postgres::{Error, Transaction};

pub(crate) async fn endpoint(
    state: &SessionHttpState,
    body: Body,
    headers: &HeaderMap,
) -> Response {
    let input: TokenUpdate = match crate::http_input::json_body(body, headers).await {
        Ok(input) => input,
        Err(response) => return response,
    };
    if let Some(response) = input.validate(headers) {
        return response;
    }
    match update(state, &input).await {
        Ok(()) => StatusCode::OK.into_response(),
        Err(_) => crate::http_format::internal_error(),
    }
}

async fn update(state: &SessionHttpState, input: &TokenUpdate) -> Result<(), Error> {
    // Never start a transaction on the shared client's concurrent read connection.
    let (mut client, connection) = state
        .transaction_config
        .as_ref()
        .expect("route gated")
        .connect(tokio_postgres::NoTls)
        .await?;
    tokio::spawn(async move {
        let _ = connection.await;
    });
    let mut tx = client.transaction().await?;
    let result = update_in_transaction(&mut tx, input).await;
    match result {
        Ok(()) => tx.commit().await,
        Err(error) => {
            let _ = tx.rollback().await;
            Err(error)
        }
    }
}

async fn update_in_transaction(tx: &mut Transaction<'_>, input: &TokenUpdate) -> Result<(), Error> {
    let device_id = input.device_id.as_deref().expect("validated");
    let token = input.token.as_deref().expect("validated");
    for attempt in 0..2 {
        let row = tx.query_opt(
            r#"SELECT "Id","DeviceId","NotificationToken" FROM "Devices" WHERE "DeviceId"=$1 OR "NotificationToken"=$2 LIMIT 1"#,
            &[&device_id, &token]).await?;
        if let Some(row) = row {
            let id: i64 = row.try_get(0)?;
            let old_device: String = row.try_get(1)?;
            let old_token: Option<String> = row.try_get(2)?;
            let changed_device = old_device != device_id;
            let changed_token = old_token.as_deref() != Some(token);
            // EF writes only changed properties; replay must not touch audit fields.
            match (changed_device, changed_token) {
                (true, true) => {
                    tx.execute(r#"UPDATE "Devices" SET "DeviceId"=$1,"NotificationToken"=$2,"ModifiedTime"=$4,"ModifiedById"=NULL WHERE "Id"=$3"#, &[&device_id,&token,&id,&chrono::Utc::now()]).await?;
                }
                (true, false) => {
                    tx.execute(r#"UPDATE "Devices" SET "DeviceId"=$1,"ModifiedTime"=$3,"ModifiedById"=NULL WHERE "Id"=$2"#, &[&device_id,&id,&chrono::Utc::now()]).await?;
                }
                (false, true) => {
                    tx.execute(r#"UPDATE "Devices" SET "NotificationToken"=$1,"ModifiedTime"=$3,"ModifiedById"=NULL WHERE "Id"=$2"#, &[&token,&id,&chrono::Utc::now()]).await?;
                }
                (false, false) => {}
            }
            return Ok(());
        }
        // EF SaveChanges creates a savepoint inside the controller transaction.
        // Restore it before the repository's one insert retry (including races).
        let savepoint = tx.transaction().await?;
        let inserted = savepoint.execute(r#"INSERT INTO "Devices" ("DeviceId","NotificationToken","Platform","ModifiedTime","CreationTime","ModifiedById") VALUES ($1,$2,$3,$4,$4,NULL)"#,
            &[&device_id,&token,&input.platform,&chrono::Utc::now()]).await;
        match inserted {
            Ok(_) => {
                savepoint.commit().await?;
                return Ok(());
            }
            Err(error) => {
                savepoint.rollback().await?;
                if attempt == 1 {
                    return Err(error);
                }
            }
        }
    }
    unreachable!("second insert either returns or fails")
}
