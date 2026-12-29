//! Asynchronous non-blocking 5-second batched telemetry shipper to `analytics-backend`.
use axum::{
    Router,
    extract::Request,
    http::header,
    middleware::{self, Next},
    response::Response,
};
use serde_json::json;
use std::{
    collections::HashMap,
    sync::{Mutex, OnceLock},
    time::{Duration, Instant},
};

type MetricKey = (String, String, u16);

#[derive(Default)]
struct MetricAcc {
    count: u64,
    errors: u64,
    latency_sum_ms: u64,
    latency_max_ms: u32,
}

struct PendingEvent {
    service: String,
    event: String,
    detail: Option<String>,
}

#[derive(Default)]
struct BatchState {
    metrics: HashMap<MetricKey, MetricAcc>,
    events: Vec<PendingEvent>,
}

struct Shipper {
    default_service: String,
    batch: Mutex<BatchState>,
}

static SHIPPER: OnceLock<Option<&'static Shipper>> = OnceLock::new();

pub fn init_shipper(default_service: &str, enable_by_default: bool) {
    let svc_owned = normalize_service_name(default_service);
    let _ = SHIPPER.get_or_init(|| {
        let ingest_url = match std::env::var("PASSI_ANALYTICS_INGEST_URL") {
            Ok(raw) => {
                let v = raw.trim();
                if v.is_empty()
                    || v.eq_ignore_ascii_case("disabled")
                    || v.eq_ignore_ascii_case("off")
                    || v == "0"
                {
                    return None;
                }
                v.to_owned()
            }
            Err(_) => {
                if enable_by_default && !cfg!(test) {
                    "http://analytics-backend:5092/internal/ingest".to_owned()
                } else {
                    return None;
                }
            }
        };

        let client = reqwest::Client::builder()
            .no_proxy()
            .timeout(Duration::from_secs(2))
            .build()
            .ok()?;

        let leaked: &'static Shipper = Box::leak(Box::new(Shipper {
            default_service: svc_owned,
            batch: Mutex::new(BatchState::default()),
        }));

        if let Ok(handle) = tokio::runtime::Handle::try_current() {
            handle.spawn(async move {
                let mut ticker = tokio::time::interval(Duration::from_secs(5));
                loop {
                    ticker.tick().await;
                    flush_once(leaked, &client, &ingest_url).await;
                }
            });
        }
        Some(leaked)
    });
}

async fn flush_once(shipper: &'static Shipper, client: &reqwest::Client, url: &str) {
    let (metrics, events) = {
        let mut guard = match shipper.batch.lock() {
            Ok(g) => g,
            Err(_) => return,
        };
        if guard.metrics.is_empty() && guard.events.is_empty() {
            return;
        }
        (
            std::mem::take(&mut guard.metrics),
            std::mem::take(&mut guard.events),
        )
    };

    let metrics_json: Vec<serde_json::Value> = metrics
        .into_iter()
        .map(|((service, endpoint, status), acc)| {
            json!({
                "service": service,
                "endpoint": endpoint,
                "status": status,
                "count": acc.count,
                "errors": acc.errors,
                "latencySumMs": acc.latency_sum_ms,
                "latencyMaxMs": acc.latency_max_ms,
            })
        })
        .collect();

    let events_json: Vec<serde_json::Value> = events
        .into_iter()
        .map(|ev| {
            json!({
                "service": ev.service,
                "event": ev.event,
                "detail": ev.detail,
            })
        })
        .collect();

    let payload = json!({
        "metrics": metrics_json,
        "events": events_json,
    });
    let _ = client.post(url).json(&payload).send().await;
}

pub fn record_http(
    service_override: Option<&str>,
    method: &str,
    path: &str,
    status: u16,
    latency_ms: u64,
    user_agent: Option<&str>,
) {
    let Some(Some(shipper)) = SHIPPER.get() else {
        return;
    };
    if should_skip_path(path, user_agent) {
        return;
    }
    let service = service_override
        .map(normalize_service_name)
        .unwrap_or_else(|| shipper.default_service.clone());
    let endpoint = format!("{} {}", method, collapse_path(path));
    let Ok(mut guard) = shipper.batch.lock() else {
        return;
    };
    if guard.metrics.len() >= 256
        && !guard
            .metrics
            .contains_key(&(service.clone(), endpoint.clone(), status))
    {
        return;
    }
    let entry = guard
        .metrics
        .entry((service, endpoint, status))
        .or_default();
    entry.count = entry.count.saturating_add(1);
    if status >= 500 {
        entry.errors = entry.errors.saturating_add(1);
    }
    entry.latency_sum_ms = entry.latency_sum_ms.saturating_add(latency_ms);
    let max_u32 = latency_ms.min(600_000) as u32;
    if max_u32 > entry.latency_max_ms {
        entry.latency_max_ms = max_u32;
    }
}

pub fn record_event(service_override: Option<&str>, event_name: &str, detail: Option<&str>) {
    let Some(Some(shipper)) = SHIPPER.get() else {
        return;
    };
    let Ok(mut guard) = shipper.batch.lock() else {
        return;
    };
    if guard.events.len() >= 64 {
        return;
    }
    let service = service_override
        .map(normalize_service_name)
        .unwrap_or_else(|| shipper.default_service.clone());
    guard.events.push(PendingEvent {
        service,
        event: event_name.chars().take(48).collect(),
        detail: detail.map(|d| d.chars().take(160).collect()),
    });
}

pub fn with_telemetry_layer(
    router: Router,
    default_service: &'static str,
    enable_by_default: bool,
) -> Router {
    init_shipper(default_service, enable_by_default);
    router.layer(middleware::from_fn(track_request))
}

async fn track_request(request: Request, next: Next) -> Response {
    let method = request.method().as_str().to_owned();
    let path = request.uri().path().to_owned();
    let ua = request
        .headers()
        .get(header::USER_AGENT)
        .and_then(|v| v.to_str().ok())
        .map(str::to_owned);
    let started = Instant::now();
    let response = next.run(request).await;
    let status = response.status().as_u16();
    let latency_ms = started.elapsed().as_millis() as u64;
    record_http(None, &method, &path, status, latency_ms, ua.as_deref());
    response
}

fn normalize_service_name(raw: &str) -> String {
    match raw.trim() {
        "PassiApi" => "passi-api".into(),
        "PassiOpenIdc" => "passi-oidc".into(),
        "PassiWebApp" => "passi-webapp".into(),
        "PassiSmartHome" => "smarthome".into(),
        other => other.to_ascii_lowercase(),
    }
}

fn should_skip_path(path: &str, user_agent: Option<&str>) -> bool {
    let lower = path.to_ascii_lowercase();
    if matches!(
        lower.as_str(),
        "/health" | "/smart-home/health" | "/webmail/health" | "/analytics/health"
    ) {
        return true;
    }
    if lower == "/passiapi/api/status"
        && user_agent.is_some_and(|ua| ua.starts_with("curl/") || ua.starts_with("HAProxy"))
    {
        return true;
    }
    lower.ends_with(".js")
        || lower.ends_with(".css")
        || lower.ends_with(".woff2")
        || lower.ends_with(".woff")
        || lower.ends_with(".png")
        || lower.ends_with(".svg")
        || lower.ends_with(".ico")
        || lower.ends_with(".map")
}

fn collapse_path(path: &str) -> String {
    let trimmed = path.split('?').next().unwrap_or("/");
    let segments: Vec<&str> = trimmed
        .split('/')
        .filter(|s| !s.is_empty())
        .take(8)
        .map(|seg| if is_uuid_or_id(seg) { ":id" } else { seg })
        .collect();
    if segments.is_empty() {
        "/".into()
    } else {
        format!("/{}", segments.join("/"))
    }
}

fn is_uuid_or_id(seg: &str) -> bool {
    if !seg.is_empty() && seg.bytes().all(|b| b.is_ascii_digit()) {
        return true;
    }
    if seg.len() == 36 && seg.bytes().all(|b| b.is_ascii_hexdigit() || b == b'-') {
        return true;
    }
    seg.len() >= 24 && seg.bytes().all(|b| b.is_ascii_hexdigit())
}
