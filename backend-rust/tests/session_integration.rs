use chrono::{DateTime, Utc};
use passi_backend::{
    postgres_store::{PostgresStore, Registration},
    redis_store::RedisStore,
    sessions::{BeginSession, SessionError, SessionTempRecord, SessionsRepository, session_key},
};
use std::{str::FromStr, time::Duration};
use tokio_postgres::{Config, NoTls, config::Host};
use uuid::Uuid;

fn guarded_settings(pg_url: &str, redis_url: &str, run: &str) -> Result<Config, &'static str> {
    if !(8..=40).contains(&run.len())
        || !run
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_')
        || !pg_url.starts_with("postgresql://")
        || pg_url.contains(['?', '#'])
    {
        return Err("dedicated session contract stores required");
    }
    let pg = Config::from_str(pg_url).map_err(|_| "invalid PostgreSQL URL")?;
    if !matches!(pg.get_hosts(),[Host::Tcp(host)] if host=="127.0.0.1")
        || !matches!(pg.get_ports(),[port] if *port>0 && *port!=5432)
        || pg.get_dbname() != Some(format!("passi_contract_{}", run.replace('-', "_")).as_str())
        || pg.get_user().is_none_or(str::is_empty)
        || pg.get_password().is_none_or(<[u8]>::is_empty)
    {
        return Err("dedicated loopback PostgreSQL required");
    }
    let port = redis_url
        .strip_prefix("redis://127.0.0.1:")
        .and_then(|v| v.strip_suffix("/0"))
        .and_then(|v| v.parse::<u16>().ok());
    if !matches!(port,Some(port) if port>0 && port!=6379) {
        return Err("dedicated loopback Redis required");
    }
    Ok(pg)
}

#[test]
fn session_test_guards_require_both_isolated_stores() {
    let pg = "postgresql://synthetic:synthetic@127.0.0.1:5544/passi_contract_synthetic_run";
    assert!(guarded_settings(pg, "redis://127.0.0.1:6633/0", "synthetic_run").is_ok());
    assert!(guarded_settings(pg, "redis://127.0.0.1:6379/0", "synthetic_run").is_err());
    assert!(guarded_settings(pg, "redis://remote.example:6633/0", "synthetic_run").is_err());
    assert!(
        guarded_settings(
            "postgresql://synthetic:synthetic@127.0.0.1:5432/passi_contract_synthetic_run",
            "redis://127.0.0.1:6633/0",
            "synthetic_run"
        )
        .is_err()
    );
    assert!(guarded_settings(pg, "redis://127.0.0.1:6633/0", "other_run").is_err());
}

async fn stores() -> (
    String,
    PostgresStore,
    RedisStore,
    tokio_postgres::Client,
    redis::aio::MultiplexedConnection,
) {
    assert_eq!(
        std::env::var("PASSI_CONTRACT_PHASE").as_deref(),
        Ok("SessionRustInterop")
    );
    let run = std::env::var("PASSI_CONTRACT_RUN_ID").unwrap();
    let pg_url = std::env::var("PASSI_CONTRACT_POSTGRES_URL").unwrap();
    let redis_url = std::env::var("PASSI_CONTRACT_REDIS_URL").unwrap();
    let config =
        guarded_settings(&pg_url, &redis_url, &run).expect("isolated session contract stores");
    let (client, connection) = passi_backend::pg_pool::connect_config(&config)
        .await
        .unwrap();
    tokio::spawn(async move {
        connection.await.unwrap();
    });
    let (raw, connection) = config.connect(NoTls).await.unwrap();
    tokio::spawn(async move {
        connection.await.unwrap();
    });
    let redis = RedisStore::connect(&redis_url).await.unwrap();
    let raw_redis = redis::Client::open(redis_url)
        .unwrap()
        .get_multiplexed_async_connection()
        .await
        .unwrap();
    (run, PostgresStore::new(client), redis, raw, raw_redis)
}

fn begin_input(username: String, random: &str) -> BeginSession {
    BeginSession {
        username,
        client_id: Some("contract-client".into()),
        random_string: Some(random.into()),
        color: Some("blue".into()),
        return_url: Some("https://client.example/callback".into()),
        check_number: Some(42),
    }
}

fn assert_foreign_key_failure<T>(result: Result<T, SessionError>) {
    match result {
        Err(SessionError::Postgres(error)) => assert_eq!(
            error.code(),
            Some(&tokio_postgres::error::SqlState::FOREIGN_KEY_VIOLATION)
        ),
        _ => panic!("expected PostgreSQL audit foreign-key failure"),
    }
}

#[tokio::test]
#[ignore = "requires .NET session seed and explicit SessionRustInterop with isolated PostgreSQL+Redis"]
async fn dotnet_sessions_roundtrip_through_rust_repository() {
    let (run, postgres, redis, raw, _) = stores().await;
    let username = format!("{run}:session-dotnet");
    let row=raw.query_one(r#"SELECT s."Guid",s."UserId" FROM "Sessions" s JOIN "Users" u ON u."Id"=s."UserId" WHERE u."EmailHash"=$1"#,&[&username]).await.unwrap();
    let guid: Uuid = row.get("Guid");
    let actor: i64 = row.get("UserId");
    let sessions =
        SessionsRepository::new(&postgres, &redis, Duration::from_secs(600), Some(actor)).unwrap();
    let from_dotnet = sessions
        .check(guid)
        .await
        .unwrap()
        .expect(".NET cached session");
    assert_eq!(from_dotnet.random_string.as_deref(), Some("dotnet-random"));
    assert_eq!(from_dotnet.check_number, Some(42));
    assert_eq!(from_dotnet.email.as_deref(), Some(username.as_str()));
    assert_eq!(from_dotnet.status, None);
    sessions
        .verify(
            guid,
            Some("synthetic-rust-session-signature"),
            Some(&format!("{username}:cert")),
        )
        .await
        .unwrap();

    let rust_username = format!("{run}:session-rust");
    let actor: i64 = raw
        .query_one(
            r#"SELECT "Id" FROM "Users" WHERE "EmailHash"=$1"#,
            &[&rust_username],
        )
        .await
        .unwrap()
        .get(0);
    let sessions =
        SessionsRepository::new(&postgres, &redis, Duration::from_secs(600), Some(actor)).unwrap();
    let created = sessions
        .begin(&begin_input(rust_username.clone(), "rust-random"))
        .await
        .unwrap();
    sessions
        .verify(
            created.guid,
            Some("synthetic-rust-session-signature"),
            Some(&format!("{rust_username}:cert")),
        )
        .await
        .unwrap();
    assert_eq!(
        sessions.check(created.guid).await.unwrap().unwrap().status,
        Some(2)
    );
}

#[tokio::test]
#[ignore = "requires explicit SessionRustInterop with isolated PostgreSQL+Redis"]
async fn session_workflows_preserve_cache_sql_order_and_selection() {
    let (run, mut postgres, redis, raw, mut raw_redis) = stores().await;
    let name = format!("{run}:session-workflow:{}", Uuid::new_v4());
    let registration = Registration {
        email_hash: name.clone(),
        account_guid: Uuid::new_v4(),
        device_id: format!("{name}:device"),
        platform: None,
        notification_token: None,
        certificate_thumbprint: format!("{name}:cert"),
        public_certificate: "synthetic-session-public".into(),
        session_guid: Uuid::new_v4(),
        expires_at: Utc::now() + chrono::Duration::minutes(10),
    };
    let ids = postgres.register(&registration).await.unwrap();
    assert!(SessionsRepository::new(&postgres, &redis, Duration::ZERO, None).is_err());
    assert!(SessionsRepository::new(&postgres, &redis, Duration::MAX, None).is_err());
    assert!(
        SessionsRepository::new(
            &postgres,
            &redis,
            Duration::from_secs(60 * 60 * 24 * 365 * 10000),
            None
        )
        .is_err()
    );
    let sessions = SessionsRepository::new(
        &postgres,
        &redis,
        Duration::from_secs(120),
        Some(ids.account_id),
    )
    .unwrap();
    // Missing Redis is a no-op even if SQL has a row.
    let initial = postgres
        .session(registration.session_guid, registration.account_guid)
        .await
        .unwrap()
        .unwrap();
    sessions.cancel(initial.guid).await.unwrap();
    sessions
        .verify(initial.guid, Some("not-written"), None)
        .await
        .unwrap();
    assert_eq!(
        postgres
            .session(initial.guid, registration.account_guid)
            .await
            .unwrap()
            .unwrap(),
        initial
    );
    let created = sessions
        .begin(&begin_input(name.clone(), "workflow-random"))
        .await
        .unwrap();
    assert_eq!(
        sessions.check(created.guid).await.unwrap(),
        Some(created.clone())
    );
    let before = postgres
        .session(created.guid, registration.account_guid)
        .await
        .unwrap()
        .unwrap();
    assert_eq!(before.audit.modified_by, Some(ids.account_id));
    assert!(
        before
            .expires_at
            .signed_duration_since(created.expiration_time)
            .num_microseconds()
            .unwrap()
            .abs()
            <= 1
    );
    sessions
        .verify(
            created.guid,
            Some("synthetic-proof"),
            Some(&registration.certificate_thumbprint),
        )
        .await
        .unwrap();
    redis::cmd("PEXPIRE")
        .arg(session_key(created.guid))
        .arg(30_000)
        .query_async::<i32>(&mut raw_redis)
        .await
        .unwrap();
    sessions.cancel(created.guid).await.unwrap();
    let canceled = sessions.check(created.guid).await.unwrap().unwrap();
    assert_eq!(canceled.status, Some(1));
    assert_eq!(
        canceled.public_cert_thumbprint.as_deref(),
        Some(registration.certificate_thumbprint.as_str())
    );
    assert_eq!(canceled.expiration_time, created.expiration_time);
    let canceled_db = postgres
        .session(created.guid, registration.account_guid)
        .await
        .unwrap()
        .unwrap();
    assert_eq!(canceled_db.signature.as_deref(), Some("synthetic-proof"));
    assert_eq!(canceled_db.audit.created_at, before.audit.created_at);
    let ttl: i64 = redis::cmd("PTTL")
        .arg(session_key(created.guid))
        .query_async(&mut raw_redis)
        .await
        .unwrap();
    assert!(ttl > 110_000 && ttl <= 120_000);
    sessions
        .verify(created.guid, Some("ignored-proof"), Some("ignored-cert"))
        .await
        .unwrap();
    assert_eq!(sessions.check(created.guid).await.unwrap(), Some(canceled));
    assert_eq!(
        postgres
            .session(created.guid, registration.account_guid)
            .await
            .unwrap()
            .unwrap(),
        canceled_db
    );

    // GetAuthorized is ownership-only, including canceled/expired sessions.
    raw.execute(
        r#"UPDATE "Sessions" SET "ExpirationTime"='2000-01-01T00:00:00Z' WHERE "Guid"=$1"#,
        &[&created.guid],
    )
    .await
    .unwrap();
    assert!(
        sessions
            .get_authorized(created.guid, &registration.certificate_thumbprint, &name)
            .await
            .unwrap()
            .is_some()
    );
    assert!(
        sessions
            .get_authorized(
                created.guid,
                &registration.certificate_thumbprint,
                "wrong-owner"
            )
            .await
            .unwrap()
            .is_none()
    );
    assert!(
        sessions
            .get_authorized(created.guid, "wrong-cert", &name)
            .await
            .unwrap()
            .is_none()
    );
    assert!(
        sessions
            .get_certificate(&name, &registration.certificate_thumbprint)
            .await
            .unwrap()
            .is_some()
    );
    assert!(
        sessions
            .get_certificate("wrong-owner", &registration.certificate_thumbprint)
            .await
            .unwrap()
            .is_none()
    );

    // Latest SQL candidate wins even when its cache is missing; do not fall back to older cache.
    let active = sessions
        .begin(&begin_input(name.clone(), "active"))
        .await
        .unwrap();
    let cutoff = DateTime::parse_from_rfc3339("2030-01-02T03:04:05.123456Z")
        .unwrap()
        .with_timezone(&Utc);
    raw.execute(
        r#"UPDATE "Sessions" SET "ExpirationTime"=$2,"Status"=3 WHERE "Guid"=$1"#,
        &[&active.guid, &cutoff],
    )
    .await
    .unwrap();
    assert_eq!(
        sessions
            .get_active(&registration.device_id, cutoff)
            .await
            .unwrap()
            .unwrap()
            .guid,
        active.guid
    );
    assert!(
        sessions
            .get_active(
                &registration.device_id,
                cutoff + chrono::Duration::microseconds(1)
            )
            .await
            .unwrap()
            .is_none()
    );
    let newest = Uuid::new_v4();
    raw.execute(r#"INSERT INTO "Sessions" ("Guid","UserId","ExpirationTime","CreationTime") VALUES ($1,$2,$3,statement_timestamp()+interval '1 minute')"#,&[&newest,&ids.account_id,&cutoff]).await.unwrap();
    assert!(
        sessions
            .get_active(&registration.device_id, cutoff)
            .await
            .unwrap()
            .is_none()
    );
    raw.execute(
        r#"UPDATE "Sessions" SET "Status"=2 WHERE "Guid"=$1"#,
        &[&newest],
    )
    .await
    .unwrap();
    assert_eq!(
        sessions
            .get_active(&registration.device_id, cutoff)
            .await
            .unwrap()
            .unwrap()
            .guid,
        active.guid
    );

    // A cached orphan verifies even without SQL, matching the current repository order.
    let orphan = SessionTempRecord {
        guid: Uuid::new_v4(),
        ..active.clone()
    };
    redis
        .put(&session_key(orphan.guid), &orphan, Duration::from_secs(120))
        .await
        .unwrap();
    sessions
        .verify(orphan.guid, Some("orphan-proof"), Some("orphan-cert"))
        .await
        .unwrap();
    assert_eq!(
        sessions.check(orphan.guid).await.unwrap().unwrap().status,
        Some(2)
    );
    assert!(
        postgres
            .session(orphan.guid, registration.account_guid)
            .await
            .unwrap()
            .is_none()
    );

    let matched = sessions
        .sync_accounts(
            &[registration.account_guid.to_string(), "not-a-guid".into()],
            &registration.device_id,
        )
        .await
        .unwrap();
    assert_eq!(matched.len(), 1);
    assert_eq!(matched[0].guid, registration.account_guid);
    assert!(
        sessions
            .sync_accounts(&[registration.account_guid.to_string()], "other-device")
            .await
            .unwrap()
            .is_empty()
    );
    // Primary DeviceId alone must never authorize polling or account synchronization.
    let primary_guid = Uuid::new_v4();
    let primary_name = format!("{name}:primary-only");
    raw.execute(r#"INSERT INTO "Users" ("EmailHash","Guid","DeviceId","CreationTime") VALUES ($1,$2,$3,statement_timestamp())"#,&[&primary_name,&primary_guid,&ids.device_id]).await.unwrap();
    let primary = sessions
        .begin(&begin_input(primary_name, "primary-only"))
        .await
        .unwrap();
    raw.execute(r#"UPDATE "Sessions" SET "ExpirationTime"=$2,"CreationTime"=statement_timestamp()+interval '2 minutes' WHERE "Guid"=$1"#,&[&primary.guid,&cutoff]).await.unwrap();
    assert_eq!(
        sessions
            .get_active(&registration.device_id, cutoff)
            .await
            .unwrap()
            .unwrap()
            .guid,
        active.guid
    );
    assert!(
        sessions
            .sync_accounts(&[primary_guid.to_string()], &registration.device_id)
            .await
            .unwrap()
            .is_empty()
    );

    // Malformed cache identity cannot redirect writes to another key or change SQL state.
    let mismatch = Uuid::new_v4();
    let target_before = sessions.check(active.guid).await.unwrap();
    let sql_before = postgres
        .session(active.guid, registration.account_guid)
        .await
        .unwrap();
    redis
        .put(&session_key(mismatch), &active, Duration::from_secs(120))
        .await
        .unwrap();
    assert!(sessions.cancel(mismatch).await.is_err());
    assert!(
        sessions
            .verify(mismatch, Some("misdirected"), None)
            .await
            .is_err()
    );
    assert_eq!(sessions.check(active.guid).await.unwrap(), target_before);
    assert_eq!(
        postgres
            .session(active.guid, registration.account_guid)
            .await
            .unwrap(),
        sql_before
    );
    assert_eq!(
        redis
            .get::<SessionTempRecord>(&session_key(mismatch))
            .await
            .unwrap(),
        Some(active.clone())
    );

    // Invalid audit actor reliably fails the SQL FK without external outages or server changes.
    let invalid_actor = i64::MAX;
    assert!(
        raw.query_opt(
            r#"SELECT "Id" FROM "Users" WHERE "Id"=$1"#,
            &[&invalid_actor]
        )
        .await
        .unwrap()
        .is_none()
    );
    let failing = SessionsRepository::new(
        &postgres,
        &redis,
        Duration::from_secs(120),
        Some(invalid_actor),
    )
    .unwrap();
    let verify_target = sessions
        .begin(&begin_input(name.clone(), "verify-failure"))
        .await
        .unwrap();
    let sql_before = postgres
        .session(verify_target.guid, registration.account_guid)
        .await
        .unwrap();
    assert_foreign_key_failure(
        failing
            .verify(verify_target.guid, Some("not-written"), Some("not-written"))
            .await,
    );
    assert_eq!(
        sessions.check(verify_target.guid).await.unwrap(),
        Some(verify_target.clone())
    );
    assert_eq!(
        postgres
            .session(verify_target.guid, registration.account_guid)
            .await
            .unwrap(),
        sql_before
    );
    // Cancel is Redis-first, so its SQL failure leaves canceled cache and unchanged SQL.
    assert_foreign_key_failure(failing.cancel(verify_target.guid).await);
    assert_eq!(
        sessions
            .check(verify_target.guid)
            .await
            .unwrap()
            .unwrap()
            .status,
        Some(1)
    );
    assert_eq!(
        postgres
            .session(verify_target.guid, registration.account_guid)
            .await
            .unwrap(),
        sql_before
    );
    // Begin is also Redis-first: find only this synthetic attempt's orphan in the isolated cache.
    let orphan_marker = format!("failed-begin-{}", Uuid::new_v4());
    assert_foreign_key_failure(
        failing
            .begin(&begin_input(name.clone(), &orphan_marker))
            .await,
    );
    let mut cursor = 0_u64;
    let mut orphan = None;
    loop {
        let (next, keys): (u64, Vec<String>) = redis::cmd("SCAN")
            .arg(cursor)
            .arg("MATCH")
            .arg("Models.SessionTempRecord.*")
            .arg("COUNT")
            .arg(100)
            .query_async(&mut raw_redis)
            .await
            .unwrap();
        for key in keys {
            // The deliberately malformed test entry is still valid wire JSON; no check() here.
            if let Some(record) = redis.get::<SessionTempRecord>(&key).await.unwrap()
                && record.email.as_deref() == Some(name.as_str())
                && record.random_string.as_deref() == Some(orphan_marker.as_str())
            {
                orphan = Some(record);
            }
        }
        cursor = next;
        if cursor == 0 {
            break;
        }
    }
    let orphan = orphan.expect("SQL-failed Begin retains its cache entry");
    assert!(
        postgres
            .session(orphan.guid, registration.account_guid)
            .await
            .unwrap()
            .is_none()
    );

    // Unchanged repeated operations refresh Redis but EF does not write SQL or change its actor.
    let other_actor = postgres.account(primary_guid).await.unwrap().unwrap().id;
    let another = SessionsRepository::new(
        &postgres,
        &redis,
        Duration::from_secs(120),
        Some(other_actor),
    )
    .unwrap();
    let repeated = sessions
        .begin(&begin_input(name.clone(), "repeated"))
        .await
        .unwrap();
    sessions
        .verify(repeated.guid, Some("same-proof"), Some("first-cert"))
        .await
        .unwrap();
    let confirmed = postgres
        .session(repeated.guid, registration.account_guid)
        .await
        .unwrap();
    another
        .verify(repeated.guid, Some("same-proof"), Some("second-cert"))
        .await
        .unwrap();
    assert_eq!(
        postgres
            .session(repeated.guid, registration.account_guid)
            .await
            .unwrap(),
        confirmed
    );
    assert_eq!(
        sessions
            .check(repeated.guid)
            .await
            .unwrap()
            .unwrap()
            .public_cert_thumbprint
            .as_deref(),
        Some("second-cert")
    );
    sessions.cancel(repeated.guid).await.unwrap();
    let canceled = postgres
        .session(repeated.guid, registration.account_guid)
        .await
        .unwrap();
    another.cancel(repeated.guid).await.unwrap();
    assert_eq!(
        postgres
            .session(repeated.guid, registration.account_guid)
            .await
            .unwrap(),
        canceled
    );

    // A tie in legacy CreationTime has an explicit, stable UUID ordering in the Rust port.
    let tied = SessionTempRecord {
        guid: Uuid::new_v4(),
        ..active.clone()
    };
    let tie_time = DateTime::parse_from_rfc3339("2032-01-01T00:00:00Z")
        .unwrap()
        .with_timezone(&Utc);
    raw.execute(
        r#"UPDATE "Sessions" SET "CreationTime"=$2 WHERE "Guid"=$1"#,
        &[&active.guid, &tie_time],
    )
    .await
    .unwrap();
    raw.execute(r#"INSERT INTO "Sessions" ("Guid","UserId","ExpirationTime","CreationTime") VALUES ($1,$2,$3,$4)"#,&[&tied.guid,&ids.account_id,&cutoff,&tie_time]).await.unwrap();
    redis
        .put(&session_key(tied.guid), &tied, Duration::from_secs(120))
        .await
        .unwrap();
    assert_eq!(
        sessions
            .get_active(&registration.device_id, cutoff)
            .await
            .unwrap()
            .unwrap()
            .guid,
        active.guid.max(tied.guid)
    );
}
