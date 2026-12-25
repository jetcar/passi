//! PostgreSQL persistence against the existing quoted EF schema.
//! No HTTP handlers, schema changes, certificate validation or authorization protocol are provided.

use crate::pg_pool::ReconnectingClient as Client;
use chrono::{DateTime, Utc};
use tokio_postgres::{Error, Row};
use uuid::Uuid;

#[derive(Debug, Clone)]
pub struct Registration {
    pub email_hash: String,
    pub account_guid: Uuid,
    pub device_id: String,
    pub platform: Option<String>,
    pub notification_token: Option<String>,
    pub certificate_thumbprint: String,
    pub public_certificate: String,
    pub session_guid: Uuid,
    pub expires_at: DateTime<Utc>,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct RegistrationIds {
    pub account_id: i64,
    pub device_id: i64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
#[repr(i32)]
pub enum SessionStatus {
    Canceled = 1,
    Confirmed = 2,
    Error = 3,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Audit {
    pub created_at: DateTime<Utc>,
    pub modified_at: Option<DateTime<Utc>>,
    pub modified_by: Option<i64>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Account {
    pub id: i64,
    pub guid: Uuid,
    pub email_hash: Option<String>,
    pub device_id: Option<i64>,
    pub audit: Audit,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Device {
    pub id: i64,
    pub device_id: String,
    pub platform: Option<String>,
    pub notification_token: Option<String>,
    pub audit: Audit,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Session {
    pub guid: Uuid,
    pub user_id: i64,
    pub expires_at: DateTime<Utc>,
    pub status: Option<i32>,
    pub signature: Option<String>,
    pub audit: Audit,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Certificate {
    pub thumbprint: String,
    pub user_id: i64,
    pub public_certificate: Option<String>,
    pub private_certificate: Option<String>,
    pub parent_id: Option<String>,
    pub parent_signature: Option<String>,
    pub audit: Audit,
}

pub(crate) fn audit(row: &Row) -> Result<Audit, Error> {
    Ok(Audit {
        created_at: row.try_get("CreationTime")?,
        modified_at: row.try_get("ModifiedTime")?,
        modified_by: row.try_get("ModifiedById")?,
    })
}

pub struct PostgresStore {
    client: Client,
    pool: Option<crate::pg_pool::DbPool>,
}

impl PostgresStore {
    /// Connection/TLS policy belongs to the caller. The owning task must drive its connection.
    pub fn new(client: Client) -> Self {
        Self { client, pool: None }
    }

    pub fn with_pool(mut self, pool: crate::pg_pool::DbPool) -> Self {
        self.pool = Some(pool);
        self
    }

    pub(crate) fn client(&self) -> &Client {
        &self.client
    }

    pub(crate) async fn query<T>(
        &self,
        statement: &T,
        params: &[&(dyn tokio_postgres::types::ToSql + Sync)],
    ) -> Result<Vec<Row>, Error>
    where
        T: ?Sized + crate::pg_pool::TraceableStatement,
    {
        match &self.pool {
            Some(pool) => pool.query(statement, params).await,
            None => self.client.query(statement, params).await,
        }
    }

    pub(crate) async fn query_opt<T>(
        &self,
        statement: &T,
        params: &[&(dyn tokio_postgres::types::ToSql + Sync)],
    ) -> Result<Option<Row>, Error>
    where
        T: ?Sized + crate::pg_pool::TraceableStatement,
    {
        match &self.pool {
            Some(pool) => pool.query_opt(statement, params).await,
            None => self.client.query_opt(statement, params).await,
        }
    }

    pub(crate) async fn query_one<T>(
        &self,
        statement: &T,
        params: &[&(dyn tokio_postgres::types::ToSql + Sync)],
    ) -> Result<Row, Error>
    where
        T: ?Sized + crate::pg_pool::TraceableStatement,
    {
        match &self.pool {
            Some(pool) => pool.query_one(statement, params).await,
            None => self.client.query_one(statement, params).await,
        }
    }

    pub(crate) async fn execute<T>(
        &self,
        statement: &T,
        params: &[&(dyn tokio_postgres::types::ToSql + Sync)],
    ) -> Result<u64, Error>
    where
        T: ?Sized + crate::pg_pool::TraceableStatement,
    {
        match &self.pool {
            Some(pool) => pool.execute(statement, params).await,
            None => self.client.execute(statement, params).await,
        }
    }

    /// Internal storage primitive that atomically inserts account/device/certificate/session rows.
    /// This combined lifecycle is not the legacy AddUser/enrollment workflow or an HTTP operation.
    /// Initial audit actor is anonymous, matching pre-authentication .NET registration.
    /// Supplied certificate text is not parsed or verified here. Callers must establish
    /// enrollment authorization and verify certificate proofs before using this primitive.
    pub async fn register(&mut self, input: &Registration) -> Result<RegistrationIds, Error> {
        let mut client = self.client.write().await;
        let tx = client.transaction().await?;
        // Exactly the same lock namespace as UserRepository and CertificateRepository.
        // DeviceId+NULL Platform is not unique under the existing PostgreSQL index.
        tx.query_one(
            "SELECT pg_advisory_xact_lock(hashtext($1)::bigint)",
            &[&input.device_id],
        )
        .await?;
        let device = tx
            .query_opt(
                r#"SELECT "Id", "Platform" FROM "Devices" WHERE "DeviceId"=$1 ORDER BY "Id" LIMIT 1"#,
                &[&input.device_id],
            )
            .await?;
        let device_id: i64 = match device {
            Some(row) => {
                let id = row.try_get("Id")?;
                let platform: Option<String> = row.try_get("Platform")?;
                if platform
                    .as_deref()
                    .is_none_or(|value| value.trim().is_empty())
                    && input
                        .platform
                        .as_deref()
                        .is_some_and(|value| !value.trim().is_empty())
                {
                    let audit_time = Utc::now();
                    tx.execute(r#"UPDATE "Devices" SET "Platform"=$1,"ModifiedTime"=$3,"ModifiedById"=NULL WHERE "Id"=$2"#, &[&input.platform, &id, &audit_time]).await?;
                }
                // Existing notification credentials are never replaced during another enrollment.
                id
            }
            None => {
                let audit_time = Utc::now();
                tx.query_one(r#"INSERT INTO "Devices" ("DeviceId","Platform","NotificationToken","CreationTime","ModifiedTime","ModifiedById") VALUES ($1,$2,$3,$4,$4,NULL) RETURNING "Id""#,
                &[&input.device_id, &input.platform, &input.notification_token, &audit_time]).await?.try_get(0)?
            }
        };
        let audit_time = Utc::now();
        let account_id: i64 = tx.query_one(r#"INSERT INTO "Users" ("EmailHash","Guid","DeviceId","CreationTime","ModifiedTime","ModifiedById") VALUES ($1,$2,$3,$4,$4,NULL) RETURNING "Id""#,
            &[&input.email_hash, &input.account_guid, &device_id, &audit_time]).await?.try_get(0)?;
        let audit_time = Utc::now();
        tx.execute(r#"INSERT INTO "UserDevices" ("UserId","DeviceId","CreationTime","ModifiedTime","ModifiedById") VALUES ($1,$2,$3,$3,NULL)"#,
            &[&account_id, &device_id, &audit_time]).await?;
        let audit_time = Utc::now();
        tx.execute(r#"INSERT INTO "Certificates" ("Thumbprint","UserId","PublicCert","PrivateCert","ParentCertId","ParentCertSignature","CreationTime","ModifiedTime","ModifiedById") VALUES ($1,$2,$3,NULL,NULL,NULL,$4,$4,NULL)"#,
            &[&input.certificate_thumbprint, &account_id, &input.public_certificate, &audit_time]).await?;
        let audit_time = Utc::now();
        tx.execute(r#"INSERT INTO "Sessions" ("Guid","UserId","ExpirationTime","Status","SignedHashNew","CreationTime","ModifiedTime","ModifiedById") VALUES ($1,$2,$3,NULL,NULL,$4,$4,NULL)"#,
            &[&input.session_guid, &account_id, &input.expires_at, &audit_time]).await?;
        tx.commit().await?;
        Ok(RegistrationIds {
            account_id,
            device_id,
        })
    }

    pub async fn account(&self, guid: Uuid) -> Result<Option<Account>, Error> {
        self.query_opt(r#"SELECT "Id","Guid","EmailHash","DeviceId","CreationTime","ModifiedTime","ModifiedById" FROM "Users" WHERE "Guid"=$1"#, &[&guid]).await?
            .map(|r| Ok(Account { id:r.try_get("Id")?, guid:r.try_get("Guid")?, email_hash:r.try_get("EmailHash")?, device_id:r.try_get("DeviceId")?, audit:audit(&r)? })).transpose()
    }

    /// Read the lowest-ID matching owned device, including the legacy primary-device link.
    /// This deterministic historical-duplicate policy is shared with register and update_notification;
    /// it is not the complete legacy GetAccountDevices collection semantics.
    pub async fn device(&self, owner: Uuid, device_id: &str) -> Result<Option<Device>, Error> {
        self.query_opt(r#"SELECT d.* FROM "Devices" d WHERE d."DeviceId"=$2 AND EXISTS (SELECT 1 FROM "Users" u WHERE u."Guid"=$1 AND (u."DeviceId"=d."Id" OR EXISTS (SELECT 1 FROM "UserDevices" l WHERE l."UserId"=u."Id" AND l."DeviceId"=d."Id"))) ORDER BY d."Id" LIMIT 1"#, &[&owner,&device_id]).await?
            .map(|r| Ok(Device { id:r.try_get("Id")?, device_id:r.try_get("DeviceId")?, platform:r.try_get("Platform")?, notification_token:r.try_get("NotificationToken")?, audit:audit(&r)? })).transpose()
    }

    pub async fn session(&self, guid: Uuid, owner: Uuid) -> Result<Option<Session>, Error> {
        self.query_opt(r#"SELECT s.* FROM "Sessions" s JOIN "Users" u ON u."Id"=s."UserId" WHERE s."Guid"=$1 AND u."Guid"=$2"#, &[&guid,&owner]).await?
            .map(|r| Ok(Session { guid:r.try_get("Guid")?, user_id:r.try_get("UserId")?, expires_at:r.try_get("ExpirationTime")?, status:r.try_get("Status")?, signature:r.try_get("SignedHashNew")?, audit:audit(&r)? })).transpose()
    }

    pub async fn certificate(
        &self,
        owner: Uuid,
        thumbprint: &str,
    ) -> Result<Option<Certificate>, Error> {
        self.query_opt(r#"SELECT c.* FROM "Certificates" c JOIN "Users" u ON u."Id"=c."UserId" WHERE c."Thumbprint"=$1 AND u."Guid"=$2"#, &[&thumbprint,&owner]).await?
            .map(|r| Ok(Certificate { thumbprint:r.try_get("Thumbprint")?, user_id:r.try_get("UserId")?, public_certificate:r.try_get("PublicCert")?, private_certificate:r.try_get("PrivateCert")?, parent_id:r.try_get("ParentCertId")?, parent_signature:r.try_get("ParentCertSignature")?, audit:audit(&r)? })).transpose()
    }

    /// Internal owner-scoped update, not the legacy notification endpoint's create/reassign flow.
    /// Owner identity is caller-supplied; this method authenticates nobody and trusts no claims.
    /// A mismatch changes no rows or audit fields.
    pub async fn update_notification(
        &self,
        owner: Uuid,
        device_id: &str,
        token: Option<&str>,
    ) -> Result<bool, Error> {
        let audit_time = Utc::now();
        let updated = self.execute(r#"WITH target AS (SELECT d."Id",u."Id" AS actor FROM "Devices" d JOIN "Users" u ON u."Guid"=$1 WHERE d."DeviceId"=$2 AND (u."DeviceId"=d."Id" OR EXISTS (SELECT 1 FROM "UserDevices" l WHERE l."UserId"=u."Id" AND l."DeviceId"=d."Id")) ORDER BY d."Id" LIMIT 1) UPDATE "Devices" d SET "NotificationToken"=$3,"ModifiedTime"=$4,"ModifiedById"=target.actor FROM target WHERE d."Id"=target."Id""#, &[&owner,&device_id,&token,&audit_time]).await?;
        Ok(updated == 1)
    }

    /// Persistence only; signature, expiry and state-transition checks belong to the service.
    pub async fn update_session(
        &self,
        owner: Uuid,
        guid: Uuid,
        status: SessionStatus,
        signature: Option<&str>,
    ) -> Result<bool, Error> {
        let status = status as i32;
        let audit_time = Utc::now();
        let updated = self.execute(r#"UPDATE "Sessions" s SET "Status"=$3,"SignedHashNew"=$4,"ModifiedTime"=$5,"ModifiedById"=u."Id" FROM "Users" u WHERE u."Guid"=$1 AND s."Guid"=$2 AND s."UserId"=u."Id""#, &[&owner,&guid,&status,&signature,&audit_time]).await?;
        Ok(updated == 1)
    }
}
