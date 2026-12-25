//! Internal SessionsRepository persistence behavior. No authentication or signature verification.
//! Redis and PostgreSQL operations deliberately retain the legacy order and are not atomic
//! across stores. Errors propagate; uncertain writes must not be automatically retried.

use crate::{
    postgres_store::{Account, Certificate, PostgresStore, Session, audit},
    redis_store::{RedisStore, StoreError},
};
use chrono::{DateTime, Datelike, Timelike, Utc};
use serde::{Deserialize, Serialize};
use std::{fmt, time::Duration};
use tokio_postgres::Row;
use uuid::Uuid;

pub const SESSION_KEY_PREFIX: &str = "Models.SessionTempRecord.";

pub fn session_key(guid: Uuid) -> String {
    format!("{SESSION_KEY_PREFIX}{guid}")
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct SessionTempRecord {
    pub guid: Uuid,
    pub user_id: i64,
    pub client_id: Option<String>,
    pub random_string: Option<String>,
    pub status: Option<i32>,
    pub public_cert_thumbprint: Option<String>,
    pub check_color: Option<String>,
    pub check_number: Option<i32>,
    pub return_url: Option<String>,
    #[serde(with = "dotnet_utc")]
    pub expiration_time: DateTime<Utc>,
    pub error_message: Option<String>,
    pub email: Option<String>,
    pub user_guid: Uuid,
}

// Newtonsoft DateTime writes UTC Z and up to seven fractional digits, trimming zeros.
pub(crate) mod dotnet_utc {
    use chrono::{DateTime, Datelike, Timelike, Utc};
    use serde::{Deserialize, Deserializer, Serializer, de::Error as _, ser::Error as _};

    pub fn serialize<S: Serializer>(
        value: &DateTime<Utc>,
        serializer: S,
    ) -> Result<S::Ok, S::Error> {
        if !(1..=9999).contains(&value.year())
            || value.nanosecond() >= 1_000_000_000
            || !value.nanosecond().is_multiple_of(100)
        {
            return Err(S::Error::custom(
                "DateTime is outside the .NET range or 100ns precision",
            ));
        }
        let mut text = value.format("%Y-%m-%dT%H:%M:%S").to_string();
        if value.nanosecond() != 0 {
            let fraction = format!("{:07}", value.nanosecond() / 100);
            text.push('.');
            text.push_str(fraction.trim_end_matches('0'));
        }
        text.push('Z');
        serializer.serialize_str(&text)
    }

    pub fn deserialize<'de, D: Deserializer<'de>>(
        deserializer: D,
    ) -> Result<DateTime<Utc>, D::Error> {
        let text = String::deserialize(deserializer)?;
        let value = DateTime::parse_from_rfc3339(&text)
            .map_err(D::Error::custom)?
            .with_timezone(&Utc);
        if !(1..=9999).contains(&value.year())
            || value.nanosecond() >= 1_000_000_000
            || !value.nanosecond().is_multiple_of(100)
        {
            return Err(D::Error::custom(
                "DateTime is outside the .NET range or 100ns precision",
            ));
        }
        Ok(value)
    }
}

#[derive(Debug, Clone)]
pub struct BeginSession {
    pub username: String,
    pub client_id: Option<String>,
    pub random_string: Option<String>,
    pub color: Option<String>,
    pub return_url: Option<String>,
    pub check_number: Option<i32>,
}

#[derive(Debug)]
pub enum SessionError {
    Postgres(tokio_postgres::Error),
    Redis(StoreError),
    InvalidTimeout,
    InvalidRecord,
}

impl fmt::Display for SessionError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        f.write_str(match self {
            Self::Postgres(_) => "Session database operation failed",
            Self::Redis(_) => "Session cache operation failed",
            Self::InvalidTimeout => "Session timeout must be positive and representable",
            Self::InvalidRecord => "Session cache identity does not match the requested key",
        })
    }
}

impl std::error::Error for SessionError {}
impl From<tokio_postgres::Error> for SessionError {
    fn from(value: tokio_postgres::Error) -> Self {
        Self::Postgres(value)
    }
}
impl From<StoreError> for SessionError {
    fn from(value: StoreError) -> Self {
        Self::Redis(value)
    }
}

pub struct SessionsRepository<'a> {
    postgres: &'a PostgresStore,
    redis: &'a RedisStore,
    timeout: Duration,
    actor: Option<i64>,
}

impl<'a> SessionsRepository<'a> {
    /// Actor is supplied by the calling service, not authenticated by this repository.
    /// The caller also owns signature/certificate, status and expiration authorization policies.
    pub fn new(
        postgres: &'a PostgresStore,
        redis: &'a RedisStore,
        timeout: Duration,
        actor: Option<i64>,
    ) -> Result<Self, SessionError> {
        if timeout.as_millis() == 0
            || !timeout.subsec_nanos().is_multiple_of(100)
            || i64::try_from(timeout.as_millis()).is_err()
            || chrono::Duration::from_std(timeout)
                .ok()
                .and_then(|d| Utc::now().checked_add_signed(d))
                .is_none_or(|date| !(1..=9999).contains(&date.year()))
        {
            return Err(SessionError::InvalidTimeout);
        }
        Ok(Self {
            postgres,
            redis,
            timeout,
            actor,
        })
    }

    pub async fn begin(&self, input: &BeginSession) -> Result<SessionTempRecord, SessionError> {
        let user = self
            .postgres
            .query_one(
                r#"SELECT "Id","Guid","EmailHash" FROM "Users" WHERE "EmailHash"=$1"#,
                &[&input.username],
            )
            .await?;
        self.begin_resolved(
            user.try_get("Id")?,
            user.try_get("Guid")?,
            user.try_get("EmailHash")?,
            input,
            &[],
        )
        .await
    }

    pub(crate) async fn begin_resolved(
        &self,
        user_id: i64,
        user_guid: Uuid,
        email: Option<String>,
        input: &BeginSession,
        device_ids: &[&str],
    ) -> Result<SessionTempRecord, SessionError> {
        let now = Utc::now();
        let expiration = now
            .with_nanosecond(now.nanosecond() / 100 * 100)
            .unwrap()
            .checked_add_signed(
                chrono::Duration::from_std(self.timeout)
                    .map_err(|_| SessionError::InvalidTimeout)?,
            )
            .ok_or(SessionError::InvalidTimeout)?;
        if !(1..=9999).contains(&expiration.year()) {
            return Err(SessionError::InvalidTimeout);
        }
        let session = SessionTempRecord {
            guid: Uuid::new_v4(),
            user_id,
            user_guid,
            email,
            client_id: input.client_id.clone(),
            random_string: input.random_string.clone(),
            status: None,
            public_cert_thumbprint: None,
            check_color: input.color.clone(),
            check_number: input.check_number,
            return_url: input.return_url.clone(),
            expiration_time: expiration,
            error_message: None,
        };
        let device_keys: Vec<String> = device_ids
            .iter()
            .filter(|id| !id.is_empty())
            .map(|id| active_device_key(id))
            .collect();
        // Pending sessions live purely in Redis (session + active-device index pipelined in 1 RTT);
        // PostgreSQL `"Sessions"` is only written once a session is cryptographically verified.
        self.redis
            .put_session_and_devices(
                &session_key(session.guid),
                &session,
                &device_keys,
                &session.guid,
                self.timeout,
            )
            .await?;
        Ok(session)
    }

    pub async fn check(&self, guid: Uuid) -> Result<Option<SessionTempRecord>, SessionError> {
        let value: Option<SessionTempRecord> = self.redis.get(&session_key(guid)).await?;
        // Intentional fail-closed deviation for malformed cache: never let one key redirect
        // cancellation/verification writes to a different session key.
        if value.as_ref().is_some_and(|record| record.guid != guid) {
            return Err(SessionError::InvalidRecord);
        }
        Ok(value)
    }

    pub async fn cancel(&self, guid: Uuid) -> Result<(), SessionError> {
        let Some(mut session) = self.check(guid).await? else {
            return Ok(());
        };
        let was_persisted = session.status == Some(2);
        session.status = Some(1);
        // Cancellation refreshes Redis TTL and only updates PostgreSQL if the session
        // had already been verified and persisted to `"Sessions"`.
        self.redis
            .put(&session_key(session.guid), &session, self.timeout)
            .await?;
        if was_persisted {
            self.postgres.execute(
                r#"UPDATE "Sessions" SET "Status"=1,"ModifiedTime"=$3,"ModifiedById"=$2 WHERE "Guid"=$1 AND "Status" IS DISTINCT FROM 1"#,
                &[&guid,&self.actor,&Utc::now()]).await?;
        }
        Ok(())
    }

    pub async fn verify(
        &self,
        guid: Uuid,
        signed_hash: Option<&str>,
        public_cert_thumbprint: Option<&str>,
    ) -> Result<(), SessionError> {
        let Some(mut session) = self.check(guid).await? else {
            return Ok(());
        };
        if session.status == Some(1) {
            return Ok(());
        }
        let created_at = chrono::Duration::from_std(self.timeout)
            .ok()
            .and_then(|d| session.expiration_time.checked_sub_signed(d))
            .unwrap_or(session.expiration_time);
        let now = Utc::now();
        // Persist to PostgreSQL `"Sessions"` on cryptographic verification (SQL-first,
        // with ON CONFLICT DO UPDATE for idempotency and pre-existing rows).
        self.postgres.execute(
            r#"INSERT INTO "Sessions" ("Guid","UserId","ExpirationTime","Status","SignedHashNew","CreationTime","ModifiedTime","ModifiedById") VALUES ($1,$2,$3,2,$4,$5,$6,$7) ON CONFLICT ("Guid") DO UPDATE SET "Status"=2,"SignedHashNew"=EXCLUDED."SignedHashNew","ModifiedTime"=EXCLUDED."ModifiedTime","ModifiedById"=EXCLUDED."ModifiedById" WHERE "Sessions"."Status" IS DISTINCT FROM 2 OR "Sessions"."SignedHashNew" IS DISTINCT FROM EXCLUDED."SignedHashNew""#,
            &[&guid,&session.user_id,&session.expiration_time,&signed_hash,&created_at,&now,&self.actor]).await?;
        session.public_cert_thumbprint = public_cert_thumbprint.map(str::to_owned);
        session.status = Some(2);
        self.redis
            .put(&session_key(session.guid), &session, self.timeout)
            .await?;
        Ok(())
    }

    pub async fn cache_active_for_devices(
        &self,
        device_ids: &[&str],
        session_guid: Uuid,
    ) -> Result<(), SessionError> {
        for device_id in device_ids {
            if !device_id.is_empty() {
                self.redis
                    .put(&active_device_key(device_id), &session_guid, self.timeout)
                    .await?;
            }
        }
        Ok(())
    }

    pub async fn get_active(
        &self,
        device_id: &str,
        cutoff: DateTime<Utc>,
    ) -> Result<Option<SessionTempRecord>, SessionError> {
        self.get_active_for_query(Some(device_id), cutoff).await
    }

    pub async fn get_active_for_query(
        &self,
        device_id: Option<&str>,
        cutoff: DateTime<Utc>,
    ) -> Result<Option<SessionTempRecord>, SessionError> {
        // Fast path: resolve Redis device -> session GUID -> session record in 1 Lua RTT.
        if let Some(id) = device_id.filter(|v| !v.is_empty())
            && let Ok(Some(session)) = self
                .redis
                .get_chained::<SessionTempRecord>(&active_device_key(id), SESSION_KEY_PREFIX)
                .await
            && !matches!(session.status, Some(1 | 2))
            && session.expiration_time >= cutoff
        {
            return Ok(Some(session));
        }
        let row=self.postgres.query_opt(
            r#"SELECT s."Guid" FROM "Sessions" s WHERE (s."Status" IS NULL OR s."Status" NOT IN (1,2)) AND s."ExpirationTime">=$2 AND EXISTS (SELECT 1 FROM "UserDevices" l JOIN "Devices" d ON d."Id"=l."DeviceId" WHERE l."UserId"=s."UserId" AND d."DeviceId" IS NOT DISTINCT FROM $1) ORDER BY s."CreationTime" DESC,s."Guid" DESC LIMIT 1"#,
            &[&device_id,&cutoff]).await?;
        match row {
            // This read-only legacy endpoint returns the selected cache payload as-is.
            // Mutation paths still use check() to prevent redirected writes.
            Some(row) => Ok(self.redis.get(&session_key(row.try_get("Guid")?)).await?),
            None => Ok(None),
        }
    }

    /// Exact lowercase UUID-text membership and UserDevices links match EF; order is deterministic.
    pub async fn sync_accounts(
        &self,
        guids: &[String],
        device_id: &str,
    ) -> Result<Vec<Account>, SessionError> {
        self.sync_accounts_for_query(guids, Some(device_id)).await
    }

    pub async fn sync_accounts_for_query(
        &self,
        guids: &[String],
        device_id: Option<&str>,
    ) -> Result<Vec<Account>, SessionError> {
        self.postgres.query(
            r#"SELECT u.* FROM "Users" u WHERE u."Guid"::text=ANY($1) AND EXISTS (SELECT 1 FROM "UserDevices" l JOIN "Devices" d ON d."Id"=l."DeviceId" WHERE l."UserId"=u."Id" AND d."DeviceId" IS NOT DISTINCT FROM $2) ORDER BY u."Id""#,
            &[&guids,&device_id]).await?.into_iter().map(|r| Ok(Account { id:r.try_get("Id")?,guid:r.try_get("Guid")?,email_hash:r.try_get("EmailHash")?,device_id:r.try_get("DeviceId")?,audit:audit(&r)? })).collect()
    }

    /// Legacy ownership lookup only: intentionally does not enforce status, expiry or signatures.
    pub async fn get_authorized_for_query(
        &self,
        guid: Uuid,
        thumbprint: &str,
        username: Option<&str>,
    ) -> Result<Option<(Session, Option<String>)>, SessionError> {
        self.postgres.query_opt(
            r#"SELECT s.*, c."PublicCert" FROM "Sessions" s JOIN "Certificates" c ON c."UserId"=s."UserId" JOIN "Users" u ON u."Id"=c."UserId" WHERE s."Guid"=$1 AND c."Thumbprint"=$2 AND u."EmailHash" IS NOT DISTINCT FROM $3"#,
            &[&guid, &thumbprint, &username]).await?
            .map(|row| Ok((session_row(&row)?, row.try_get("PublicCert")?))).transpose()
    }

    /// Legacy ownership lookup only: intentionally does not enforce status, expiry or signatures.
    pub async fn get_authorized(
        &self,
        guid: Uuid,
        thumbprint: &str,
        username: &str,
    ) -> Result<Option<Session>, SessionError> {
        self.postgres.query_opt(
            r#"SELECT s.* FROM "Sessions" s JOIN "Certificates" c ON c."UserId"=s."UserId" JOIN "Users" u ON u."Id"=c."UserId" WHERE s."Guid"=$1 AND c."Thumbprint"=$2 AND u."EmailHash"=$3"#,
            &[&guid,&thumbprint,&username]).await?.map(|r| Ok(session_row(&r)?)).transpose()
    }

    pub async fn get_certificate(
        &self,
        username: &str,
        thumbprint: &str,
    ) -> Result<Option<Certificate>, SessionError> {
        self.get_certificate_for_query(Some(username), thumbprint)
            .await
    }

    pub async fn get_certificate_for_query(
        &self,
        username: Option<&str>,
        thumbprint: &str,
    ) -> Result<Option<Certificate>, SessionError> {
        self.postgres.query_opt(
            r#"SELECT c.* FROM "Certificates" c JOIN "Users" u ON u."Id"=c."UserId" WHERE u."EmailHash" IS NOT DISTINCT FROM $1 AND c."Thumbprint"=$2 LIMIT 1"#,
            &[&username,&thumbprint]).await?.map(|r| Ok(Certificate {
                thumbprint:r.try_get("Thumbprint")?,user_id:r.try_get("UserId")?,public_certificate:r.try_get("PublicCert")?,
                private_certificate:r.try_get("PrivateCert")?,parent_id:r.try_get("ParentCertId")?,parent_signature:r.try_get("ParentCertSignature")?,audit:audit(&r)?,
            })).transpose()
    }
}

fn active_device_key(device_id: &str) -> String {
    format!("passi_webapi.ActiveDeviceSession.{device_id}")
}

fn session_row(row: &Row) -> Result<Session, tokio_postgres::Error> {
    Ok(Session {
        guid: row.try_get("Guid")?,
        user_id: row.try_get("UserId")?,
        expires_at: row.try_get("ExpirationTime")?,
        status: row.try_get("Status")?,
        signature: row.try_get("SignedHashNew")?,
        audit: audit(row)?,
    })
}
