//! Explicit isolated transport fault tests. They sever only sockets opened by this
//! test proxy; no server/container termination or existing-data deletion occurs.
use crate::pg_pool::{DbPool, connect};
use crate::redis_store::RedisStore;
use std::{
    sync::{
        Arc,
        atomic::{AtomicBool, Ordering},
    },
    time::Duration,
};
use tokio::{
    io::{AsyncReadExt, AsyncWriteExt},
    net::{TcpListener, TcpStream},
    sync::watch,
};

struct FaultProxy {
    port: u16,
    reset: watch::Sender<u64>,
    frozen: Arc<AtomicBool>,
    drop_response: Arc<AtomicBool>,
    task: tokio::task::JoinHandle<()>,
}
impl Drop for FaultProxy {
    fn drop(&mut self) {
        self.task.abort();
    }
}
impl FaultProxy {
    async fn start(upstream: u16) -> Self {
        let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
        let port = listener.local_addr().unwrap().port();
        let (reset, _) = watch::channel(0);
        let frozen = Arc::new(AtomicBool::new(false));
        let drop_response = Arc::new(AtomicBool::new(false));
        let epoch = reset.clone();
        let freeze = frozen.clone();
        let discard = drop_response.clone();
        let task = tokio::spawn(async move {
            loop {
                let (client, _) = listener.accept().await.unwrap();
                let mut changed = epoch.subscribe();
                let is_frozen = freeze.load(Ordering::SeqCst);
                let discard = discard.clone();
                tokio::spawn(async move {
                    tokio::select! {
                        _ = changed.changed() => {},
                        _ = async {
                            if is_frozen { std::future::pending::<()>().await; }
                            let upstream = TcpStream::connect(("127.0.0.1", upstream)).await.unwrap();
                            let (mut client_read, mut client_write) = client.into_split();
                            let (mut server_read, mut server_write) = upstream.into_split();
                            tokio::select! {
                                _ = tokio::io::copy(&mut client_read, &mut server_write) => {},
                                _ = async {
                                    let mut buf = [0; 8192];
                                    while let Ok(count) = server_read.read(&mut buf).await {
                                        if count == 0 || discard.swap(false, Ordering::SeqCst) { break; }
                                        if client_write.write_all(&buf[..count]).await.is_err() { break; }
                                    }
                                } => {},
                            }
                        } => {},
                    }
                });
            }
        });
        Self {
            port,
            reset,
            frozen,
            drop_response,
            task,
        }
    }
    fn disconnect(&self) {
        self.reset.send_modify(|epoch| *epoch += 1);
    }
}

fn settings() -> (String, u16, u16) {
    assert_eq!(
        std::env::var("PASSI_RECOVERY_TEST_AUTHORIZATION").as_deref(),
        Ok("isolated-test-owned-only")
    );
    let pg = std::env::var("PASSI_RECOVERY_POSTGRES_URL").expect("isolated PG URL");
    let url = url::Url::parse(&pg).unwrap();
    assert_eq!(url.scheme(), "postgresql");
    assert_eq!(url.host_str(), Some("127.0.0.1"));
    assert!(url.path().starts_with("/passi_contract_recovery_"));
    assert!(url.query().is_none() && url.fragment().is_none());
    let pg_port = url.port().unwrap();
    assert_ne!(pg_port, 5432);
    let redis_port: u16 = std::env::var("PASSI_RECOVERY_REDIS_PORT")
        .unwrap()
        .parse()
        .unwrap();
    assert_ne!(redis_port, 6379);
    assert_ne!(redis_port, 0);
    (pg, pg_port, redis_port)
}
fn via(pg: &str, port: u16) -> String {
    let mut url = url::Url::parse(pg).unwrap();
    url.set_port(Some(port)).unwrap();
    url.to_string()
}

#[tokio::test]
#[ignore = "requires explicitly authorized isolated PostgreSQL/Redis; creates only uniquely named test objects"]
async fn postgres_pool_recovers_after_disconnect_timeout_and_cancelled_acquire() {
    let (pg, port, _) = settings();
    let proxy = FaultProxy::start(port).await;
    let pool = DbPool::connect(&via(&pg, proxy.port), 1).await.unwrap();
    let client = pool.lock().await;
    assert_eq!(
        client
            .query_one("SELECT 1::int", &[])
            .await
            .unwrap()
            .get::<_, i32>(0),
        1
    );
    proxy.disconnect();
    tokio::time::timeout(Duration::from_secs(2), async {
        while !client.is_closed() {
            tokio::time::sleep(Duration::from_millis(10)).await;
        }
    })
    .await
    .unwrap();
    drop(client);

    proxy.frozen.store(true, Ordering::SeqCst);
    assert!(
        tokio::time::timeout(Duration::from_millis(100), pool.lock())
            .await
            .is_err()
    );
    // Cancellation must not lose the single slot or its permit.
    let started = tokio::time::Instant::now();
    let failed = tokio::time::timeout(Duration::from_secs(7), pool.lock())
        .await
        .unwrap();
    assert!(failed.is_closed());
    assert!(started.elapsed() < Duration::from_secs(7));
    assert!(failed.query_one("SELECT 1", &[]).await.is_err());
    drop(failed);
    proxy.frozen.store(false, Ordering::SeqCst);
    proxy.disconnect();
    let recovered = tokio::time::timeout(Duration::from_secs(2), pool.lock())
        .await
        .unwrap();
    assert_eq!(
        recovered
            .query_one("SELECT 2::int", &[])
            .await
            .unwrap()
            .get::<_, i32>(0),
        2
    );
}

#[tokio::test]
#[ignore = "requires explicitly authorized isolated PostgreSQL/Redis; creates only uniquely named test objects"]
async fn postgres_shared_client_recovers_without_replaying_ambiguous_operation() {
    let (pg, port, _) = settings();
    let proxy = FaultProxy::start(port).await;
    let (client, driver) = connect(&via(&pg, proxy.port), tokio_postgres::NoTls)
        .await
        .unwrap();
    tokio::spawn(async move {
        let _ = driver.await;
    });
    let client = Arc::new(client);
    let (observer, driver) = tokio_postgres::connect(&pg, tokio_postgres::NoTls)
        .await
        .unwrap();
    tokio::spawn(async move {
        let _ = driver.await;
    });
    let sequence = format!("recovery_{}", uuid::Uuid::new_v4().simple());
    observer
        .batch_execute(&format!("CREATE SEQUENCE {sequence}"))
        .await
        .unwrap();
    let pending = client.clone();
    let sql = format!("SELECT nextval('{sequence}'), pg_sleep(20)");
    let operation = tokio::spawn(async move { pending.query_one(&sql, &[]).await });
    tokio::time::timeout(Duration::from_secs(3), async {
        loop {
            let called: bool = observer
                .query_one(&format!("SELECT is_called FROM {sequence}"), &[])
                .await
                .unwrap()
                .get(0);
            if called {
                break;
            }
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
    })
    .await
    .unwrap();
    proxy.disconnect();
    assert!(
        tokio::time::timeout(Duration::from_secs(2), operation)
            .await
            .unwrap()
            .unwrap()
            .is_err()
    );
    let mut checks = Vec::new();
    for _ in 0..16 {
        let client = client.clone();
        checks.push(tokio::spawn(async move {
            client
                .query_one("SELECT 7::int", &[])
                .await
                .unwrap()
                .get::<_, i32>(0)
        }));
    }
    for check in checks {
        assert_eq!(check.await.unwrap(), 7);
    }
    assert_eq!(
        observer
            .query_one(&format!("SELECT last_value FROM {sequence}"), &[])
            .await
            .unwrap()
            .get::<_, i64>(0),
        1
    );
}

#[tokio::test]
#[ignore = "requires explicitly authorized isolated PostgreSQL/Redis; creates only uniquely named test objects"]
async fn redis_recovers_without_replaying_ambiguous_atomic_consume() {
    let (_, _, port) = settings();
    let proxy = FaultProxy::start(port).await;
    let store = RedisStore::connect(&format!("redis://127.0.0.1:{}/0", proxy.port))
        .await
        .unwrap();
    let key = format!("recovery:{}", uuid::Uuid::new_v4());
    store
        .put(&key, &"first", Duration::from_secs(120))
        .await
        .unwrap();
    proxy.drop_response.store(true, Ordering::SeqCst);
    assert!(
        store.consume::<String>(&key).await.is_err(),
        "an uncertain consume must be returned, never replayed"
    );
    let observer = RedisStore::connect(&format!("redis://127.0.0.1:{port}/0"))
        .await
        .unwrap();
    assert_eq!(
        observer.get::<String>(&key).await.unwrap(),
        None,
        "the original transaction really consumed the key"
    );
    observer
        .put(&key, &"second", Duration::from_secs(120))
        .await
        .unwrap();
    tokio::time::timeout(Duration::from_secs(3), async {
        loop {
            if store.get::<String>(&key).await.is_ok() {
                break;
            }
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
    })
    .await
    .unwrap();
    assert_eq!(
        store.get::<String>(&key).await.unwrap(),
        Some("second".to_owned())
    );
    assert_eq!(
        store.consume::<String>(&key).await.unwrap(),
        Some("second".to_owned())
    );
    assert_eq!(store.consume::<String>(&key).await.unwrap(), None);
    // A failed reconnect must not permanently poison the manager. The proxy
    // accepts TCP but never answers the Redis handshake, exercising its bound.
    proxy.frozen.store(true, Ordering::SeqCst);
    proxy.disconnect();
    assert!(
        tokio::time::timeout(Duration::from_secs(7), store.get::<String>(&key))
            .await
            .unwrap()
            .is_err()
    );
    assert!(
        tokio::time::timeout(Duration::from_secs(7), store.get::<String>(&key))
            .await
            .unwrap()
            .is_err()
    );
    proxy.frozen.store(false, Ordering::SeqCst);
    proxy.disconnect();
    tokio::time::timeout(Duration::from_secs(7), async {
        loop {
            if store.get::<String>(&key).await.is_ok() {
                break;
            }
            tokio::time::sleep(Duration::from_millis(20)).await;
        }
    })
    .await
    .unwrap();
}
