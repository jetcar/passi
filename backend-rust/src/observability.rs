//! Structured request logs and minimal production metrics.
use axum::{
    Router,
    extract::Request,
    http::{StatusCode, header},
    middleware::{self, Next},
    response::{IntoResponse, Response},
};
use serde_json::{Value, json};
use std::{
    sync::atomic::{AtomicU64, Ordering},
    time::Instant,
};

static REQUESTS: AtomicU64 = AtomicU64::new(0);
static ERRORS: AtomicU64 = AtomicU64::new(0);
static IN_FLIGHT: AtomicU64 = AtomicU64::new(0);
static LATENCY_MS: AtomicU64 = AtomicU64::new(0);

pub fn with_observability(router: Router) -> Router {
    router.layer(middleware::from_fn(request_log))
}

async fn request_log(request: Request, next: Next) -> Response {
    let started = Instant::now();
    let method = request.method().clone();
    let path = request.uri().path().to_owned();
    let correlation = crate::http::correlation_id(request.headers())
        .to_str()
        .unwrap_or("")
        .to_owned();
    IN_FLIGHT.fetch_add(1, Ordering::Relaxed);
    let response = next.run(request).await;
    IN_FLIGHT.fetch_sub(1, Ordering::Relaxed);
    let status = response.status().as_u16();
    let latency = started.elapsed().as_millis() as u64;
    REQUESTS.fetch_add(1, Ordering::Relaxed);
    LATENCY_MS.fetch_add(latency, Ordering::Relaxed);
    if status >= 500 {
        ERRORS.fetch_add(1, Ordering::Relaxed);
    }
    event(
        "request",
        json!({
            "method": method.as_str(),
            "path": path,
            "status": status,
            "latency_ms": latency,
            "correlation_id": correlation,
        }),
    );
    response
}

pub fn event(name: &str, fields: Value) {
    let mut line = json!({
        "ts": chrono::Utc::now().to_rfc3339(),
        "level": "info",
        "event": name,
    });
    if let (Some(line), Some(fields)) = (line.as_object_mut(), fields.as_object()) {
        for (key, value) in fields {
            line.insert(key.clone(), value.clone());
        }
    }
    eprintln!("{line}");
}

pub async fn health() -> impl IntoResponse {
    (
        StatusCode::OK,
        [(header::CONTENT_TYPE, "application/json")],
        json!({"status":"ok"}).to_string(),
    )
}

pub async fn metrics() -> Response {
    (
        StatusCode::OK,
        [(header::CONTENT_TYPE, "text/plain; version=0.0.4")],
        metrics_body(),
    )
        .into_response()
}

fn metrics_body() -> String {
    format!(
        "# HELP passi_http_requests_total Total HTTP requests.\n# TYPE passi_http_requests_total counter\npassi_http_requests_total {}\n# HELP passi_http_errors_total HTTP 5xx responses.\n# TYPE passi_http_errors_total counter\npassi_http_errors_total {}\n# HELP passi_http_in_flight In-flight HTTP requests.\n# TYPE passi_http_in_flight gauge\npassi_http_in_flight {}\n# HELP passi_http_latency_ms_total Cumulative request latency in milliseconds.\n# TYPE passi_http_latency_ms_total counter\npassi_http_latency_ms_total {}\n",
        REQUESTS.load(Ordering::Relaxed),
        ERRORS.load(Ordering::Relaxed),
        IN_FLIGHT.load(Ordering::Relaxed),
        LATENCY_MS.load(Ordering::Relaxed),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn metrics_are_prometheus_text() {
        let body = metrics_body();
        assert!(body.contains("passi_http_requests_total"));
        assert!(body.contains("passi_http_in_flight"));
    }
}
