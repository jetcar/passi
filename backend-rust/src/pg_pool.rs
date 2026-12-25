//! Small bounded PostgreSQL connection pool preserving the existing client API.
use std::{
    collections::HashMap,
    sync::{Arc, Mutex},
    time::Duration,
};
use tokio::sync::{OwnedSemaphorePermit, RwLock, RwLockReadGuard, RwLockWriteGuard, Semaphore};
use tokio_postgres::{Client, Config, Error, NoTls, Row, Statement, ToStatement, types::ToSql};

const RECONNECT_TIMEOUT: Duration = Duration::from_secs(5);
const MAX_CACHED_STATEMENTS: usize = 256;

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

type StatementCache = Mutex<HashMap<String, Statement>>;

async fn prepare_cached(
    client: &Client,
    cache: &StatementCache,
    sql: &str,
) -> Result<Statement, Error> {
    if let Some(stmt) = cache.lock().expect("statement cache").get(sql).cloned() {
        return Ok(stmt);
    }
    let stmt = client.prepare(sql).await?;
    let mut map = cache.lock().expect("statement cache");
    if map.len() >= MAX_CACHED_STATEMENTS {
        map.clear();
    }
    map.insert(sql.to_owned(), stmt.clone());
    Ok(stmt)
}

fn evict_if_plan_stale(cache: &StatementCache, sql: &str, err: &Error) {
    if err.code() == Some(&tokio_postgres::error::SqlState::FEATURE_NOT_SUPPORTED) {
        cache.lock().expect("statement cache").remove(sql);
    }
}

async fn cached_query<T>(
    client: &Client,
    cache: &StatementCache,
    statement: &T,
    params: &[&(dyn ToSql + Sync)],
) -> Result<Vec<Row>, Error>
where
    T: ?Sized + TraceableStatement,
{
    let sql_opt = statement.sql_text();
    crate::observability::trace_db_span("pg.query", sql_opt, async {
        if let Some(sql) = sql_opt {
            let stmt = prepare_cached(client, cache, sql).await?;
            let res = client.query(&stmt, params).await;
            if let Err(ref err) = res {
                evict_if_plan_stale(cache, sql, err);
            }
            res
        } else {
            client.query(statement, params).await
        }
    })
    .await
}

async fn cached_query_opt<T>(
    client: &Client,
    cache: &StatementCache,
    statement: &T,
    params: &[&(dyn ToSql + Sync)],
) -> Result<Option<Row>, Error>
where
    T: ?Sized + TraceableStatement,
{
    let sql_opt = statement.sql_text();
    crate::observability::trace_db_span("pg.query_opt", sql_opt, async {
        if let Some(sql) = sql_opt {
            let stmt = prepare_cached(client, cache, sql).await?;
            let res = client.query_opt(&stmt, params).await;
            if let Err(ref err) = res {
                evict_if_plan_stale(cache, sql, err);
            }
            res
        } else {
            client.query_opt(statement, params).await
        }
    })
    .await
}

async fn cached_query_one<T>(
    client: &Client,
    cache: &StatementCache,
    statement: &T,
    params: &[&(dyn ToSql + Sync)],
) -> Result<Row, Error>
where
    T: ?Sized + TraceableStatement,
{
    let sql_opt = statement.sql_text();
    crate::observability::trace_db_span("pg.query_one", sql_opt, async {
        if let Some(sql) = sql_opt {
            let stmt = prepare_cached(client, cache, sql).await?;
            let res = client.query_one(&stmt, params).await;
            if let Err(ref err) = res {
                evict_if_plan_stale(cache, sql, err);
            }
            res
        } else {
            client.query_one(statement, params).await
        }
    })
    .await
}

async fn cached_execute<T>(
    client: &Client,
    cache: &StatementCache,
    statement: &T,
    params: &[&(dyn ToSql + Sync)],
) -> Result<u64, Error>
where
    T: ?Sized + TraceableStatement,
{
    let sql_opt = statement.sql_text();
    crate::observability::trace_db_span("pg.execute", sql_opt, async {
        if let Some(sql) = sql_opt {
            let stmt = prepare_cached(client, cache, sql).await?;
            let res = client.execute(&stmt, params).await;
            if let Err(ref err) = res {
                evict_if_plan_stale(cache, sql, err);
            }
            res
        } else {
            client.execute(statement, params).await
        }
    })
    .await
}

pub fn pool_size() -> usize {
    std::env::var("PASSI_DB_POOL_SIZE")
        .ok()
        .and_then(|value| value.parse::<usize>().ok())
        .filter(|size| (1..=64).contains(size))
        .unwrap_or(10)
}

pub(crate) struct PooledClient {
    client: Client,
    statements: StatementCache,
}

impl PooledClient {
    fn new(client: Client) -> Self {
        Self {
            client,
            statements: Mutex::new(HashMap::new()),
        }
    }
}

pub struct DbPool {
    config: Config,
    clients: Arc<Mutex<Vec<PooledClient>>>,
    permits: Arc<Semaphore>,
}

impl DbPool {
    pub async fn connect(url: &str, size: usize) -> Result<Self, ConnectError> {
        let config: Config = url.parse()?;
        let size = size.clamp(1, 64);
        let mut clients = Vec::with_capacity(size);
        for _ in 0..size {
            let (client, connection) =
                tokio::time::timeout(RECONNECT_TIMEOUT, config.connect(NoTls)).await??;
            tokio::spawn(async move {
                let _ = connection.await;
            });
            clients.push(PooledClient::new(client));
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
        let entry = self
            .clients
            .lock()
            .expect("pool lock")
            .pop()
            .expect("permit without client");
        // Construct the guard before awaiting: cancellation must return both the
        // connection slot and semaphore permit, even while reconnecting.
        let mut guard = DbGuard {
            entry: Some(entry),
            clients: Arc::clone(&self.clients),
            _permit: permit,
        };
        if guard.is_closed()
            && let Some(client) =
                crate::observability::trace_client_span("pg.reconnect", reconnect(&self.config))
                    .await
        {
            guard.entry = Some(PooledClient::new(client));
        }
        guard
    }

    pub(crate) async fn query<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<Vec<Row>, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let guard = self.lock().await;
        guard.query(statement, params).await
    }

    pub(crate) async fn query_opt<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<Option<Row>, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let guard = self.lock().await;
        guard.query_opt(statement, params).await
    }

    pub(crate) async fn query_one<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<Row, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let guard = self.lock().await;
        guard.query_one(statement, params).await
    }

    pub(crate) async fn execute<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<u64, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let guard = self.lock().await;
        guard.execute(statement, params).await
    }
}

pub(crate) struct DbGuard {
    entry: Option<PooledClient>,
    clients: Arc<Mutex<Vec<PooledClient>>>,
    _permit: OwnedSemaphorePermit,
}

impl DbGuard {
    pub(crate) async fn query<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<Vec<Row>, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let entry = self.entry.as_ref().expect("pooled client");
        cached_query(&entry.client, &entry.statements, statement, params).await
    }

    pub(crate) async fn query_opt<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<Option<Row>, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let entry = self.entry.as_ref().expect("pooled client");
        cached_query_opt(&entry.client, &entry.statements, statement, params).await
    }

    pub(crate) async fn query_one<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<Row, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let entry = self.entry.as_ref().expect("pooled client");
        cached_query_one(&entry.client, &entry.statements, statement, params).await
    }

    pub(crate) async fn execute<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<u64, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let entry = self.entry.as_ref().expect("pooled client");
        cached_execute(&entry.client, &entry.statements, statement, params).await
    }
}

impl std::ops::Deref for DbGuard {
    type Target = Client;

    fn deref(&self) -> &Self::Target {
        &self.entry.as_ref().expect("pooled client").client
    }
}

impl std::ops::DerefMut for DbGuard {
    fn deref_mut(&mut self) -> &mut Self::Target {
        &mut self.entry.as_mut().expect("pooled client").client
    }
}

impl Drop for DbGuard {
    fn drop(&mut self) {
        if let Some(entry) = self.entry.take() {
            self.clients.lock().expect("pool lock").push(entry);
        }
    }
}

/// Bounded lazy connection pool for isolated request transactions.
/// Eliminates per-request TCP + SCRAM-SHA-256 handshakes while keeping
/// synchronous `SessionHttpState::with_postgres_transactions` construction.
pub(crate) struct LazyDbPool {
    config: Config,
    clients: Arc<Mutex<Vec<PooledClient>>>,
    permits: Arc<Semaphore>,
}

impl LazyDbPool {
    pub(crate) fn new(config: Config, size: usize) -> Self {
        let size = size.clamp(1, 64);
        Self {
            config,
            clients: Arc::new(Mutex::new(Vec::with_capacity(size))),
            permits: Arc::new(Semaphore::new(size)),
        }
    }

    pub(crate) async fn acquire(&self) -> Result<LazyDbGuard, Error> {
        let permit = crate::observability::trace_span("pg.tx_pool.acquire", async {
            self.permits
                .clone()
                .acquire_owned()
                .await
                .expect("tx pool semaphore closed")
        })
        .await;
        let existing = self.clients.lock().expect("tx pool lock").pop();
        if let Some(entry) = existing
            && !entry.client.is_closed()
        {
            return Ok(LazyDbGuard {
                entry: Some(entry),
                clients: Arc::clone(&self.clients),
                _permit: permit,
            });
        }
        let (client, connection) = crate::observability::trace_client_span(
            "pg.tx_pool.connect",
            self.config.connect(NoTls),
        )
        .await?;
        tokio::spawn(async move {
            let _ = connection.await;
        });
        Ok(LazyDbGuard {
            entry: Some(PooledClient::new(client)),
            clients: Arc::clone(&self.clients),
            _permit: permit,
        })
    }
}

pub(crate) struct LazyDbGuard {
    entry: Option<PooledClient>,
    clients: Arc<Mutex<Vec<PooledClient>>>,
    _permit: OwnedSemaphorePermit,
}

impl LazyDbGuard {
    pub(crate) async fn query<T>(
        &self,
        statement: &T,
        params: &[&(dyn ToSql + Sync)],
    ) -> Result<Vec<Row>, Error>
    where
        T: ?Sized + TraceableStatement,
    {
        let entry = self.entry.as_ref().expect("tx pooled client");
        cached_query(&entry.client, &entry.statements, statement, params).await
    }
}

impl std::ops::Deref for LazyDbGuard {
    type Target = Client;

    fn deref(&self) -> &Self::Target {
        &self.entry.as_ref().expect("tx pooled client").client
    }
}

impl std::ops::DerefMut for LazyDbGuard {
    fn deref_mut(&mut self) -> &mut Self::Target {
        &mut self.entry.as_mut().expect("tx pooled client").client
    }
}

impl Drop for LazyDbGuard {
    fn drop(&mut self) {
        if let Some(entry) = self.entry.take()
            && !entry.client.is_closed()
        {
            self.clients.lock().expect("tx pool lock").push(entry);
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
    statements: StatementCache,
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
            statements: Mutex::new(HashMap::new()),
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
            self.statements.lock().expect("statement cache").clear();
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
        cached_query(&client, &self.statements, statement, params).await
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
        cached_query_opt(&client, &self.statements, statement, params).await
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
        cached_query_one(&client, &self.statements, statement, params).await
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
        cached_execute(&client, &self.statements, statement, params).await
    }
}
