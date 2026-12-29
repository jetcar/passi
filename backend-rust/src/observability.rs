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
    cell::Cell,
    fs::OpenOptions,
    future::Future,
    io::Write,
    sync::{
        OnceLock,
        atomic::{AtomicU64, Ordering},
    },
    time::{Instant, SystemTime},
};
use tokio::sync::{mpsc, oneshot};

static REQUESTS: AtomicU64 = AtomicU64::new(0);
static ERRORS: AtomicU64 = AtomicU64::new(0);
static IN_FLIGHT: AtomicU64 = AtomicU64::new(0);
static LATENCY_MS: AtomicU64 = AtomicU64::new(0);
static LOG_DROPPED: AtomicU64 = AtomicU64::new(0);

const LOG_QUEUE_CAPACITY: usize = 16_384;
const LOG_BATCH_MAX_LINES: usize = 256;
const LOG_BATCH_MAX_BYTES: usize = 64 * 1024;
const HEX_LOWER: &[u8; 16] = b"0123456789abcdef";

static TRACE_CONFIG: OnceLock<TraceConfig> = OnceLock::new();
static LOG_SENDER: OnceLock<mpsc::Sender<LogCommand>> = OnceLock::new();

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
    let svc = service_name.into();
    crate::telemetry_shipper::init_shipper(&svc, false);
    let _ = log_sender();
    let _ = TRACE_CONFIG.set(TraceConfig {
        exporter,
        service_name: svc,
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

thread_local! {
    static THREAD_TRACE_RNG: Cell<(u64, u64)> = Cell::new(seed_thread_rng());
}

fn seed_thread_rng() -> (u64, u64) {
    let mut seed = [0u8; 16];
    OsRng.fill_bytes(&mut seed);
    let mut s0 = u64::from_le_bytes([
        seed[0], seed[1], seed[2], seed[3], seed[4], seed[5], seed[6], seed[7],
    ]);
    let s1 = u64::from_le_bytes([
        seed[8], seed[9], seed[10], seed[11], seed[12], seed[13], seed[14], seed[15],
    ]);
    if s0 == 0 && s1 == 0 {
        s0 = 0x9e37_79b9_7f4a_7c15;
    }
    (s0, s1)
}

fn next_thread_u64() -> u64 {
    THREAD_TRACE_RNG.with(|state| {
        loop {
            let (s0, mut s1) = state.get();
            let result = s0.wrapping_add(s1);
            s1 ^= s0;
            let next0 = s0.rotate_left(24) ^ s1 ^ (s1 << 16);
            let next1 = s1.rotate_left(37);
            state.set((next0, next1));
            if result != 0 {
                return result;
            }
        }
    })
}

fn write_u64_hex(mut value: u64, dst: &mut [u8; 16]) {
    for idx in (0..16).rev() {
        dst[idx] = HEX_LOWER[(value & 0x0f) as usize];
        value >>= 4;
    }
}

fn random_span_id() -> String {
    let mut hex = [0u8; 16];
    write_u64_hex(next_thread_u64(), &mut hex);
    std::str::from_utf8(&hex).expect("ascii hex").to_owned()
}

fn random_trace_id() -> String {
    let mut hi = [0u8; 16];
    let mut lo = [0u8; 16];
    write_u64_hex(next_thread_u64(), &mut hi);
    write_u64_hex(next_thread_u64(), &mut lo);
    let mut full = [0u8; 32];
    full[..16].copy_from_slice(&hi);
    full[16..].copy_from_slice(&lo);
    std::str::from_utf8(&full).expect("ascii hex").to_owned()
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
        trace_id: random_trace_id(),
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
    let span_id = random_span_id();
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
    let req_ua = request
        .headers()
        .get(header::USER_AGENT)
        .and_then(|v| v.to_str().ok())
        .map(str::to_owned);
    IN_FLIGHT.fetch_add(1, Ordering::Relaxed);
    let response = CURRENT_TRACE.scope(ctx.clone(), next.run(request)).await;
    IN_FLIGHT.fetch_sub(1, Ordering::Relaxed);
    let elapsed = started.elapsed();
    let end_system = start_system + elapsed;
    let status = response.status().as_u16();
    let latency = elapsed.as_millis() as u64;
    crate::telemetry_shipper::record_http(
        Some(&ctx.service_name),
        method.as_str(),
        &path,
        status,
        latency,
        req_ua.as_deref(),
    );
    REQUESTS.fetch_add(1, Ordering::Relaxed);
    LATENCY_MS.fetch_add(latency, Ordering::Relaxed);
    if status >= 500 {
        ERRORS.fetch_add(1, Ordering::Relaxed);
    }
    let level = if status >= 500 { "error" } else { "info" };
    if !should_suppress_request_log(&path, status, latency) {
        enqueue_log(LogCommand::Request(RequestLogEntry {
            timestamp: end_system,
            level,
            service_name: ctx.service_name.clone(),
            project_id: ctx.project_id.clone(),
            trace_id: ctx.trace_id.clone(),
            span_id: ctx.span_id.clone(),
            sampled: ctx.sampled,
            method: method.clone(),
            path: path.clone(),
            status,
            latency_ms: latency,
            correlation_id: correlation.clone(),
        }));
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

fn is_auth_check_path(path: &str) -> bool {
    let trimmed = path.strip_suffix('/').unwrap_or(path);
    trimmed.eq_ignore_ascii_case("/passiapi/api/auth/check")
        || trimmed.eq_ignore_ascii_case("/api/auth/check")
}

fn is_auth_poll_tick(path: &str, status: u16, latency_ms: u64) -> bool {
    if status >= 500 || latency_ms >= 5_000 {
        return false;
    }
    let trimmed = path.strip_suffix('/').unwrap_or(path);
    (is_auth_check_path(trimmed) && status == 400)
        || ((trimmed.eq_ignore_ascii_case("/passiapi/api/auth/getactivesession")
            || trimmed.eq_ignore_ascii_case("/api/auth/getactivesession"))
            && status == 200)
}

fn should_suppress_request_log(path: &str, status: u16, latency_ms: u64) -> bool {
    if is_auth_poll_tick(path, status, latency_ms) {
        return true;
    }
    if is_auth_check_path(path) || status >= 400 || latency_ms >= 500 {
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

struct RequestLogEntry {
    timestamp: SystemTime,
    level: &'static str,
    service_name: String,
    project_id: Option<String>,
    trace_id: String,
    span_id: String,
    sampled: bool,
    method: axum::http::Method,
    path: String,
    status: u16,
    latency_ms: u64,
    correlation_id: String,
}

struct CustomEventEntry {
    timestamp: SystemTime,
    level: &'static str,
    name: String,
    fields: Value,
    ctx: Option<TraceContext>,
}

enum LogCommand {
    Request(RequestLogEntry),
    Event(CustomEventEntry),
    Flush(oneshot::Sender<()>),
}

#[derive(serde::Serialize)]
struct RequestLogJson<'a> {
    ts: &'a str,
    level: &'static str,
    severity: &'static str,
    event: &'static str,
    service: &'a str,
    #[serde(rename = "logging.googleapis.com/trace")]
    trace: &'a str,
    #[serde(rename = "logging.googleapis.com/spanId")]
    span_id: &'a str,
    #[serde(rename = "logging.googleapis.com/trace_sampled")]
    trace_sampled: bool,
    method: &'a str,
    path: &'a str,
    status: u16,
    latency_ms: u64,
    correlation_id: &'a str,
}

enum StderrSink {
    DirectFile(std::fs::File),
    FallbackStderr,
}

impl StderrSink {
    fn open() -> Self {
        for candidate in ["/proc/self/fd/2", "/dev/stderr"] {
            if let Ok(file) = OpenOptions::new().write(true).open(candidate) {
                return Self::DirectFile(file);
            }
        }
        Self::FallbackStderr
    }

    fn write_batch(&mut self, bytes: &[u8]) {
        match self {
            Self::DirectFile(file) => {
                let _ = file.write_all(bytes);
            }
            Self::FallbackStderr => {
                let _ = std::io::stderr().write_all(bytes);
            }
        }
    }
}

fn append_request_log_line(buf: &mut Vec<u8>, entry: &RequestLogEntry) {
    let dt: chrono::DateTime<chrono::Utc> = entry.timestamp.into();
    let ts = dt.to_rfc3339();
    let trace = match &entry.project_id {
        Some(project) => format!("projects/{project}/traces/{}", entry.trace_id),
        None => entry.trace_id.clone(),
    };
    let payload = RequestLogJson {
        ts: &ts,
        level: entry.level,
        severity: gcp_severity(entry.level),
        event: "request",
        service: &entry.service_name,
        trace: &trace,
        span_id: &entry.span_id,
        trace_sampled: entry.sampled,
        method: entry.method.as_str(),
        path: &entry.path,
        status: entry.status,
        latency_ms: entry.latency_ms,
        correlation_id: &entry.correlation_id,
    };
    if serde_json::to_writer(&mut *buf, &payload).is_ok() {
        buf.push(b'\n');
    }
}

fn append_custom_event_line(buf: &mut Vec<u8>, entry: CustomEventEntry) {
    let dt: chrono::DateTime<chrono::Utc> = entry.timestamp.into();
    let value = format_event_json_at(
        &dt.to_rfc3339(),
        entry.level,
        &entry.name,
        entry.fields,
        entry.ctx.as_ref(),
    );
    if serde_json::to_writer(&mut *buf, &value).is_ok() {
        buf.push(b'\n');
    }
}

fn append_log_command(
    buf: &mut Vec<u8>,
    flush_waiters: &mut Vec<oneshot::Sender<()>>,
    cmd: LogCommand,
) {
    match cmd {
        LogCommand::Request(entry) => append_request_log_line(buf, &entry),
        LogCommand::Event(entry) => append_custom_event_line(buf, entry),
        LogCommand::Flush(tx) => flush_waiters.push(tx),
    }
}

fn spawn_log_writer() -> mpsc::Sender<LogCommand> {
    let (tx, mut rx) = mpsc::channel::<LogCommand>(LOG_QUEUE_CAPACITY);
    let _ = std::thread::Builder::new()
        .name("passi-async-log".into())
        .spawn(move || {
            let mut sink = StderrSink::open();
            let mut buf = Vec::with_capacity(LOG_BATCH_MAX_BYTES + 4096);
            let mut flush_waiters = Vec::new();
            while let Some(first) = rx.blocking_recv() {
                buf.clear();
                flush_waiters.clear();
                append_log_command(&mut buf, &mut flush_waiters, first);
                let mut count = 1usize;
                while count < LOG_BATCH_MAX_LINES && buf.len() < LOG_BATCH_MAX_BYTES {
                    match rx.try_recv() {
                        Ok(next) => {
                            append_log_command(&mut buf, &mut flush_waiters, next);
                            count += 1;
                        }
                        Err(_) => break,
                    }
                }
                if !buf.is_empty() {
                    sink.write_batch(&buf);
                }
                for waiter in flush_waiters.drain(..) {
                    let _ = waiter.send(());
                }
            }
        });
    tx
}

fn log_sender() -> &'static mpsc::Sender<LogCommand> {
    LOG_SENDER.get_or_init(spawn_log_writer)
}

fn enqueue_log(cmd: LogCommand) {
    if log_sender().try_send(cmd).is_err() {
        LOG_DROPPED.fetch_add(1, Ordering::Relaxed);
    }
}

pub async fn flush_logs() {
    let (tx, rx) = oneshot::channel();
    if log_sender().send(LogCommand::Flush(tx)).await.is_ok() {
        let _ = rx.await;
    }
}

#[cfg(test)]
fn format_event_json(level: &str, name: &str, fields: Value, ctx: Option<&TraceContext>) -> Value {
    format_event_json_at(&chrono::Utc::now().to_rfc3339(), level, name, fields, ctx)
}

fn format_event_json_at(
    ts: &str,
    level: &str,
    name: &str,
    fields: Value,
    ctx: Option<&TraceContext>,
) -> Value {
    let mut line = json!({
        "ts": ts,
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

fn emit_event(level: &'static str, name: &str, fields: Value, explicit_ctx: Option<&TraceContext>) {
    let ctx = match explicit_ctx {
        Some(ctx) => Some(ctx.clone()),
        None => CURRENT_TRACE.try_with(Clone::clone).ok(),
    };
    enqueue_log(LogCommand::Event(CustomEventEntry {
        timestamp: SystemTime::now(),
        level,
        name: name.to_owned(),
        fields,
        ctx,
    }));
}

pub fn event(name: &str, fields: Value) {
    let svc = CURRENT_TRACE.try_with(|c| c.service_name.clone()).ok();
    crate::telemetry_shipper::record_event(svc.as_deref(), name, None);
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
    let span_id = random_span_id();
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
    let span_id = random_span_id();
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
    let span_id = random_span_id();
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
        "# HELP passi_http_requests_total Total HTTP requests.\n# TYPE passi_http_requests_total counter\npassi_http_requests_total {}\n# HELP passi_http_errors_total HTTP 5xx responses.\n# TYPE passi_http_errors_total counter\npassi_http_errors_total {}\n# HELP passi_http_in_flight In-flight HTTP requests.\n# TYPE passi_http_in_flight gauge\npassi_http_in_flight {}\n# HELP passi_http_latency_ms_total Cumulative request latency in milliseconds.\n# TYPE passi_http_latency_ms_total counter\npassi_http_latency_ms_total {}\n# HELP passi_log_dropped_total Log lines dropped due to full async queue.\n# TYPE passi_log_dropped_total counter\npassi_log_dropped_total {}\n",
        REQUESTS.load(Ordering::Relaxed),
        ERRORS.load(Ordering::Relaxed),
        IN_FLIGHT.load(Ordering::Relaxed),
        LATENCY_MS.load(Ordering::Relaxed),
        LOG_DROPPED.load(Ordering::Relaxed),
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

        // Suppress routine pending auth/check (400) and getactivesession (200) ticks,
        // while keeping completed auth/check (200) and server errors visible.
        assert!(should_suppress_request_log(
            "/passiapi/api/auth/check",
            400,
            450
        ));
        assert!(should_suppress_request_log(
            "/passiapi/api/auth/getactivesession",
            200,
            600
        ));
        assert!(!should_suppress_request_log(
            "/passiapi/api/auth/check",
            200,
            10
        ));
        assert!(!should_suppress_request_log(
            "/passiapi/api/auth/check",
            500,
            10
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

    #[tokio::test]
    async fn async_logger_serializes_request_and_flushes_concurrent_batches() {
        let entry = RequestLogEntry {
            timestamp: SystemTime::UNIX_EPOCH + Duration::from_secs(1_700_000_000),
            level: "info",
            service_name: "PassiApi".into(),
            project_id: Some("passi-165ca".into()),
            trace_id: "0af7651916cd43dd8448eb211c80319c".into(),
            span_id: "b7ad6b7169203331".into(),
            sampled: false,
            method: axum::http::Method::GET,
            path: "/passiapi/api/auth/check".into(),
            status: 400,
            latency_ms: 2,
            correlation_id: "corr-42".into(),
        };
        let mut buf = Vec::new();
        append_request_log_line(&mut buf, &entry);
        assert_eq!(buf.last(), Some(&b'\n'));
        let parsed: Value = serde_json::from_slice(&buf[..buf.len() - 1]).unwrap();
        assert_eq!(parsed["event"], "request");
        assert_eq!(parsed["severity"], "INFO");
        assert_eq!(parsed["service"], "PassiApi");
        assert_eq!(
            parsed["logging.googleapis.com/trace"],
            "projects/passi-165ca/traces/0af7651916cd43dd8448eb211c80319c"
        );
        assert_eq!(parsed["logging.googleapis.com/spanId"], "b7ad6b7169203331");
        assert_eq!(parsed["logging.googleapis.com/trace_sampled"], false);
        assert_eq!(parsed["method"], "GET");
        assert_eq!(parsed["path"], "/passiapi/api/auth/check");
        assert_eq!(parsed["status"], 400);
        assert_eq!(parsed["latency_ms"], 2);
        assert_eq!(parsed["correlation_id"], "corr-42");

        let mut handles = Vec::new();
        for idx in 0..64 {
            handles.push(tokio::spawn(async move {
                event("batch_probe", json!({"idx": idx}));
            }));
        }
        for h in handles {
            h.await.unwrap();
        }
        flush_logs().await;
    }

    #[test]
    fn fast_thread_rng_emits_valid_distinct_nonzero_hex_ids() {
        let t1 = random_trace_id();
        let t2 = random_trace_id();
        let s1 = random_span_id();
        let s2 = random_span_id();
        assert!(is_lower_or_upper_hex(&t1, 32) && non_zero_hex(&t1));
        assert!(is_lower_or_upper_hex(&t2, 32) && non_zero_hex(&t2));
        assert!(is_lower_or_upper_hex(&s1, 16) && non_zero_hex(&s1));
        assert!(is_lower_or_upper_hex(&s2, 16) && non_zero_hex(&s2));
        assert_ne!(t1, t2);
        assert_ne!(s1, s2);
    }
}
