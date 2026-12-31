//! MVC-compatible input behavior for the characterized session DTOs.
use axum::{
    body::{Body, to_bytes},
    http::{HeaderMap, StatusCode, header},
    response::Response,
};
use serde::{
    Deserialize, Deserializer,
    de::{Error as _, MapAccess, Visitor},
};
use serde_json::json;
use uuid::Uuid;

#[derive(Default)]
pub(crate) struct SyncAccounts {
    pub device_id: Option<String>,
    pub guids: Option<Vec<Option<String>>>,
}

#[derive(Default)]
pub(crate) struct ClientRegistration {
    pub display_name: Option<String>,
    pub client_type: Option<String>,
    pub redirect_uris: Option<Vec<Option<String>>>,
}

impl<'de> Deserialize<'de> for ClientRegistration {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = ClientRegistration;
            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("a client registration")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = ClientRegistration::default();
                while let Some(key) = map.next_key::<String>()? {
                    match key.to_ascii_lowercase().as_str() {
                        "displayname" => value.display_name = map.next_value()?,
                        "clienttype" => value.client_type = map.next_value()?,
                        "redirecturis" => value.redirect_uris = map.next_value()?,
                        _ => {
                            map.next_value::<BoundedIgnored>()?;
                        }
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

#[derive(Default)]
pub(crate) struct ClientUpdate {
    pub display_name: Option<String>,
    pub redirect_uris: Option<Vec<Option<String>>>,
}

impl<'de> Deserialize<'de> for ClientUpdate {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = ClientUpdate;
            fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                f.write_str("a client update")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = ClientUpdate::default();
                while let Some(key) = map.next_key::<String>()? {
                    match key.to_ascii_lowercase().as_str() {
                        "displayname" => value.display_name = map.next_value()?,
                        "redirecturis" => value.redirect_uris = map.next_value()?,
                        _ => {
                            map.next_value::<BoundedIgnored>()?;
                        }
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

#[derive(Default)]
pub(crate) struct ActiveSession {
    pub device_id: Option<String>,
}

#[derive(Default)]
pub(crate) struct TokenUpdate {
    pub device_id: Option<String>,
    pub token: Option<String>,
    pub platform: Option<String>,
}

#[derive(Default)]
pub(crate) struct SignupConfirm {
    pub email: Option<String>,
    pub code: Option<String>,
    pub public_cert: Option<String>,
    pub guid: Option<String>,
    pub device_id: Option<String>,
}

impl<'de> Deserialize<'de> for SignupConfirm {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = SignupConfirm;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("a signup confirmation")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = SignupConfirm::default();
                while let Some(key) = map.next_key::<String>()? {
                    match key.to_ascii_lowercase().as_str() {
                        "email" => value.email = map.next_value()?,
                        "code" => value.code = map.next_value()?,
                        "publiccert" => value.public_cert = map.next_value()?,
                        "guid" => value.guid = map.next_value()?,
                        "deviceid" => value.device_id = map.next_value()?,
                        _ => {
                            map.next_value::<BoundedIgnored>()?;
                        }
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

impl SignupConfirm {
    pub(crate) fn validate(&self, headers: &HeaderMap) -> Option<Response> {
        required_strings(
            &[
                ("Email", &self.email),
                ("Code", &self.code),
                ("PublicCert", &self.public_cert),
                ("Guid", &self.guid),
                ("DeviceId", &self.device_id),
            ],
            headers,
        )
    }
}

#[derive(Default)]
pub(crate) struct SignupOAuthConfirm {
    pub email: Option<String>,
    pub oauth_ticket: Option<String>,
    pub public_cert: Option<String>,
    pub guid: Option<String>,
    pub device_id: Option<String>,
}

impl<'de> Deserialize<'de> for SignupOAuthConfirm {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = SignupOAuthConfirm;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("an OAuth signup confirmation")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = SignupOAuthConfirm::default();
                while let Some(key) = map.next_key::<String>()? {
                    match key.to_ascii_lowercase().as_str() {
                        "email" => value.email = map.next_value()?,
                        "oauthticket" => value.oauth_ticket = map.next_value()?,
                        "publiccert" => value.public_cert = map.next_value()?,
                        "guid" => value.guid = map.next_value()?,
                        "deviceid" => value.device_id = map.next_value()?,
                        _ => {
                            map.next_value::<BoundedIgnored>()?;
                        }
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

impl SignupOAuthConfirm {
    pub(crate) fn validate(&self, headers: &HeaderMap) -> Option<Response> {
        required_strings(
            &[
                ("Email", &self.email),
                ("OAuthTicket", &self.oauth_ticket),
                ("PublicCert", &self.public_cert),
                ("Guid", &self.guid),
                ("DeviceId", &self.device_id),
            ],
            headers,
        )
    }
}

#[derive(Default)]
pub(crate) struct SignupCode {
    pub email: Option<String>,
    pub device_id: Option<String>,
    pub user_guid: Option<Uuid>,
}

impl<'de> Deserialize<'de> for SignupCode {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = SignupCode;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("a signup code request")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = SignupCode::default();
                while let Some(key) = map.next_key::<String>()? {
                    match key.to_ascii_lowercase().as_str() {
                        "email" => value.email = map.next_value()?,
                        "deviceid" => value.device_id = map.next_value()?,
                        "userguid" => {
                            value.user_guid = map.next_value::<Option<JsonGuid>>()?.map(|v| v.0)
                        }
                        _ => {
                            map.next_value::<BoundedIgnored>()?;
                        }
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

impl SignupCode {
    pub(crate) fn validate(&self, headers: &HeaderMap) -> Option<Response> {
        let mut errors = serde_json::Map::new();
        if self.device_id.as_ref().is_none_or(|v| v.trim().is_empty()) {
            errors.insert(
                "DeviceId".into(),
                json!(["The DeviceId field is required."]),
            );
        }
        if self.user_guid.is_none() {
            errors.insert(
                "UserGuid".into(),
                json!(["The UserGuid field is required."]),
            );
        }
        // EmailAddressAttribute permits null and deliberately does not enforce RFC syntax.
        if self.email.as_ref().is_some_and(|email| {
            email.contains(['\r', '\n'])
                || !email.split_once('@').is_some_and(|(left, right)| {
                    !left.is_empty() && !right.is_empty() && !right.contains('@')
                })
        }) {
            errors.insert(
                "Email".into(),
                json!(["The Email field is not a valid e-mail address."]),
            );
        }
        validation_errors(errors, headers)
    }
}

#[derive(Default)]
pub(crate) struct SignupCheck {
    pub username: Option<String>,
    pub code: Option<String>,
}

impl<'de> Deserialize<'de> for SignupCheck {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = SignupCheck;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("a signup code check")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = SignupCheck::default();
                while let Some(key) = map.next_key::<String>()? {
                    match key.to_ascii_lowercase().as_str() {
                        "username" => value.username = map.next_value()?,
                        "code" => value.code = map.next_value()?,
                        _ => {
                            map.next_value::<BoundedIgnored>()?;
                        }
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

impl SignupCheck {
    pub(crate) fn validate(&self, headers: &HeaderMap) -> Option<Response> {
        required_strings(
            &[("Username", &self.username), ("Code", &self.code)],
            headers,
        )
    }
}

#[derive(Default)]
pub(crate) struct CertificateUpdate {
    pub public_cert: Option<String>,
    pub parent_cert_thumbprint: Option<String>,
    pub parent_cert_hash_signature: Option<String>,
    pub device_id: Option<String>,
}

impl<'de> Deserialize<'de> for CertificateUpdate {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = CertificateUpdate;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("a certificate update")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = CertificateUpdate::default();
                while let Some(key) = map.next_key::<String>()? {
                    match key.to_ascii_lowercase().as_str() {
                        "publiccert" => value.public_cert = map.next_value()?,
                        "parentcertthumbprint" => {
                            value.parent_cert_thumbprint = map.next_value()?
                        }
                        "parentcerthashsignature" => {
                            value.parent_cert_hash_signature = map.next_value()?
                        }
                        "deviceid" => value.device_id = map.next_value()?,
                        _ => {
                            map.next_value::<BoundedIgnored>()?;
                        }
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

impl CertificateUpdate {
    pub(crate) fn validate(&self, headers: &HeaderMap) -> Option<Response> {
        required_strings(
            &[
                ("PublicCert", &self.public_cert),
                ("ParentCertThumbprint", &self.parent_cert_thumbprint),
                ("ParentCertHashSignature", &self.parent_cert_hash_signature),
                ("DeviceId", &self.device_id),
            ],
            headers,
        )
    }
}

impl<'de> Deserialize<'de> for TokenUpdate {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = TokenUpdate;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("a device token update")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = TokenUpdate::default();
                while let Some(key) = map.next_key::<String>()? {
                    match key.to_ascii_lowercase().as_str() {
                        "deviceid" => value.device_id = map.next_value()?,
                        "token" => value.token = map.next_value()?,
                        "platform" => value.platform = map.next_value()?,
                        _ => {
                            map.next_value::<BoundedIgnored>()?;
                        }
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

impl TokenUpdate {
    pub(crate) fn validate(&self, headers: &HeaderMap) -> Option<Response> {
        required_strings(
            &[
                ("Token", &self.token),
                ("DeviceId", &self.device_id),
                ("Platform", &self.platform),
            ],
            headers,
        )
    }
}

#[derive(Default)]
pub(crate) struct Authorize {
    pub session_id: Uuid,
    pub signed_hash: Option<String>,
    pub public_cert_thumbprint: Option<String>,
}

#[derive(Default)]
pub(crate) struct ManageDevices {
    pub account_guid: Uuid,
    pub thumbprint: Option<String>,
    pub current_device_id: Option<String>,
}

impl<'de> Deserialize<'de> for ManageDevices {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = ManageDevices;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("a device management request")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = ManageDevices::default();
                while let Some(key) = map.next_key::<String>()? {
                    match key.to_ascii_lowercase().as_str() {
                        "accountguid" => value.account_guid = map.next_value::<JsonGuid>()?.0,
                        "thumbprint" => value.thumbprint = map.next_value()?,
                        "currentdeviceid" => value.current_device_id = map.next_value()?,
                        _ => {
                            map.next_value::<BoundedIgnored>()?;
                        }
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

#[derive(Default)]
pub(crate) struct Start {
    pub username: Option<String>,
    pub client_id: Option<String>,
    pub random_string: Option<String>,
    pub return_url: Option<String>,
    pub check_color: i32,
    pub check_number: Option<i32>,
}

// MVC's web defaults allow quoted integers for numeric properties, but its
// default enum converter still requires a numeric JSON token for CheckColor.
struct WebInt(i32);
impl<'de> Deserialize<'de> for WebInt {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Number;
        impl Visitor<'_> for Number {
            type Value = WebInt;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("an Int32 number or numeric string")
            }
            fn visit_i64<E: serde::de::Error>(self, value: i64) -> Result<WebInt, E> {
                i32::try_from(value).map(WebInt).map_err(E::custom)
            }
            fn visit_u64<E: serde::de::Error>(self, value: u64) -> Result<WebInt, E> {
                i32::try_from(value).map(WebInt).map_err(E::custom)
            }
            fn visit_str<E: serde::de::Error>(self, value: &str) -> Result<WebInt, E> {
                let digits = value.strip_prefix(['-', '+']).unwrap_or(value);
                if digits.is_empty() || !digits.bytes().all(|c| c.is_ascii_digit()) {
                    return Err(E::custom("Invalid Int32 string"));
                }
                value.parse().map(WebInt).map_err(E::custom)
            }
        }
        deserializer.deserialize_any(Number)
    }
}

impl Start {
    pub(crate) fn validate(&self, headers: &HeaderMap) -> Option<Response> {
        required_strings(
            &[
                ("Username", &self.username),
                ("ClientId", &self.client_id),
                ("RandomString", &self.random_string),
                ("ReturnUrl", &self.return_url),
            ],
            headers,
        )
    }
}

fn required_strings(fields: &[(&str, &Option<String>)], headers: &HeaderMap) -> Option<Response> {
    let mut errors = serde_json::Map::new();
    for &(name, value) in fields {
        if value.as_ref().is_none_or(|value| value.trim().is_empty()) {
            errors.insert(
                name.into(),
                json!([format!("The {name} field is required.")]),
            );
        }
    }
    validation_errors(errors, headers)
}

fn validation_errors(
    errors: serde_json::Map<String, serde_json::Value>,
    headers: &HeaderMap,
) -> Option<Response> {
    if errors.is_empty() {
        return None;
    }
    Some(crate::http_format::encoded(
        StatusCode::BAD_REQUEST,
        json!({
            "type":"https://tools.ietf.org/html/rfc9110#section-15.5.1",
            "title":"One or more validation errors occurred.",
            "status":400,"errors":errors,"traceId":Uuid::new_v4().to_string()
        })
        .to_string(),
        "application/problem+json",
        headers,
    ))
}

impl<'de> Deserialize<'de> for Start {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = Start;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("a login start request")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = Start::default();
                while let Some(key) = map.next_key::<String>()? {
                    match key.to_ascii_lowercase().as_str() {
                        "username" => value.username = map.next_value()?,
                        "clientid" => value.client_id = map.next_value()?,
                        "randomstring" => value.random_string = map.next_value()?,
                        "returnurl" => value.return_url = map.next_value()?,
                        "checkcolor" => value.check_color = map.next_value()?,
                        "checknumber" => {
                            value.check_number = map.next_value::<Option<WebInt>>()?.map(|n| n.0)
                        }
                        _ => {
                            map.next_value::<BoundedIgnored>()?;
                        }
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

struct JsonGuid(Uuid);
impl<'de> Deserialize<'de> for JsonGuid {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let value = String::deserialize(deserializer)?;
        // System.Text.Json requires the D format; query GUID binding is broader.
        if value.len() != 36 {
            return Err(D::Error::custom("Invalid GUID."));
        }
        Uuid::parse_str(&value).map(Self).map_err(D::Error::custom)
    }
}

impl<'de> Deserialize<'de> for Authorize {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = Authorize;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("an authorization request")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = Authorize::default();
                while let Some(key) = map.next_key::<String>()? {
                    if key.eq_ignore_ascii_case("sessionId") {
                        value.session_id = map.next_value::<JsonGuid>()?.0;
                    } else if key.eq_ignore_ascii_case("signedHash") {
                        value.signed_hash = map.next_value()?;
                    } else if key.eq_ignore_ascii_case("publicCertThumbprint") {
                        value.public_cert_thumbprint = map.next_value()?;
                    } else {
                        map.next_value::<BoundedIgnored>()?;
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

impl<'de> Deserialize<'de> for ActiveSession {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = ActiveSession;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("an active session request")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = ActiveSession::default();
                while let Some(key) = map.next_key::<String>()? {
                    if key.eq_ignore_ascii_case("deviceId") {
                        value.device_id = map.next_value()?;
                    } else {
                        map.next_value::<BoundedIgnored>()?;
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

// MVC limits the whole DTO to 32 containers. Inspect each unknown value in wire
// order, retaining the property's error path and avoiding recursive allocations.
struct BoundedIgnored;
impl<'de> Deserialize<'de> for BoundedIgnored {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let raw = <&'de serde_json::value::RawValue>::deserialize(deserializer)?;
        let (mut depth, mut quoted, mut escaped) = (1_u32, false, false);
        for byte in raw.get().bytes() {
            if quoted {
                if escaped {
                    escaped = false;
                } else if byte == b'\\' {
                    escaped = true;
                } else if byte == b'"' {
                    quoted = false;
                }
            } else {
                match byte {
                    b'"' => quoted = true,
                    b'[' | b'{' => {
                        depth += 1;
                        if depth > 32 {
                            return Err(D::Error::custom("Maximum JSON depth exceeded."));
                        }
                    }
                    b']' | b'}' => depth -= 1,
                    _ => {}
                }
            }
        }
        Ok(Self)
    }
}

impl<'de> Deserialize<'de> for SyncAccounts {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        struct Object;
        impl<'de> Visitor<'de> for Object {
            type Value = SyncAccounts;
            fn expecting(&self, formatter: &mut std::fmt::Formatter) -> std::fmt::Result {
                formatter.write_str("an account synchronization object")
            }
            fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                let mut value = SyncAccounts::default();
                while let Some(key) = map.next_key::<String>()? {
                    // Visit in wire order: converting to a map first loses duplicate-key chronology.
                    if key.eq_ignore_ascii_case("deviceId") {
                        value.device_id = map.next_value()?;
                    } else if key.eq_ignore_ascii_case("guids") {
                        value.guids = map.next_value()?;
                    } else {
                        map.next_value::<BoundedIgnored>()?;
                    }
                }
                Ok(value)
            }
        }
        deserializer.deserialize_map(Object)
    }
}

fn problem(status: StatusCode, error: Option<(&str, &str)>, headers: &HeaderMap) -> Response {
    let validation = status == StatusCode::BAD_REQUEST;
    let mut value = json!({
        "type": if validation { "https://tools.ietf.org/html/rfc9110#section-15.5.1" } else { "https://tools.ietf.org/html/rfc9110#section-15.5.16" },
        "title": if validation { "One or more validation errors occurred." } else { "Unsupported Media Type" },
        "status": status.as_u16(),
        "traceId": Uuid::new_v4().to_string()
    });
    if let Some((path, message)) = error {
        value["errors"] = json!({path: [message]});
    }
    crate::http_format::encoded(
        status,
        value.to_string(),
        "application/problem+json",
        headers,
    )
}

pub(crate) async fn json_body<T: serde::de::DeserializeOwned>(
    body: Body,
    headers: &HeaderMap,
) -> Result<T, Response> {
    let unsupported = || problem(StatusCode::UNSUPPORTED_MEDIA_TYPE, None, headers);
    let invalid = |path: &str| {
        problem(
            StatusCode::BAD_REQUEST,
            Some((path, "Invalid JSON request body.")),
            headers,
        )
    };
    let empty = || {
        problem(
            StatusCode::BAD_REQUEST,
            Some(("", "A non-empty request body is required.")),
            headers,
        )
    };
    let content_type = headers
        .get(header::CONTENT_TYPE)
        .and_then(|v| v.to_str().ok())
        .ok_or_else(unsupported)?;
    let mut parts = content_type.split(';');
    let media = parts.next().unwrap_or("").trim().to_ascii_lowercase();
    if media != "application/json"
        && media != "text/json"
        && !(media.starts_with("application/") && media.ends_with("+json"))
    {
        return Err(unsupported());
    }
    let mut utf16 = false;
    for parameter in parts {
        if let Some((name, value)) = parameter.split_once('=')
            && name.trim().eq_ignore_ascii_case("charset")
        {
            utf16 = match value.trim().trim_matches('"').to_ascii_lowercase().as_str() {
                "utf-8" => false,
                "utf-16" | "unicode" | "utf-16le" => true,
                _ => return Err(unsupported()),
            };
        }
    }
    // Same size ceiling as default Kestrel. Oversized/transport failure envelopes
    // still require dedicated reference scenarios before production rollout.
    let raw = to_bytes(body, 30_000_000)
        .await
        .map_err(|_| crate::http_format::internal_error())?;
    if raw.is_empty() {
        return Err(empty());
    }
    let bytes = if utf16 {
        let raw = raw.strip_prefix(&[0xff, 0xfe]).unwrap_or(&raw);
        if raw.len() % 2 != 0 {
            return Err(invalid("$"));
        }
        let units: Vec<_> = raw
            .as_chunks::<2>()
            .0
            .iter()
            .map(|p| u16::from_le_bytes([p[0], p[1]]))
            .collect();
        String::from_utf16(&units)
            .map_err(|_| invalid("$"))?
            .into_bytes()
    } else {
        raw.strip_prefix(&[0xef, 0xbb, 0xbf])
            .unwrap_or(&raw)
            .to_vec()
    };
    let mut deserializer = serde_json::Deserializer::from_slice(&bytes);
    let parsed: Option<T> =
        serde_path_to_error::deserialize(&mut deserializer).map_err(|error| {
            let mut path = String::from("$");
            for segment in error.path() {
                match segment {
                    serde_path_to_error::Segment::Map { key } => {
                        path.push('.');
                        path.push_str(key);
                    }
                    serde_path_to_error::Segment::Seq { index } => {
                        path.push_str(&format!("[{index}]"))
                    }
                    serde_path_to_error::Segment::Enum { variant } => {
                        path.push('.');
                        path.push_str(variant);
                    }
                    serde_path_to_error::Segment::Unknown => break,
                }
            }
            invalid(&path)
        })?;
    deserializer.end().map_err(|_| invalid("$"))?;
    parsed.ok_or_else(empty)
}
