use crate::http_sessions::SessionHttpState;
use aes::{
    Aes128,
    cipher::{BlockEncrypt, KeyInit, generic_array::GenericArray},
};
use axum::{
    Router,
    extract::{Request, State},
    http::{HeaderMap, HeaderValue, Method, StatusCode, header},
    response::{IntoResponse, Response},
};
use std::{
    cell::RefCell,
    sync::Arc,
    time::{SystemTime, UNIX_EPOCH},
};
use unicode_general_category::{GeneralCategory, get_general_category};

const CORRELATION_HEADER: &str = "x-correlation-id";
const UNIX_EPOCH_TICKS: u128 = 621_355_968_000_000_000;

pub fn app() -> Router {
    // Explicit static-path dispatch preserves ASP.NET case/trailing-slash and HEAD
    // behavior. Normalizing arbitrary paths would change future auth/identifier routes.
    Router::new()
        .fallback(public_endpoint)
        .with_state(None::<Arc<SessionHttpState>>)
}

pub fn app_with_sessions(state: SessionHttpState) -> Router {
    Router::new()
        .fallback(public_endpoint)
        .with_state(Some(Arc::new(state)))
}

async fn public_endpoint(
    State(state): State<Option<Arc<SessionHttpState>>>,
    request: Request,
) -> Response {
    let path = request.uri().path();
    let Some(without_slash) = path.strip_prefix('/') else {
        return StatusCode::NOT_FOUND.into_response();
    };
    let (prefix, remainder) = without_slash.split_once('/').unwrap_or((without_slash, ""));
    if !prefix_is_passiapi(prefix) {
        return StatusCode::NOT_FOUND.into_response();
    }

    let correlation_id = correlation_id(request.headers());
    let decoded_storage: String;
    let decoded_cow: std::borrow::Cow<'_, str>;
    let (encoded_slash, route_rel) = if !remainder.as_bytes().contains(&b'%') {
        (false, remainder.strip_suffix('/').unwrap_or(remainder))
    } else {
        let encoded_slash = contains_encoded_slash(remainder.as_bytes());
        decoded_storage = format!("/{remainder}");
        let route = match percent_encoding::percent_decode_str(&decoded_storage).decode_utf8() {
            Ok(cow) => {
                decoded_cow = cow;
                decoded_cow.as_ref()
            }
            Err(_) => decoded_storage.as_str(),
        };
        let route = route.strip_suffix('/').unwrap_or(route);
        (
            encoded_slash,
            route.strip_prefix('/').unwrap_or("__no_match__"),
        )
    };
    let is_status = !encoded_slash && route_rel.eq_ignore_ascii_case("api/status");
    let is_time = !encoded_slash && route_rel.eq_ignore_ascii_case("api/service/time");
    let is_check =
        state.is_some() && !encoded_slash && route_rel.eq_ignore_ascii_case("api/auth/check");
    let is_cancel =
        state.is_some() && !encoded_slash && route_rel.eq_ignore_ascii_case("api/auth/cancel");
    let is_session =
        state.is_some() && !encoded_slash && route_rel.eq_ignore_ascii_case("api/auth/session");
    let is_sync = state.is_some()
        && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/auth/syncaccounts");
    let is_active = state.is_some()
        && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/auth/getactivesession");
    let is_authorize =
        state.is_some() && !encoded_slash && route_rel.eq_ignore_ascii_case("api/auth/authorize");
    let is_start = state
        .as_ref()
        .is_some_and(|s| s.notification_directory.is_some() || s.firebase.is_some())
        && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/auth/start");
    let is_devices =
        state.is_some() && !encoded_slash && route_rel.eq_ignore_ascii_case("api/auth/devices");
    let is_delete_device = state.is_some()
        && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/auth/deletedevice");
    let is_unlink_device = state.is_some()
        && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/auth/unlinkdevice");
    let is_public_certificate = state.is_some()
        && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/certificate/public");
    let is_token = state
        .as_ref()
        .is_some_and(|s| s.transaction_config.is_some())
        && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/token/update");
    let is_certificate_update = state
        .as_ref()
        .is_some_and(|s| s.transaction_config.is_some())
        && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/certificate/updatepubliccert");
    let is_signup_check =
        state.is_some() && !encoded_slash && route_rel.eq_ignore_ascii_case("api/signup/check");
    let is_signup_code =
        state.is_some() && !encoded_slash && route_rel.eq_ignore_ascii_case("api/signup/code");
    let is_signup_confirm = state
        .as_ref()
        .is_some_and(|s| s.transaction_config.is_some())
        && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/signup/confirm");
    let is_signup_confirm_oauth = state
        .as_ref()
        .is_some_and(|s| s.transaction_config.is_some())
        && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/signup/confirm-oauth");
    let is_signup_oauth_providers = state.is_some()
        && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/signup/oauth/providers");
    let is_signup_oauth_start = state.is_some()
        && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/signup/oauth/start");
    let oauth_callback_provider = if state.is_some() && !encoded_slash {
        if route_rel.eq_ignore_ascii_case("api/signup/oauth/callback/google") {
            Some(crate::http_signup_oauth::OAuthProvider::Google)
        } else if route_rel.eq_ignore_ascii_case("api/signup/oauth/callback/facebook") {
            Some(crate::http_signup_oauth::OAuthProvider::Facebook)
        } else if route_rel.eq_ignore_ascii_case("api/signup/oauth/callback/azure") {
            Some(crate::http_signup_oauth::OAuthProvider::Azure)
        } else {
            None
        }
    } else {
        None
    };
    let is_signup_create = state.as_ref().is_some_and(|s| {
        s.transaction_config.is_some()
            && (s.notification_directory.is_some()
                || s.signup_email.is_some()
                || s.do_not_send_mail)
    }) && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/signup/signup");
    let is_account_delete =
        state.is_some() && !encoded_slash && route_rel.eq_ignore_ascii_case("api/auth/delete");
    let is_delete_confirmation = state
        .as_ref()
        .is_some_and(|s| s.transaction_config.is_some())
        && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/signup/deleteconfirmation");
    let is_delete_code = state.as_ref().is_some_and(|s| {
        signup_delete_enabled(
            s.transaction_config.is_some(),
            s.notification_directory.is_some() && crate::contract_delete_email::enabled(),
            s.signup_email.is_some(),
            s.do_not_send_mail,
        )
    }) && !encoded_slash
        && route_rel.eq_ignore_ascii_case("api/signup/delete");
    let is_post = is_delete_code
        || is_delete_confirmation
        || is_signup_create
        || is_signup_confirm
        || is_signup_confirm_oauth
        || is_signup_code
        || is_signup_check
        || is_sync
        || is_active
        || is_authorize
        || is_start
        || is_devices
        || is_delete_device
        || is_unlink_device
        || is_token
        || is_certificate_update;
    let expected_method = if is_account_delete {
        Method::DELETE
    } else if is_post {
        Method::POST
    } else {
        Method::GET
    };
    let is_oauth_get =
        is_signup_oauth_providers || is_signup_oauth_start || oauth_callback_provider.is_some();
    let mut response = if !is_status
        && !is_time
        && !is_check
        && !is_cancel
        && !is_session
        && !is_post
        && !is_public_certificate
        && !is_account_delete
        && !is_oauth_get
    {
        StatusCode::NOT_FOUND.into_response()
    } else if request.method() != expected_method {
        let mut response = StatusCode::METHOD_NOT_ALLOWED.into_response();
        response.headers_mut().insert(
            header::ALLOW,
            HeaderValue::from_static(if is_account_delete {
                "DELETE"
            } else if is_post {
                "POST"
            } else {
                "GET"
            }),
        );
        response
    } else if is_account_delete {
        crate::http_account_delete::endpoint(
            state.as_ref().unwrap(),
            request.uri().query(),
            request.headers(),
        )
        .await
    } else if is_delete_code {
        let (parts, body) = request.into_parts();
        crate::http_account_lifecycle::request_code(state.as_ref().unwrap(), body, &parts.headers)
            .await
    } else if is_delete_confirmation {
        let (parts, body) = request.into_parts();
        crate::http_account_lifecycle::confirm(state.as_ref().unwrap(), body, &parts.headers).await
    } else if is_signup_create {
        let (parts, body) = request.into_parts();
        crate::http_signup_create::endpoint(state.as_ref().unwrap(), body, &parts.headers).await
    } else if is_signup_confirm {
        let (parts, body) = request.into_parts();
        crate::http_signup_confirm::endpoint(state.as_ref().unwrap(), body, &parts.headers).await
    } else if is_signup_confirm_oauth {
        let (parts, body) = request.into_parts();
        crate::http_signup_oauth::confirm_oauth_endpoint(
            state.as_ref().unwrap(),
            body,
            &parts.headers,
        )
        .await
    } else if is_signup_oauth_providers {
        crate::http_signup_oauth::providers_endpoint(state.as_ref().unwrap(), request.headers())
            .await
    } else if is_signup_oauth_start {
        crate::http_signup_oauth::start_endpoint(
            state.as_ref().unwrap(),
            request.uri().query(),
            request.headers(),
        )
        .await
    } else if let Some(provider) = oauth_callback_provider {
        crate::http_signup_oauth::callback_endpoint(
            state.as_ref().unwrap(),
            provider,
            request.uri().query(),
        )
        .await
    } else if is_signup_code {
        let (parts, body) = request.into_parts();
        crate::http_signup::code_endpoint(state.as_ref().unwrap(), body, &parts.headers).await
    } else if is_signup_check {
        let (parts, body) = request.into_parts();
        crate::http_signup::check_endpoint(state.as_ref().unwrap(), body, &parts.headers).await
    } else if is_certificate_update {
        let (parts, body) = request.into_parts();
        crate::http_certificate_update::endpoint(state.as_ref().unwrap(), body, &parts.headers)
            .await
    } else if is_token {
        let (parts, body) = request.into_parts();
        crate::http_token::endpoint(state.as_ref().unwrap(), body, &parts.headers).await
    } else if is_public_certificate {
        crate::http_certificates::public_endpoint(
            state.as_ref().unwrap(),
            request.uri().query(),
            request.headers(),
        )
        .await
    } else if is_delete_device {
        let (parts, body) = request.into_parts();
        crate::http_delete_device::endpoint(state.as_ref().unwrap(), body, &parts.headers).await
    } else if is_unlink_device {
        let (parts, body) = request.into_parts();
        crate::http_unlink_device::endpoint(state.as_ref().unwrap(), body, &parts.headers).await
    } else if is_devices {
        let (parts, body) = request.into_parts();
        crate::http_devices::endpoint(state.as_ref().unwrap(), body, &parts.headers).await
    } else if is_start {
        let (parts, body) = request.into_parts();
        crate::http_start::endpoint(state.as_ref().unwrap(), body, &parts.headers).await
    } else if is_authorize {
        let (parts, body) = request.into_parts();
        crate::http_sessions::authorize_endpoint(state.as_ref().unwrap(), body, &parts.headers)
            .await
    } else if is_active {
        let (parts, body) = request.into_parts();
        crate::http_sessions::active_endpoint(state.as_ref().unwrap(), body, &parts.headers).await
    } else if is_sync {
        let (parts, body) = request.into_parts();
        crate::http_sessions::sync_endpoint(state.as_ref().unwrap(), body, &parts.headers).await
    } else if is_session {
        crate::http_sessions::read_endpoint(
            state.as_ref().unwrap(),
            request.uri().query(),
            request.headers(),
        )
        .await
    } else if is_check || is_cancel {
        crate::http_sessions::endpoint(
            state.as_ref().unwrap(),
            request.uri().query(),
            request.headers(),
            is_cancel,
        )
        .await
    } else if is_status {
        StatusCode::OK.into_response()
    } else {
        match dotnet_ticks(SystemTime::now()) {
            Some(ticks) => crate::http_format::json(
                StatusCode::OK,
                serde_json::json!(ticks as u64),
                request.headers(),
            ),
            None => StatusCode::INTERNAL_SERVER_ERROR.into_response(),
        }
    };
    response
        .headers_mut()
        .insert(CORRELATION_HEADER, correlation_id);
    response
}

fn dotnet_ticks(time: SystemTime) -> Option<u128> {
    match time.duration_since(UNIX_EPOCH) {
        Ok(duration) => UNIX_EPOCH_TICKS.checked_add(duration.as_nanos() / 100),
        Err(error) => UNIX_EPOCH_TICKS.checked_sub(error.duration().as_nanos() / 100),
    }
}

fn prefix_is_passiapi(prefix: &str) -> bool {
    if !prefix.as_bytes().contains(&b'%') {
        prefix.eq_ignore_ascii_case("passiapi")
    } else {
        percent_encoding::percent_decode_str(prefix)
            .decode_utf8()
            .is_ok_and(|decoded| decoded.eq_ignore_ascii_case("passiapi"))
    }
}

fn contains_encoded_slash(bytes: &[u8]) -> bool {
    // ASP.NET leaves encoded slashes inside a segment; never turn them into routes.
    bytes
        .windows(3)
        .any(|w| w[0] == b'%' && w[1] == b'2' && (w[2] == b'f' || w[2] == b'F'))
}

struct ThreadCsprng {
    cipher: Aes128,
    counter: u128,
    remaining_blocks: u32,
}

impl ThreadCsprng {
    const RESEED_BLOCKS: u32 = 65_536;

    fn seeded() -> Self {
        let mut seed = [0u8; 32];
        crate::os_rng::OsRng.fill_bytes(&mut seed);
        let cipher = Aes128::new(GenericArray::from_slice(&seed[..16]));
        let counter = u128::from_le_bytes(seed[16..32].try_into().expect("16-byte counter"));
        Self {
            cipher,
            counter,
            remaining_blocks: Self::RESEED_BLOCKS,
        }
    }

    fn next_uuid_v4_header(&mut self) -> HeaderValue {
        if self.remaining_blocks == 0 {
            *self = Self::seeded();
        }
        self.remaining_blocks -= 1;
        self.counter = self.counter.wrapping_add(1);
        let mut block = GenericArray::clone_from_slice(&self.counter.to_le_bytes());
        self.cipher.encrypt_block(&mut block);
        let mut bytes: [u8; 16] = block.into();
        bytes[6] = (bytes[6] & 0x0f) | 0x40;
        bytes[8] = (bytes[8] & 0x3f) | 0x80;

        const HEX: &[u8; 16] = b"0123456789abcdef";
        let mut out = [b'-'; 36];
        let mut out_idx = 0;
        for (i, &byte) in bytes.iter().enumerate() {
            if matches!(i, 4 | 6 | 8 | 10) {
                out_idx += 1;
            }
            out[out_idx] = HEX[(byte >> 4) as usize];
            out[out_idx + 1] = HEX[(byte & 0x0f) as usize];
            out_idx += 2;
        }
        HeaderValue::from_bytes(&out).expect("ASCII UUID v4 is a valid header")
    }
}

thread_local! {
    static CORRELATION_RNG: RefCell<ThreadCsprng> = RefCell::new(ThreadCsprng::seeded());
}

pub(crate) fn correlation_id(headers: &HeaderMap) -> HeaderValue {
    let mut values = headers.get_all(CORRELATION_HEADER).iter();
    if let Some(value) = values.next()
        && values.next().is_none()
        && let Ok(text) = std::str::from_utf8(value.as_bytes())
        && valid_correlation_id(text)
    {
        return value.clone();
    }
    CORRELATION_RNG.with(|rng| rng.borrow_mut().next_uuid_v4_header())
}

fn valid_correlation_id(value: &str) -> bool {
    !value.is_empty()
        && value.encode_utf16().count() <= 64
        && value.chars().all(|c| {
            // .NET checks individual UTF-16 chars: supplementary letters fail.
            c <= '\u{ffff}'
                && (c == '-'
                    || c == '_'
                    || matches!(
                        get_general_category(c),
                        GeneralCategory::UppercaseLetter
                            | GeneralCategory::LowercaseLetter
                            | GeneralCategory::TitlecaseLetter
                            | GeneralCategory::ModifierLetter
                            | GeneralCategory::OtherLetter
                            | GeneralCategory::DecimalNumber
                    ))
        })
}

fn signup_delete_enabled(
    has_transactions: bool,
    contract_ready: bool,
    has_smtp: bool,
    do_not_send_mail: bool,
) -> bool {
    has_transactions && (contract_ready || has_smtp || do_not_send_mail)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::time::Duration;

    #[test]
    fn signup_delete_route_requires_transactions_and_delivery_or_disabled() {
        assert!(!signup_delete_enabled(false, true, true, true));
        assert!(!signup_delete_enabled(true, false, false, false));
        assert!(signup_delete_enabled(true, true, false, false));
        assert!(signup_delete_enabled(true, false, true, false));
        assert!(signup_delete_enabled(true, false, false, true));
    }

    #[test]
    fn time_uses_dotnet_epoch_and_100ns_units() {
        assert_eq!(dotnet_ticks(UNIX_EPOCH), Some(UNIX_EPOCH_TICKS));
        assert_eq!(
            dotnet_ticks(UNIX_EPOCH + Duration::from_nanos(123_456_789)),
            Some(UNIX_EPOCH_TICKS + 1_234_567)
        );
        assert_eq!(
            dotnet_ticks(UNIX_EPOCH - Duration::from_secs(1)),
            Some(UNIX_EPOCH_TICKS - 10_000_000)
        );
    }
}
