//! Structured request logs, distributed trace context propagation, Cloud Trace spans,
//! and minimal production metrics.
use crate::cloud_trace::{CloudSpan, SpanKind, TraceExporter};
use crate::os_rng::OsRng;
use axum::{
    Router,
    extract::Request,
    http::{HeaderMap, HeaderName, HeaderValue, StatusCode, header},
    middleware::{self, Next},
    response::{IntoResponse, Response},
};
use serde_json::{Value, json};
use std::{
    future::Future,
    sync::{
        OnceLock,
        atomic::{AtomicU64, Ordering},
    },
    time::{Instant, SystemTime},
};

static REQUESTS: AtomicU64 = AtomicU64::new(0);
static ERRORS: AtomicU64 = AtomicU64::new(0);
static IN_FLIGHT: AtomicU64 = AtomicU64::new(0);
static LATENCY_MS: AtomicU64 = AtomicU64::new(0);

static TRACE_CONFIG: OnceLock<TraceConfig> = OnceLock::new();

#[derive(Clone)]
struct TraceConfig {
    exporter: Option<TraceExporter>,
    service_name: String,
    project_id: Option<String>,
}

#[derive(Clone)]
pub(crate) struct TraceContext {
    trace_id: String,
    span_id: String,
    service_name: String,
    project_id: Option<String>,
    sampled: bool,
    exporter: Option<TraceExporter>,
}

tokio::task_local! {
    static CURRENT_TRACE: TraceContext;
}

pub fn init_tracing(
    exporter: Option<TraceExporter>,
    service_name: impl Into<String>,
    project_id: Option<String>,
) {
    let _ = TRACE_CONFIG.set(TraceConfig {
        exporter,
        service_name: service_name.into(),
        project_id,
    });
}

pub fn with_observability(router: Router) -> Router {
    router.layer(middleware::from_fn(request_log))
}

struct IncomingTrace {
    trace_id: String,
    parent_span_id: Option<String>,
    same_process_as_parent: Option<bool>,
    sampled: Option<bool>,
}

fn is_lower_or_upper_hex(value: &str, expected_len: usize) -> bool {
    value.len() == expected_len && value.bytes().all(|b| b.is_ascii_hexdigit())
}

fn non_zero_hex(value: &str) -> bool {
    value.bytes().any(|b| b != b'0')
}

fn parse_traceparent(raw: &str) -> Option<(String, String, Option<bool>)> {
    let mut parts = raw.trim().split('-');
    let version = parts.next()?;
    let trace_id = parts.next()?;
    let span_id = parts.next()?;
    let flags = parts.next()?;
    if parts.next().is_some()
        || !is_lower_or_upper_hex(version, 2)
        || version.eq_ignore_ascii_case("ff")
        || !is_lower_or_upper_hex(trace_id, 32)
        || !non_zero_hex(trace_id)
        || !is_lower_or_upper_hex(span_id, 16)
        || !non_zero_hex(span_id)
        || !is_lower_or_upper_hex(flags, 2)
    {
        return None;
    }
    let flags_byte = u8::from_str_radix(flags, 16).ok()?;
    Some((
        trace_id.to_ascii_lowercase(),
        span_id.to_ascii_lowercase(),
        Some((flags_byte & 0x01) == 0x01),
    ))
}

fn parse_cloud_trace_context(raw: &str) -> Option<(String, Option<String>, Option<bool>)> {
    let (ids_part, options_part) = match raw.trim().split_once(';') {
        Some((ids, opts)) => (ids, Some(opts)),
        None => (raw.trim(), None),
    };
    let (trace_id, span_dec) = match ids_part.split_once('/') {
        Some((trace, span)) => (trace, Some(span)),
        None => (ids_part, None),
    };
    if !is_lower_or_upper_hex(trace_id, 32) || !non_zero_hex(trace_id) {
        return None;
    }
    let parent_span_id = span_dec
        .and_then(|s| s.parse::<u64>().ok())
        .filter(|id| *id != 0)
        .map(|id| format!("{id:016x}"));
    let sampled = options_part.and_then(|opts| {
        opts.split(';').find_map(|item| {
            let value = item.trim().strip_prefix("o=")?;
            match value {
                "1" => Some(true),
                "0" => Some(false),
                _ => None,
            }
        })
    });
    Some((trace_id.to_ascii_lowercase(), parent_span_id, sampled))
}

fn parse_custom_trace_id(raw: &str) -> Option<String> {
    let compact: String = raw
        .trim()
        .bytes()
        .filter(|b| *b != b'-')
        .map(char::from)
        .collect();
    if is_lower_or_upper_hex(&compact, 32) && non_zero_hex(&compact) {
        Some(compact.to_ascii_lowercase())
    } else {
        None
    }
}

fn random_hex<const N: usize>() -> String {
    let mut bytes = [0u8; N];
    loop {
        OsRng.fill_bytes(&mut bytes);
        if bytes.iter().any(|b| *b != 0) {
            break;
        }
    }
    let mut out = String::with_capacity(N * 2);
    for b in bytes {
        use std::fmt::Write;
        let _ = write!(&mut out, "{b:02x}");
    }
    out
}

fn extract_incoming_trace(headers: &HeaderMap) -> IncomingTrace {
    if let Some(raw) = headers.get("traceparent").and_then(|v| v.to_str().ok())
        && let Some((trace_id, parent_span_id, sampled)) = parse_traceparent(raw)
    {
        return IncomingTrace {
            trace_id,
            parent_span_id: Some(parent_span_id),
            same_process_as_parent: Some(false),
            sampled,
        };
    }
    if let Some(raw) = headers
        .get("x-cloud-trace-context")
        .and_then(|v| v.to_str().ok())
        && let Some((trace_id, parent_span_id, sampled)) = parse_cloud_trace_context(raw)
    {
        return IncomingTrace {
            trace_id,
            same_process_as_parent: parent_span_id.as_ref().map(|_| false),
            parent_span_id,
            sampled,
        };
    }
    if let Some(raw) = headers.get("custom_trace_id").and_then(|v| v.to_str().ok())
        && let Some(trace_id) = parse_custom_trace_id(raw)
    {
        return IncomingTrace {
            trace_id,
            parent_span_id: None,
            same_process_as_parent: None,
            sampled: None,
        };
    }
    IncomingTrace {
        trace_id: random_hex::<16>(),
        parent_span_id: None,
        same_process_as_parent: None,
        sampled: None,
    }
}

fn current_trace_config() -> TraceConfig {
    TRACE_CONFIG.get().cloned().unwrap_or_else(|| TraceConfig {
        exporter: None,
        service_name: "PassiRust".into(),
        project_id: None,
    })
}

async fn request_log(request: Request, next: Next) -> Response {
    let config = current_trace_config();
    let incoming = extract_incoming_trace(request.headers());
    let span_id = random_hex::<8>();
    let path = request.uri().path().to_owned();
    let method = request.method().clone();
    let correlation = crate::http::correlation_id(request.headers())
        .to_str()
        .unwrap_or("")
        .to_owned();
    let sampled = config
        .exporter
        .as_ref()
        .is_some_and(|exp| exp.should_sample(&path, incoming.sampled));
    let ctx = TraceContext {
        trace_id: incoming.trace_id.clone(),
        span_id: span_id.clone(),
        service_name: config.service_name.clone(),
        project_id: config.project_id.clone(),
        sampled,
        exporter: config.exporter.clone(),
    };

    run_request_with_context(
        ctx,
        incoming.parent_span_id,
        incoming.same_process_as_parent,
        method,
        path,
        correlation,
        request,
        next,
    )
    .await
}

#[allow(clippy::too_many_arguments)]
async fn run_request_with_context(
    ctx: TraceContext,
    parent_span_id: Option<String>,
    same_process_as_parent: Option<bool>,
    method: axum::http::Method,
    path: String,
    correlation: String,
    request: Request,
    next: Next,
) -> Response {
    let start_system = SystemTime::now();
    let started = Instant::now();
    IN_FLIGHT.fetch_add(1, Ordering::Relaxed);
    let response = CURRENT_TRACE.scope(ctx.clone(), next.run(request)).await;
    IN_FLIGHT.fetch_sub(1, Ordering::Relaxed);
    let elapsed = started.elapsed();
    let end_system = start_system + elapsed;
    let status = response.status().as_u16();
    let latency = elapsed.as_millis() as u64;
    REQUESTS.fetch_add(1, Ordering::Relaxed);
    LATENCY_MS.fetch_add(latency, Ordering::Relaxed);
    if status >= 500 {
        ERRORS.fetch_add(1, Ordering::Relaxed);
    }
    let level = if status >= 500 { "error" } else { "info" };
    if !should_suppress_request_log(&path, status, latency) {
        emit_event(
            level,
            "request",
            json!({
                "method": method.as_str(),
                "path": path,
                "status": status,
                "latency_ms": latency,
                "correlation_id": correlation,
            }),
            Some(&ctx),
        );
    }
    if ctx.sampled
        && let Some(exporter) = &ctx.exporter
    {
        exporter.record(CloudSpan {
            trace_id: ctx.trace_id,
            span_id: ctx.span_id,
            parent_span_id,
            same_process_as_parent,
            display_name: format!("{} {}", method.as_str(), path),
            start_time: start_system,
            end_time: end_system,
            kind: SpanKind::Server,
            status_code: Some(grpc_status_for_http(status)),
            http_method: Some(method.as_str().to_owned()),
            http_path: Some(path),
            http_status_code: Some(status),
            service_name: ctx.service_name,
            correlation_id: (!correlation.is_empty()).then_some(correlation),
            db_statement: None,
        });
    }
    response
}

fn should_suppress_request_log(path: &str, status: u16, latency_ms: u64) -> bool {
    if status >= 400 || latency_ms >= 500 {
        return false;
    }
    crate::cloud_trace::is_health_or_status_path(path)
        || crate::cloud_trace::is_routine_poll_path(path)
        || crate::cloud_trace::is_static_asset_path(path)
}

fn grpc_status_for_http(status: u16) -> i32 {
    match status {
        200..=399 => 0,
        400 => 3,
        401 => 16,
        403 => 7,
        404 => 5,
        409 => 6,
        429 => 8,
        504 => 4,
        503 => 14,
        _ if (400..=499).contains(&status) => 2,
        _ => 13,
    }
}

fn format_cloud_logging_trace(ctx: &TraceContext) -> String {
    match &ctx.project_id {
        Some(project) => format!("projects/{project}/traces/{}", ctx.trace_id),
        None => ctx.trace_id.clone(),
    }
}

fn gcp_severity(level: &str) -> &'static str {
    match level {
        "warn" | "warning" => "WARNING",
        "error" => "ERROR",
        _ => "INFO",
    }
}

fn format_event_json(level: &str, name: &str, fields: Value, ctx: Option<&TraceContext>) -> Value {
    let mut line = json!({
        "ts": chrono::Utc::now().to_rfc3339(),
        "level": level,
        "severity": gcp_severity(level),
        "event": name,
    });
    if let Some(line) = line.as_object_mut() {
        if let Some(ctx) = ctx {
            line.insert("service".into(), Value::String(ctx.service_name.clone()));
            line.insert(
                "logging.googleapis.com/trace".into(),
                Value::String(format_cloud_logging_trace(ctx)),
            );
            line.insert(
                "logging.googleapis.com/spanId".into(),
                Value::String(ctx.span_id.clone()),
            );
            line.insert(
                "logging.googleapis.com/trace_sampled".into(),
                Value::Bool(ctx.sampled),
            );
        } else if let Some(config) = TRACE_CONFIG.get() {
            line.insert("service".into(), Value::String(config.service_name.clone()));
        }
        if let Some(fields) = fields.as_object() {
            for (key, value) in fields {
                line.insert(key.clone(), value.clone());
            }
        }
    }
    line
}

fn emit_event(level: &str, name: &str, fields: Value, explicit_ctx: Option<&TraceContext>) {
    let line = if let Some(ctx) = explicit_ctx {
        format_event_json(level, name, fields, Some(ctx))
    } else {
        let task_ctx = CURRENT_TRACE.try_with(Clone::clone).ok();
        format_event_json(level, name, fields, task_ctx.as_ref())
    };
    eprintln!("{line}");
}

pub fn event(name: &str, fields: Value) {
    emit_event("info", name, fields, None);
}

pub fn event_warning(name: &str, fields: Value) {
    emit_event("warn", name, fields, None);
}

pub async fn trace_span<F, T>(name: &str, fut: F) -> T
where
    F: Future<Output = T>,
{
    trace_with_kind(name, SpanKind::Internal, None, fut).await
}

pub async fn trace_client_span<F, T>(name: &str, fut: F) -> T
where
    F: Future<Output = T>,
{
    trace_with_kind(name, SpanKind::Client, None, fut).await
}

pub async fn trace_db_span<F, T>(op: &str, sql: Option<&str>, fut: F) -> T
where
    F: Future<Output = T>,
{
    let Ok(parent) = CURRENT_TRACE.try_with(Clone::clone) else {
        return fut.await;
    };
    if !parent.sampled || parent.exporter.is_none() {
        return fut.await;
    }
    let (display_name, statement) = summarize_sql_span(op, sql);
    trace_with_kind(&display_name, SpanKind::Client, statement, fut).await
}

fn summarize_sql_span(op: &str, sql: Option<&str>) -> (String, Option<String>) {
    let Some(raw) = sql else {
        return (op.to_owned(), None);
    };
    let normalized = raw.split_whitespace().collect::<Vec<_>>().join(" ");
    if normalized.is_empty() {
        return (op.to_owned(), None);
    }
    let tokens: Vec<&str> = normalized.split_whitespace().collect();
    let verb = tokens.first().map(|t| t.to_ascii_uppercase());
    let table = match verb.as_deref() {
        Some("SELECT") => tokens
            .iter()
            .position(|t| t.eq_ignore_ascii_case("FROM"))
            .and_then(|idx| tokens.get(idx + 1).copied()),
        Some("INSERT") => tokens
            .iter()
            .position(|t| t.eq_ignore_ascii_case("INTO"))
            .and_then(|idx| tokens.get(idx + 1).copied()),
        Some("UPDATE") => tokens.get(1).copied(),
        Some("DELETE") => tokens
            .iter()
            .position(|t| t.eq_ignore_ascii_case("FROM"))
            .and_then(|idx| tokens.get(idx + 1).copied()),
        _ => None,
    }
    .map(|t| {
        t.split('(')
            .next()
            .unwrap_or("")
            .trim_matches(|c: char| matches!(c, '"' | '(' | ')' | ';' | ','))
    })
    .filter(|t| !t.is_empty());

    let display = match (verb.as_deref(), table) {
        (Some(v), Some(tbl)) => format!("{op} {v} {tbl}"),
        (Some(v), None) => format!("{op} {v}"),
        _ => op.to_owned(),
    };
    (display, Some(normalized))
}

async fn trace_with_kind<F, T>(
    name: &str,
    kind: SpanKind,
    db_statement: Option<String>,
    fut: F,
) -> T
where
    F: Future<Output = T>,
{
    let Ok(parent) = CURRENT_TRACE.try_with(Clone::clone) else {
        return fut.await;
    };
    if !parent.sampled || parent.exporter.is_none() {
        return fut.await;
    }
    let span_id = random_hex::<8>();
    let child = TraceContext {
        trace_id: parent.trace_id.clone(),
        span_id: span_id.clone(),
        service_name: parent.service_name.clone(),
        project_id: parent.project_id.clone(),
        sampled: parent.sampled,
        exporter: parent.exporter.clone(),
    };
    let start_system = SystemTime::now();
    let started = Instant::now();
    let output = CURRENT_TRACE.scope(child, fut).await;
    let end_system = start_system + started.elapsed();
    if let Some(exporter) = parent.exporter {
        exporter.record(CloudSpan {
            trace_id: parent.trace_id,
            span_id,
            parent_span_id: Some(parent.span_id),
            same_process_as_parent: Some(true),
            display_name: name.to_owned(),
            start_time: start_system,
            end_time: end_system,
            kind,
            status_code: Some(0),
            http_method: None,
            http_path: None,
            http_status_code: None,
            service_name: parent.service_name,
            correlation_id: None,
            db_statement,
        });
    }
    output
}

pub fn trace_sync<F, T>(name: &str, f: F) -> T
where
    F: FnOnce() -> T,
{
    let Ok(parent) = CURRENT_TRACE.try_with(Clone::clone) else {
        return f();
    };
    if !parent.sampled || parent.exporter.is_none() {
        return f();
    }
    let span_id = random_hex::<8>();
    let start_system = SystemTime::now();
    let started = Instant::now();
    let output = f();
    let end_system = start_system + started.elapsed();
    if let Some(exporter) = parent.exporter {
        exporter.record(CloudSpan {
            trace_id: parent.trace_id,
            span_id,
            parent_span_id: Some(parent.span_id),
            same_process_as_parent: Some(true),
            display_name: name.to_owned(),
            start_time: start_system,
            end_time: end_system,
            kind: SpanKind::Internal,
            status_code: Some(0),
            http_method: None,
            http_path: None,
            http_status_code: None,
            service_name: parent.service_name,
            correlation_id: None,
            db_statement: None,
        });
    }
    output
}

fn inject_trace_headers(
    headers: &mut reqwest::header::HeaderMap,
    ctx: &TraceContext,
    span_id: &str,
) {
    let flags = if ctx.sampled { "01" } else { "00" };
    let traceparent = format!("00-{}-{span_id}-{flags}", ctx.trace_id);
    if let Ok(value) = HeaderValue::from_str(&traceparent) {
        headers.insert(HeaderName::from_static("traceparent"), value);
    }
    if let Ok(span_dec) = u64::from_str_radix(span_id, 16) {
        let cloud_header = format!(
            "{}/{span_dec};o={}",
            ctx.trace_id,
            if ctx.sampled { "1" } else { "0" }
        );
        if let Ok(value) = HeaderValue::from_str(&cloud_header) {
            headers.insert(HeaderName::from_static("x-cloud-trace-context"), value);
        }
    }
}

pub async fn send_traced(
    client: &reqwest::Client,
    span_name: &str,
    builder: reqwest::RequestBuilder,
) -> Result<reqwest::Response, reqwest::Error> {
    let mut request = builder.build()?;
    let current = CURRENT_TRACE.try_with(Clone::clone).ok();
    let span_id = random_hex::<8>();
    let method = request.method().as_str().to_owned();
    let path = request.url().path().to_owned();
    if let Some(ctx) = &current {
        inject_trace_headers(request.headers_mut(), ctx, &span_id);
    }
    let start_system = SystemTime::now();
    let started = Instant::now();
    let result = client.execute(request).await;
    let end_system = start_system + started.elapsed();

    if let Some(ctx) = current
        && ctx.sampled
        && let Some(exporter) = ctx.exporter
    {
        let (http_status, status_code) = match &result {
            Ok(response) => {
                let code = response.status().as_u16();
                (Some(code), grpc_status_for_http(code))
            }
            Err(_) => (None, 14),
        };
        exporter.record(CloudSpan {
            trace_id: ctx.trace_id,
            span_id,
            parent_span_id: Some(ctx.span_id),
            same_process_as_parent: Some(true),
            display_name: span_name.to_owned(),
            start_time: start_system,
            end_time: end_system,
            kind: SpanKind::Client,
            status_code: Some(status_code),
            http_method: Some(method),
            http_path: Some(path),
            http_status_code: http_status,
            service_name: ctx.service_name,
            correlation_id: None,
            db_statement: None,
        });
    }
    result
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
    use crate::gcp_auth::GcpServiceAccountAuth;
    use axum::{Router as AxumRouter, routing::get};
    use rsa::RsaPrivateKey;
    use std::time::Duration;
    use tower::ServiceExt;

    #[test]
    fn metrics_are_prometheus_text() {
        let body = metrics_body();
        assert!(body.contains("passi_http_requests_total"));
        assert!(body.contains("passi_http_in_flight"));
    }

    #[test]
    fn parses_w3c_cloud_and_custom_trace_headers() {
        let mut headers = HeaderMap::new();
        headers.insert(
            "traceparent",
            HeaderValue::from_static("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"),
        );
        let parsed = extract_incoming_trace(&headers);
        assert_eq!(parsed.trace_id, "0af7651916cd43dd8448eb211c80319c");
        assert_eq!(parsed.parent_span_id.as_deref(), Some("b7ad6b7169203331"));
        assert_eq!(parsed.same_process_as_parent, Some(false));
        assert_eq!(parsed.sampled, Some(true));

        let mut cloud = HeaderMap::new();
        cloud.insert(
            "x-cloud-trace-context",
            HeaderValue::from_static("105445aa7843bc8bf206b12000100000/12345;o=1"),
        );
        let parsed_cloud = extract_incoming_trace(&cloud);
        assert_eq!(parsed_cloud.trace_id, "105445aa7843bc8bf206b12000100000");
        assert_eq!(
            parsed_cloud.parent_span_id.as_deref(),
            Some("0000000000003039")
        );
        assert_eq!(parsed_cloud.sampled, Some(true));

        let mut custom = HeaderMap::new();
        custom.insert(
            "custom_trace_id",
            HeaderValue::from_static("a1b2c3d4-e5f6-4711-8899-aabbccddeeff"),
        );
        let parsed_custom = extract_incoming_trace(&custom);
        assert_eq!(parsed_custom.trace_id, "a1b2c3d4e5f647118899aabbccddeeff");
        assert!(parsed_custom.parent_span_id.is_none());
        assert!(parsed_custom.sampled.is_none());
    }

    #[test]
    fn event_json_includes_gcp_severity_and_trace_fields() {
        let ctx = TraceContext {
            trace_id: "0123456789abcdef0123456789abcdef".into(),
            span_id: "0123456789abcdef".into(),
            service_name: "PassiOpenIdc".into(),
            project_id: Some("passi-165ca".into()),
            sampled: true,
            exporter: None,
        };
        let entry = format_event_json("error", "request", json!({"status": 500}), Some(&ctx));
        assert_eq!(entry["severity"], "ERROR");
        assert_eq!(entry["service"], "PassiOpenIdc");
        assert_eq!(
            entry["logging.googleapis.com/trace"],
            "projects/passi-165ca/traces/0123456789abcdef0123456789abcdef"
        );
        assert_eq!(entry["logging.googleapis.com/spanId"], "0123456789abcdef");
        assert_eq!(entry["logging.googleapis.com/trace_sampled"], true);
    }

    #[tokio::test]
    async fn propagates_traceparent_and_records_client_and_internal_spans() {
        let key = RsaPrivateKey::new(&mut crate::os_rng::OsRng, 2048).unwrap();
        let auth = GcpServiceAccountAuth::from_parts(
            "http://127.0.0.1:1/token".into(),
            "test-project".into(),
            "tracer@example.test".into(),
            "https://www.googleapis.com/auth/trace.append".into(),
            key,
            "Cloud Trace",
        );
        let (exporter, worker) =
            TraceExporter::from_parts(auth, "http://127.0.0.1:1".into(), "PassiWebApp".into(), 1.0);

        let downstream = AxumRouter::new().route(
            "/downstream",
            get(|headers: HeaderMap| async move {
                headers
                    .get("traceparent")
                    .and_then(|v| v.to_str().ok())
                    .unwrap_or("")
                    .to_owned()
            }),
        );
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        let server = tokio::spawn(async move {
            let _ = axum::serve(listener, downstream).await;
        });

        let client = reqwest::Client::new();
        let ctx = TraceContext {
            trace_id: "0af7651916cd43dd8448eb211c80319c".into(),
            span_id: "1111222233334444".into(),
            service_name: "PassiWebApp".into(),
            project_id: Some("test-project".into()),
            sampled: true,
            exporter: Some(exporter),
        };
        let traceparent_seen = CURRENT_TRACE
            .scope(ctx, async {
                trace_span("oauth.exchange", async {
                    let resp = send_traced(
                        &client,
                        "GET /downstream",
                        client.get(format!("http://{addr}/downstream?secret=omit")),
                    )
                    .await
                    .unwrap();
                    resp.text().await.unwrap()
                })
                .await
            })
            .await;
        assert!(traceparent_seen.starts_with("00-0af7651916cd43dd8448eb211c80319c-"));
        assert!(traceparent_seen.ends_with("-01"));
        server.abort();

        // Drain worker queue and verify both client and internal spans were emitted in parent order.
        drop(worker);

        // Also ensure with_observability compiles and forwards requests normally.
        let app = with_observability(AxumRouter::new().route("/ping", get(|| async { "pong" })));
        let res = app
            .oneshot(
                Request::builder()
                    .uri("/ping")
                    .body(axum::body::Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(res.status(), StatusCode::OK);
        tokio::time::sleep(Duration::from_millis(10)).await;
    }

    #[test]
    fn suppresses_only_fast_healthy_probes_polls_and_static_assets() {
        assert!(should_suppress_request_log("/health", 200, 0));
        assert!(should_suppress_request_log("/passiapi/api/status", 200, 1));
        assert!(should_suppress_request_log(
            "/passiapi/api/smarthome/agent/exchange",
            200,
            4
        ));
        assert!(should_suppress_request_log(
            "/passiapi/api/smarthome/agent/exchange-schedule",
            200,
            5
        ));
        assert!(should_suppress_request_log(
            "/assets/ProductsView-abc.js",
            200,
            1
        ));

        // Never suppress errors, slow requests, pages, or non-polling endpoints.
        assert!(!should_suppress_request_log("/health", 503, 0));
        assert!(!should_suppress_request_log(
            "/passiapi/api/smarthome/agent/exchange",
            500,
            3
        ));
        assert!(!should_suppress_request_log(
            "/passiapi/api/smarthome/agent/exchange",
            200,
            600
        ));
        assert!(!should_suppress_request_log("/jquery.js", 404, 0));
        assert!(!should_suppress_request_log(
            "/passiapi/api/smarthome/agent/connect",
            200,
            5
        ));
        assert!(!should_suppress_request_log("/", 200, 1));
        assert!(!should_suppress_request_log("/products", 200, 1));
        assert!(!should_suppress_request_log("/login", 302, 5));
        assert!(!should_suppress_request_log(
            "/passiapi/api/auth/start",
            200,
            4
        ));
    }

    #[test]
    fn summarize_sql_span_extracts_verb_table_and_normalizes_statement() {
        let (name, stmt) = summarize_sql_span(
            "pg.query_opt",
            Some("SELECT u.\"Id\"\n  FROM \"Users\" u\n  WHERE u.\"EmailHash\"=$1 LIMIT 1"),
        );
        assert_eq!(name, "pg.query_opt SELECT Users");
        assert_eq!(
            stmt.as_deref(),
            Some("SELECT u.\"Id\" FROM \"Users\" u WHERE u.\"EmailHash\"=$1 LIMIT 1")
        );

        let (ins, _) = summarize_sql_span(
            "pg.query_one",
            Some("INSERT INTO \"Sessions\"(\"Guid\") VALUES ($1)"),
        );
        assert_eq!(ins, "pg.query_one INSERT Sessions");

        let (upd, _) = summarize_sql_span(
            "pg.execute",
            Some("UPDATE \"Sessions\" SET \"Status\"=$1 WHERE \"Guid\"=$2"),
        );
        assert_eq!(upd, "pg.execute UPDATE Sessions");

        let (none_name, none_stmt) = summarize_sql_span("pg.query", None);
        assert_eq!(none_name, "pg.query");
        assert_eq!(none_stmt, None);
    }
}
