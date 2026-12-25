//! Non-blocking Google Cloud Trace v2 batch exporter with rate-limited sampling.

use crate::gcp_auth::{GcpServiceAccountAuth, setting, validate_endpoint};
use serde_json::{Map, Value, json};
use std::{
    sync::{
        Arc,
        atomic::{AtomicU64, Ordering},
    },
    time::{Duration, Instant, SystemTime},
};
use tokio::sync::mpsc;

const TRACE_SCOPE: &str = "https://www.googleapis.com/auth/trace.append";
const QUEUE_CAPACITY: usize = 2048;
const MAX_BATCH_SIZE: usize = 128;
const FLUSH_INTERVAL: Duration = Duration::from_secs(5);
const DEFAULT_QPS: f64 = 0.5;
const DEFAULT_BURST: f64 = 5.0;

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum SpanKind {
    Server,
    Client,
    Internal,
}

impl SpanKind {
    fn as_str(self) -> &'static str {
        match self {
            Self::Server => "SERVER",
            Self::Client => "CLIENT",
            Self::Internal => "INTERNAL",
        }
    }
}

#[derive(Clone, Debug)]
pub struct CloudSpan {
    pub trace_id: String,
    pub span_id: String,
    pub parent_span_id: Option<String>,
    pub same_process_as_parent: Option<bool>,
    pub display_name: String,
    pub start_time: SystemTime,
    pub end_time: SystemTime,
    pub kind: SpanKind,
    pub status_code: Option<i32>,
    pub http_method: Option<String>,
    pub http_path: Option<String>,
    pub http_status_code: Option<u16>,
    pub service_name: String,
    pub correlation_id: Option<String>,
    pub db_statement: Option<String>,
}

const TOKEN_SCALE: u64 = 1_000_000;
const TOKENS_BITS: u32 = 26;
const TOKENS_MASK: u64 = (1 << TOKENS_BITS) - 1;
const MAX_TIMESTAMP_MS: u64 = (1 << (64 - TOKENS_BITS)) - 1;

/// Lock-free token bucket packing (last_refill_ms << 26 | micro_tokens) into one AtomicU64.
/// Eliminates mutex contention on every incoming HTTP request.
struct AtomicTokenBucket {
    qps: f64,
    burst_micros: u64,
    base: Instant,
    state: AtomicU64,
}

impl AtomicTokenBucket {
    fn new(qps: f64) -> Self {
        let burst_micros = if qps > 0.0 {
            ((DEFAULT_BURST * TOKEN_SCALE as f64) as u64).min(TOKENS_MASK)
        } else {
            0
        };
        Self {
            qps,
            burst_micros,
            base: Instant::now(),
            state: AtomicU64::new(burst_micros),
        }
    }

    fn take(&self, now: Instant) -> bool {
        if self.qps <= 0.0 {
            return false;
        }
        let now_ms =
            (now.saturating_duration_since(self.base).as_millis() as u64).min(MAX_TIMESTAMP_MS);
        self.state
            .fetch_update(Ordering::Relaxed, Ordering::Relaxed, |packed| {
                let last_ms = packed >> TOKENS_BITS;
                let tokens = packed & TOKENS_MASK;
                let elapsed_ms = now_ms.saturating_sub(last_ms);
                let added = ((elapsed_ms as f64) * self.qps * 1_000.0) as u64;
                let (new_last_ms, new_tokens) = if added > 0 || tokens >= self.burst_micros {
                    (now_ms, tokens.saturating_add(added).min(self.burst_micros))
                } else {
                    (last_ms, tokens)
                };
                if new_tokens >= TOKEN_SCALE {
                    Some((new_last_ms << TOKENS_BITS) | (new_tokens - TOKEN_SCALE))
                } else {
                    None
                }
            })
            .is_ok()
    }
}

#[derive(Clone)]
pub struct TraceExporter {
    project_id: String,
    service_name: String,
    tx: mpsc::Sender<CloudSpan>,
    limiter: Arc<AtomicTokenBucket>,
}

pub struct TraceWorker {
    auth: GcpServiceAccountAuth,
    api_base: String,
    rx: mpsc::Receiver<CloudSpan>,
}

impl TraceExporter {
    pub fn from_environment(production: bool) -> Result<Option<(Self, TraceWorker)>, &'static str> {
        let Some(credentials_path) = setting("PASSI_TRACE_CREDENTIALS_PATH") else {
            return Ok(None);
        };
        let auth = GcpServiceAccountAuth::from_file(
            &credentials_path,
            setting("PASSI_TRACE_PROJECT_ID"),
            TRACE_SCOPE,
            production,
            "Cloud Trace",
        )?;
        let api_base = validate_endpoint(
            &setting("PASSI_TRACE_API_BASE")
                .unwrap_or_else(|| "https://cloudtrace.googleapis.com".into()),
            production,
            false,
            "Cloud Trace",
        )?;
        let service_name =
            setting("PASSI_TRACE_SERVICE_NAME").unwrap_or_else(|| "PassiRust".into());
        let qps = match setting("PASSI_TRACE_QPS") {
            Some(raw) => {
                let parsed: f64 = raw.parse().map_err(|_| "Invalid PASSI_TRACE_QPS")?;
                if !parsed.is_finite() || parsed < 0.0 {
                    return Err("Invalid PASSI_TRACE_QPS");
                }
                parsed
            }
            None => DEFAULT_QPS,
        };
        Ok(Some(Self::from_parts(auth, api_base, service_name, qps)))
    }

    pub(crate) fn from_parts(
        auth: GcpServiceAccountAuth,
        api_base: String,
        service_name: String,
        qps: f64,
    ) -> (Self, TraceWorker) {
        let (tx, rx) = mpsc::channel(QUEUE_CAPACITY);
        let exporter = Self {
            project_id: auth.project_id().to_owned(),
            service_name,
            tx,
            limiter: Arc::new(AtomicTokenBucket::new(qps)),
        };
        let worker = TraceWorker { auth, api_base, rx };
        (exporter, worker)
    }

    pub fn project_id(&self) -> &str {
        &self.project_id
    }

    pub fn service_name(&self) -> &str {
        &self.service_name
    }

    pub fn should_sample(&self, path: &str, upstream_sampled: Option<bool>) -> bool {
        if should_ignore_path(path) {
            return false;
        }
        match upstream_sampled {
            Some(sampled) => sampled,
            None => self.limiter.take(Instant::now()),
        }
    }

    pub fn record(&self, span: CloudSpan) {
        let _ = self.tx.try_send(span);
    }
}

impl TraceWorker {
    pub async fn run(mut self) {
        let mut interval = tokio::time::interval(FLUSH_INTERVAL);
        interval.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Delay);
        let mut batch = Vec::with_capacity(MAX_BATCH_SIZE);
        loop {
            tokio::select! {
                maybe_span = self.rx.recv() => {
                    match maybe_span {
                        Some(span) => {
                            batch.push(span);
                            while batch.len() < MAX_BATCH_SIZE {
                                match self.rx.try_recv() {
                                    Ok(next) => batch.push(next),
                                    Err(_) => break,
                                }
                            }
                            if batch.len() >= MAX_BATCH_SIZE {
                                self.flush_batch(&mut batch).await;
                            }
                        }
                        None => {
                            self.flush_batch(&mut batch).await;
                            break;
                        }
                    }
                }
                _ = interval.tick() => {
                    if !batch.is_empty() {
                        self.flush_batch(&mut batch).await;
                    }
                }
            }
        }
    }

    pub(crate) async fn flush_batch(&self, batch: &mut Vec<CloudSpan>) {
        if batch.is_empty() {
            return;
        }
        let payload = build_batch_payload(self.auth.project_id(), batch);
        batch.clear();
        if let Err(error) = self.send_payload(&payload).await {
            crate::observability::event_warning(
                "cloud_trace_export_failed",
                json!({"detail": error}),
            );
        }
    }

    async fn send_payload(&self, payload: &Value) -> Result<(), String> {
        let access_token = self.auth.access_token().await?;
        let url = format!(
            "{}/v2/projects/{}/traces:batchWrite",
            self.api_base.trim_end_matches('/'),
            self.auth.project_id()
        );
        let response = self
            .auth
            .client()
            .post(url)
            .bearer_auth(access_token)
            .json(payload)
            .send()
            .await
            .map_err(|_| "Cloud Trace write request failed".to_owned())?;
        if response.status().is_success() {
            return Ok(());
        }
        let status = response.status().as_u16();
        let detail = response
            .text()
            .await
            .unwrap_or_default()
            .chars()
            .take(200)
            .collect::<String>();
        Err(format!("Cloud Trace returned HTTP {status}: {detail}"))
    }
}

pub(crate) fn is_health_or_status_path(path: &str) -> bool {
    path.eq_ignore_ascii_case("/health")
        || path.eq_ignore_ascii_case("/metrics")
        || path.eq_ignore_ascii_case("/passiapi/api/status")
        || path.eq_ignore_ascii_case("/api/status")
        || path.to_ascii_lowercase().contains("health")
}

pub(crate) fn is_routine_poll_path(path: &str) -> bool {
    let trimmed = path.strip_suffix('/').unwrap_or(path);
    trimmed.eq_ignore_ascii_case("/passiapi/api/smarthome/agent/exchange")
        || trimmed.eq_ignore_ascii_case("/passiapi/api/smarthome/agent/exchange-schedule")
        || trimmed.eq_ignore_ascii_case("/passiapi/api/auth/check")
        || trimmed.eq_ignore_ascii_case("/api/auth/check")
        || trimmed.eq_ignore_ascii_case("/passiapi/api/auth/getactivesession")
        || trimmed.eq_ignore_ascii_case("/api/auth/getactivesession")
}

pub(crate) fn is_static_asset_path(path: &str) -> bool {
    if path.eq_ignore_ascii_case("/favicon.ico") {
        return true;
    }
    let lower = path.to_ascii_lowercase();
    if lower.starts_with("/assets/")
        || lower.starts_with("/openidc/assets/")
        || lower.starts_with("/img/")
    {
        return true;
    }
    [
        ".html", ".htm", ".js", ".css", ".ico", ".txt", ".png", ".jpg", ".jpeg", ".webp", ".svg",
        ".woff", ".woff2", ".map", ".mp4", ".vtt",
    ]
    .iter()
    .any(|ext| lower.ends_with(ext))
}

pub fn should_ignore_path(path: &str) -> bool {
    path == "/"
        || is_health_or_status_path(path)
        || is_routine_poll_path(path)
        || is_static_asset_path(path)
}

fn format_rfc3339_utc(time: SystemTime) -> String {
    let dt: chrono::DateTime<chrono::Utc> = time.into();
    dt.to_rfc3339_opts(chrono::SecondsFormat::Nanos, true)
}

fn truncatable(value: &str, max_bytes: usize) -> Value {
    if value.len() <= max_bytes {
        return json!({
            "value": value,
            "truncatedByteCount": 0,
        });
    }
    let mut end = max_bytes;
    while end > 0 && !value.is_char_boundary(end) {
        end -= 1;
    }
    let truncated_bytes = value.len().saturating_sub(end);
    json!({
        "value": &value[..end],
        "truncatedByteCount": truncated_bytes,
    })
}

fn str_attr(value: &str) -> Value {
    json!({ "stringValue": truncatable(value, 256) })
}

pub(crate) fn build_batch_payload(project_id: &str, spans: &[CloudSpan]) -> Value {
    let items: Vec<Value> = spans
        .iter()
        .map(|span| {
            let mut attrs = Map::new();
            attrs.insert("service.name".into(), str_attr(&span.service_name));
            if let Some(method) = &span.http_method {
                attrs.insert("/http/method".into(), str_attr(method));
            }
            if let Some(path) = &span.http_path {
                attrs.insert("/http/path".into(), str_attr(path));
            }
            if let Some(status) = span.http_status_code {
                attrs.insert(
                    "/http/status_code".into(),
                    json!({ "intValue": status.to_string() }),
                );
            }
            if let Some(corr) = &span.correlation_id
                && !corr.is_empty()
            {
                attrs.insert("correlation_id".into(), str_attr(corr));
            }
            if let Some(sql) = &span.db_statement
                && !sql.is_empty()
            {
                attrs.insert("db.system".into(), str_attr("postgresql"));
                attrs.insert("db.statement".into(), str_attr(sql));
            }

            let mut entry = Map::new();
            entry.insert(
                "name".into(),
                Value::String(format!(
                    "projects/{project_id}/traces/{}/spans/{}",
                    span.trace_id, span.span_id
                )),
            );
            entry.insert("spanId".into(), Value::String(span.span_id.clone()));
            if let Some(parent) = &span.parent_span_id {
                entry.insert("parentSpanId".into(), Value::String(parent.clone()));
            }
            if let Some(same_process) = span.same_process_as_parent {
                entry.insert("sameProcessAsParentSpan".into(), Value::Bool(same_process));
            }
            entry.insert("displayName".into(), truncatable(&span.display_name, 128));
            entry.insert(
                "startTime".into(),
                Value::String(format_rfc3339_utc(span.start_time)),
            );
            entry.insert(
                "endTime".into(),
                Value::String(format_rfc3339_utc(span.end_time)),
            );
            entry.insert("spanKind".into(), Value::String(span.kind.as_str().into()));
            entry.insert(
                "attributes".into(),
                json!({
                    "attributeMap": Value::Object(attrs),
                    "droppedAttributesCount": 0,
                }),
            );
            if let Some(code) = span.status_code {
                entry.insert("status".into(), json!({ "code": code }));
            }
            Value::Object(entry)
        })
        .collect();
    json!({ "spans": items })
}

#[cfg(test)]
mod tests {
    use super::*;
    use axum::{
        Router,
        body::Bytes,
        extract::State,
        http::{HeaderMap, StatusCode},
        routing::post,
    };
    use rsa::RsaPrivateKey;
    use tokio::sync::mpsc as tokio_mpsc;

    #[derive(Debug)]
    struct Captured {
        path: String,
        authorization: Option<String>,
        body: String,
    }

    async fn fake_trace_server(
        fail: bool,
    ) -> (
        String,
        tokio_mpsc::UnboundedReceiver<Captured>,
        tokio::task::JoinHandle<()>,
    ) {
        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let address = listener.local_addr().unwrap();
        let (tx, rx) = tokio_mpsc::unbounded_channel::<Captured>();
        let app = Router::new()
            .route(
                "/token",
                post(
                    |State(tx): State<tokio_mpsc::UnboundedSender<Captured>>,
                     headers: HeaderMap,
                     body: Bytes| async move {
                        let _ = tx.send(Captured {
                            path: "/token".into(),
                            authorization: headers
                                .get("authorization")
                                .and_then(|v| v.to_str().ok())
                                .map(str::to_owned),
                            body: String::from_utf8_lossy(&body).into_owned(),
                        });
                        axum::Json(json!({
                            "access_token": "trace-access-token",
                            "expires_in": 3600
                        }))
                    },
                ),
            )
            .route(
                "/v2/projects/test-project/traces:batchWrite",
                post(
                    move |State(tx): State<tokio_mpsc::UnboundedSender<Captured>>,
                          headers: HeaderMap,
                          body: Bytes| async move {
                        let _ = tx.send(Captured {
                            path: "/v2/projects/test-project/traces:batchWrite".into(),
                            authorization: headers
                                .get("authorization")
                                .and_then(|v| v.to_str().ok())
                                .map(str::to_owned),
                            body: String::from_utf8_lossy(&body).into_owned(),
                        });
                        if fail {
                            (StatusCode::INTERNAL_SERVER_ERROR, "synthetic trace error")
                        } else {
                            (StatusCode::OK, "{}")
                        }
                    },
                ),
            )
            .with_state(tx);
        let server = tokio::spawn(async move {
            let _ = axum::serve(listener, app).await;
        });
        (format!("http://{address}"), rx, server)
    }

    fn test_exporter(base: &str, qps: f64) -> (TraceExporter, TraceWorker) {
        let key = RsaPrivateKey::new(&mut crate::os_rng::OsRng, 2048).unwrap();
        let auth = GcpServiceAccountAuth::from_parts(
            format!("{base}/token"),
            "test-project".into(),
            "tracer@example.test".into(),
            TRACE_SCOPE.into(),
            key,
            "Cloud Trace",
        );
        TraceExporter::from_parts(auth, base.to_owned(), "PassiApi".into(), qps)
    }

    #[test]
    fn filters_static_and_health_paths() {
        assert!(should_ignore_path("/"));
        assert!(should_ignore_path("/health"));
        assert!(should_ignore_path("/metrics"));
        assert!(should_ignore_path("/passiapi/api/status"));
        assert!(should_ignore_path("/passiapi/api/smarthome/agent/exchange"));
        assert!(should_ignore_path(
            "/passiapi/api/smarthome/agent/exchange-schedule"
        ));
        assert!(!should_ignore_path("/passiapi/api/smarthome/agent/connect"));
        assert!(should_ignore_path("/openidc/assets/LoginView-abc.js"));
        assert!(should_ignore_path("/img/logo.png"));
        assert!(!should_ignore_path("/login"));
        assert!(!should_ignore_path("/openidc/api/login"));
        assert!(!should_ignore_path("/passiapi/api/auth/start"));
        assert!(!should_ignore_path("/api/board-games/interest"));
    }

    #[test]
    fn sampling_honors_upstream_flag_and_rate_limit() {
        let (exporter, _worker) = test_exporter("http://127.0.0.1:1", 0.0);
        assert!(!exporter.should_sample("/login", None));
        assert!(exporter.should_sample("/login", Some(true)));
        assert!(!exporter.should_sample("/health", Some(true)));
        assert!(!exporter.should_sample("/login", Some(false)));

        let (burst_exporter, _worker2) = test_exporter("http://127.0.0.1:1", 0.1);
        for _ in 0..5 {
            assert!(burst_exporter.should_sample("/login", None));
        }
        assert!(!burst_exporter.should_sample("/login", None));
    }

    #[tokio::test]
    async fn exports_batch_write_spans_and_reuses_oauth_token() {
        let (base, mut rx, server) = fake_trace_server(false).await;
        let (exporter, worker) = test_exporter(&base, 1.0);
        let now = SystemTime::now();
        let mut batch = vec![CloudSpan {
            trace_id: "0123456789abcdef0123456789abcdef".into(),
            span_id: "0123456789abcdef".into(),
            parent_span_id: Some("fedcba9876543210".into()),
            same_process_as_parent: Some(false),
            display_name: "POST /openidc/api/login".into(),
            start_time: now,
            end_time: now + Duration::from_millis(12),
            kind: SpanKind::Server,
            status_code: Some(0),
            http_method: Some("POST".into()),
            http_path: Some("/openidc/api/login".into()),
            http_status_code: Some(200),
            service_name: exporter.service_name().to_owned(),
            correlation_id: Some("corr-1".into()),
            db_statement: None,
        }];
        worker.flush_batch(&mut batch).await;
        assert!(batch.is_empty());

        let token = rx.recv().await.unwrap();
        assert_eq!(token.path, "/token");
        assert!(token.body.contains("grant_type=urn"));
        let assertion = url::form_urlencoded::parse(token.body.as_bytes())
            .find_map(|(k, v)| (k == "assertion").then(|| v.into_owned()))
            .unwrap();
        let jwt_claims_b64 = assertion.split('.').nth(1).unwrap();
        let jwt_claims: Value = serde_json::from_slice(
            &base64::Engine::decode(
                &base64::engine::general_purpose::URL_SAFE_NO_PAD,
                jwt_claims_b64,
            )
            .unwrap(),
        )
        .unwrap();
        assert_eq!(jwt_claims["scope"], TRACE_SCOPE);

        let write = rx.recv().await.unwrap();
        assert_eq!(write.path, "/v2/projects/test-project/traces:batchWrite");
        assert_eq!(
            write.authorization.as_deref(),
            Some("Bearer trace-access-token")
        );
        let parsed: Value = serde_json::from_str(&write.body).unwrap();
        let span = &parsed["spans"][0];
        assert_eq!(
            span["name"],
            "projects/test-project/traces/0123456789abcdef0123456789abcdef/spans/0123456789abcdef"
        );
        assert_eq!(span["parentSpanId"], "fedcba9876543210");
        assert_eq!(span["sameProcessAsParentSpan"], false);
        assert_eq!(span["displayName"]["value"], "POST /openidc/api/login");
        assert_eq!(span["spanKind"], "SERVER");
        assert_eq!(
            span["attributes"]["attributeMap"]["/http/status_code"]["intValue"],
            "200"
        );
        assert_eq!(
            span["attributes"]["attributeMap"]["service.name"]["stringValue"]["value"],
            "PassiApi"
        );
        assert_eq!(span["status"]["code"], 0);
        server.abort();
    }
}
