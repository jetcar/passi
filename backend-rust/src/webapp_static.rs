//! Static WebApp SPA and asset serving for `webapp-rust` (`PASSI_WEBAPP_WWWROOT`).
//! Replaces the remaining static-file / SPA-fallback responsibilities of `.NET WebApp`.
use axum::{
    Router,
    body::Body,
    extract::{Request, State},
    http::{HeaderMap, HeaderValue, Method, StatusCode, header},
    middleware::{self, Next},
    response::{IntoResponse, Response},
};
use std::{
    path::{Path, PathBuf},
    sync::Arc,
};

#[derive(Clone)]
pub struct WebAppStatic {
    root: PathBuf,
}

impl WebAppStatic {
    /// Loads `PASSI_WEBAPP_WWWROOT`, requiring an existing absolute directory.
    pub fn from_environment() -> Result<Option<Self>, &'static str> {
        let Some(value) = std::env::var("PASSI_WEBAPP_WWWROOT")
            .ok()
            .filter(|v| !v.is_empty())
        else {
            return Ok(None);
        };
        let path = PathBuf::from(value);
        if !path.is_absolute() {
            return Err("WebApp wwwroot requires an absolute directory");
        }
        let canonical = path
            .canonicalize()
            .map_err(|_| "WebApp wwwroot does not exist")?;
        if !canonical.is_dir() {
            return Err("WebApp wwwroot is not a directory");
        }
        Ok(Some(Self { root: canonical }))
    }

    #[cfg(test)]
    fn from_dir(root: PathBuf) -> Self {
        Self {
            root: root.canonicalize().expect("canonical test wwwroot"),
        }
    }
}

pub fn with_webapp_static(app: Router, state: WebAppStatic) -> Router {
    app.layer(middleware::from_fn_with_state(Arc::new(state), serve))
}

async fn serve(State(state): State<Arc<WebAppStatic>>, request: Request, next: Next) -> Response {
    let raw_path = request.uri().path();
    let lower = raw_path.to_ascii_lowercase();
    if lower == "/passiapi"
        || lower.starts_with("/passiapi/")
        || lower == "/openidc"
        || lower.starts_with("/openidc/")
        || lower == "/health"
        || lower == "/metrics"
        || lower == "/mcp"
        || lower.starts_with("/mcp/")
    {
        return next.run(request).await;
    }
    if lower == "/api" || lower.starts_with("/api/") {
        return StatusCode::NOT_FOUND.into_response();
    }

    let head = request.method() == Method::HEAD;
    if request.method() != Method::GET && !head {
        return next.run(request).await;
    }

    let correlation = crate::http::correlation_id(request.headers());
    if lower.contains("%2f") || lower.contains("%5c") {
        return with_correlation(StatusCode::NOT_FOUND.into_response(), correlation);
    }

    if raw_path.eq_ignore_ascii_case("/board-games") {
        let mut location = "/board-games/".to_owned();
        if let Some(query) = request.uri().query() {
            location.push('?');
            location.push_str(query);
        }
        let mut response = StatusCode::FOUND.into_response();
        if let Ok(value) = HeaderValue::from_str(&location) {
            response.headers_mut().insert(header::LOCATION, value);
        }
        return with_correlation(response, correlation);
    }

    let trimmed = raw_path.strip_prefix('/').unwrap_or(raw_path);
    let Ok(decoded) = percent_encoding::percent_decode_str(trimmed).decode_utf8() else {
        return with_correlation(StatusCode::NOT_FOUND.into_response(), correlation);
    };
    let relative = decoded.trim_end_matches('/');

    let response = if relative.is_empty() {
        static_file_response(&state.root, "index.html", head).await
    } else if let Some(response) = try_static_file_response(&state.root, relative, head).await {
        response
    } else if is_non_spa_path(relative) {
        StatusCode::NOT_FOUND.into_response()
    } else {
        static_file_response(&state.root, "index.html", head).await
    };

    with_correlation(response, correlation)
}

fn is_non_spa_path(relative: &str) -> bool {
    let lower = relative.to_ascii_lowercase();
    lower == ".well-known"
        || lower.starts_with(".well-known/")
        || lower == "assets"
        || lower.starts_with("assets/")
        || lower == "img"
        || lower.starts_with("img/")
        || lower
            .split('/')
            .next_back()
            .is_some_and(|seg| seg.contains('.'))
}

async fn try_static_file_response(root: &Path, relative: &str, head: bool) -> Option<Response> {
    let (bytes, mime) = read_static(root, relative).await?;
    Some(build_static_response(bytes, mime, head))
}

async fn static_file_response(root: &Path, relative: &str, head: bool) -> Response {
    match read_static(root, relative).await {
        Some((bytes, mime)) => build_static_response(bytes, mime, head),
        None => StatusCode::NOT_FOUND.into_response(),
    }
}

fn build_static_response(bytes: Vec<u8>, mime: &'static str, head: bool) -> Response {
    let len = bytes.len();
    let body = if head {
        Body::empty()
    } else {
        Body::from(bytes)
    };
    let mut response = Response::new(body);
    let headers: &mut HeaderMap = response.headers_mut();
    headers.insert(
        header::CONTENT_TYPE,
        mime.parse().expect("static content type is valid"),
    );
    if let Ok(value) = HeaderValue::from_str(&len.to_string()) {
        headers.insert(header::CONTENT_LENGTH, value);
    }
    headers.insert(
        header::CACHE_CONTROL,
        HeaderValue::from_static("no-cache, no-store"),
    );
    headers.insert(header::PRAGMA, HeaderValue::from_static("no-cache"));
    headers.insert(header::EXPIRES, HeaderValue::from_static("-1"));
    response
}

fn with_correlation(mut response: Response, correlation: HeaderValue) -> Response {
    response
        .headers_mut()
        .insert("X-Correlation-ID", correlation);
    response
}

pub(crate) fn safe_relative(value: &str) -> bool {
    !value.is_empty()
        && value.split('/').all(|segment| {
            !segment.is_empty()
                && segment != "."
                && segment != ".."
                && !segment.contains('\\')
                && !segment.chars().any(char::is_control)
        })
}

pub(crate) async fn read_static(root: &Path, relative: &str) -> Option<(Vec<u8>, &'static str)> {
    if !safe_relative(relative) {
        return None;
    }
    let candidate = root.join(relative).canonicalize().ok()?;
    if !candidate.starts_with(root) {
        return None;
    }
    let (file, resolved_relative) = if candidate.is_file() {
        (candidate, relative.to_owned())
    } else if candidate.is_dir() {
        let index = candidate.join("index.html").canonicalize().ok()?;
        if !index.starts_with(root) || !index.is_file() {
            return None;
        }
        (index, format!("{relative}/index.html"))
    } else {
        return None;
    };
    let bytes = tokio::task::spawn_blocking(move || std::fs::read(file))
        .await
        .ok()?
        .ok()?;
    Some((bytes, content_type(&resolved_relative)))
}

pub(crate) fn content_type(relative: &str) -> &'static str {
    match relative
        .rsplit_once('.')
        .map(|(_, extension)| extension.to_ascii_lowercase())
        .as_deref()
    {
        Some("html") => "text/html; charset=utf-8",
        Some("js" | "mjs") => "text/javascript; charset=utf-8",
        Some("css") => "text/css; charset=utf-8",
        Some("json") => "application/json; charset=utf-8",
        Some("md") => "text/markdown; charset=utf-8",
        Some("svg") => "image/svg+xml",
        Some("png") => "image/png",
        Some("mp4") => "video/mp4",
        Some("vtt") => "text/vtt; charset=utf-8",
        Some("txt") => "text/plain; charset=utf-8",
        Some("xml") => "application/xml; charset=utf-8",
        Some("ico") => "image/x-icon",
        Some("woff") => "font/woff",
        Some("woff2") => "font/woff2",
        _ => "application/octet-stream",
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use axum::body::to_bytes;
    use tower::ServiceExt;

    #[tokio::test]
    async fn serves_spa_routes_static_assets_privacy_md_and_404_guards() {
        let temp_root =
            std::env::temp_dir().join(format!("passi-webapp-static-{}", uuid::Uuid::new_v4()));
        struct Cleanup(PathBuf);
        impl Drop for Cleanup {
            fn drop(&mut self) {
                let _ = std::fs::remove_dir_all(&self.0);
            }
        }
        let _cleanup = Cleanup(temp_root.clone());
        std::fs::create_dir_all(temp_root.join("assets")).unwrap();
        std::fs::create_dir_all(temp_root.join(".well-known")).unwrap();
        std::fs::create_dir_all(temp_root.join("board-games/media")).unwrap();
        std::fs::write(
            temp_root.join("index.html"),
            "<!doctype html><html>Passi</html>",
        )
        .unwrap();
        std::fs::write(
            temp_root.join("board-games/index.html"),
            "<!doctype html><html>Passi Table</html>",
        )
        .unwrap();
        std::fs::write(temp_root.join("board-games/media/clip.mp4"), b"mp4").unwrap();
        std::fs::write(temp_root.join("assets/app.js"), "console.log('ok');").unwrap();
        std::fs::write(temp_root.join(".well-known/PRIVACY_POLICY.md"), "# Privacy").unwrap();

        let app = with_webapp_static(crate::http::app(), WebAppStatic::from_dir(temp_root));

        // Root index & SPA fallback route
        for uri in ["/", "/smart-home", "/news/some-release"] {
            let resp = app
                .clone()
                .oneshot(Request::builder().uri(uri).body(Body::empty()).unwrap())
                .await
                .unwrap();
            assert_eq!(resp.status(), StatusCode::OK, "{uri}");
            assert_eq!(
                resp.headers().get(header::CONTENT_TYPE).unwrap(),
                "text/html; charset=utf-8"
            );
            assert_eq!(
                resp.headers().get(header::CACHE_CONTROL).unwrap(),
                "no-cache, no-store"
            );
            let body = to_bytes(resp.into_body(), 4096).await.unwrap();
            assert_eq!(body.as_ref(), b"<!doctype html><html>Passi</html>");
        }

        // Static JS asset & .well-known/PRIVACY_POLICY.md
        let js = app
            .clone()
            .oneshot(
                Request::builder()
                    .uri("/assets/app.js")
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(js.status(), StatusCode::OK);
        assert_eq!(
            js.headers().get(header::CONTENT_TYPE).unwrap(),
            "text/javascript; charset=utf-8"
        );

        let md = app
            .clone()
            .oneshot(
                Request::builder()
                    .uri("/.well-known/PRIVACY_POLICY.md")
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(md.status(), StatusCode::OK);
        assert_eq!(
            md.headers().get(header::CONTENT_TYPE).unwrap(),
            "text/markdown; charset=utf-8"
        );

        // HEAD returns empty body with headers
        let head = app
            .clone()
            .oneshot(
                Request::builder()
                    .method(Method::HEAD)
                    .uri("/")
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(head.status(), StatusCode::OK);
        assert!(to_bytes(head.into_body(), 4096).await.unwrap().is_empty());

        // Guards: unknown .well-known, missing assets, unknown /api, traversal -> 404; /passiapi/api/status passes through
        for uri in [
            "/.well-known/unknown",
            "/assets/missing.js",
            "/api/unknown",
            "/../secret.txt",
        ] {
            let resp = app
                .clone()
                .oneshot(Request::builder().uri(uri).body(Body::empty()).unwrap())
                .await
                .unwrap();
            assert_eq!(resp.status(), StatusCode::NOT_FOUND, "{uri}");
        }

        let status = app
            .clone()
            .oneshot(
                Request::builder()
                    .uri("/passiapi/api/status")
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(status.status(), StatusCode::OK);

        let bg_redirect = app
            .clone()
            .oneshot(
                Request::builder()
                    .uri("/board-games?lang=ru")
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(bg_redirect.status(), StatusCode::FOUND);
        assert_eq!(
            bg_redirect.headers().get(header::LOCATION).unwrap(),
            "/board-games/?lang=ru"
        );

        let bg_dir = app
            .clone()
            .oneshot(
                Request::builder()
                    .uri("/board-games/")
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(bg_dir.status(), StatusCode::OK);
        assert_eq!(
            to_bytes(bg_dir.into_body(), 4096).await.unwrap(),
            &b"<!doctype html><html>Passi Table</html>"[..]
        );

        let bg_mp4 = app
            .oneshot(
                Request::builder()
                    .uri("/board-games/media/clip.mp4")
                    .body(Body::empty())
                    .unwrap(),
            )
            .await
            .unwrap();
        assert_eq!(bg_mp4.status(), StatusCode::OK);
        assert_eq!(
            bg_mp4.headers().get(header::CONTENT_TYPE).unwrap(),
            "video/mp4"
        );
    }
}
