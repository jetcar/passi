//! Isolated contract transport for the real SmartHome BFF boundary.
//! Trust is limited to the prepared public certificate and loopback authority.

use std::{io::Read, path::Path, time::Duration};

use serde::Deserialize;
use sha2::{Digest, Sha256};

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Config {
    pub(crate) upstream_url: String,
    pub(crate) tls_der_path: String,
    pub(crate) tls_sha256: String,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct ProductionConfig {
    pub(crate) upstream_url: String,
}

pub(crate) struct SmartHomeBff {
    client: reqwest::Client,
    base: url::Url,
}

impl SmartHomeBff {
    pub(crate) fn new_production(config: ProductionConfig) -> Result<Self, &'static str> {
        let upstream =
            url::Url::parse(&config.upstream_url).map_err(|_| "Invalid SmartHome BFF upstream")?;
        if upstream.scheme() != "https"
            || upstream.host_str().is_none_or(str::is_empty)
            || !upstream.username().is_empty()
            || upstream.password().is_some()
            || upstream.query().is_some()
            || upstream.fragment().is_some()
            || upstream.path().trim_end_matches('/') != "/passiapi"
        {
            return Err("SmartHome BFF requires an HTTPS PassiAPI origin");
        }
        let mut base = upstream;
        base.set_path("/passiapi/api/smarthome/");
        let client = reqwest::Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .retry(reqwest::retry::never())
            .timeout(Duration::from_secs(10))
            .build()
            .map_err(|_| "Cannot construct SmartHome BFF transport")?;
        Ok(Self { client, base })
    }

    pub(crate) fn new(config: Config, config_directory: &Path) -> Result<Self, &'static str> {
        let upstream =
            url::Url::parse(&config.upstream_url).map_err(|_| "Invalid SmartHome BFF upstream")?;
        if upstream.scheme() != "https"
            || upstream.host_str() != Some("127.0.0.1")
            || !upstream.port().is_some_and(|port| port > 1024)
            || !upstream.username().is_empty()
            || upstream.password().is_some()
            || upstream.query().is_some()
            || upstream.fragment().is_some()
            || upstream.path().trim_end_matches('/') != "/passiapi"
        {
            return Err("SmartHome BFF requires the isolated HTTPS upstream");
        }
        let mut base = upstream;
        base.set_path("/passiapi/api/smarthome/");

        let directory = config_directory
            .canonicalize()
            .map_err(|_| "Missing SmartHome BFF config directory")?;
        let certificate_path = Path::new(&config.tls_der_path)
            .canonicalize()
            .map_err(|_| "Missing SmartHome BFF certificate")?;
        if certificate_path.parent() != Some(directory.as_path())
            || certificate_path.file_name().and_then(|name| name.to_str())
                != Some("smarthome-bff-tls.der")
        {
            return Err("SmartHome BFF certificate outside prepared run directory");
        }
        let mut der = Vec::new();
        std::fs::File::open(certificate_path)
            .map_err(|_| "Cannot open SmartHome BFF certificate")?
            .take(65537)
            .read_to_end(&mut der)
            .map_err(|_| "Cannot read SmartHome BFF certificate")?;
        if der.is_empty() || der.len() > 65536 {
            return Err("SmartHome BFF certificate size is invalid");
        }
        let hash: String = Sha256::digest(&der)
            .iter()
            .map(|byte| format!("{byte:02X}"))
            .collect();
        if hash != config.tls_sha256 {
            return Err("SmartHome BFF certificate pin mismatch");
        }
        let client = reqwest::Client::builder()
            .no_proxy()
            .redirect(reqwest::redirect::Policy::none())
            .retry(reqwest::retry::never())
            .tls_built_in_root_certs(false)
            .add_root_certificate(
                reqwest::Certificate::from_der(&der)
                    .map_err(|_| "Invalid SmartHome BFF certificate")?,
            )
            .timeout(Duration::from_secs(10))
            .build()
            .map_err(|_| "Cannot construct SmartHome BFF transport")?;
        Ok(Self { client, base })
    }

    pub(crate) async fn send(
        &self,
        method: reqwest::Method,
        path: &str,
        token: &str,
        body: Option<&str>,
    ) -> Result<(axum::http::StatusCode, Vec<u8>), ()> {
        let target = self.base.join(path).map_err(|_| ())?;
        if target.origin() != self.base.origin()
            || !target.path().starts_with(self.base.path())
            || !target.username().is_empty()
            || target.password().is_some()
            || target.fragment().is_some()
        {
            return Err(());
        }
        // One deadline includes connection, headers and the entire response body.
        tokio::time::timeout(Duration::from_secs(10), async {
            let span_name = format!("{method} {}", target.path());
            let mut request = self.client.request(method, target).bearer_auth(token);
            if let Some(raw) = body {
                request = request
                    .header(
                        reqwest::header::CONTENT_TYPE,
                        "application/json; charset=utf-8",
                    )
                    .body(raw.to_owned());
            }
            let response = crate::observability::send_traced(&self.client, &span_name, request)
                .await
                .map_err(|_| ())?;
            let status = response.status();
            let bytes = response.bytes().await.map_err(|_| ())?;
            Ok((status, bytes.to_vec()))
        })
        .await
        .map_err(|_| ())?
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn production_bff_requires_https_passiapi_origin() {
        for value in [
            "https://passi.cloud/passiapi",
            "https://passi.cloud/passiapi/",
        ] {
            assert!(
                SmartHomeBff::new_production(ProductionConfig {
                    upstream_url: value.into()
                })
                .is_ok(),
                "{value}"
            );
        }
        for value in [
            "http://passi.cloud/passiapi",
            "https://user:secret@passi.cloud/passiapi",
            "https://passi.cloud/other",
            "https://passi.cloud/passiapi?x=1",
            "https://passi.cloud/passiapi#fragment",
        ] {
            assert!(
                SmartHomeBff::new_production(ProductionConfig {
                    upstream_url: value.into()
                })
                .is_err(),
                "{value}"
            );
        }
    }
}
