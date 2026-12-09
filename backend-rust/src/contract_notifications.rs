//! Opt-in local delivery recorder for isolated API contracts, never Firebase delivery.
use std::{net::SocketAddr, path::PathBuf};

/// A validated directory capability; callers cannot enable recording with an unchecked path.
pub struct ContractNotificationDirectory(PathBuf);

impl ContractNotificationDirectory {
    pub fn from_environment(
        listen: SocketAddr,
        postgres: Option<&str>,
        redis: Option<&str>,
    ) -> Result<Option<Self>, &'static str> {
        let Some(directory) =
            std::env::var_os("PASSI_CONTRACT_NOTIFICATION_DIR").filter(|value| !value.is_empty())
        else {
            return Ok(None);
        };
        let invalid = "Notification recording requires isolated loopback contract configuration";
        let run = std::env::var("PASSI_CONTRACT_RUN_ID").unwrap_or_default();
        let phase = std::env::var("PASSI_CONTRACT_PHASE").unwrap_or_default();
        if !listen.ip().is_loopback()
            || phase != "AuthSessionHttp"
            || !(8..=40).contains(&run.len())
            || !run
                .bytes()
                .all(|c| c.is_ascii_alphanumeric() || c == b'_' || c == b'-')
            || postgres != std::env::var("PASSI_CONTRACT_POSTGRES_URL").ok().as_deref()
            || redis != std::env::var("PASSI_CONTRACT_REDIS_URL").ok().as_deref()
            || !valid_stores(postgres, redis, &run)
        {
            return Err(invalid);
        }
        let directory = PathBuf::from(directory);
        // The runner creates this directory beneath retained HTTP evidence. Reject
        // UNC paths and symlink/junction escapes before giving the handler a path.
        if !directory.is_absolute() || directory.to_string_lossy().starts_with("\\\\") {
            return Err(invalid);
        }
        let root = std::env::current_dir()
            .map_err(|_| invalid)?
            .join("BackendContractTests/TestResults")
            .canonicalize()
            .map_err(|_| invalid)?;
        let directory = directory.canonicalize().map_err(|_| invalid)?;
        if !directory.is_dir() || !directory.starts_with(root) {
            return Err(invalid);
        }
        Ok(Some(Self(directory)))
    }

    pub(crate) fn into_path(self) -> PathBuf {
        self.0
    }
}

fn valid_stores(postgres: Option<&str>, redis: Option<&str>, run: &str) -> bool {
    let (Some(postgres), Some(redis)) = (postgres, redis) else {
        return false;
    };
    let (Ok(pg), Ok(cache)) = (url::Url::parse(postgres), url::Url::parse(redis)) else {
        return false;
    };
    let loopback = |url: &url::Url, default_port| {
        url.host_str()
            .and_then(|host| host.parse::<std::net::Ipv4Addr>().ok())
            .is_some_and(|ip| ip.is_loopback())
            && url
                .port()
                .is_some_and(|port| port != 0 && port != default_port)
            && url.query().is_none()
            && url.fragment().is_none()
    };
    pg.scheme() == "postgresql"
        && loopback(&pg, 5432)
        && !pg.username().is_empty()
        && pg.password().is_some_and(|p| !p.is_empty())
        && pg.path() == format!("/passi_contract_{}", run.replace('-', "_"))
        && cache.scheme() == "redis"
        && loopback(&cache, 6379)
        && cache.username().is_empty()
        && cache.password().is_none()
        && matches!(cache.path(), "" | "/" | "/0")
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn recorder_rejects_nonisolated_store_targets() {
        let pg = "postgresql://test:test@127.0.0.1:15432/passi_contract_test12345";
        let cache = "redis://127.0.0.1:16379/0";
        assert!(valid_stores(Some(pg), Some(cache), "test12345"));
        for unsafe_pg in [
            pg.replace("127.0.0.1", "192.0.2.1"),
            pg.replace("15432", "5432"),
            pg.replace("passi_contract_test12345", "passi"),
            format!("{pg}?options=unsafe"),
        ] {
            assert!(!valid_stores(Some(&unsafe_pg), Some(cache), "test12345"));
        }
        for unsafe_cache in [
            cache.replace("127.0.0.1", "192.0.2.1"),
            cache.replace("16379", "6379"),
            cache.replace("/0", "/1"),
            cache.replace("redis://", "redis://user:password@"),
        ] {
            assert!(!valid_stores(Some(pg), Some(&unsafe_cache), "test12345"));
        }
        assert!(!valid_stores(None, Some(cache), "test12345"));
    }
}
