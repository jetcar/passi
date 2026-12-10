//! ASP.NET Core 10 cookie interoperability for the isolated Admin contract host.
//! Keys come from the fixture's real Data Protection keyring, never cookie allowlists.
//! Format references (dotnet/aspnetcore v10.0.0): KeyRingBasedDataProtector.cs,
//! ManagedAuthenticatedEncryptor.cs, ManagedSP800_108_CTR_HMACSHA512.cs,
//! TicketSerializer.cs and PropertiesSerializer.cs.
use aes::Aes256;
use base64::{
    Engine as _,
    engine::general_purpose::{STANDARD, URL_SAFE_NO_PAD},
};
use cbc::cipher::{BlockDecryptMut, BlockEncryptMut, KeyIvInit, block_padding::Pkcs7};
use chrono::{DateTime, Datelike, Utc};
use hmac::{Hmac, KeyInit, Mac};
use rsa::rand_core::{OsRng, RngCore};
use sha2::{Sha256, Sha512};
use std::{
    collections::BTreeMap,
    sync::{Arc, RwLock},
};
use uuid::Uuid;

const NAME: &str = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/name";
const ROLE: &str = "http://schemas.microsoft.com/ws/2008/06/identity/claims/role";
const PURPOSES: [&str; 4] = [
    "PassiApp",
    "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware",
    "Cookies",
    "v2",
];

pub struct AdminCookieKeys {
    keys: Vec<StoredKey>,
    default_index: usize,
}
struct StoredKey {
    id: Uuid,
    master: Vec<u8>,
    creation: DateTime<Utc>,
    activation: DateTime<Utc>,
    expiration: DateTime<Utc>,
    revoked: bool,
}

pub struct CookieIdentity {
    pub authentication_type: String,
    pub claims: Vec<(String, String)>,
    pub claim_issuers: Vec<String>,
}

pub struct CookieTicket {
    pub identities: Vec<CookieIdentity>,
    pub properties: BTreeMap<String, String>,
    scheme: String,
    serialized_identities: Vec<u8>,
    property_order: Vec<String>,
}

pub struct PendingRenewal {
    plaintext: Vec<u8>,
    expires: Option<DateTime<Utc>>,
}

pub struct RenewedCookie {
    pub value: String,
    pub expires: Option<DateTime<Utc>>,
}

fn property_date(value: &str) -> Option<DateTime<Utc>> {
    let parsed = DateTime::parse_from_rfc2822(value).ok()?;
    (parsed.format("%a, %d %b %Y %H:%M:%S GMT").to_string() == value)
        .then_some(parsed.with_timezone(&Utc))
}

fn xml_children<'a, 'input>(
    node: roxmltree::Node<'a, 'input>,
    names: &[&str],
) -> Result<Vec<roxmltree::Node<'a, 'input>>, &'static str> {
    let children: Vec<_> = node.children().filter(|n| n.is_element()).collect();
    if children.len() != names.len() {
        return Err("Unsupported or duplicate cookie XML elements");
    }
    names
        .iter()
        .map(|name| {
            let matches: Vec<_> = children
                .iter()
                .filter(|n| n.tag_name().name() == *name)
                .copied()
                .collect();
            if matches.len() == 1 {
                Ok(matches[0])
            } else {
                Err("Missing or duplicate cookie XML element")
            }
        })
        .collect()
}

fn xml_text<'a, 'input>(node: roxmltree::Node<'a, 'input>) -> Result<&'a str, &'static str> {
    if node.children().any(|n| n.is_element()) {
        return Err("Unsupported nested cookie XML value");
    }
    node.text().ok_or("Missing cookie XML value")
}

fn parse_key_xml(xml: &str) -> Result<roxmltree::Document<'_>, &'static str> {
    if xml.len() > 16_384 || xml.contains("<!DOCTYPE") {
        return Err("Unsupported cookie key XML size or DTD");
    }
    let document = roxmltree::Document::parse_with_options(
        xml,
        roxmltree::ParsingOptions {
            allow_dtd: false,
            nodes_limit: 128,
            entity_resolver: None,
        },
    )
    .map_err(|_| "Invalid cookie key XML")?;
    if document
        .descendants()
        .any(|n| n.is_element() && n.tag_name().namespace().is_some())
    {
        return Err("Unsupported cookie key XML namespace");
    }
    Ok(document)
}

impl CookieTicket {
    /// Capture the renewal decision and timestamps before endpoint execution.
    pub fn prepare_renewal(
        &self,
        now: DateTime<Utc>,
    ) -> Result<Option<PendingRenewal>, &'static str> {
        let Some(issued) = self
            .properties
            .get(".issued")
            .and_then(|s| property_date(s))
        else {
            return Ok(None);
        };
        let Some(expires) = self
            .properties
            .get(".expires")
            .and_then(|s| property_date(s))
        else {
            return Ok(None);
        };
        if self
            .properties
            .get(".refresh")
            .is_some_and(|s| s.trim().eq_ignore_ascii_case("false"))
            || expires - now >= now - issued
        {
            return Ok(None);
        }
        let expires = now
            .checked_add_signed(expires - issued)
            .ok_or("Cookie renewal time overflow")?;
        if !(1..=9999).contains(&expires.year()) || !(1..=9999).contains(&now.year()) {
            return Err("Cookie renewal time outside .NET DateTime range");
        }
        let mut plaintext = 5i32.to_le_bytes().to_vec();
        write_string(&mut plaintext, &self.scheme);
        plaintext.extend_from_slice(&self.serialized_identities);
        plaintext.extend_from_slice(&1i32.to_le_bytes());
        plaintext.extend_from_slice(&(self.property_order.len() as i32).to_le_bytes());
        for name in &self.property_order {
            write_string(&mut plaintext, name);
            let value = match name.as_str() {
                ".issued" => now.format("%a, %d %b %Y %H:%M:%S GMT").to_string(),
                ".expires" => expires.format("%a, %d %b %Y %H:%M:%S GMT").to_string(),
                _ => self.properties[name].clone(),
            };
            write_string(&mut plaintext, &value);
        }
        Ok(Some(PendingRenewal {
            plaintext,
            expires: self
                .properties
                .contains_key(".persistent")
                .then_some(expires),
        }))
    }

    pub fn is_authenticated(&self) -> bool {
        self.identities
            .iter()
            .any(|i| !i.authentication_type.is_empty())
    }
    // The production authorization filter casts Principal.Identity, then FindFirst.
    pub fn name_identifier(&self) -> Option<&str> {
        self.identities
            .first()?
            .claims
            .iter()
            .find(|(kind, _)| {
                kind.eq_ignore_ascii_case(
                    "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier",
                )
            })
            .map(|(_, value)| value.as_str())
    }
}

impl AdminCookieKeys {
    /// Issue one WebApp Cookies identity without transforming claims or properties.
    /// Wire format: ASP.NET Core v10.0.14 TicketSerializer.Write/WriteIdentity/
    /// WriteClaim and PropertiesSerializer.Write (dotnet/aspnetcore, MIT):
    /// https://github.com/dotnet/aspnetcore/blob/v10.0.14/src/Security/Authentication/Core/src/TicketSerializer.cs
    /// https://github.com/dotnet/aspnetcore/blob/v10.0.14/src/Security/Authentication/Core/src/PropertiesSerializer.cs
    /// Dates, persistence and saved-token properties belong to the caller.
    pub(crate) fn issue_web_cookie(
        &self,
        claims: Vec<(String, String)>,
        properties: BTreeMap<String, String>,
    ) -> Option<String> {
        let claim_count = i32::try_from(claims.len()).ok()?;
        let property_count = i32::try_from(properties.len()).ok()?;
        let mut plaintext = 5i32.to_le_bytes().to_vec();
        write_string(&mut plaintext, "Cookies");
        plaintext.extend_from_slice(&1i32.to_le_bytes()); // One identity.
        write_string(&mut plaintext, "Cookies");
        write_string(&mut plaintext, "\0"); // Default name claim type.
        write_string(&mut plaintext, "\0"); // Default role claim type.
        plaintext.extend_from_slice(&claim_count.to_le_bytes());
        for (kind, value) in claims {
            write_string(&mut plaintext, if kind == NAME { "\0" } else { &kind });
            write_string(&mut plaintext, &value);
            write_string(&mut plaintext, "\0"); // ClaimValueTypes.String.
            write_string(&mut plaintext, "\0"); // LOCAL AUTHORITY issuer.
            write_string(&mut plaintext, "\0"); // Original issuer equals issuer.
            plaintext.extend_from_slice(&0i32.to_le_bytes()); // No claim properties.
        }
        plaintext.extend_from_slice(&[0, 0]); // No bootstrap context or actor.
        plaintext.extend_from_slice(&1i32.to_le_bytes()); // Properties format v1.
        plaintext.extend_from_slice(&property_count.to_le_bytes());
        for (key, value) in properties {
            write_string(&mut plaintext, &key);
            write_string(&mut plaintext, &value);
        }
        self.protect_payload(
            &plaintext,
            &[
                "WebApp",
                "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware",
                "Cookies",
                "v2",
            ],
            Utc::now(),
        )
        .ok()
    }

    /// Data Protection looks up the key before validating the encrypted payload.
    /// Even a header-only unknown key can trigger repository refresh.
    pub fn envelope_key_id(cookie: &str) -> Option<Uuid> {
        if cookie.len() > 131_072 {
            return None;
        }
        let bytes = URL_SAFE_NO_PAD.decode(cookie).ok()?;
        if bytes.len() < 20 || bytes[..4] != [9, 240, 201, 240] {
            return None;
        }
        Some(Uuid::from_bytes_le(bytes[4..20].try_into().ok()?))
    }

    pub fn contains_key(&self, id: Uuid) -> bool {
        self.keys.iter().any(|key| key.id == id)
    }

    /// Loads a bounded static .NET keyring. Revocations are applied after
    /// parsing all rows. Expiration restricts encryption, never decryption.
    pub fn from_database_records(
        records: &[String],
        now: DateTime<Utc>,
    ) -> Result<Self, &'static str> {
        Self::from_records(records, now, true)
    }

    /// Runtime refresh keeps a decrypt-only ring when the newest key was
    /// revoked/expired. Encryption still fails until .NET generates a new key.
    pub(crate) fn from_database_records_for_refresh(
        records: &[String],
        now: DateTime<Utc>,
    ) -> Result<Self, &'static str> {
        Self::from_records(records, now, false)
    }

    fn from_records(
        records: &[String],
        now: DateTime<Utc>,
        require_default: bool,
    ) -> Result<Self, &'static str> {
        if records.is_empty() || records.len() > 32 {
            return Err("Unsupported cookie key repository size");
        }
        let mut keys: Vec<StoredKey> = Vec::new();
        let mut revoked_ids = std::collections::BTreeSet::new();
        let mut global_cutoff: Option<DateTime<Utc>> = None;
        for xml in records {
            let document = parse_key_xml(xml)?;
            let root = document.root_element();
            match root.tag_name().name() {
                "key" => {
                    match Self::parse_key(xml, now) {
                        Ok(key) => {
                            if keys.iter().any(|existing| existing.id == key.id) {
                                return Err("Duplicate cookie key identifier");
                            }
                            keys.push(key);
                        }
                        // .NET schedules a future key before it becomes the default.
                        // It cannot decrypt or issue until activation, so omit it from
                        // this bounded snapshot; refresh picks it up after activation.
                        Err("Future cookie key creation" | "Future cookie key activation") => {
                            continue;
                        }
                        Err(error) => return Err(error),
                    }
                }
                "revocation" => {
                    if root.attribute("version") != Some("1") {
                        return Err("Unsupported cookie revocation version");
                    }
                    let children = xml_children(root, &["revocationDate", "key", "reason"])?;
                    let date = DateTime::parse_from_rfc3339(xml_text(children[0])?)
                        .map_err(|_| "Invalid cookie revocation date")?
                        .with_timezone(&Utc);
                    if children[1].children().any(|n| n.is_element())
                        || children[2].children().any(|n| n.is_element())
                    {
                        return Err("Invalid cookie revocation payload");
                    }
                    let id = children[1]
                        .attribute("id")
                        .ok_or("Missing cookie revocation key")?;
                    if id == "*" {
                        global_cutoff = Some(global_cutoff.map_or(date, |old| old.max(date)));
                    } else {
                        let id =
                            Uuid::parse_str(id).map_err(|_| "Invalid cookie revocation key")?;
                        // Specific-key revocation is immediate, irrespective of its timestamp.
                        revoked_ids.insert(id);
                    }
                }
                _ => return Err("Unsupported cookie repository record"),
            }
        }
        for key in &mut keys {
            // XmlKeyManager uses strict creation < cutoff, including future cutoffs.
            key.revoked = revoked_ids.contains(&key.id)
                || global_cutoff.is_some_and(|cutoff| key.creation < cutoff);
        }
        // DefaultKeyResolver considers the newest activation first, then rejects
        // it if revoked/expired. Filtering first would silently issue under an
        // older key in a state where .NET generates a replacement instead.
        let maximum = keys
            .iter()
            .map(|k| k.activation)
            .max()
            .ok_or("Cookie repository contains no keys")?;
        let candidates: Vec<usize> = keys
            .iter()
            .enumerate()
            .filter(|(_, k)| k.activation == maximum)
            .map(|(i, _)| i)
            .collect();
        if candidates.len() != 1 {
            return Err("Cookie activation ties are unsupported");
        }
        let default_index = candidates[0];
        if require_default && (keys[default_index].revoked || keys[default_index].expiration <= now)
        {
            return Err("Cookie repository needs unsupported default key generation");
        }
        Ok(Self {
            keys,
            default_index,
        })
    }

    fn parse_key(xml: &str, now: DateTime<Utc>) -> Result<StoredKey, &'static str> {
        let document = parse_key_xml(xml)?;
        let root = document.root_element();
        if root.tag_name().name() != "key" || root.attribute("version") != Some("1") {
            return Err("Unsupported cookie key record");
        }
        let id = root
            .attribute("id")
            .and_then(|id| Uuid::parse_str(id).ok())
            .ok_or("Invalid cookie key identifier")?;
        let children = xml_children(
            root,
            &[
                "creationDate",
                "activationDate",
                "expirationDate",
                "descriptor",
            ],
        )?;
        let date = |node| -> Result<DateTime<Utc>, &'static str> {
            DateTime::parse_from_rfc3339(xml_text(node)?)
                .map(|d| d.with_timezone(&Utc))
                .map_err(|_| "Invalid cookie key date")
        };
        let creation = date(children[0])?;
        let activation = date(children[1])?;
        let expiration = date(children[2])?;
        if creation > now {
            return Err("Future cookie key creation");
        }
        if activation > now {
            return Err("Future cookie key activation");
        }
        if expiration <= activation {
            return Err("Invalid cookie key interval");
        }
        let outer = children[3];
        if outer.attribute("deserializerType")
            != Some(
                "Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.ConfigurationModel.AuthenticatedEncryptorDescriptorDeserializer, Microsoft.AspNetCore.DataProtection, Version=10.0.0.0, Culture=neutral, PublicKeyToken=adb9793829ddae60",
            )
        {
            return Err("Unsupported cookie key descriptor type");
        }
        let descriptor = xml_children(outer, &["descriptor"])?[0];
        let settings = xml_children(descriptor, &["encryption", "validation", "masterKey"])?;
        if settings[0].attribute("algorithm") != Some("AES_256_CBC")
            || settings[1].attribute("algorithm") != Some("HMACSHA256")
            || settings[0].children().any(|n| n.is_element())
            || settings[1].children().any(|n| n.is_element())
        {
            return Err("Unsupported cookie encryption algorithms");
        }
        let value = xml_children(settings[2], &["value"])?[0];
        let master = STANDARD
            .decode(xml_text(value)?.trim())
            .map_err(|_| "Invalid cookie key encoding")?;
        if master.len() != 64 {
            return Err("Invalid cookie master key length");
        }
        Ok(StoredKey {
            id,
            master,
            creation,
            activation,
            expiration,
            revoked: false,
        })
    }

    pub fn authenticate(&self, cookie: &str, now: DateTime<Utc>) -> Option<CookieTicket> {
        self.authenticate_with_purposes(cookie, &PURPOSES, now)
    }
    pub(crate) fn authenticate_with_purposes(
        &self,
        cookie: &str,
        purposes: &[&str],
        now: DateTime<Utc>,
    ) -> Option<CookieTicket> {
        let plaintext = self.unprotect_payload(cookie, purposes)?;
        let ticket = read_ticket(&plaintext)?;
        if ticket
            .properties
            .get(".expires")
            .and_then(|s| property_date(s))
            .is_some_and(|expires| expires < now)
        {
            return None;
        }
        Some(ticket)
    }
    pub(crate) fn unprotect_payload(&self, cookie: &str, purposes: &[&str]) -> Option<Vec<u8>> {
        if cookie.len() > 131_072 {
            return None;
        }
        let bytes = URL_SAFE_NO_PAD.decode(cookie).ok()?;
        if bytes.len() < 100 || bytes[..4] != [9, 240, 201, 240] {
            return None;
        }
        let id = Uuid::from_bytes_le(bytes[4..20].try_into().ok()?);
        let key = self.keys.iter().find(|key| key.id == id)?;
        if key.revoked {
            return None;
        }
        let mut aad = bytes[..20].to_vec();
        aad.extend_from_slice(&(purposes.len() as u32).to_be_bytes());
        for purpose in purposes {
            write_string(&mut aad, purpose);
        }
        let derived = derive(&key.master, &aad, &context_header(), &bytes[20..36]);
        let mac_offset = bytes.len() - 32;
        let mut mac = <Hmac<Sha256> as KeyInit>::new_from_slice(&derived[32..]).ok()?;
        mac.update(&bytes[36..mac_offset]);
        mac.verify_slice(&bytes[mac_offset..]).ok()?;
        let plaintext = cbc::Decryptor::<Aes256>::new_from_slices(&derived[..32], &bytes[36..52])
            .ok()?
            .decrypt_padded_vec_mut::<Pkcs7>(&bytes[52..mac_offset])
            .ok()?;
        Some(plaintext)
    }

    /// Protect at response time using the latest cached default key.
    pub fn protect_renewal(
        &self,
        renewal: PendingRenewal,
        now: DateTime<Utc>,
    ) -> Result<RenewedCookie, &'static str> {
        self.protect_renewal_with_purposes(renewal, &PURPOSES, now)
    }

    pub fn protect_renewal_with_purposes(
        &self,
        renewal: PendingRenewal,
        purposes: &[&str],
        now: DateTime<Utc>,
    ) -> Result<RenewedCookie, &'static str> {
        Ok(RenewedCookie {
            value: self.protect_payload(&renewal.plaintext, purposes, now)?,
            expires: renewal.expires,
        })
    }
    pub(crate) fn protect_payload(
        &self,
        plaintext: &[u8],
        purposes: &[&str],
        now: DateTime<Utc>,
    ) -> Result<String, &'static str> {
        let key = &self.keys[self.default_index];
        if key.revoked || key.expiration <= now || key.activation > now {
            return Err("Cannot renew without a current unrevoked default key");
        }
        let mut output = vec![9, 240, 201, 240];
        output.extend_from_slice(&key.id.to_bytes_le());
        let mut aad = output.clone();
        aad.extend_from_slice(&(purposes.len() as u32).to_be_bytes());
        for purpose in purposes {
            write_string(&mut aad, purpose);
        }
        let mut random = [0u8; 32];
        OsRng
            .try_fill_bytes(&mut random)
            .map_err(|_| "Cookie renewal entropy unavailable")?;
        let derived = derive(&key.master, &aad, &context_header(), &random[..16]);
        output.extend_from_slice(&random);
        let ciphertext = cbc::Encryptor::<Aes256>::new_from_slices(&derived[..32], &random[16..])
            .map_err(|_| "Invalid cookie encryption parameters")?
            .encrypt_padded_vec_mut::<Pkcs7>(plaintext);
        output.extend_from_slice(&ciphertext);
        let mut mac = <Hmac<Sha256> as KeyInit>::new_from_slice(&derived[32..])
            .map_err(|_| "Invalid cookie authentication key")?;
        mac.update(&output[36..]);
        output.extend_from_slice(&mac.finalize().into_bytes());
        Ok(URL_SAFE_NO_PAD.encode(output))
    }
}

fn derive(key: &[u8], label: &[u8], header: &[u8], modifier: &[u8]) -> [u8; 64] {
    let mut mac =
        <Hmac<Sha512> as KeyInit>::new_from_slice(key).expect("HMAC accepts every key size");
    mac.update(&1u32.to_be_bytes());
    mac.update(label);
    mac.update(&[0]);
    mac.update(header);
    mac.update(modifier);
    mac.update(&512u32.to_be_bytes());
    mac.finalize().into_bytes().into()
}

fn context_header() -> Vec<u8> {
    let temporary = derive(&[], &[], &[], &[]);
    let mut header = vec![0, 0];
    for size in [32u32, 16, 32, 32] {
        header.extend_from_slice(&size.to_be_bytes());
    }
    header.extend_from_slice(
        &cbc::Encryptor::<Aes256>::new_from_slices(&temporary[..32], &[0; 16])
            .expect("fixed AES key and IV sizes")
            .encrypt_padded_vec_mut::<Pkcs7>(&[]),
    );
    let mac =
        <Hmac<Sha256> as KeyInit>::new_from_slice(&temporary[32..]).expect("fixed HMAC key size");
    header.extend_from_slice(&mac.finalize().into_bytes());
    header
}

fn write_string(output: &mut Vec<u8>, value: &str) {
    let mut n = value.len();
    while n >= 128 {
        output.push((n as u8) | 128);
        n >>= 7;
    }
    output.push(n as u8);
    output.extend_from_slice(value.as_bytes());
}

struct Reader<'a> {
    bytes: &'a [u8],
    offset: usize,
}
impl<'a> Reader<'a> {
    fn take(&mut self, n: usize) -> Option<&'a [u8]> {
        let end = self.offset.checked_add(n)?;
        let result = self.bytes.get(self.offset..end)?;
        self.offset = end;
        Some(result)
    }
    fn int(&mut self) -> Option<i32> {
        Some(i32::from_le_bytes(self.take(4)?.try_into().ok()?))
    }
    fn count(&mut self) -> Option<usize> {
        let count = usize::try_from(self.int()?).ok()?;
        (count <= self.bytes.len()).then_some(count)
    }
    fn boolean(&mut self) -> Option<bool> {
        Some(self.take(1)?[0] != 0)
    }
    fn string(&mut self) -> Option<String> {
        let mut n = 0usize;
        for shift in (0..35).step_by(7) {
            let byte = self.take(1)?[0];
            if shift == 28 && byte > 7 {
                return None;
            }
            n |= usize::from(byte & 127) << shift;
            if byte < 128 {
                return String::from_utf8(self.take(n)?.to_vec()).ok();
            }
        }
        None
    }
    fn default_string(&mut self, default: &str) -> Option<String> {
        let value = self.string()?;
        Some(if value == "\0" {
            default.to_owned()
        } else {
            value
        })
    }
    fn identity(&mut self, depth: usize) -> Option<CookieIdentity> {
        if depth > 16 {
            return None;
        }
        let authentication_type = self.string()?;
        let name_type = self.default_string(NAME)?;
        self.default_string(ROLE)?;
        let mut claims = Vec::new();
        let mut claim_issuers = Vec::new();
        for _ in 0..self.count()? {
            let kind = self.default_string(&name_type)?;
            let value = self.string()?;
            self.default_string("http://www.w3.org/2001/XMLSchema#string")?;
            let issuer = self.default_string("LOCAL AUTHORITY")?;
            self.default_string(&issuer)?;
            let mut property_keys = std::collections::BTreeSet::new();
            for _ in 0..self.count()? {
                if !property_keys.insert(self.string()?) {
                    return None;
                }
                self.string()?;
            }
            claims.push((kind, value));
            claim_issuers.push(issuer);
        }
        if self.boolean()? {
            self.string()?;
        }
        if self.boolean()? {
            self.identity(depth + 1)?;
        }
        Some(CookieIdentity {
            authentication_type,
            claims,
            claim_issuers,
        })
    }
}

pub struct KeyRing {
    keys: RwLock<Arc<AdminCookieKeys>>,
}

impl KeyRing {
    pub fn new(keys: AdminCookieKeys) -> Arc<Self> {
        Arc::new(Self {
            keys: RwLock::new(Arc::new(keys)),
        })
    }

    pub fn current(&self) -> Arc<AdminCookieKeys> {
        Arc::clone(&self.keys.read().expect("key ring lock"))
    }

    pub fn replace(&self, keys: AdminCookieKeys) {
        *self.keys.write().expect("key ring lock") = Arc::new(keys);
    }
}

fn refresh_interval() -> std::time::Duration {
    std::env::var("PASSI_DATAPROTECTION_REFRESH_SECONDS")
        .ok()
        .and_then(|value| value.parse::<u64>().ok())
        .filter(|seconds| (1..=3600).contains(seconds))
        .map(std::time::Duration::from_secs)
        .unwrap_or(std::time::Duration::from_secs(60))
}

const KEYS_QUERY: &str = "SELECT CASE WHEN octet_length(\"Xml\") <= 16384 THEN \"Xml\" END FROM \"DataProtectionKeys\" ORDER BY \"Id\" DESC LIMIT 32";
const KEY_LIFETIME_DAYS: i64 = 7;
const ROTATION_LEAD_HOURS: i64 = 48;
const ADVISORY_LOCK_ID: i64 = 0x5041_5353_4944_504b;

/// Inspects the latest repository XML records and returns a replacement `(FriendlyName, Xml)`
/// pair if no active or already-scheduled unrevoked key covers beyond the 48-hour lead window.
pub(crate) fn plan_rotation(
    records: &[String],
    now: DateTime<Utc>,
) -> Result<Option<(String, String)>, &'static str> {
    if records.len() > 32 {
        return Err("Unsupported cookie key repository size");
    }
    let lead_cutoff = now + chrono::Duration::hours(ROTATION_LEAD_HOURS);
    let mut revoked_ids = std::collections::BTreeSet::new();
    let mut global_cutoff: Option<DateTime<Utc>> = None;
    let mut max_activation: Option<DateTime<Utc>> = None;

    struct RawMeta {
        id: Uuid,
        creation: DateTime<Utc>,
        activation: DateTime<Utc>,
        expiration: DateTime<Utc>,
    }
    let mut metas = Vec::new();
    for xml in records {
        let document = parse_key_xml(xml)?;
        let root = document.root_element();
        match root.tag_name().name() {
            "key" => {
                if root.attribute("version") != Some("1") {
                    return Err("Unsupported cookie key record");
                }
                let id = root
                    .attribute("id")
                    .and_then(|id| Uuid::parse_str(id).ok())
                    .ok_or("Invalid cookie key identifier")?;
                let children = xml_children(
                    root,
                    &[
                        "creationDate",
                        "activationDate",
                        "expirationDate",
                        "descriptor",
                    ],
                )?;
                let parse_date = |node| -> Result<DateTime<Utc>, &'static str> {
                    DateTime::parse_from_rfc3339(xml_text(node)?)
                        .map(|d| d.with_timezone(&Utc))
                        .map_err(|_| "Invalid cookie key date")
                };
                let creation = parse_date(children[0])?;
                let activation = parse_date(children[1])?;
                let expiration = parse_date(children[2])?;
                max_activation = Some(max_activation.map_or(activation, |m| m.max(activation)));
                metas.push(RawMeta {
                    id,
                    creation,
                    activation,
                    expiration,
                });
            }
            "revocation" => {
                if root.attribute("version") != Some("1") {
                    return Err("Unsupported cookie revocation version");
                }
                let children = xml_children(root, &["revocationDate", "key", "reason"])?;
                let date = DateTime::parse_from_rfc3339(xml_text(children[0])?)
                    .map_err(|_| "Invalid cookie revocation date")?
                    .with_timezone(&Utc);
                let id = children[1]
                    .attribute("id")
                    .ok_or("Missing cookie revocation key")?;
                if id == "*" {
                    global_cutoff = Some(global_cutoff.map_or(date, |old| old.max(date)));
                } else {
                    let id = Uuid::parse_str(id).map_err(|_| "Invalid cookie revocation key")?;
                    revoked_ids.insert(id);
                }
            }
            _ => return Err("Unsupported cookie repository record"),
        }
    }

    let is_revoked = |m: &RawMeta| {
        revoked_ids.contains(&m.id) || global_cutoff.is_some_and(|cutoff| m.creation < cutoff)
    };
    let has_future_coverage = metas
        .iter()
        .any(|m| !is_revoked(m) && m.activation > now && m.expiration > lead_cutoff);
    let active_valid_beyond_lead = !records.is_empty()
        && AdminCookieKeys::from_records(records, now, true)
            .ok()
            .is_some_and(|ring| ring.keys[ring.default_index].expiration > lead_cutoff);

    if active_valid_beyond_lead || has_future_coverage {
        return Ok(None);
    }

    // Ensure the replacement activation timestamp is strictly greater than any existing key
    // without moving into the future relative to `now` unless a tie already sits at `now`.
    let activation = match max_activation {
        Some(m) if m >= now => return Ok(None),
        _ => now,
    };
    let expiration = activation + chrono::Duration::days(KEY_LIFETIME_DAYS);
    let id = Uuid::new_v4();
    let mut master = [0u8; 64];
    OsRng
        .try_fill_bytes(&mut master)
        .map_err(|_| "Data Protection key entropy unavailable")?;
    let xml = format_key_xml(id, activation, activation, expiration, &master);
    Ok(Some((format!("key-{id}"), xml)))
}

pub(crate) fn format_key_xml(
    id: Uuid,
    creation: DateTime<Utc>,
    activation: DateTime<Utc>,
    expiration: DateTime<Utc>,
    master: &[u8; 64],
) -> String {
    let creation_str = creation.to_rfc3339_opts(chrono::SecondsFormat::Micros, true);
    let activation_str = activation.to_rfc3339_opts(chrono::SecondsFormat::Micros, true);
    let expiration_str = expiration.to_rfc3339_opts(chrono::SecondsFormat::Micros, true);
    let master_b64 = STANDARD.encode(master);
    format!(
        "<key id=\"{id}\" version=\"1\">\
         <creationDate>{creation_str}</creationDate>\
         <activationDate>{activation_str}</activationDate>\
         <expirationDate>{expiration_str}</expirationDate>\
         <descriptor deserializerType=\"Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.ConfigurationModel.AuthenticatedEncryptorDescriptorDeserializer, Microsoft.AspNetCore.DataProtection, Version=10.0.0.0, Culture=neutral, PublicKeyToken=adb9793829ddae60\">\
           <descriptor>\
             <encryption algorithm=\"AES_256_CBC\"/>\
             <validation algorithm=\"HMACSHA256\"/>\
             <masterKey xmlns:p4=\"http://schemas.asp.net/2015/03/dataProtection\" p4:requiresEncryption=\"true\">\
               <value>{master_b64}</value>\
             </masterKey>\
           </descriptor>\
         </descriptor>\
       </key>"
    )
}

async fn read_key_records(rows: Vec<tokio_postgres::Row>) -> Result<Vec<String>, &'static str> {
    rows.iter()
        .map(|row| {
            row.get::<_, Option<String>>(0)
                .ok_or("Missing or oversized cookie key XML")
        })
        .collect()
}

/// Ensures `"DataProtectionKeys"` contains an unrevoked active key valid beyond the
/// 48-hour lead window, using a PostgreSQL transaction advisory lock across instances.
pub(crate) async fn ensure_active_key(
    client: &mut tokio_postgres::Client,
    now: DateTime<Utc>,
) -> Result<bool, &'static str> {
    let rows = client
        .query(KEYS_QUERY, &[])
        .await
        .map_err(|_| "Cannot read Data Protection keys")?;
    let records = read_key_records(rows).await?;
    if plan_rotation(&records, now)?.is_none() {
        return Ok(false);
    }

    let tx = client
        .transaction()
        .await
        .map_err(|_| "Cannot start Data Protection key rotation transaction")?;
    tx.execute("SELECT pg_advisory_xact_lock($1)", &[&ADVISORY_LOCK_ID])
        .await
        .map_err(|_| "Cannot lock Data Protection key rotation")?;
    let rows = tx
        .query(KEYS_QUERY, &[])
        .await
        .map_err(|_| "Cannot reload Data Protection keys under lock")?;
    let records = read_key_records(rows).await?;
    let inserted = match plan_rotation(&records, Utc::now())? {
        Some((friendly_name, xml)) => {
            tx.execute(
                "INSERT INTO \"DataProtectionKeys\" (\"FriendlyName\", \"Xml\") VALUES ($1, $2)",
                &[&friendly_name, &xml],
            )
            .await
            .map_err(|_| "Cannot insert rotated Data Protection key")?;
            true
        }
        None => false,
    };
    tx.commit()
        .await
        .map_err(|_| "Cannot commit Data Protection key rotation")?;
    Ok(inserted)
}

/// Refresh a production keyring from the Data Protection table. Failed reloads
/// keep the last complete ring; empty/invalid repositories are ignored.
pub fn spawn_refresh(postgres_url: String, query: &'static str, ring: Arc<KeyRing>) {
    spawn_refresh_with_rotation(postgres_url, query, ring, false);
}

/// Refreshes a production keyring and, when `rotate` is true, automatically generates
/// replacement Data Protection keys in PostgreSQL before the active key expires.
pub fn spawn_refresh_with_rotation(
    postgres_url: String,
    query: &'static str,
    ring: Arc<KeyRing>,
    rotate: bool,
) {
    tokio::spawn(async move {
        let interval = refresh_interval();
        loop {
            tokio::time::sleep(interval).await;
            let Ok((mut client, connection)) =
                tokio_postgres::connect(&postgres_url, tokio_postgres::NoTls).await
            else {
                continue;
            };
            tokio::spawn(async move {
                let _ = connection.await;
            });
            if rotate && let Ok(true) = ensure_active_key(&mut client, Utc::now()).await {
                eprintln!("{{\"level\":\"info\",\"event\":\"dataprotection_key_rotated\"}}");
            }
            let Ok(rows) = client.query(query, &[]).await else {
                continue;
            };
            let Ok(records) = read_key_records(rows).await else {
                continue;
            };
            if let Ok(keys) =
                AdminCookieKeys::from_database_records_for_refresh(&records, Utc::now())
            {
                ring.replace(keys);
            }
        }
    });
}

fn read_ticket(bytes: &[u8]) -> Option<CookieTicket> {
    let mut reader = Reader { bytes, offset: 0 };
    if reader.int()? != 5 {
        return None;
    }
    let scheme = reader.string()?; // Preserved by the refresh-ticket clone, not validated on read.
    let identity_start = reader.offset;
    let mut identities = Vec::new();
    for _ in 0..reader.count()? {
        identities.push(reader.identity(0)?);
    }
    let serialized_identities = bytes[identity_start..reader.offset].to_vec();
    if reader.int()? != 1 {
        return None;
    }
    let mut properties = BTreeMap::new();
    let mut property_order = Vec::new();
    for _ in 0..reader.count()? {
        let name = reader.string()?;
        property_order.push(name.clone());
        if properties.insert(name, reader.string()?).is_some() {
            return None;
        }
    }
    Some(CookieTicket {
        identities,
        properties,
        scheme,
        serialized_identities,
        property_order,
    })
}

pub fn auth_cookie_headers<F>(
    cookie_value: &str,
    expires: Option<DateTime<Utc>>,
    attributes_tail: &str,
    old_chunks: usize,
    mut has_old_chunk: F,
) -> Vec<String>
where
    F: FnMut(&str) -> bool,
{
    let name = ".AspNetCore.Cookies";
    let mut attributes = String::new();
    if let Some(expires) = expires {
        attributes.push_str(&format!(
            "; expires={}",
            expires.format("%a, %d %b %Y %H:%M:%S GMT")
        ));
    }
    attributes.push_str(attributes_tail);
    let template_len = name.len() + 1 + attributes.len();
    let chunk_size = 4050 - template_len - 3;
    let new_chunks = if template_len + cookie_value.len() >= 4050 {
        cookie_value.len().div_ceil(chunk_size)
    } else {
        0
    };
    let mut headers = Vec::new();
    for index in (new_chunks + 1)..=old_chunks {
        let key = format!("{name}C{index}");
        if !has_old_chunk(&key) {
            break;
        }
        headers.push(format!(
            "{key}=; expires=Thu, 01 Jan 1970 00:00:00 GMT{attributes_tail}"
        ));
    }
    if new_chunks == 0 {
        headers.push(format!("{name}={cookie_value}{attributes}"));
    } else {
        headers.push(format!("{name}=chunks-{new_chunks}{attributes}"));
        for (index, chunk) in cookie_value.as_bytes().chunks(chunk_size).enumerate() {
            let value = std::str::from_utf8(chunk).expect("base64 cookie is ASCII");
            headers.push(format!("{name}C{}={value}{attributes}", index + 1));
        }
    }
    headers
}

#[cfg(test)]
mod database_key_tests {
    use super::*;

    #[test]
    fn issued_web_cookie_matches_ticket_wire_format_and_is_purpose_isolated() {
        let now = Utc::now();
        let keys = AdminCookieKeys {
            keys: vec![StoredKey {
                id: Uuid::from_u128(1),
                master: vec![0x42; 64],
                creation: now - chrono::Duration::days(1),
                activation: now - chrono::Duration::days(1),
                expiration: now + chrono::Duration::days(1),
                revoked: false,
            }],
            default_index: 0,
        };
        let purposes = [
            "WebApp",
            "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware",
            "Cookies",
            "v2",
        ];
        let cookie = keys
            .issue_web_cookie(
                vec![(NAME.to_owned(), "Alice".to_owned())],
                BTreeMap::from([("x".to_owned(), "y".to_owned())]),
            )
            .unwrap();
        // Independent literal encoding of TicketSerializer v5: one default-name
        // claim, default value/issuer fields, no actor, PropertiesSerializer v1.
        let expected = [
            b"\x05\0\0\0\x07Cookies\x01\0\0\0".as_slice(),
            b"\x07Cookies\x01\0\x01\0\x01\0\0\0".as_slice(),
            b"\x01\0\x05Alice\x01\0\x01\0\x01\0\0\0\0\0".as_slice(),
            b"\0\0\x01\0\0\0\x01\0\0\0\x01x\x01y".as_slice(),
        ]
        .concat();
        assert_eq!(
            keys.unprotect_payload(&cookie, &purposes).unwrap(),
            expected
        );
        assert!(keys.authenticate(&cookie, now).is_none()); // PassiApp purpose.
        let ticket = keys
            .authenticate_with_purposes(&cookie, &purposes, now)
            .unwrap();
        assert_eq!(ticket.identities[0].authentication_type, "Cookies");
        assert_eq!(
            ticket.identities[0].claims,
            vec![(NAME.to_owned(), "Alice".to_owned())]
        );
        assert_eq!(ticket.identities[0].claim_issuers, vec!["LOCAL AUTHORITY"]);
        assert_eq!(
            ticket.properties,
            BTreeMap::from([("x".to_owned(), "y".to_owned())])
        );
    }

    fn xml() -> String {
        format!(
            r#"<key id="00112233-4455-6677-8899-aabbccddeeff" version="1"><creationDate>2026-01-02T00:00:00Z</creationDate><activationDate>2026-01-01T00:00:00Z</activationDate><expirationDate>2027-01-01T00:00:00Z</expirationDate><descriptor deserializerType="Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.ConfigurationModel.AuthenticatedEncryptorDescriptorDeserializer, Microsoft.AspNetCore.DataProtection, Version=10.0.0.0, Culture=neutral, PublicKeyToken=adb9793829ddae60"><descriptor><encryption algorithm="AES_256_CBC"/><validation algorithm="HMACSHA256"/><masterKey xmlns:p4="http://schemas.asp.net/2015/03/dataProtection" p4:requiresEncryption="true"><value>{}</value></masterKey></descriptor></descriptor></key>"#,
            STANDARD.encode([0u8; 64])
        )
    }
    fn load(xml: &str) -> Result<AdminCookieKeys, &'static str> {
        AdminCookieKeys::from_database_records(
            &[xml.to_owned()],
            DateTime::parse_from_rfc3339("2026-06-01T00:00:00Z")
                .unwrap()
                .with_timezone(&Utc),
        )
    }

    #[test]
    fn key_ring_swaps_complete_snapshots() {
        let ring = KeyRing::new(load(&xml()).unwrap());
        let old = Uuid::parse_str("00112233-4455-6677-8899-aabbccddeeff").unwrap();
        let new = Uuid::parse_str("11112233-4455-6677-8899-aabbccddeeff").unwrap();
        assert!(ring.current().contains_key(old));
        ring.replace(
            load(&xml().replace(
                "00112233-4455-6677-8899-aabbccddeeff",
                "11112233-4455-6677-8899-aabbccddeeff",
            ))
            .unwrap(),
        );
        assert!(!ring.current().contains_key(old));
        assert!(ring.current().contains_key(new));
    }

    #[test]
    fn loads_default_descriptor_without_requiring_creation_before_activation() {
        let keys = load(&xml()).unwrap();
        assert_eq!(keys.keys.len(), 1);
        assert_eq!(
            keys.keys[0].id.to_string(),
            "00112233-4455-6677-8899-aabbccddeeff"
        );
        assert_eq!(keys.keys[0].master.len(), 64);
    }
    #[test]
    fn rejects_dtd_even_empty_and_external_entities() {
        assert!(load(&format!("<!DOCTYPE key>{}", xml())).is_err());
        assert!(
            load(&format!(
                "<!DOCTYPE key [<!ENTITY x SYSTEM 'file:///nonexistent'>]>{}",
                xml()
            ))
            .is_err()
        );
    }
    #[test]
    fn rejects_malformed_oversized_and_duplicate_elements() {
        for value in [
            "<key>".to_owned(),
            " ".repeat(16385),
            xml().replace(
                "</key>",
                "<activationDate>2026-01-01T00:00:00Z</activationDate></key>",
            ),
            xml().replace("</masterKey>", "<value>AA==</value></masterKey>"),
        ] {
            assert!(load(&value).is_err());
        }
    }
    #[test]
    fn rejects_unsupported_crypto_encrypted_keys_namespaces_and_revocation() {
        for value in [
            xml().replace("AES_256_CBC", "AES_256_GCM"),
            xml().replace("HMACSHA256", "HMACSHA512"),
            xml().replace(
                "AuthenticatedEncryptorDescriptorDeserializer",
                "OtherDeserializer",
            ),
            xml().replace("<value>", "<encryptedSecret>"),
            xml().replace("<key ", "<key xmlns=\"urn:unknown\" "),
            "<revocation version=\"1\"/>".to_owned(),
        ] {
            assert!(load(&value).is_err());
        }
    }
    #[test]
    fn scheduled_future_key_is_ignored_but_retained_after_activation() {
        let future = current()
            .replace(
                "11112233-4455-6677-8899-aabbccddeeff",
                "22112233-4455-6677-8899-aabbccddeeff",
            )
            .replace("<activationDate>2026-05-01", "<activationDate>2028-05-01");
        let catalog = ring(vec![current(), future]).unwrap();
        assert_eq!(catalog.keys.len(), 1);
        assert_eq!(
            catalog.keys[catalog.default_index].id.to_string(),
            "11112233-4455-6677-8899-aabbccddeeff"
        );
    }

    #[test]
    fn rejects_future_or_expired_key_dates_and_bad_master_material() {
        for value in [
            xml().replace("2026-01-01T00:00:00Z", "2028-01-01T00:00:00Z"),
            xml().replace("2026-01-02T00:00:00Z", "2028-01-02T00:00:00Z"),
            xml().replace("2027-01-01T00:00:00Z", "2026-06-01T00:00:00Z"),
            xml().replace(&STANDARD.encode([0u8; 64]), "AA=="),
            xml().replace("00112233-4455-6677-8899-aabbccddeeff", "not-a-guid"),
        ] {
            assert!(load(&value).is_err());
        }
    }

    fn ring(records: Vec<String>) -> Result<AdminCookieKeys, &'static str> {
        AdminCookieKeys::from_database_records(
            &records,
            DateTime::parse_from_rfc3339("2026-06-01T00:00:00Z")
                .unwrap()
                .with_timezone(&Utc),
        )
    }
    fn current() -> String {
        xml()
            .replace(
                "00112233-4455-6677-8899-aabbccddeeff",
                "11112233-4455-6677-8899-aabbccddeeff",
            )
            .replace("<activationDate>2026-01-01", "<activationDate>2026-05-01")
    }
    fn revocation(id: &str) -> String {
        format!(
            r#"<revocation version="1"><revocationDate>2026-05-01T00:00:00Z</revocationDate><key id="{id}"/><reason>synthetic</reason></revocation>"#
        )
    }
    #[test]
    fn retains_expired_keys_and_applies_revocation_before_or_after_key() {
        let expired = xml().replace("2027-01-01T00:00:00Z", "2026-02-01T00:00:00Z");
        let catalog = ring(vec![current(), expired.clone()]).unwrap();
        assert_eq!(catalog.keys.len(), 2);
        assert_eq!(
            catalog.keys[catalog.default_index].id.to_string(),
            "11112233-4455-6677-8899-aabbccddeeff"
        );
        assert!(
            catalog
                .keys
                .iter()
                .any(|k| k.expiration.year() == 2026 && !k.revoked)
        );
        for records in [
            vec![
                revocation("00112233-4455-6677-8899-aabbccddeeff"),
                expired.clone(),
                current(),
            ],
            vec![
                current(),
                expired,
                revocation("00112233-4455-6677-8899-aabbccddeeff"),
            ],
        ] {
            let catalog = ring(records).unwrap();
            assert!(
                catalog
                    .keys
                    .iter()
                    .find(|k| k.id.to_string().starts_with("0011"))
                    .unwrap()
                    .revoked
            );
            assert!(!catalog.keys[catalog.default_index].revoked);
        }
    }
    #[test]
    fn refresh_ring_decrypts_but_never_issues_under_revoked_default() {
        let now = DateTime::parse_from_rfc3339("2026-06-01T00:00:00Z")
            .unwrap()
            .with_timezone(&Utc);
        let current_xml = current();
        let issued =
            AdminCookieKeys::from_database_records(std::slice::from_ref(&current_xml), now)
                .unwrap();
        let cookie = issued
            .issue_web_cookie(vec![(NAME.to_owned(), "Alice".to_owned())], BTreeMap::new())
            .unwrap();
        let refresh = AdminCookieKeys::from_database_records_for_refresh(
            &[
                current_xml,
                revocation("11112233-4455-6677-8899-aabbccddeeff"),
            ],
            now,
        )
        .unwrap();
        assert!(refresh.keys[refresh.default_index].revoked);
        assert!(
            refresh
                .authenticate_with_purposes(
                    &cookie,
                    &[
                        "WebApp",
                        "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware",
                        "Cookies",
                        "v2",
                    ],
                    now,
                )
                .is_none()
        );
        assert!(
            refresh
                .protect_payload(
                    b"x",
                    &[
                        "WebApp",
                        "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware",
                        "Cookies",
                        "v2",
                    ],
                    now,
                )
                .is_err()
        );
    }

    #[test]
    fn never_falls_back_behind_revoked_or_expired_newest_key() {
        assert!(
            ring(vec![
                xml(),
                current(),
                revocation("11112233-4455-6677-8899-aabbccddeeff")
            ])
            .is_err()
        );
        assert!(
            ring(vec![
                xml(),
                current().replace("2027-01-01T00:00:00Z", "2026-05-02T00:00:00Z")
            ])
            .is_err()
        );
    }
    #[test]
    fn rejects_invalid_revocations_duplicate_ids_and_activation_ties() {
        for record in [
            revocation("bad-guid"),
            revocation("00112233-4455-6677-8899-aabbccddeeff")
                .replace("2026-05-01T00:00:00Z", "not-a-date"),
            revocation("00112233-4455-6677-8899-aabbccddeeff").replace(
                "</revocation>",
                "<key id='00112233-4455-6677-8899-aabbccddeeff'/></revocation>",
            ),
        ] {
            assert!(ring(vec![current(), record]).is_err());
        }
        assert!(ring(vec![xml(), xml()]).is_err());
        assert!(
            ring(vec![
                xml(),
                xml().replace(
                    "00112233-4455-6677-8899-aabbccddeeff",
                    "11112233-4455-6677-8899-aabbccddeeff"
                )
            ])
            .is_err()
        );
        assert!(ring(vec![xml(); 33]).is_err());
    }

    fn global(date: &str) -> String {
        revocation("*").replace("2026-05-01T00:00:00Z", date)
    }
    fn newer_created() -> String {
        current().replace("<creationDate>2026-01-02", "<creationDate>2026-05-01")
    }

    #[test]
    fn global_cutoff_is_strict_and_latest_record_wins_in_either_order() {
        let older = xml()
            .replace(
                "00112233-4455-6677-8899-aabbccddeeff",
                "22112233-4455-6677-8899-aabbccddeeff",
            )
            .replace("<creationDate>2026-01-02", "<creationDate>2026-01-01");
        let latest = global("2026-01-02T00:00:00Z");
        let earliest = global("2025-01-01T00:00:00Z");
        for records in [
            vec![
                latest.clone(),
                earliest.clone(),
                older.clone(),
                xml(),
                newer_created(),
            ],
            vec![newer_created(), xml(), older, earliest, latest],
        ] {
            let catalog = ring(records).unwrap();
            assert!(
                catalog
                    .keys
                    .iter()
                    .find(|k| k.id.to_string().starts_with("2211"))
                    .unwrap()
                    .revoked
            );
            assert!(
                !catalog
                    .keys
                    .iter()
                    .find(|k| k.id.to_string().starts_with("0011"))
                    .unwrap()
                    .revoked
            );
            assert!(!catalog.keys[catalog.default_index].revoked);
        }
    }
    #[test]
    fn specific_revocation_unions_with_global_cutoff() {
        let catalog = ring(vec![
            newer_created(),
            xml(),
            global("2026-01-02T00:00:00Z"),
            revocation("00112233-4455-6677-8899-aabbccddeeff"),
        ])
        .unwrap();
        assert!(
            catalog
                .keys
                .iter()
                .find(|k| k.id.to_string().starts_with("0011"))
                .unwrap()
                .revoked
        );
        assert!(!catalog.keys[catalog.default_index].revoked);
    }
    #[test]
    fn future_global_cutoff_applies_immediately_and_blocks_default() {
        assert!(ring(vec![newer_created(), global("2028-01-01T00:00:00Z")]).is_err());
    }

    #[test]
    fn rotation_plan_generates_valid_xml_when_empty_expired_revoked_or_expiring_soon() {
        let now = DateTime::parse_from_rfc3339("2026-12-10T12:00:00Z")
            .unwrap()
            .with_timezone(&Utc);

        // Empty repository produces an initial valid 7-day key.
        let (name, generated) = plan_rotation(&[], now).unwrap().expect("initial key");
        assert!(name.starts_with("key-"));
        let ring = AdminCookieKeys::from_database_records(std::slice::from_ref(&generated), now)
            .expect("generated key loads");
        let protected = ring
            .protect_payload(b"hello", &PURPOSES, now)
            .expect("generated key encrypts");
        assert_eq!(
            ring.unprotect_payload(&protected, &PURPOSES).unwrap(),
            b"hello"
        );

        // Key valid for > 48h does not rotate early.
        assert!(
            plan_rotation(std::slice::from_ref(&generated), now)
                .unwrap()
                .is_none()
        );

        // Key with <= 48h remaining triggers replacement.
        let near_expiry = now + chrono::Duration::days(5) + chrono::Duration::hours(1);
        assert!(
            plan_rotation(std::slice::from_ref(&generated), near_expiry)
                .unwrap()
                .is_some()
        );

        // Revoked key triggers replacement immediately.
        let id = ring.keys[0].id.to_string();
        let revoked_records = vec![generated.clone(), revocation(&id)];
        assert!(
            plan_rotation(&revoked_records, now + chrono::Duration::seconds(1))
                .unwrap()
                .is_some()
        );
    }
}
