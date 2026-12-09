//! Bounded legacy certificate renewal policy; not PKI trust validation.
use crate::signature::{certificate, decode_base64, verify_strict};
use chrono::{DateTime, Local, Utc};
use sha1::{Digest, Sha1};
use x509_cert::{
    Certificate,
    der::{Encode, Tag, Tagged, asn1::Any},
    ext::pkix::{IssuerAltName, name::GeneralName},
};

pub(crate) enum Failure {
    Internal,
    BadRequest(&'static str),
}
impl From<tokio_postgres::Error> for Failure {
    fn from(_: tokio_postgres::Error) -> Self {
        Self::Internal
    }
}

fn load(value: &str) -> Result<Certificate, Failure> {
    decode_base64(value)
        .and_then(|bytes| certificate(&bytes))
        .ok_or(Failure::Internal)
}

pub(crate) fn validate(public: &str, proof: &str, parent: &str) -> Result<String, Failure> {
    if !verify_strict(public, proof, parent).map_err(|_| Failure::Internal)? {
        return Err(Failure::BadRequest(
            "invalid signature or parentCertificate",
        ));
    }
    let child = load(public)?;
    let parent = load(parent)?;
    // The reference compares local DateTime properties to UtcNow without conversion.
    // Preserve that behavior on the current host, including its timezone boundaries.
    let after: DateTime<Local> = child
        .tbs_certificate
        .validity
        .not_after
        .to_system_time()
        .into();
    let before: DateTime<Local> = child
        .tbs_certificate
        .validity
        .not_before
        .to_system_time()
        .into();
    if after.naive_local() < Utc::now().naive_utc() {
        return Err(Failure::BadRequest("Certificate is expired"));
    }
    if before.naive_local() > Utc::now().naive_utc() {
        return Err(Failure::BadRequest("Certificate is not started"));
    }
    if issuer_name(&child)? != issuer_name(&parent)?.replace('@', "") {
        return Err(Failure::BadRequest("Certificate Email do not match"));
    }
    // SHA1 is legacy identity only; proof verification above uses SHA512.
    let der = child.to_der().map_err(|_| Failure::Internal)?;
    Ok(Sha1::digest(der)
        .iter()
        .map(|b| format!("{b:02X}"))
        .collect())
}

/// Signup uses the email overload: no parent proof and a different start boundary.
pub(crate) fn validate_email(public: &str, email: &str) -> Result<String, Failure> {
    let cert = load(public)?;
    let after: DateTime<Local> = cert
        .tbs_certificate
        .validity
        .not_after
        .to_system_time()
        .into();
    let before: DateTime<Local> = cert
        .tbs_certificate
        .validity
        .not_before
        .to_system_time()
        .into();
    if after.naive_local() < Utc::now().naive_utc()
        || before.naive_local() >= Utc::now().naive_utc()
    {
        return Err(Failure::BadRequest("Certificate is expired"));
    }
    if issuer_name(&cert)? != email.replace('@', "") {
        return Err(Failure::BadRequest("Certificate Email do not match"));
    }
    let der = cert.to_der().map_err(|_| Failure::Internal)?;
    Ok(Sha1::digest(der)
        .iter()
        .map(|b| format!("{b:02X}"))
        .collect())
}

fn name_value(value: &Any) -> Result<String, Failure> {
    match value.tag() {
        Tag::Utf8String | Tag::PrintableString | Tag::Ia5String | Tag::TeletexString => {
            std::str::from_utf8(value.value())
                .map(str::to_owned)
                .map_err(|_| Failure::Internal)
        }
        Tag::BmpString => {
            // Windows encodes supplementary characters as UTF16 surrogate pairs
            // even under the BMPString tag; der::BmpString intentionally rejects
            // these. Preserve the observed valid UTF16BE representation.
            let (pairs, remainder) = value.value().as_chunks::<2>();
            if !remainder.is_empty() {
                return Err(Failure::Internal);
            }
            let units: Vec<_> = pairs.iter().map(|pair| u16::from_be_bytes(*pair)).collect();
            String::from_utf16(&units).map_err(|_| Failure::Internal)
        }
        _ => Err(Failure::Internal),
    }
}

fn issuer_name(cert: &Certificate) -> Result<String, Failure> {
    let attributes: Vec<_> = cert
        .tbs_certificate
        .issuer
        .0
        .iter()
        .rev()
        .flat_map(|rdn| rdn.0.iter())
        .collect();
    for oid in ["2.5.4.3", "2.5.4.11", "2.5.4.10", "1.2.840.113549.1.9.1"] {
        if let Some(attribute) = attributes.iter().find(|a| a.oid.to_string() == oid) {
            return name_value(&attribute.value);
        }
    }
    if let Some(attribute) = attributes.first() {
        return name_value(&attribute.value);
    }
    if let Some((_, names)) = cert
        .tbs_certificate
        .get::<IssuerAltName>()
        .map_err(|_| Failure::Internal)?
    {
        for name in names.0 {
            if let GeneralName::Rfc822Name(value) = name {
                return Ok(value.to_string());
            }
        }
    }
    Ok(String::new())
}
