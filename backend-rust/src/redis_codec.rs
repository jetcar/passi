//! Existing Redis wire format only: no networking, expiration or transaction handling.

use indexmap::IndexMap;
use serde::{Deserialize, Serialize, de::DeserializeOwned};

pub const AUTHORIZATION_CODE_KEY_PREFIX: &str = "OpenIDC.Models.AuthorizationCode.oidc:authcode:";
pub const REFRESH_TOKEN_KEY_PREFIX: &str = "OpenIDC.Models.RefreshToken.oidc:refresh:";

pub fn authorization_code_key(id: &str) -> String {
    format!("{AUTHORIZATION_CODE_KEY_PREFIX}{id}")
}

pub fn refresh_token_key(id: &str) -> String {
    format!("{REFRESH_TOKEN_KEY_PREFIX}{id}")
}

// Declaration order intentionally follows Newtonsoft serialization in the .NET models.
// Expiry strings are preserved here; expiry validation belongs to the token service.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct AuthorizationCode {
    pub code: Option<String>,
    pub client_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub resource: Option<String>,
    pub subject: Option<String>,
    pub redirect_uri: Option<String>,
    pub scopes: Vec<String>,
    pub expires_at: String,
    pub code_challenge: Option<String>,
    pub code_challenge_method: Option<String>,
    pub nonce: Option<String>,
    pub claims: IndexMap<String, Option<String>>,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct RefreshToken {
    pub token: Option<String>,
    pub client_id: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub resource: Option<String>,
    pub subject: Option<String>,
    pub scopes: Vec<String>,
    pub expires_at: String,
    pub claims: IndexMap<String, Option<String>>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub issued_at: Option<i64>,
}

/// Match Newtonsoft object JSON followed by ServiceStack's JSON string encoding.
pub fn encode<T: Serialize>(value: &T) -> Result<String, serde_json::Error> {
    serde_json::to_string(&serde_json::to_string(value)?)
}

/// Raw Redis GET values contain a JSON string whose contents contain the model JSON.
pub fn decode<T: DeserializeOwned>(raw: &str) -> Result<T, serde_json::Error> {
    let payload: String = serde_json::from_str(raw)?;
    serde_json::from_str(&payload)
}

#[cfg(test)]
mod user_access_wire_tests {
    use super::{AuthorizationCode, RefreshToken, decode, encode};

    #[test]
    fn resource_round_trips_and_legacy_records_without_it_still_decode() {
        let code: AuthorizationCode = serde_json::from_str(
            r#"{"Code":"c","ClientId":"client","Resource":"https://mail.passi.cloud","Subject":"user@example.com","RedirectUri":"https://client/cb","Scopes":[],"ExpiresAt":"2030-01-01T00:00:00Z","Claims":{}}"#,
        )
        .unwrap();
        assert_eq!(code.resource.as_deref(), Some("https://mail.passi.cloud"));
        let wire = encode(&code).unwrap();
        let decoded: AuthorizationCode = decode(&wire).unwrap();
        assert_eq!(decoded, code);

        let old: AuthorizationCode = serde_json::from_str(
            r#"{"Code":"c","ClientId":"client","Subject":"user@example.com","RedirectUri":"https://client/cb","Scopes":[],"ExpiresAt":"2030-01-01T00:00:00Z","Claims":{}}"#,
        )
        .unwrap();
        assert_eq!(old.resource, None);

        let refresh: RefreshToken = serde_json::from_str(
            r#"{"Token":"t","ClientId":"client","Resource":"https://finance.passi.cloud/mcp","Subject":"user@example.com","Scopes":[],"ExpiresAt":"2030-01-01T00:00:00Z","Claims":{}}"#,
        )
        .unwrap();
        assert_eq!(
            refresh.resource.as_deref(),
            Some("https://finance.passi.cloud/mcp")
        );
        assert_eq!(refresh.issued_at, None);
        let wire_without_issued = encode(&refresh).unwrap();
        assert!(!wire_without_issued.contains("IssuedAt"));

        let mut with_issued = refresh.clone();
        with_issued.issued_at = Some(1_700_000_000);
        let wire_with_issued = encode(&with_issued).unwrap();
        assert!(wire_with_issued.contains("IssuedAt"));
        assert_eq!(
            decode::<RefreshToken>(&wire_with_issued).unwrap(),
            with_issued
        );
    }
}
