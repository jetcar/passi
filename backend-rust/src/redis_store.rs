//! Redis transport preserving the existing .NET wire format and atomic consume.

use crate::redis_codec;
use serde::{Serialize, de::DeserializeOwned};
use std::{
    fmt,
    sync::{
        Arc, OnceLock,
        atomic::{AtomicUsize, Ordering},
    },
    time::Duration,
};
use uuid::Uuid;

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

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub(crate) enum StartAdmission {
    Allowed,
    RateLimited(Duration),
    UnknownUserCached,
}

pub fn redis_pool_size() -> usize {
    std::env::var("PASSI_REDIS_POOL_SIZE")
        .ok()
        .and_then(|value| value.parse::<usize>().ok())
        .filter(|size| (1..=32).contains(size))
        .unwrap_or(8)
}

fn fixed_window_script() -> &'static redis::Script {
    static SCRIPT: OnceLock<redis::Script> = OnceLock::new();
    SCRIPT.get_or_init(|| {
        redis::Script::new(
            r#"
local current = redis.call('INCR', KEYS[1])
local ttl = redis.call('PTTL', KEYS[1])
if current == 1 or ttl < 0 then
    redis.call('PEXPIRE', KEYS[1], ARGV[1])
    ttl = tonumber(ARGV[1])
end
return { current, ttl }"#,
        )
    })
}

fn bounded_add_script() -> &'static redis::Script {
    static SCRIPT: OnceLock<redis::Script> = OnceLock::new();
    SCRIPT.get_or_init(|| {
        redis::Script::new(
            r#"
local time = redis.call('TIME')
local now = tonumber(time[1]) * 1000 + math.floor(tonumber(time[2]) / 1000)
redis.call('ZREMRANGEBYSCORE', KEYS[1], '-inf', now)
if redis.call('ZCARD', KEYS[1]) >= tonumber(ARGV[1]) then return 0 end
if not redis.call('SET', KEYS[2], ARGV[3], 'PX', ARGV[2], 'NX') then return 0 end
redis.call('ZADD', KEYS[1], now + tonumber(ARGV[2]), KEYS[2])
local last = redis.call('ZREVRANGE', KEYS[1], 0, 0, 'WITHSCORES')
redis.call('PEXPIREAT', KEYS[1], last[2])
return 1"#,
        )
    })
}

fn start_admission_script() -> &'static redis::Script {
    static SCRIPT: OnceLock<redis::Script> = OnceLock::new();
    SCRIPT.get_or_init(|| {
        redis::Script::new(
            r#"
local function acquire(key, limit, window_ms)
    if limit <= 0 then return 0 end
    local cur = redis.call('INCR', key)
    local ttl = redis.call('PTTL', key)
    if cur == 1 or ttl < 0 then
        redis.call('PEXPIRE', key, window_ms)
        ttl = window_ms
    end
    if cur > limit then
        if ttl < 1 then return 1 end
        return ttl
    end
    return 0
end

local r1 = acquire(KEYS[1], tonumber(ARGV[1]), tonumber(ARGV[2]))
if r1 > 0 then return { 1, r1, '' } end
local r2 = acquire(KEYS[2], tonumber(ARGV[3]), tonumber(ARGV[4]))
if r2 > 0 then return { 1, r2, '' } end
local r3 = acquire(KEYS[3], tonumber(ARGV[5]), tonumber(ARGV[6]))
if r3 > 0 then return { 1, r3, '' } end
local unk = redis.call('GET', KEYS[4])
if unk then return { 2, 0, unk } end
return { 0, 0, '' }"#,
        )
    })
}

fn chained_get_script() -> &'static redis::Script {
    static SCRIPT: OnceLock<redis::Script> = OnceLock::new();
    SCRIPT.get_or_init(|| {
        redis::Script::new(
            r#"
local raw_guid = redis.call('GET', KEYS[1])
if not raw_guid then return false end
local ok1, inner = pcall(cjson.decode, raw_guid)
if not ok1 or type(inner) ~= 'string' then return false end
local ok2, guid = pcall(cjson.decode, inner)
if not ok2 or type(guid) ~= 'string' then return false end
return redis.call('GET', ARGV[1] .. guid)"#,
        )
    })
}

#[derive(Clone)]
pub struct RedisStore {
    connections: Arc<Vec<redis::aio::ConnectionManager>>,
    next: Arc<AtomicUsize>,
}

impl RedisStore {
    pub async fn connect(url: &str) -> Result<Self, StoreError> {
        Self::connect_pooled(url, 1).await
    }

    pub async fn connect_pooled(url: &str, pool_size: usize) -> Result<Self, StoreError> {
        let client = redis::Client::open(url)?;
        let count = pool_size.clamp(1, 32);
        let mut connections = Vec::with_capacity(count);
        for _ in 0..count {
            // ConnectionManager returns the failed command unchanged and reconnects
            // for subsequent calls; it never replays an ambiguous consume/write.
            // https://docs.rs/redis/1.8.3/redis/aio/struct.ConnectionManager.html
            let config = redis::aio::ConnectionManagerConfig::new()
                .set_number_of_retries(0)
                .set_connection_timeout(Some(Duration::from_secs(5)))
                .set_response_timeout(Some(Duration::from_secs(5)));
            let connection = client.get_connection_manager_with_config(config).await?;
            connections.push(connection);
        }
        Ok(Self {
            connections: Arc::new(connections),
            next: Arc::new(AtomicUsize::new(0)),
        })
    }

    #[inline]
    fn connection(&self) -> redis::aio::ConnectionManager {
        let len = self.connections.len();
        if len <= 1 {
            self.connections[0].clone()
        } else {
            let idx = self.next.fetch_add(1, Ordering::Relaxed) % len;
            self.connections[idx].clone()
        }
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
        let mut conn = self.connection();
        crate::observability::trace_client_span("redis.set", async {
            redis::cmd("SET")
                .arg(key)
                .arg(raw)
                .arg("PX")
                .arg(milliseconds)
                .query_async::<()>(&mut conn)
                .await
        })
        .await?;
        Ok(())
    }

    /// Batches session creation + active device pointers into a single Redis network round-trip.
    pub(crate) async fn put_session_and_devices<T: Serialize>(
        &self,
        session_key: &str,
        session: &T,
        device_keys: &[String],
        session_guid: &Uuid,
        ttl: Duration,
    ) -> Result<(), StoreError> {
        let milliseconds = i64::try_from(ttl.as_millis()).map_err(|_| StoreError::InvalidExpiry)?;
        if milliseconds == 0 {
            return Err(StoreError::InvalidExpiry);
        }
        let raw_session = redis_codec::encode(session)?;
        let mut conn = self.connection();
        if device_keys.is_empty() {
            crate::observability::trace_client_span("redis.set", async {
                redis::cmd("SET")
                    .arg(session_key)
                    .arg(raw_session)
                    .arg("PX")
                    .arg(milliseconds)
                    .query_async::<()>(&mut conn)
                    .await
            })
            .await?;
            return Ok(());
        }
        let raw_guid = redis_codec::encode(session_guid)?;
        crate::observability::trace_client_span("redis.set_pipeline", async {
            let mut pipe = redis::pipe();
            pipe.cmd("SET")
                .arg(session_key)
                .arg(&raw_session)
                .arg("PX")
                .arg(milliseconds)
                .ignore();
            for dev_key in device_keys {
                pipe.cmd("SET")
                    .arg(dev_key)
                    .arg(&raw_guid)
                    .arg("PX")
                    .arg(milliseconds)
                    .ignore();
            }
            pipe.query_async::<()>(&mut conn).await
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
        let mut conn = self.connection();
        Ok(crate::observability::trace_client_span("redis.get", async {
            redis::cmd("GET").arg(key).query_async(&mut conn).await
        })
        .await?)
    }

    /// Resolves `index_key -> guid` and fetches `target_prefix + guid` in one Redis round-trip.
    pub(crate) async fn get_chained<T: DeserializeOwned>(
        &self,
        index_key: &str,
        target_prefix: &str,
    ) -> Result<Option<T>, StoreError> {
        let mut conn = self.connection();
        let raw: Option<String> =
            crate::observability::trace_client_span("redis.get_chained", async {
                chained_get_script()
                    .key(index_key)
                    .arg(target_prefix)
                    .invoke_async(&mut conn)
                    .await
            })
            .await?;
        raw.as_deref()
            .map(redis_codec::decode)
            .transpose()
            .map_err(Into::into)
    }

    /// Evaluates IP, email-burst, email-window limits and unknown-user negative cache in one round-trip.
    #[allow(clippy::too_many_arguments)]
    pub(crate) async fn check_start_admission(
        &self,
        ip_key: &str,
        ip_limit: u32,
        ip_window: Duration,
        burst_key: &str,
        burst_limit: u32,
        burst_window: Duration,
        window_key: &str,
        window_limit: u32,
        long_window: Duration,
        unknown_user_key: &str,
    ) -> Result<StartAdmission, StoreError> {
        let ip_ms = i64::try_from(ip_window.as_millis()).map_err(|_| StoreError::InvalidExpiry)?;
        let burst_ms =
            i64::try_from(burst_window.as_millis()).map_err(|_| StoreError::InvalidExpiry)?;
        let long_ms =
            i64::try_from(long_window.as_millis()).map_err(|_| StoreError::InvalidExpiry)?;
        let mut conn = self.connection();
        let (code, retry_ms, raw_unknown): (i64, i64, String) =
            crate::observability::trace_client_span("redis.start_admission", async {
                start_admission_script()
                    .key(ip_key)
                    .key(burst_key)
                    .key(window_key)
                    .key(unknown_user_key)
                    .arg(i64::from(ip_limit))
                    .arg(ip_ms)
                    .arg(i64::from(burst_limit))
                    .arg(burst_ms)
                    .arg(i64::from(window_limit))
                    .arg(long_ms)
                    .invoke_async(&mut conn)
                    .await
            })
            .await?;
        match code {
            1 => Ok(StartAdmission::RateLimited(Duration::from_millis(
                u64::try_from(retry_ms.max(1)).unwrap_or(1),
            ))),
            2 if matches!(redis_codec::decode::<bool>(&raw_unknown), Ok(true)) => {
                Ok(StartAdmission::UnknownUserCached)
            }
            _ => Ok(StartAdmission::Allowed),
        }
    }

    /// Atomic fixed-window admission matching the production .NET Redis limiter.
    pub async fn try_acquire_fixed_window(
        &self,
        key: &str,
        permit_limit: u32,
        window: Duration,
    ) -> Result<(bool, Duration), StoreError> {
        let milliseconds =
            i64::try_from(window.as_millis()).map_err(|_| StoreError::InvalidExpiry)?;
        if milliseconds == 0 || permit_limit == 0 {
            return Err(StoreError::InvalidExpiry);
        }
        let mut conn = self.connection();
        let (current, ttl): (i64, i64) =
            crate::observability::trace_client_span("redis.rate_limit", async {
                fixed_window_script()
                    .key(key)
                    .arg(milliseconds)
                    .invoke_async(&mut conn)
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
        let milliseconds =
            i64::try_from(lifetime.as_millis()).map_err(|_| StoreError::InvalidExpiry)?;
        if milliseconds == 0 || capacity == 0 {
            return Err(StoreError::InvalidExpiry);
        }
        let raw = redis_codec::encode(value)?;
        let mut conn = self.connection();
        let added: i64 = crate::observability::trace_client_span("redis.add_bounded", async {
            bounded_add_script()
                .key(bucket)
                .key(key)
                .arg(capacity)
                .arg(milliseconds)
                .arg(raw)
                .invoke_async(&mut conn)
                .await
        })
        .await?;
        Ok(added == 1)
    }

    pub async fn consume<T: DeserializeOwned>(&self, key: &str) -> Result<Option<T>, StoreError> {
        // Same MULTI/EXEC GET+DEL transaction as RedisService.GetAndDelete. Do not
        // split the commands or retry after an uncertain network result: codes are single use.
        // https://docs.rs/redis/1.8.3/redis/struct.Pipeline.html#method.atomic
        let mut conn = self.connection();
        let (raw,): (Option<String>,) =
            crate::observability::trace_client_span("redis.consume", async {
                redis::pipe()
                    .atomic()
                    .cmd("GET")
                    .arg(key)
                    .cmd("DEL")
                    .arg(key)
                    .ignore()
                    .query_async(&mut conn)
                    .await
            })
            .await?;
        raw.as_deref()
            .map(redis_codec::decode)
            .transpose()
            .map_err(Into::into)
    }
}
