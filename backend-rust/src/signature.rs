//! Legacy challenge verification; no certificate chain or expiration policy.
use base64::{
    Engine as _, alphabet,
    engine::general_purpose::{GeneralPurpose, GeneralPurposeConfig},
};
use rsa::{
    Pkcs1v15Sign, RsaPublicKey,
    pkcs8::DecodePublicKey,
    sha2::{Digest, Sha512},
};
use x509_cert::{
    Certificate,
    der::{Decode, DecodePem, Encode, SliceReader},
};

pub(crate) fn decode_base64(value: &str) -> Option<Vec<u8>> {
    let bytes: Vec<_> = value
        .bytes()
        .filter(|b| !matches!(b, b' ' | b'\t' | b'\r' | b'\n'))
        .collect();
    GeneralPurpose::new(
        &alphabet::STANDARD,
        GeneralPurposeConfig::new().with_decode_allow_trailing_bits(true),
    )
    .decode(bytes)
    .ok()
}

pub(crate) fn certificate(bytes: &[u8]) -> Option<Certificate> {
    // LoadCertificate accepts trailing bytes after the first DER certificate.
    if let Ok(mut reader) = SliceReader::new(bytes)
        && let Ok(cert) = Certificate::decode(&mut reader)
    {
        return Some(cert);
    }
    // PEM may have surrounding text. The library still validates its complete
    // encapsulation and DER contents; this only selects the certificate block.
    const BEGIN: &[u8] = b"-----BEGIN CERTIFICATE-----";
    const END: &[u8] = b"-----END CERTIFICATE-----";
    let start = bytes.windows(BEGIN.len()).position(|v| v == BEGIN)?;
    let end = bytes[start..].windows(END.len()).position(|v| v == END)? + start + END.len();
    Certificate::from_pem(&bytes[start..end]).ok()
}

/// None represents the legacy null-argument server error; false is invalid proof.
pub(crate) fn verify(
    challenge: Option<&str>,
    signature: &str,
    public_cert: Option<&str>,
) -> Option<bool> {
    let challenge = challenge?;
    let public_cert = public_cert?;
    Some(verify_strict(challenge, signature, public_cert).unwrap_or(false))
}

/// Renewal does not catch cryptographic format errors as invalid proofs.
pub(crate) fn verify_strict(
    challenge: &str,
    signature: &str,
    public_cert: &str,
) -> Result<bool, ()> {
    crate::observability::trace_sync("crypto.rsa.verify", || {
        let bytes = decode_base64(public_cert).ok_or(())?;
        let cert = certificate(&bytes).ok_or(())?;
        let spki = cert
            .tbs_certificate
            .subject_public_key_info
            .to_der()
            .map_err(|_| ())?;
        let key = RsaPublicKey::from_public_key_der(&spki).map_err(|_| ())?;
        let signature = decode_base64(signature).ok_or(())?;
        // Encoding.ASCII replaces each non-ASCII UTF-16 code unit, including each
        // half of a surrogate pair, with '?'. It does not sign UTF-8 bytes.
        let ascii: Vec<_> = challenge
            .encode_utf16()
            .map(|unit| if unit <= 127 { unit as u8 } else { b'?' })
            .collect();
        Ok(key
            .verify(
                Pkcs1v15Sign::new::<Sha512>(),
                &Sha512::digest(ascii),
                &signature,
            )
            .is_ok())
    })
}
