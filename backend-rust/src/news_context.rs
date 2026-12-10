//! Public context issuance using real WebApp Data Protection and antiforgery formats.
//! ASP.NET Core v10.0.0: DefaultAntiforgeryTokenSerializer, DefaultClaimUidExtractor,
//! AntiforgeryOptionsSetup. No fixture cookie/claim lookup is used for authentication.
use crate::admin_cookie::{AdminCookieKeys, CookieTicket, KeyRing};
use axum::{
    http::{HeaderMap, StatusCode, header},
    response::Response,
};
use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
use chrono::Utc;
use rsa::rand_core::{OsRng, RngCore};
use serde::Deserialize;
use sha2::{Digest, Sha256};
use std::sync::Arc;

const CSRF_PURPOSES: [&str; 2] = [
    "WebApp",
    "Microsoft.AspNetCore.Antiforgery.AntiforgeryToken.v1",
];
const AUTH_PURPOSES: [&str; 4] = [
    "WebApp",
    "Microsoft.AspNetCore.Authentication.Cookies.CookieAuthenticationMiddleware",
    "Cookies",
    "v2",
];
const EMAIL: &str = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/emailaddress";
const NAME_ID: &str = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/nameidentifier";
const UPN: &str = "http://schemas.xmlsoap.org/ws/2005/05/identity/claims/upn";
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct Config {
    application_name: String,
    key_source: String,
    scheme: String,
    auth_cookie_name: String,
    csrf_cookie_name: String,
    admin_emails: String,
}
#[derive(Clone, Copy)]
enum CsrfResponseShape {
    Context,
    SmartHome,
    BoardGames,
}
pub(crate) struct NewsContext {
    keys: Arc<KeyRing>,
    csrf_name: String,
    admins: Vec<String>,
}
impl NewsContext {
    pub(crate) fn issue_web_cookie(
        &self,
        claims: Vec<(String, String)>,
        properties: std::collections::BTreeMap<String, String>,
    ) -> Option<String> {
        self.keys.current().issue_web_cookie(claims, properties)
    }
    /// Saved authentication tokens belong to the authenticated ticket, not request headers.
    pub(crate) fn saved_access_token(&self, headers: &HeaderMap) -> Option<String> {
        let keys = self.keys.current();
        let ticket = cookie_auth(&keys, headers)?;
        ticket
            .identities
            .first()
            .filter(|i| !i.authentication_type.is_empty())?;
        ticket
            .properties
            .get(".Token.access_token")
            .filter(|v| !v.is_empty())
            .cloned()
    }
    /// WebApp ApiController projects only User.Identity, not all principal identities.
    pub(crate) fn user_identity(&self, headers: &HeaderMap) -> (bool, Vec<(String, String)>) {
        let keys = self.keys.current();
        let Some(identity) = cookie_auth(&keys, headers)
            .and_then(|ticket| ticket.identities.into_iter().next())
            .filter(|identity| !identity.authentication_type.is_empty())
        else {
            return (false, Vec::new());
        };
        (true, identity.claims)
    }
    /// Real cookie authentication followed by the same email precedence as NewsAdmins.
    pub(crate) fn admin_access(&self, headers: &HeaderMap) -> Option<bool> {
        self.admin_identity(headers).map(|(allowed, _)| allowed)
    }
    pub(crate) fn admin_identity(&self, headers: &HeaderMap) -> Option<(bool, Option<String>)> {
        let keys = self.keys.current();
        let ticket = cookie_auth(&keys, headers)?;
        if !ticket
            .identities
            .first()
            .is_some_and(|identity| !identity.authentication_type.is_empty())
        {
            return None;
        }
        let email = find_claim(&ticket, EMAIL).or_else(|| find_claim(&ticket, "email"));
        let allowed = email.is_some_and(|email| {
            self.admins
                .iter()
                .any(|admin| admin.eq_ignore_ascii_case(email))
        });
        Some((allowed, email.map(str::to_owned)))
    }
    pub(crate) async fn load(
        config: Config,
        database: &tokio_postgres::Client,
    ) -> Result<Self, &'static str> {
        Self::load_with_rotation(config, database, false).await
    }

    pub(crate) async fn load_production(
        config: Config,
        database: &mut tokio_postgres::Client,
    ) -> Result<Self, &'static str> {
        if crate::admin_cookie::ensure_active_key(database, Utc::now()).await? {
            crate::observability::event(
                "dataprotection_key_rotated",
                serde_json::json!({"scope": "webapp_startup"}),
            );
        }
        Self::load_with_rotation(config, database, true).await
    }

    async fn load_with_rotation(
        config: Config,
        database: &tokio_postgres::Client,
        _production: bool,
    ) -> Result<Self, &'static str> {
        let csrf_name = format!(
            ".AspNetCore.Antiforgery.{}",
            URL_SAFE_NO_PAD.encode(&Sha256::digest(b"WebApp")[..8])
        );
        if config.application_name != "WebApp"
            || config.key_source != "database"
            || config.scheme != "Cookies"
            || config.auth_cookie_name != ".AspNetCore.Cookies"
            || config.csrf_cookie_name != csrf_name
        {
            return Err("Unsupported News context configuration");
        }
        let rows=database.query("SELECT CASE WHEN octet_length(\"Xml\") <= 16384 THEN \"Xml\" END FROM \"DataProtectionKeys\" ORDER BY \"Id\" DESC LIMIT 32",&[]).await.map_err(|_|"Cannot load News protection keys")?;
        let records = rows
            .iter()
            .map(|r| {
                r.get::<_, Option<String>>(0)
                    .ok_or("Oversized News key XML")
            })
            .collect::<Result<Vec<_>, _>>()?;
        let keys = KeyRing::new(AdminCookieKeys::from_database_records(
            &records,
            Utc::now(),
        )?);
        Ok(Self {
            keys,
            csrf_name,
            admins: config
                .admin_emails
                .split([',', ';'])
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .map(str::to_owned)
                .collect(),
        })
    }
    pub(crate) fn enable_refresh(&self, postgres_url: String) {
        const QUERY: &str = "SELECT CASE WHEN octet_length(\"Xml\") <= 16384 THEN \"Xml\" END FROM \"DataProtectionKeys\" ORDER BY \"Id\" DESC LIMIT 32";
        crate::admin_cookie::spawn_refresh_with_rotation(
            postgres_url,
            QUERY,
            Arc::clone(&self.keys),
            true,
        );
    }
    pub(crate) fn validate(&self, headers: &HeaderMap, request: &str) -> bool {
        let keys = self.keys.current();
        let Some(cookie) = cookie(headers, &self.csrf_name)
            .and_then(|v| keys.unprotect_payload(&v, &CSRF_PURPOSES))
        else {
            return false;
        };
        let Some(token) = keys.unprotect_payload(request, &CSRF_PURPOSES) else {
            return false;
        };
        if cookie.len() != 18
            || cookie[0] != 1
            || cookie[17] == 0
            || token.len() < 21
            || token[0] != 1
            || token[17] != 0
            || cookie[1..17] != token[1..17]
        {
            return false;
        }
        let ticket = cookie_auth(&keys, headers);
        let current_uid = ticket.as_ref().and_then(claim_uid);
        let mut position = 19;
        if token[18] != 0 {
            if token.len() < 52
                || current_uid.as_ref().map(|u| u.as_slice()) != Some(&token[19..51])
            {
                return false;
            }
            position = 51;
        } else {
            if current_uid.is_some() {
                return false;
            }
            let Some(username) = token_string(&token, &mut position) else {
                return false;
            };
            // Supported cookie identities use claims-based UIDs; anonymous tokens have empty usernames.
            if !username.is_empty() {
                return false;
            }
        }
        token_string(&token, &mut position).is_some_and(|s| s.is_empty()) && position == token.len()
    }
    pub(crate) fn csrf_cookie_digest(&self, headers: &HeaderMap) -> Option<String> {
        let value = cookie(headers, &self.csrf_name)?;
        if value.is_empty() {
            return None;
        }
        Some(
            Sha256::digest(value.as_bytes())
                .iter()
                .map(|b| format!("{b:02X}"))
                .collect(),
        )
    }
    pub(crate) fn board_game_token_response(
        &self,
        headers: &HeaderMap,
    ) -> Result<Response, &'static str> {
        self.response_shape(headers, None, CsrfResponseShape::BoardGames)
    }
    pub(crate) fn response(&self, headers: &HeaderMap) -> Result<Response, &'static str> {
        self.response_with_discovery(headers, None)
    }
    pub(crate) fn response_with_discovery(
        &self,
        headers: &HeaderMap,
        discovery: Option<&str>,
    ) -> Result<Response, &'static str> {
        self.response_shape(headers, discovery, CsrfResponseShape::Context)
    }
    pub(crate) fn smart_home_response(
        &self,
        headers: &HeaderMap,
    ) -> Result<Response, &'static str> {
        self.response_shape(headers, None, CsrfResponseShape::SmartHome)
    }
    fn response_shape(
        &self,
        headers: &HeaderMap,
        discovery: Option<&str>,
        shape: CsrfResponseShape,
    ) -> Result<Response, &'static str> {
        let now = Utc::now();
        let keys = self.keys.current();
        let ticket = cookie(headers, ".AspNetCore.Cookies")
            .and_then(|v| keys.authenticate_with_purposes(&v, &AUTH_PURPOSES, now));
        let authenticated = ticket
            .as_ref()
            .and_then(|t| t.identities.first())
            .is_some_and(|i| !i.authentication_type.is_empty());
        let email = ticket
            .as_ref()
            .and_then(|t| find_claim(t, EMAIL).or_else(|| find_claim(t, "email")));
        let is_admin = authenticated
            && email.is_some_and(|email| self.admins.iter().any(|a| a.eq_ignore_ascii_case(email)));
        let existing = cookie(headers, &self.csrf_name)
            .and_then(|v| keys.unprotect_payload(&v, &CSRF_PURPOSES))
            .filter(|v| v.len() == 18 && v[0] == 1 && v[17] != 0);
        let fresh = existing.is_none();
        let security = if let Some(token) = existing {
            token[1..17].to_vec()
        } else {
            let mut bytes = [0u8; 16];
            OsRng
                .try_fill_bytes(&mut bytes)
                .map_err(|_| "Antiforgery entropy unavailable")?;
            bytes.to_vec()
        };
        let mut request = vec![1];
        request.extend_from_slice(&security);
        request.push(0);
        if let Some(uid) = ticket.as_ref().and_then(claim_uid) {
            request.push(1);
            request.extend_from_slice(&uid)
        } else {
            if ticket.as_ref().is_some_and(|t| {
                t.identities
                    .iter()
                    .any(|i| !i.authentication_type.is_empty())
            }) {
                return Err("Authenticated identity has no antiforgery identifier");
            }
            request.extend_from_slice(&[0, 0]);
        }
        request.push(0); // Default additional-data provider emits the empty string.
        let token = keys.protect_payload(&request, &CSRF_PURPOSES, now)?;
        let body = match shape {
            CsrfResponseShape::SmartHome => serde_json::json!({"token":token}),
            CsrfResponseShape::BoardGames => {
                serde_json::json!({"csrfToken":token,"csrfHeaderName":"RequestVerificationToken"})
            }
            CsrfResponseShape::Context => {
                if let Some(discovery) = discovery {
                    serde_json::json!({"csrfToken":token,"csrfHeaderName":"RequestVerificationToken","discoveryUrl":discovery})
                } else {
                    serde_json::json!({"csrfToken":token,"csrfHeaderName":"RequestVerificationToken","isAdmin":is_admin})
                }
            }
        };
        let mut response = crate::http_format::json(StatusCode::OK, body, headers);
        response
            .headers_mut()
            .insert(header::CACHE_CONTROL, "no-store, no-cache".parse().unwrap());
        response
            .headers_mut()
            .insert(header::PRAGMA, "no-cache".parse().unwrap());
        if fresh {
            let mut plain = vec![1];
            plain.extend_from_slice(&security);
            plain.push(1);
            let protected = keys.protect_payload(&plain, &CSRF_PURPOSES, now)?;
            response.headers_mut().insert(
                header::SET_COOKIE,
                format!(
                    "{}={}; path=/; secure; samesite=strict; httponly",
                    self.csrf_name, protected
                )
                .parse()
                .map_err(|_| "Invalid antiforgery cookie")?,
            );
            response
                .headers_mut()
                .insert(header::X_FRAME_OPTIONS, "SAMEORIGIN".parse().unwrap());
        }
        Ok(response)
    }
}
fn cookie(headers: &HeaderMap, name: &str) -> Option<String> {
    let raw = |name: &str| {
        headers
            .get_all(header::COOKIE)
            .iter()
            .filter_map(|v| v.to_str().ok())
            .flat_map(|v| v.split(';'))
            .filter_map(|v| v.trim().split_once('='))
            .rfind(|(k, _)| k.eq_ignore_ascii_case(name))
            .map(|(_, v)| v.trim_matches('"').to_owned())
    };
    let value = raw(name)?;
    if name == ".AspNetCore.Cookies"
        && let Some(count) = value
            .strip_prefix("chunks-")
            .and_then(|v| v.parse::<usize>().ok())
        && count > 0
        && count <= 100
    {
        let mut joined = String::new();
        for index in 1..=count {
            let chunk = raw(&format!("{name}C{index}"))?;
            if chunk.is_empty() {
                return None;
            }
            joined.push_str(&chunk);
        }
        return Some(joined);
    }
    Some(value)
}
fn find_claim<'a>(ticket: &'a CookieTicket, name: &str) -> Option<&'a str> {
    ticket
        .identities
        .iter()
        .flat_map(|i| &i.claims)
        .find(|(k, _)| k.eq_ignore_ascii_case(name))
        .map(|(_, v)| v.as_str())
}
fn write_string(bytes: &mut Vec<u8>, s: &str) {
    let mut size = s.len();
    while size >= 128 {
        bytes.push((size as u8) | 128);
        size >>= 7
    }
    bytes.push(size as u8);
    bytes.extend_from_slice(s.as_bytes())
}
fn claim_uid(ticket: &CookieTicket) -> Option<[u8; 32]> {
    let mut selected = Vec::new();
    for identity in ticket
        .identities
        .iter()
        .filter(|i| !i.authentication_type.is_empty())
    {
        for name in ["sub", NAME_ID, UPN] {
            if let Some((index, (kind, value))) = identity
                .claims
                .iter()
                .enumerate()
                .find(|(_, (k, _))| k == name)
                && !value.is_empty()
            {
                selected.push((kind, value, &identity.claim_issuers[index]));
                break;
            }
        }
        if !selected.is_empty() {
            break;
        }
    }
    if selected.is_empty() {
        for identity in ticket
            .identities
            .iter()
            .filter(|i| !i.authentication_type.is_empty())
        {
            for (index, (kind, value)) in identity.claims.iter().enumerate() {
                selected.push((kind, value, &identity.claim_issuers[index]))
            }
        }
        selected.sort_by(|a, b| a.0.encode_utf16().cmp(b.0.encode_utf16()));
    }
    if selected.is_empty() {
        return None;
    }
    let mut bytes = Vec::new();
    for (kind, value, issuer) in selected {
        for s in [kind, value, issuer] {
            write_string(&mut bytes, s)
        }
    }
    Some(Sha256::digest(bytes).into())
}

fn cookie_auth(keys: &AdminCookieKeys, headers: &HeaderMap) -> Option<CookieTicket> {
    cookie(headers, ".AspNetCore.Cookies")
        .and_then(|v| keys.authenticate_with_purposes(&v, &AUTH_PURPOSES, Utc::now()))
}
fn token_string<'a>(bytes: &'a [u8], position: &mut usize) -> Option<&'a str> {
    let mut length = 0usize;
    for shift in (0..35).step_by(7) {
        let value = *bytes.get(*position)?;
        *position += 1;
        if shift == 28 && value > 7 {
            return None;
        }
        length |= usize::from(value & 127) << shift;
        if value & 128 == 0 {
            let end = position.checked_add(length)?;
            let result = std::str::from_utf8(bytes.get(*position..end)?).ok()?;
            *position = end;
            return Some(result);
        }
    }
    None
}
