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
    pub subject: Option<String>,
    pub scopes: Vec<String>,
    pub expires_at: String,
    pub claims: IndexMap<String, Option<String>>,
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
