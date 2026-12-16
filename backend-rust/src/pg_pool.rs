//! Small bounded PostgreSQL connection pool preserving the existing client API.
use std::{
    sync::{Arc, Mutex},
    time::Duration,
};
use tokio::sync::{RwLock, RwLockReadGuard, RwLockWriteGuard};
use tokio_postgres::{Config, Row, ToStatement, types::ToSql};

const RECONNECT_TIMEOUT: Duration = Duration::from_secs(5);
use tokio::sync::{OwnedSemaphorePermit, Semaphore};
use tokio_postgres::{Client, Error, NoTls, Statement};

pub trait TraceableStatement: ToStatement {
    fn sql_text(&self) -> Option<&str>;
}

impl TraceableStatement for str {
    fn sql_text(&self) -> Option<&str> {
        Some(self)
    }
}

impl TraceableStatement for String {
    fn sql_text(&self) -> Option<&str> {
        Some(self.as_str())
    }
}

impl TraceableStatement for Statement {
    fn sql_text(&self) -> Option<&str> {
        None
    }
}

pub(crate) fn pool_size() -> usize {
    std::env::var("PASSI_DB_POOL_SIZE")
        .ok()
        .and_then(|value| value.parse::<usize>().ok())
        .filter(|size| (1..=64).contains(size))
        .unwrap_or(10)
}

pub(crate) struct DbPool {
    config: Config,
    clients: Arc<Mutex<Vec<Client>>>,
    permits: Arc<Semaphore>,
}

impl DbPool {
    pub(crate) async fn connect(url: &str, size: usize) -> Result<Self, ConnectError> {
        let config: Config = url.parse()?;
        let size = size.clamp(1, 64);
        let mut clients = Vec::with_capacity(size);
        for _ in 0..size {
            let (client, connection) =
                tokio::time::timeout(RECONNECT_TIMEOUT, config.connect(NoTls)).await??;
            tokio::spawn(async move {
                let _ = connection.await;
            });
            clients.push(client);
        }
        Ok(Self {
            config,
            clients: Arc::new(Mutex::new(clients)),
            permits: Arc::new(Semaphore::new(size)),
        })
    }

    /// Acquire an exclusive connection. The guard returns it to the pool on drop.
    pub(crate) async fn lock(&self) -> DbGuard {
        let permit = crate::observability::trace_span("pg.pool.acquire", async {
            self.permits
                .clone()
                .acquire_owned()
                .await
                .expect("pool semaphore closed")
        })
        .await;
        let client = self
            .clients
            .lock()
            .expect("pool lock")
            .pop()
            .expect("permit without client");
        // Construct the guard before awaiting: cancellation must return both the
        // connection slot and semaphore permit, even while reconnecting.
        let mut guard = DbGuard {
            client: Some(client),
            clients: Arc::clone(&self.clients),
            _permit: permit,
        };
        if guard.is_closed()
            && let Some(client) =
                crate::observability::trace_client_span("pg.reconnect", reconnect(&self.config))
                    .await
        {
            guard.client = Some(client);
        }
        guard
    }

    pub(crate) async fn query_opt<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<Option<Row>, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let client = self.lock().await;
        crate::observability::trace_db_span(
            "pg.query_opt",
            statement.sql_text(),
            client.query_opt(statement, params),
        )
        .await
    }

    pub(crate) async fn query_one<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<Row, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let client = self.lock().await;
        crate::observability::trace_db_span(
            "pg.query_one",
            statement.sql_text(),
            client.query_one(statement, params),
        )
        .await
    }

    pub(crate) async fn execute<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<u64, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let client = self.lock().await;
        crate::observability::trace_db_span(
            "pg.execute",
            statement.sql_text(),
            client.execute(statement, params),
        )
        .await
    }
}

pub(crate) struct DbGuard {
    client: Option<Client>,
    clients: Arc<Mutex<Vec<Client>>>,
    _permit: OwnedSemaphorePermit,
}

impl std::ops::Deref for DbGuard {
    type Target = Client;

    fn deref(&self) -> &Self::Target {
        self.client.as_ref().expect("pooled client")
    }
}

impl std::ops::DerefMut for DbGuard {
    fn deref_mut(&mut self) -> &mut Self::Target {
        self.client.as_mut().expect("pooled client")
    }
}

impl Drop for DbGuard {
    fn drop(&mut self) {
        if let Some(client) = self.client.take() {
            self.clients.lock().expect("pool lock").push(client);
        }
    }
}

// A reconnect is only attempted before a NEW operation on a known-closed
// connection. Never replay a query or transaction with an ambiguous outcome.
async fn reconnect(config: &Config) -> Option<Client> {
    let (client, connection) = tokio::time::timeout(RECONNECT_TIMEOUT, config.connect(NoTls))
        .await
        .ok()?
        .ok()?;
    tokio::spawn(async move {
        let _ = connection.await;
    });
    Some(client)
}

/// Shared PostgreSQL client retaining concurrent reads and the connection settings
/// needed to recover after disconnect. SQL is never automatically retried.
pub struct ReconnectingClient {
    client: RwLock<Client>,
    config: Config,
}

type ConnectError = Box<dyn std::error::Error + Send + Sync>;

pub async fn connect(
    url: &str,
    _: NoTls,
) -> Result<
    (
        ReconnectingClient,
        tokio_postgres::Connection<tokio_postgres::Socket, tokio_postgres::tls::NoTlsStream>,
    ),
    ConnectError,
> {
    connect_config(&url.parse()?).await
}

pub async fn connect_config(
    config: &Config,
) -> Result<
    (
        ReconnectingClient,
        tokio_postgres::Connection<tokio_postgres::Socket, tokio_postgres::tls::NoTlsStream>,
    ),
    ConnectError,
> {
    let (client, connection) =
        tokio::time::timeout(RECONNECT_TIMEOUT, config.connect(NoTls)).await??;
    Ok((
        ReconnectingClient {
            client: RwLock::new(client),
            config: config.clone(),
        },
        connection,
    ))
}

impl ReconnectingClient {
    pub(crate) async fn read(&self) -> RwLockReadGuard<'_, Client> {
        let client = self.client.read().await;
        if !client.is_closed() {
            return client;
        }
        drop(client);
        let client = self.write().await;
        RwLockWriteGuard::downgrade(client)
    }

    pub(crate) async fn write(&self) -> RwLockWriteGuard<'_, Client> {
        let mut client = self.client.write().await;
        if client.is_closed()
            && let Some(replacement) = reconnect(&self.config).await
        {
            *client = replacement;
        }
        // On failed/timed-out reconnect, the original closed client returns its
        // normal driver error. A later operation can try to reconnect again.
        client
    }

    pub async fn query<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<Vec<Row>, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let client = self.read().await;
        crate::observability::trace_db_span(
            "pg.query",
            statement.sql_text(),
            client.query(statement, params),
        )
        .await
    }
    pub async fn query_opt<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<Option<Row>, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let client = self.read().await;
        crate::observability::trace_db_span(
            "pg.query_opt",
            statement.sql_text(),
            client.query_opt(statement, params),
        )
        .await
    }
    pub async fn query_one<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<Row, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let client = self.read().await;
        crate::observability::trace_db_span(
            "pg.query_one",
            statement.sql_text(),
            client.query_one(statement, params),
        )
        .await
    }
    pub async fn execute<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<u64, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let client = self.read().await;
        crate::observability::trace_db_span(
            "pg.execute",
            statement.sql_text(),
            client.execute(statement, params),
        )
        .await
    }
}
