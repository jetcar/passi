//! Explicit isolated deletion-email recorder. No SMTP/provider transport exists here.
use crate::http_sessions::SessionHttpState;
use std::{error::Error, path::PathBuf};

type Failure = Box<dyn Error + Send + Sync>;

pub(crate) fn enabled() -> bool {
    capability().is_some()
}

fn capability() -> Option<String> {
    let env = |name| std::env::var(name).ok();
    let run = env("PASSI_CONTRACT_RUN_ID")?;
    let hex = |s: &str| {
        s.len() == 32
            && s.bytes()
                .all(|b| b.is_ascii_digit() || (b'a'..=b'f').contains(&b))
    };
    if !hex(&run)
        || env("PASSI_CONTRACT_OWNED_DELETION_AUTHORIZATION")?.as_str() != "fixture-owned-only"
        || env("PASSI_CONTRACT_PHASE")?.as_str() != "AuthSessionHttp"
    {
        return None;
    }
    let path = PathBuf::from(env("PASSI_CONTRACT_AUTH_DELETION_RESOURCE_RECORD")?);
    if !path.is_absolute()
        || path.file_name()?.to_str()? != "resources.json"
        || path.parent()?.file_name()?.to_str()? != format!("account-resources-{run}")
        || std::fs::metadata(&path).ok()?.len() > 65_536
    {
        return None;
    }
    let expected = std::env::current_dir()
        .ok()?
        .join("BackendContractTests/TestResults")
        .join(format!("account-resources-{run}/resources.json"));
    if path.canonicalize().ok()? != expected.canonicalize().ok()? {
        return None;
    }
    let record: serde_json::Value = serde_json::from_slice(&std::fs::read(path).ok()?).ok()?;
    let pg_text = env("PASSI_CONTRACT_POSTGRES_URL")?;
    let redis_text = env("PASSI_CONTRACT_REDIS_URL")?;
    for (key, value) in [
        ("batch", "Account43"),
        ("run", run.as_str()),
        ("scope", "fresh-owned-account-deletion-only"),
        ("recorder", "local-deletion-email-only"),
        ("postgresUrl", pg_text.as_str()),
        ("redisUrl", redis_text.as_str()),
    ] {
        if record.get(key)?.as_str()? != value {
            return None;
        }
    }
    if record.get("postgresContainer")?.as_str()? != format!("passi-account-postgres-{run}")
        || record.get("redisContainer")?.as_str()? != format!("passi-account-redis-{run}")
        || record.get("initialRedisDbSize")?.as_i64()? != 0
    {
        return None;
    }
    let pg = url::Url::parse(&pg_text).ok()?;
    let redis = url::Url::parse(&redis_text).ok()?;
    let local = |u: &url::Url, default| {
        u.host_str() == Some("127.0.0.1")
            && u.port().is_some_and(|p| p > 1024 && p != default)
            && u.query().is_none()
            && u.fragment().is_none()
    };
    if pg.scheme() != "postgresql"
        || !local(&pg, 5432)
        || pg.username() != "passi_contract"
        || !pg.password().is_some_and(hex)
        || pg.path() != format!("/passi_contract_{run}")
        || redis.scheme() != "redis"
        || !local(&redis, 6379)
        || !redis.username().is_empty()
        || redis.password().is_some()
        || redis.path() != "/0"
    {
        return None;
    }
    Some(run)
}

pub(crate) async fn record(
    state: &SessionHttpState,
    email: &str,
    code: &str,
) -> Result<(), Failure> {
    let run = capability().ok_or("Account deletion recorder capability mismatch")?;
    let root = state
        .notification_directory
        .as_ref()
        .ok_or("Deletion recorder requires notification capability")?;
    if !root.is_absolute() || !email.contains(&format!("{run}:delete-code:")) {
        return Err("Deletion recorder requires guarded synthetic recipient/directory".into());
    }
    let config = state
        .transaction_config
        .as_ref()
        .ok_or("Deletion recorder requires independent database connection")?;
    let (client, connection) = config.connect(tokio_postgres::NoTls).await?;
    tokio::spawn(async move {
        let _ = connection.await;
    });
    // Independent connection observes only a committed invitation, not the
    // request transaction's uncommitted replacement.
    let ids = client
        .query(
            r#"SELECT i."Id" FROM "Invitations" i JOIN "Users" u ON u."Id"=i."UserId"
        WHERE u."EmailHash"=$1 AND i."Code"=$2 AND i."Delete"=TRUE
        AND i."IsConfirmed"=FALSE AND i."TryCount"=0"#,
            &[&email, &code],
        )
        .await?;
    if ids.len() != 1 {
        return Err("Deletion invitation not uniquely committed before mail attempt".into());
    }
    let id: i64 = ids[0].try_get(0)?;
    let failed = email.starts_with("contract-delete-fail-");
    let receipt = serde_json::to_vec(&serde_json::json!({
        "method":"deletion","email":email,"code":code,"failed":failed,"committedInvitationId":id
    }))?;
    let root = root.clone();
    tokio::task::spawn_blocking(move || -> Result<(), Failure> {
        use std::io::Write;
        let directory = root.join("delete-emails");
        std::fs::create_dir_all(&directory)?;
        let directory = directory.canonicalize()?;
        if directory.parent() != Some(root.canonicalize()?.as_path()) {
            return Err("Deletion recorder directory escaped retained evidence".into());
        }
        let path = directory.join(uuid::Uuid::new_v4().simple().to_string());
        let temporary = path.with_extension("tmp");
        let published = path.with_extension("json");
        let mut file = std::fs::OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)?;
        file.write_all(&receipt)?;
        file.sync_all()?;
        drop(file);
        if published.exists() {
            return Err("Deletion receipt already exists".into());
        }
        std::fs::rename(temporary, published)?;
        Ok(())
    })
    .await??;
    if failed {
        return Err("Synthetic deletion email failure".into());
    }
    Ok(())
}
