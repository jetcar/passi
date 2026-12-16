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
    connection: redis::aio::ConnectionManager,
}

impl RedisStore {
    pub async fn connect(url: &str) -> Result<Self, StoreError> {
        let client = redis::Client::open(url)?;
        // ConnectionManager returns the failed command unchanged and reconnects
        // for subsequent calls; it never replays an ambiguous consume/write.
        // https://docs.rs/redis/1.8.3/redis/aio/struct.ConnectionManager.html
        let config = redis::aio::ConnectionManagerConfig::new()
            .set_number_of_retries(0)
            .set_connection_timeout(Some(Duration::from_secs(5)))
            .set_response_timeout(Some(Duration::from_secs(5)));
        let connection = client.get_connection_manager_with_config(config).await?;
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
        crate::observability::trace_client_span("redis.set", async {
            redis::cmd("SET")
                .arg(key)
                .arg(raw)
                .arg("PX")
                .arg(milliseconds)
                .query_async::<()>(&mut self.connection.clone())
                .await
        })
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
        Ok(crate::observability::trace_client_span("redis.get", async {
            redis::cmd("GET")
                .arg(key)
                .query_async(&mut self.connection.clone())
                .await
        })
        .await?)
    }

    /// Atomic fixed-window admission matching the production .NET Redis limiter.
    pub async fn try_acquire_fixed_window(
        &self,
        key: &str,
        permit_limit: u32,
        window: Duration,
    ) -> Result<(bool, Duration), StoreError> {
        const SCRIPT: &str = r#"
local current = redis.call('INCR', KEYS[1])
local ttl = redis.call('PTTL', KEYS[1])
if current == 1 or ttl < 0 then
    redis.call('PEXPIRE', KEYS[1], ARGV[1])
    ttl = tonumber(ARGV[1])
end
return { current, ttl }"#;
        let milliseconds =
            i64::try_from(window.as_millis()).map_err(|_| StoreError::InvalidExpiry)?;
        if milliseconds == 0 || permit_limit == 0 {
            return Err(StoreError::InvalidExpiry);
        }
        let (current, ttl): (i64, i64) =
            crate::observability::trace_client_span("redis.rate_limit", async {
                redis::Script::new(SCRIPT)
                    .key(key)
                    .arg(milliseconds)
                    .invoke_async(&mut self.connection.clone())
                    .await
            })
            .await?;
        let acquired = current <= i64::from(permit_limit);
        Ok((
            acquired,
            if acquired {
                Duration::ZERO
            } else {
                Duration::from_millis(u64::try_from(ttl.max(1)).unwrap_or(1))
            },
        ))
    }

    /// Atomic capacity-bound insert matching the production .NET dynamic-client index.
    pub async fn try_add_bounded<T: Serialize>(
        &self,
        bucket: &str,
        key: &str,
        value: &T,
        capacity: u32,
        lifetime: Duration,
    ) -> Result<bool, StoreError> {
        const SCRIPT: &str = r#"
local time = redis.call('TIME')
local now = tonumber(time[1]) * 1000 + math.floor(tonumber(time[2]) / 1000)
redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', now)
if redis.call('ZCARD', KEYS[1]) >= tonumber(ARGV[1]) then return 0 end
if not redis.call('SET', KEYS[2], ARGV[3], 'PX', ARGV[2], 'NX') then return 0 end
redis.call('ZADD', KEYS[1], now + tonumber(ARGV[2]), KEYS[2])
local last = redis.call('ZREVRANGE', KEYS[1], 0, 0, 'WITHSCORES')
redis.call('PEXPIREAT', KEYS[1], last[2])
return 1"#;
        let milliseconds =
            i64::try_from(lifetime.as_millis()).map_err(|_| StoreError::InvalidExpiry)?;
        if milliseconds == 0 || capacity == 0 {
            return Err(StoreError::InvalidExpiry);
        }
        let raw = redis_codec::encode(value)?;
        let added: i64 = crate::observability::trace_client_span("redis.add_bounded", async {
            redis::Script::new(SCRIPT)
                .key(bucket)
                .key(key)
                .arg(capacity)
                .arg(milliseconds)
                .arg(raw)
                .invoke_async(&mut self.connection.clone())
                .await
        })
        .await?;
        Ok(added == 1)
    }

    pub async fn consume<T: DeserializeOwned>(&self, key: &str) -> Result<Option<T>, StoreError> {
        // Same MULTI/EXEC GET+DEL transaction as RedisService.GetAndDelete. Do not
        // split the commands or retry after an uncertain network result: codes are single use.
        // https://docs.rs/redis/1.8.3/redis/struct.Pipeline.html#method.atomic
        let (raw,): (Option<String>,) =
            crate::observability::trace_client_span("redis.consume", async {
                redis::pipe()
                    .atomic()
                    .cmd("GET")
                    .arg(key)
                    .cmd("DEL")
                    .arg(key)
                    .ignore()
                    .query_async(&mut self.connection.clone())
                    .await
            })
            .await?;
        raw.as_deref()
            .map(redis_codec::decode)
            .transpose()
            .map_err(Into::into)
    }
}
