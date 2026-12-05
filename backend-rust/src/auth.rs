//! Compatibility primitives for the current OpenIDC implementation.

use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use sha2::{Digest, Sha256};
use subtle::ConstantTimeEq;

pub fn validate_code_challenge(
    verifier: Option<&str>,
    challenge: Option<&str>,
    method: Option<&str>,
) -> bool {
    let (Some(verifier), Some(challenge)) = (verifier, challenge) else {
        return false;
    };
    if verifier.is_empty() || challenge.is_empty() {
        return false;
    }
    match method {
        Some("S256") => {
            // .NET Encoding.ASCII replaces each non-ASCII UTF-16 code unit with '?'.
            // Keep this legacy behavior; protocol input validation belongs at the endpoint.
            let ascii: Vec<u8> = verifier
                .encode_utf16()
                .map(|unit| if unit <= 127 { unit as u8 } else { b'?' })
                .collect();
            let computed = URL_SAFE_NO_PAD.encode(Sha256::digest(ascii));
            bool::from(computed.as_bytes().ct_eq(challenge.as_bytes()))
        }
        Some("plain") => bool::from(verifier.as_bytes().ct_eq(challenge.as_bytes())),
        _ => false,
    }
}

pub fn hash_client_secret(secret: &str) -> String {
    Sha256::digest(secret.as_bytes())
        .iter()
        .map(|byte| format!("{byte:02x}"))
        .collect()
}

pub fn verify_client_secret(secret: Option<&str>, expected_hash: Option<&str>) -> bool {
    let (Some(secret), Some(expected_hash)) = (secret, expected_hash) else {
        return false;
    };
    if secret.is_empty() || expected_hash.is_empty() {
        return false;
    }
    bool::from(
        hash_client_secret(secret)
            .as_bytes()
            .ct_eq(expected_hash.as_bytes()),
    )
}
