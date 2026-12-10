//! Passi Table early-access signup endpoint (`/api/board-games/interest`).
//! Ported from `WebApp/Controllers/BoardGameInterestController.cs`.

use crate::http_news::NewsState;
use axum::{
    body::{Body, to_bytes},
    extract::Request,
    http::{HeaderMap, Method, StatusCode, header},
    response::Response,
};
use chrono::Utc;
use serde::Deserialize;
use serde_json::json;
use std::{
    collections::HashMap,
    sync::Mutex,
    time::{Duration, Instant},
};
use uuid::Uuid;

const CONSENT_VERSION: &str = "board-games-v1";
const MAX_BODY_BYTES: usize = 4096;
const MAX_CLIENTS: usize = 4096;
const MAX_ATTEMPTS_PER_MINUTE: u64 = 10;
const MAX_TOTAL_ATTEMPTS_PER_MINUTE: u64 = 1200;
const WINDOW_LENGTH: Duration = Duration::from_secs(60);

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BoardGameInterestInput {
    #[serde(default)]
    email: Option<String>,
    #[serde(default)]
    role: Option<String>,
    #[serde(default)]
    locale: Option<String>,
    #[serde(default)]
    consent: bool,
    #[serde(default)]
    website: Option<String>,
}

struct Window {
    start: Instant,
    count: u64,
}

/// Bounded per-browser signup rate limiter keyed by hashed antiforgery cookie.
pub struct BoardGameRateLimiter {
    state: Mutex<RateLimiterState>,
}

struct RateLimiterState {
    total: Window,
    clients: HashMap<String, Window>,
}

impl Default for BoardGameRateLimiter {
    fn default() -> Self {
        Self {
            state: Mutex::new(RateLimiterState {
                total: Window {
                    start: Instant::now() - WINDOW_LENGTH,
                    count: 0,
                },
                clients: HashMap::new(),
            }),
        }
    }
}

impl BoardGameRateLimiter {
    pub fn try_acquire(&self, peer_digest: Option<&str>) -> bool {
        self.try_acquire_at(peer_digest, Instant::now())
    }

    fn try_acquire_at(&self, peer_digest: Option<&str>, now: Instant) -> bool {
        let Some(peer) = peer_digest.filter(|value| !value.is_empty()) else {
            return false;
        };
        let mut guard = self.state.lock().expect("board game rate limiter poisoned");
        if now.duration_since(guard.total.start) >= WINDOW_LENGTH {
            guard.total = Window {
                start: now,
                count: 0,
            };
        }
        if guard.total.count >= MAX_TOTAL_ATTEMPTS_PER_MINUTE {
            return false;
        }
        if let Some(window) = guard.clients.get_mut(peer)
            && now.duration_since(window.start) < WINDOW_LENGTH
        {
            if window.count >= MAX_ATTEMPTS_PER_MINUTE {
                return false;
            }
            window.count += 1;
            guard.total.count += 1;
            return true;
        }
        if guard.clients.len() >= MAX_CLIENTS {
            guard
                .clients
                .retain(|_, window| now.duration_since(window.start) < WINDOW_LENGTH);
            if guard.clients.len() >= MAX_CLIENTS && !guard.clients.contains_key(peer) {
                return false;
            }
        }
        guard.clients.insert(
            peer.to_owned(),
            Window {
                start: now,
                count: 1,
            },
        );
        guard.total.count += 1;
        true
    }
}

pub(crate) fn handle_token(state: &NewsState, method: &Method, headers: &HeaderMap) -> Response {
    if method != Method::GET {
        return empty(StatusCode::METHOD_NOT_ALLOWED);
    }
    state
        .context()
        .board_game_token_response(headers)
        .unwrap_or_else(|_| empty(StatusCode::INTERNAL_SERVER_ERROR))
}

pub(crate) async fn handle_subscribe(state: &NewsState, request: Request) -> Response {
    if request.method() != Method::POST {
        return empty(StatusCode::METHOD_NOT_ALLOWED);
    }
    let (parts, body) = request.into_parts();
    let headers = &parts.headers;
    let context = state.context();
    let csrf_token = headers
        .get_all("RequestVerificationToken")
        .iter()
        .filter_map(|v| v.to_str().ok())
        .collect::<Vec<_>>()
        .join(",");
    if csrf_token.is_empty() || !context.validate(headers, &csrf_token) {
        return crate::http_format::json(
            StatusCode::BAD_REQUEST,
            json!({"errors": "Invalid antiforgery token."}),
            headers,
        );
    }

    let peer_digest = context.csrf_cookie_digest(headers);
    if !state
        .board_game_limiter()
        .try_acquire(peer_digest.as_deref())
    {
        return crate::http_format::json(
            StatusCode::TOO_MANY_REQUESTS,
            json!({"errors": "Too many requests. Please try again later."}),
            headers,
        );
    }

    let Ok(bytes) = to_bytes(body, MAX_BODY_BYTES).await else {
        return crate::http_format::json(
            StatusCode::BAD_REQUEST,
            json!({"errors": "Invalid request."}),
            headers,
        );
    };
    let Ok(input) = serde_json::from_slice::<BoardGameInterestInput>(&bytes) else {
        return crate::http_format::json(
            StatusCode::BAD_REQUEST,
            json!({"errors": "Invalid request."}),
            headers,
        );
    };

    match validate_input(&input) {
        Ok(Validated::Honeypot) => {
            crate::http_format::json(StatusCode::OK, json!({"accepted": true}), headers)
        }
        Ok(Validated::Signup {
            email,
            normalized_email,
            role,
            locale,
        }) => {
            let id = Uuid::new_v4();
            let now = Utc::now();
            match state
                .database()
                .execute(
                    "INSERT INTO \"BoardGameInterests\" \
                     (\"Id\", \"Email\", \"NormalizedEmail\", \"Role\", \"Locale\", \"ConsentedAt\", \"ConsentVersion\") \
                     VALUES ($1, $2, $3, $4, $5, $6, $7) \
                     ON CONFLICT (\"NormalizedEmail\") DO NOTHING",
                    &[
                        &id,
                        &email,
                        &normalized_email,
                        &role,
                        &locale,
                        &now,
                        &CONSENT_VERSION,
                    ],
                )
                .await
            {
                Ok(_) => crate::http_format::json(
                    StatusCode::OK,
                    json!({"accepted": true}),
                    headers,
                ),
                Err(_) => empty(StatusCode::INTERNAL_SERVER_ERROR),
            }
        }
        Err(message) => {
            crate::http_format::json(StatusCode::BAD_REQUEST, json!({"errors": message}), headers)
        }
    }
}

enum Validated {
    Honeypot,
    Signup {
        email: String,
        normalized_email: String,
        role: String,
        locale: String,
    },
}

fn validate_input(input: &BoardGameInterestInput) -> Result<Validated, &'static str> {
    if input.website.as_deref().is_some_and(|v| !v.is_empty()) {
        return Ok(Validated::Honeypot);
    }
    let Some(email) = input.email.as_deref().map(str::trim) else {
        return Err("Invalid signup details.");
    };
    if !is_valid_email(email) {
        return Err("Invalid signup details.");
    }
    let Some(role) = input.role.as_deref() else {
        return Err("Invalid signup details.");
    };
    if !matches!(role, "player" | "creator" | "publisher") {
        return Err("Invalid signup details.");
    }
    let Some(locale) = input.locale.as_deref() else {
        return Err("Invalid signup details.");
    };
    if !matches!(locale, "ru" | "en") || !input.consent {
        return Err("Invalid signup details.");
    }
    Ok(Validated::Signup {
        email: email.to_owned(),
        normalized_email: email.to_lowercase(),
        role: role.to_owned(),
        locale: locale.to_owned(),
    })
}

fn is_valid_email(email: &str) -> bool {
    if email.is_empty() || email.len() > 254 || email.chars().any(char::is_whitespace) {
        return false;
    }
    let Ok(parsed) = mailparse::addrparse(email) else {
        return false;
    };
    if parsed.len() != 1 {
        return false;
    }
    let Some(mailparse::MailAddr::Single(single)) = parsed.first() else {
        return false;
    };
    if single.display_name.is_some() || single.addr != email {
        return false;
    }
    let Some((local, host)) = single.addr.split_once('@') else {
        return false;
    };
    !local.is_empty()
        && !host.is_empty()
        && !host.starts_with('.')
        && !host.ends_with('.')
        && host.contains('.')
        && !host.contains('@')
}

fn empty(status: StatusCode) -> Response {
    Response::builder()
        .status(status)
        .header(header::CONTENT_LENGTH, "0")
        .body(Body::empty())
        .unwrap()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn validates_email_role_locale_and_consent() {
        let ok = BoardGameInterestInput {
            email: Some("  Player@Example.COM ".into()),
            role: Some("player".into()),
            locale: Some("ru".into()),
            consent: true,
            website: None,
        };
        match validate_input(&ok).unwrap() {
            Validated::Signup {
                email,
                normalized_email,
                role,
                locale,
            } => {
                assert_eq!(email, "Player@Example.COM");
                assert_eq!(normalized_email, "player@example.com");
                assert_eq!(role, "player");
                assert_eq!(locale, "ru");
            }
            Validated::Honeypot => panic!("unexpected honeypot"),
        }

        let bot = BoardGameInterestInput {
            email: None,
            role: None,
            locale: None,
            consent: false,
            website: Some("https://spam.invalid".into()),
        };
        assert!(matches!(validate_input(&bot), Ok(Validated::Honeypot)));

        for bad in [
            BoardGameInterestInput {
                email: Some("not-an-email".into()),
                role: Some("player".into()),
                locale: Some("en".into()),
                consent: true,
                website: None,
            },
            BoardGameInterestInput {
                email: Some("user@localhost".into()),
                role: Some("player".into()),
                locale: Some("en".into()),
                consent: true,
                website: None,
            },
            BoardGameInterestInput {
                email: Some("user@example.com".into()),
                role: Some("admin".into()),
                locale: Some("en".into()),
                consent: true,
                website: None,
            },
            BoardGameInterestInput {
                email: Some("user@example.com".into()),
                role: Some("creator".into()),
                locale: Some("de".into()),
                consent: true,
                website: None,
            },
            BoardGameInterestInput {
                email: Some("user@example.com".into()),
                role: Some("publisher".into()),
                locale: Some("en".into()),
                consent: false,
                website: None,
            },
        ] {
            assert!(validate_input(&bad).is_err());
        }
    }

    #[test]
    fn rate_limiter_enforces_missing_cookie_and_per_client_window() {
        let limiter = BoardGameRateLimiter::default();
        let start = Instant::now();
        assert!(!limiter.try_acquire_at(None, start));
        assert!(!limiter.try_acquire_at(Some(""), start));
        for _ in 0..10 {
            assert!(limiter.try_acquire_at(Some("peer-a"), start));
        }
        assert!(!limiter.try_acquire_at(Some("peer-a"), start));
        assert!(limiter.try_acquire_at(Some("peer-b"), start));
        assert!(limiter.try_acquire_at(Some("peer-a"), start + Duration::from_secs(61)));
    }
}
