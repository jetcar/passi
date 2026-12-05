//! Redis transport preserving the existing .NET wire format and atomic consume.

use crate::redis_codec;
use serde::{Serialize, de::DeserializeOwned};
use std::{fmt, time::Duration};

#[derive(Debug)]
pub enum StoreError {
    Redis(redis::RedisError),
    Encoding(serde_json::Error),
    InvalidExpiry,
}

impl fmt::Display for StoreError {
    fn fmt(&self, f: &mut fmt::Formatter<'_>) -> fmt::Result {
        // Avoid including keys, raw payloads or credentials in an application log.
        f.write_str(match self {
            Self::Redis(_) => "Redis operation failed",
            Self::Encoding(_) => "Invalid Redis payload",
            Self::InvalidExpiry => "Redis expiry must be a positive number of milliseconds",
        })
    }
}

impl std::error::Error for StoreError {}

impl From<redis::RedisError> for StoreError {
    fn from(error: redis::RedisError) -> Self {
        Self::Redis(error)
    }
}

impl From<serde_json::Error> for StoreError {
    fn from(error: serde_json::Error) -> Self {
        Self::Encoding(error)
    }
}

#[derive(Clone)]
pub struct RedisStore {
    connection: redis::aio::MultiplexedConnection,
}

impl RedisStore {
    pub async fn connect(url: &str) -> Result<Self, StoreError> {
        let client = redis::Client::open(url)?;
        let connection = client.get_multiplexed_async_connection().await?;
        Ok(Self { connection })
    }

    /// `key` must already contain the complete legacy type and application prefix.
    pub async fn put<T: Serialize>(
        &self,
        key: &str,
        value: &T,
        ttl: Duration,
    ) -> Result<(), StoreError> {
        let milliseconds = i64::try_from(ttl.as_millis()).map_err(|_| StoreError::InvalidExpiry)?;
        if milliseconds == 0 {
            return Err(StoreError::InvalidExpiry);
        }
        let raw = redis_codec::encode(value)?;
        redis::cmd("SET")
            .arg(key)
            .arg(raw)
            .arg("PX")
            .arg(milliseconds)
            .query_async::<()>(&mut self.connection.clone())
            .await?;
        Ok(())
    }

    pub async fn get<T: DeserializeOwned>(&self, key: &str) -> Result<Option<T>, StoreError> {
        let raw = self.get_raw(key).await?;
        raw.as_deref()
            .map(redis_codec::decode)
            .transpose()
            .map_err(Into::into)
    }

    pub(crate) async fn get_raw(&self, key: &str) -> Result<Option<String>, StoreError> {
        Ok(redis::cmd("GET")
            .arg(key)
            .query_async(&mut self.connection.clone())
            .await?)
    }

    pub async fn consume<T: DeserializeOwned>(&self, key: &str) -> Result<Option<T>, StoreError> {
        // Same MULTI/EXEC GET+DEL transaction as RedisService.GetAndDelete. Do not
        // split the commands or retry after an uncertain network result: codes are single use.
        // https://docs.rs/redis/1.8.3/redis/struct.Pipeline.html#method.atomic
        let (raw,): (Option<String>,) = redis::pipe()
            .atomic()
            .cmd("GET")
            .arg(key)
            .cmd("DEL")
            .arg(key)
            .ignore()
            .query_async(&mut self.connection.clone())
            .await?;
        raw.as_deref()
            .map(redis_codec::decode)
            .transpose()
            .map_err(Into::into)
    }
}
