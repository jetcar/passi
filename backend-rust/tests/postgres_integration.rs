use chrono::{DateTime, Utc};
use passi_backend::postgres_store::{PostgresStore, Registration, SessionStatus};
use std::str::FromStr;
use tokio_postgres::{Config, NoTls, config::Host};
use uuid::Uuid;

fn validate_settings(url: &str, run: &str) -> Result<Config, &'static str> {
    if !(8..=40).contains(&run.len())
        || !run
            .bytes()
            .all(|c| c.is_ascii_alphanumeric() || c == b'_' || c == b'-')
        || !url.starts_with("postgresql://")
        || url.contains(['?', '#'])
    {
        return Err("dedicated contract database and safe unique run ID required");
    }
    let config = Config::from_str(url).map_err(|_| "invalid PostgreSQL URL")?;
    if !matches!(config.get_hosts(), [Host::Tcp(host)] if host == "127.0.0.1")
        || !matches!(config.get_ports(), [port] if *port > 0 && *port != 5432)
        || config.get_dbname() != Some(format!("passi_contract_{}", run.replace('-', "_")).as_str())
        || config.get_user().is_none_or(str::is_empty)
        || config.get_password().is_none_or(<[u8]>::is_empty)
    {
        return Err("dedicated loopback nondefault port with credentials required");
    }
    Ok(config)
}

#[test]
fn postgres_test_guard_rejects_real_or_ambiguous_destinations() {
    let run = "synthetic_run";
    for url in [
        "postgresql://synthetic:synthetic@127.0.0.1:5432/passi_contract_synthetic_run",
        "postgresql://synthetic:synthetic@db.example:5544/passi_contract_synthetic_run",
        "postgresql://synthetic:synthetic@127.0.0.1:5544/production",
        "postgresql://synthetic:synthetic@127.0.0.1:5544/passi_contract_synthetic_run?host=db.example",
        "postgresql://127.0.0.1:5544/passi_contract_synthetic_run",
    ] {
        assert!(validate_settings(url, run).is_err());
    }
    assert!(
        validate_settings(
            "postgresql://synthetic:synthetic@127.0.0.1:5544/passi_contract_synthetic_run",
            run
        )
        .is_ok()
    );
}

fn expiry() -> DateTime<Utc> {
    DateTime::parse_from_rfc3339("2030-01-02T03:04:05.123456Z")
        .unwrap()
        .with_timezone(&Utc)
}

fn registration(run: &str, direction: &str) -> Registration {
    Registration {
        email_hash: format!("{run}:{direction}"),
        account_guid: if direction == "rust" {
            Uuid::parse_str("22222222-2222-4222-8222-222222222222").unwrap()
        } else {
            Uuid::new_v4()
        },
        device_id: format!("{run}:{direction}:device"),
        platform: Some("contract".into()),
        notification_token: Some(format!("{run}:{direction}:push")),
        certificate_thumbprint: format!("{run}:{direction}:cert"),
        public_certificate: format!("synthetic-public-{direction}"),
        session_guid: if direction == "rust" {
            Uuid::parse_str("bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb").unwrap()
        } else {
            Uuid::new_v4()
        },
        expires_at: expiry(),
    }
}

async fn connect(config: &Config) -> PostgresStore {
    let (client, connection) = passi_backend::pg_pool::connect_config(config)
        .await
        .expect("isolated PostgreSQL connection");
    tokio::spawn(async move {
        connection.await.expect("PostgreSQL connection task");
    });
    PostgresStore::new(client)
}

#[tokio::test]
#[ignore = "requires fresh dedicated PostgreSQL initialized by .NET; explicit interop runner only"]
async fn dotnet_to_rust_and_rust_to_dotnet() {
    assert_eq!(
        std::env::var("PASSI_CONTRACT_PHASE").as_deref(),
        Ok("PgRustInterop")
    );
    let run = std::env::var("PASSI_CONTRACT_RUN_ID").expect("unique run ID");
    let url = std::env::var("PASSI_CONTRACT_POSTGRES_URL").expect("dedicated PostgreSQL URL");
    let config = validate_settings(&url, &run).expect("isolated contract database required");
    let mut store = connect(&config).await;
    let dotnet_guid = Uuid::parse_str("11111111-1111-4111-8111-111111111111").unwrap();
    let dotnet = store.account(dotnet_guid).await.unwrap().unwrap();
    assert_eq!(
        dotnet.email_hash.as_deref(),
        Some(format!("{run}:dotnet").as_str())
    );
    let dotnet_session = store
        .session(
            Uuid::parse_str("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa").unwrap(),
            dotnet_guid,
        )
        .await
        .unwrap()
        .unwrap();
    assert_eq!(dotnet_session.status, Some(SessionStatus::Confirmed as i32));
    assert_eq!(dotnet_session.expires_at, expiry());
    assert_eq!(
        dotnet_session.signature.as_deref(),
        Some("synthetic-dotnet-signature")
    );
    assert_eq!(dotnet_session.audit.modified_by, Some(dotnet.id));
    let dotnet_device = store
        .device(dotnet_guid, &format!("{run}:dotnet:device"))
        .await
        .unwrap()
        .unwrap();
    assert_eq!(
        dotnet_device.notification_token.as_deref(),
        Some(format!("{run}:dotnet:push:updated").as_str())
    );
    assert_eq!(dotnet.device_id, Some(dotnet_device.id));
    let cert = store
        .certificate(dotnet_guid, &format!("{run}:dotnet:cert"))
        .await
        .unwrap()
        .unwrap();
    assert_eq!(
        cert.public_certificate.as_deref(),
        Some("synthetic-public-dotnet")
    );
    assert!(
        cert.private_certificate.is_none()
            && cert.parent_id.is_none()
            && cert.parent_signature.is_none()
    );

    let input = registration(&run, "rust");
    let ids = store.register(&input).await.unwrap();
    let before_device = store
        .device(input.account_guid, &input.device_id)
        .await
        .unwrap()
        .unwrap();
    let before_session = store
        .session(input.session_guid, input.account_guid)
        .await
        .unwrap()
        .unwrap();
    assert!(before_session.status.is_none());
    assert!(
        store
            .update_notification(
                input.account_guid,
                &input.device_id,
                Some(&format!("{run}:rust:push:updated"))
            )
            .await
            .unwrap()
    );
    assert!(
        store
            .update_session(
                input.account_guid,
                input.session_guid,
                SessionStatus::Confirmed,
                Some("synthetic-rust-signature")
            )
            .await
            .unwrap()
    );
    let after_device = store
        .device(input.account_guid, &input.device_id)
        .await
        .unwrap()
        .unwrap();
    let after_session = store
        .session(input.session_guid, input.account_guid)
        .await
        .unwrap()
        .unwrap();
    assert_eq!(
        after_device.audit.created_at,
        before_device.audit.created_at
    );
    assert_eq!(
        after_session.audit.created_at,
        before_session.audit.created_at
    );
    assert!(after_device.audit.modified_at >= before_device.audit.modified_at);
    assert!(after_session.audit.modified_at >= before_session.audit.modified_at);
    assert_eq!(after_device.audit.modified_by, Some(ids.account_id));
    assert_eq!(after_session.audit.modified_by, Some(ids.account_id));

    // Neither another real owner nor an unknown account may alter or read owned state.
    assert!(
        !store
            .update_notification(dotnet_guid, &input.device_id, Some("wrong-owner"))
            .await
            .unwrap()
    );
    assert!(
        !store
            .update_session(
                dotnet_guid,
                input.session_guid,
                SessionStatus::Canceled,
                None
            )
            .await
            .unwrap()
    );
    assert!(
        store
            .session(input.session_guid, dotnet_guid)
            .await
            .unwrap()
            .is_none()
    );
    assert!(
        store
            .certificate(dotnet_guid, &input.certificate_thumbprint)
            .await
            .unwrap()
            .is_none()
    );
    assert!(
        store
            .device(dotnet_guid, &input.device_id)
            .await
            .unwrap()
            .is_none()
    );
    assert_eq!(
        store
            .session(input.session_guid, input.account_guid)
            .await
            .unwrap()
            .unwrap(),
        after_session
    );
    assert_eq!(
        store
            .device(input.account_guid, &input.device_id)
            .await
            .unwrap()
            .unwrap(),
        after_device
    );

    // Conflict occurs after account/device/link writes; the complete transaction must roll back.
    let mut bad = registration(&run, "rollback");
    bad.certificate_thumbprint = input.certificate_thumbprint.clone();
    assert!(store.register(&bad).await.is_err());
    assert!(store.account(bad.account_guid).await.unwrap().is_none());
    let (raw, connection) = config.connect(NoTls).await.unwrap();
    tokio::spawn(async move {
        connection.await.unwrap();
    });
    let remaining: i64 = raw
        .query_one(
            r#"SELECT count(*) FROM "Devices" WHERE "DeviceId"=$1"#,
            &[&bad.device_id],
        )
        .await
        .unwrap()
        .get(0);
    assert_eq!(remaining, 0);

    // NULL platform does not enforce uniqueness in the old index: the shared advisory lock must.
    let mut first = registration(&run, "concurrent-first");
    first.platform = None;
    first.notification_token = None;
    let mut second = registration(&run, "concurrent-second");
    second.device_id = first.device_id.clone();
    second.platform = None;
    second.notification_token = None;
    let mut a = connect(&config).await;
    let mut b = connect(&config).await;
    let (a, b) = tokio::join!(a.register(&first), b.register(&second));
    assert_eq!(a.unwrap().device_id, b.unwrap().device_id);
    let count: i64 = raw
        .query_one(
            r#"SELECT count(*) FROM "Devices" WHERE "DeviceId"=$1"#,
            &[&first.device_id],
        )
        .await
        .unwrap()
        .get(0);
    assert_eq!(count, 1);
}

#[tokio::test]
#[ignore = "requires dedicated PostgreSQL initialized by .NET; explicit interop runner only"]
async fn historical_devices_have_deterministic_selection_and_transactional_backfill() {
    assert_eq!(
        std::env::var("PASSI_CONTRACT_PHASE").as_deref(),
        Ok("PgRustInterop")
    );
    let run = std::env::var("PASSI_CONTRACT_RUN_ID").unwrap();
    let url = std::env::var("PASSI_CONTRACT_POSTGRES_URL").unwrap();
    let config = validate_settings(&url, &run).unwrap();
    let mut store = connect(&config).await;
    let (raw, connection) = config.connect(NoTls).await.unwrap();
    tokio::spawn(async move {
        connection.await.unwrap();
    });
    // Unique per attempt: failed test data is retained, never deleted or overwritten.
    let name = format!("historical-{}", Uuid::new_v4());
    let input = registration(&run, &name);
    let first_token = format!("{run}:{name}:original-first");
    let second_token = format!("{run}:{name}:original-second");
    // Historical rows precede the backfill. Do not mix the container clock with
    // the application's SaveChanges clock when asserting that audit time advances.
    let historical_audit = Utc::now() - chrono::Duration::days(1);
    let insert = r#"INSERT INTO "Devices" ("DeviceId","Platform","NotificationToken","CreationTime","ModifiedTime","ModifiedById") VALUES ($1,$2,$3,$4,$4,NULL) RETURNING "Id","CreationTime","ModifiedTime""#;
    let first = raw
        .query_one(
            insert,
            &[
                &input.device_id,
                &None::<String>,
                &first_token,
                &historical_audit,
            ],
        )
        .await
        .unwrap();
    let second = raw
        .query_one(
            insert,
            &[
                &input.device_id,
                &Some("ios"),
                &second_token,
                &historical_audit,
            ],
        )
        .await
        .unwrap();
    let first_id: i64 = first.get("Id");
    let second_id: i64 = second.get("Id");
    let ids = store.register(&input).await.unwrap();
    assert_eq!(ids.device_id, first_id);
    let device = store
        .device(input.account_guid, &input.device_id)
        .await
        .unwrap()
        .unwrap();
    assert_eq!(device.platform.as_deref(), Some("contract"));
    assert_eq!(
        device.notification_token.as_deref(),
        Some(first_token.as_str())
    );
    assert_eq!(
        device.audit.created_at,
        first.get::<_, DateTime<Utc>>("CreationTime")
    );
    assert!(device.audit.modified_at > first.get::<_, Option<DateTime<Utc>>>("ModifiedTime"));
    // Both rows can historically be linked to one account; target exactly the first, not all.
    raw.execute(r#"INSERT INTO "UserDevices" ("UserId","DeviceId","CreationTime","ModifiedTime","ModifiedById") VALUES ($1,$2,statement_timestamp(),statement_timestamp(),NULL)"#, &[&ids.account_id,&second_id]).await.unwrap();
    assert_eq!(
        store
            .device(input.account_guid, &input.device_id)
            .await
            .unwrap()
            .unwrap()
            .id,
        first_id
    );
    assert!(
        store
            .update_notification(input.account_guid, &input.device_id, Some(&input.device_id))
            .await
            .unwrap()
    );
    let unchanged = raw.query_one(r#"SELECT "NotificationToken","CreationTime","ModifiedTime","ModifiedById" FROM "Devices" WHERE "Id"=$1"#,&[&second_id]).await.unwrap();
    assert_eq!(
        unchanged.get::<_, String>("NotificationToken"),
        second_token
    );
    assert_eq!(
        unchanged.get::<_, DateTime<Utc>>("CreationTime"),
        second.get::<_, DateTime<Utc>>("CreationTime")
    );
    assert_eq!(
        unchanged.get::<_, Option<DateTime<Utc>>>("ModifiedTime"),
        second.get::<_, Option<DateTime<Utc>>>("ModifiedTime")
    );
    assert_eq!(unchanged.get::<_, Option<i64>>("ModifiedById"), None);

    let mut rollback = registration(&run, &format!("rollback-{name}"));
    let before = raw
        .query_one(
            insert,
            &[
                &rollback.device_id,
                &None::<String>,
                &rollback.notification_token,
                &historical_audit,
            ],
        )
        .await
        .unwrap();
    let rollback_id: i64 = before.get("Id");
    rollback.certificate_thumbprint = input.certificate_thumbprint.clone();
    assert!(store.register(&rollback).await.is_err());
    assert!(
        store
            .account(rollback.account_guid)
            .await
            .unwrap()
            .is_none()
    );
    let after=raw.query_one(r#"SELECT "Platform","NotificationToken","CreationTime","ModifiedTime","ModifiedById" FROM "Devices" WHERE "Id"=$1"#,&[&rollback_id]).await.unwrap();
    assert_eq!(after.get::<_, Option<String>>("Platform"), None);
    assert_eq!(
        after.get::<_, Option<String>>("NotificationToken"),
        rollback.notification_token
    );
    assert_eq!(
        after.get::<_, DateTime<Utc>>("CreationTime"),
        before.get::<_, DateTime<Utc>>("CreationTime")
    );
    assert_eq!(
        after.get::<_, Option<DateTime<Utc>>>("ModifiedTime"),
        before.get::<_, Option<DateTime<Utc>>>("ModifiedTime")
    );
    assert_eq!(after.get::<_, Option<i64>>("ModifiedById"), None);
}
