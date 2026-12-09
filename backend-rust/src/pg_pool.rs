//! Small bounded PostgreSQL connection pool preserving the existing client API.
use std::sync::{Arc, Mutex};
use tokio::sync::{OwnedSemaphorePermit, Semaphore};
use tokio_postgres::{Client, Error, NoTls};

pub(crate) fn pool_size() -> usize {
    std::env::var("PASSI_DB_POOL_SIZE")
        .ok()
        .and_then(|value| value.parse::<usize>().ok())
        .filter(|size| (1..=64).contains(size))
        .unwrap_or(10)
}

pub(crate) struct DbPool {
    clients: Arc<Mutex<Vec<Client>>>,
    permits: Arc<Semaphore>,
}

impl DbPool {
    pub(crate) async fn connect(url: &str, size: usize) -> Result<Self, Error> {
        let size = size.clamp(1, 64);
        let mut clients = Vec::with_capacity(size);
        for _ in 0..size {
            let (client, connection) = tokio_postgres::connect(url, NoTls).await?;
            tokio::spawn(async move {
                let _ = connection.await;
            });
            clients.push(client);
        }
        Ok(Self {
            clients: Arc::new(Mutex::new(clients)),
            permits: Arc::new(Semaphore::new(size)),
        })
    }

    /// Acquire an exclusive connection. The guard returns it to the pool on drop.
    pub(crate) async fn lock(&self) -> DbGuard {
        let permit = self
            .permits
            .clone()
            .acquire_owned()
            .await
            .expect("pool semaphore closed");
        let client = self
            .clients
            .lock()
            .expect("pool lock")
            .pop()
            .expect("permit without client");
        DbGuard {
            client: Some(client),
            clients: Arc::clone(&self.clients),
            _permit: permit,
        }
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
