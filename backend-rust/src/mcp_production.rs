//! Production MCP origin/issuer configuration shared by discovery and read hosts.
use serde::Deserialize;

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Config {
    pub(crate) postgres_url: String,
    pub(crate) origin: String,
    pub(crate) issuer: String,
    #[serde(alias = "clientId")]
    pub(crate) client_ids: String,
    pub(crate) admin_emails: String,
}

pub(crate) struct Loaded {
    pub(crate) config: Config,
    pub(crate) origin: url::Url,
    pub(crate) issuer: String,
    pub(crate) audiences: Vec<String>,
}

pub(crate) fn split_list(value: &str) -> Vec<String> {
    value
        .split([',', ';'])
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(str::to_owned)
        .collect()
}

fn validate_database(connection: &str) -> Result<(), &'static str> {
    let url = url::Url::parse(connection).map_err(|_| "Invalid MCP database")?;
    let database = url.path().trim_start_matches('/');
    if url.scheme() != "postgresql"
        || url.host_str().is_none_or(str::is_empty)
        || database.is_empty()
        || url.username().is_empty()
        || url.password().is_none_or(str::is_empty)
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err("Invalid MCP database");
    }
    if url.username() == "passi_contract" || database.starts_with("passi_news_contract_") {
        return Err("MCP production config cannot use synthetic database");
    }
    Ok(())
}

fn validate_origin(value: &str) -> Result<url::Url, &'static str> {
    let url = url::Url::parse(value).map_err(|_| "Invalid MCP origin")?;
    let loopback = url.host_str().is_some_and(|host| {
        host.eq_ignore_ascii_case("127.0.0.1") || host.eq_ignore_ascii_case("localhost")
    });
    if !(url.scheme() == "https" || (url.scheme() == "http" && loopback))
        || url.host_str().is_none_or(str::is_empty)
        || url
            .host_str()
            .is_some_and(|host| host.ends_with(".example.test"))
        || !matches!(url.path(), "" | "/")
        || !url.username().is_empty()
        || url.password().is_some()
        || url.query().is_some()
        || url.fragment().is_some()
    {
        return Err("MCP origin requires HTTPS or loopback HTTP");
    }
    Ok(url)
}

pub(crate) fn load() -> Result<Option<Loaded>, &'static str> {
    let Some(path) = std::env::var_os("PASSI_MCP_CONFIG").filter(|value| !value.is_empty()) else {
        return Ok(None);
    };
    if std::env::var_os("PASSI_CONTRACT_NEWS_CONFIG")
        .filter(|value| !value.is_empty())
        .is_some()
    {
        return Err("Both MCP contract and production config are set");
    }
    let path = std::fs::canonicalize(path).map_err(|_| "Cannot locate MCP config")?;
    if std::fs::metadata(&path)
        .map_err(|_| "Cannot inspect MCP config")?
        .len()
        > 1_048_576
    {
        return Err("Oversized MCP config");
    }
    let config: Config =
        serde_json::from_slice(&std::fs::read(&path).map_err(|_| "Cannot read MCP config")?)
            .map_err(|_| "Invalid MCP config")?;
    validate_database(&config.postgres_url)?;
    let origin = validate_origin(&config.origin)?;
    let issuer = config.issuer.trim_end_matches('/').to_owned();
    let expected = format!("{}/openidc", origin.as_str().trim_end_matches('/'));
    if issuer != expected {
        return Err("MCP issuer must be origin/openidc");
    }
    let parsed = url::Url::parse(&issuer).map_err(|_| "Invalid MCP issuer")?;
    if !matches!(parsed.scheme(), "https" | "http")
        || parsed.host_str().is_none_or(str::is_empty)
        || parsed.path() != "/openidc"
        || !parsed.username().is_empty()
        || parsed.password().is_some()
        || parsed.query().is_some()
        || parsed.fragment().is_some()
    {
        return Err("Invalid MCP issuer");
    }
    if config.client_ids.trim().is_empty() {
        return Err("MCP client ID is required");
    }
    let audiences = split_list(&config.client_ids);
    Ok(Some(Loaded {
        config,
        origin,
        issuer,
        audiences,
    }))
}

#[cfg(test)]
mod tests {
    use super::{split_list, validate_database, validate_origin};

    #[test]
    fn client_id_list_accepts_comma_semicolon_and_spaces() {
        assert_eq!(
            split_list(" a , b;c ;; "),
            vec!["a".to_owned(), "b".to_owned(), "c".to_owned()]
        );
        assert!(split_list(" ; , ").is_empty());
    }

    #[test]
    fn production_database_rejects_synthetic_identity() {
        assert!(validate_database("postgresql://passi:secret@database:5432/passi").is_ok());
        assert!(
            validate_database(
                "postgresql://passi_contract:secret@127.0.0.1:15432/passi_news_contract_x"
            )
            .is_err()
        );
        assert!(validate_database("postgresql://passi:secret@database:5432/").is_err());
    }

    #[test]
    fn production_origin_requires_https_or_loopback() {
        assert!(validate_origin("https://passi.cloud").is_ok());
        assert!(validate_origin("http://127.0.0.1:15000").is_ok());
        for invalid in [
            "http://passi.cloud",
            "https://passi.cloud/mcp",
            "https://user:secret@passi.cloud",
            "https://passi.cloud?x=1",
            "https://passi.cloud#fragment",
            "https://passi.example.test",
        ] {
            assert!(validate_origin(invalid).is_err(), "{invalid}");
        }
    }
}
