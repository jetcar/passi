//! MVC output selection for the migrated controller actions.
use axum::{
    body::Body,
    http::{HeaderMap, StatusCode, header},
    response::Response,
};

fn preferences(headers: &HeaderMap, name: header::HeaderName) -> Vec<(Option<f32>, String)> {
    let mut result = Vec::new();
    for value in headers.get_all(name) {
        let Ok(value) = value.to_str() else { continue };
        for item in value.split(',') {
            let mut parts = item.split(';');
            let token = parts.next().unwrap_or("").trim().to_ascii_lowercase();
            let mut quality = None;
            let mut supported = true;
            for parameter in parts {
                match parameter.trim().split_once('=') {
                    Some((name, value)) if name.trim().eq_ignore_ascii_case("q") => {
                        match value.trim().parse::<f32>() {
                            Ok(value) if (0.0..=1.0).contains(&value) => quality = Some(value),
                            _ => supported = false,
                        }
                    }
                    _ => supported = false,
                }
            }
            if supported {
                result.push((quality, token));
            }
        }
    }
    result
}

fn media_type(headers: &HeaderMap, string: bool) -> &'static str {
    let mut accepted = preferences(headers, header::ACCEPT);
    accepted.sort_by(|a, b| b.0.unwrap_or(1.0).total_cmp(&a.0.unwrap_or(1.0)));
    let fallback = if string {
        "text/plain"
    } else {
        "application/json"
    };
    // MVC's default browser handling ignores the entire list if */* occurs.
    if accepted.iter().any(|(_, media)| media == "*/*") {
        return fallback;
    }
    for (_, media) in accepted {
        match media.as_str() {
            "text/plain" | "text/*" if string => return "text/plain",
            "application/json" | "application/*" => return "application/json",
            "text/json" | "text/*" => return "text/json",
            _ => {}
        }
    }
    fallback
}

pub(crate) fn encoded(
    status: StatusCode,
    text: String,
    media: &str,
    headers: &HeaderMap,
) -> Response {
    let mut charsets = preferences(headers, header::ACCEPT_CHARSET);
    // TextOutputFormatter sorts only when a nonzero explicit quality occurs.
    // Otherwise even a lone q=0 remains eligible. Preserve the observed legacy quirk.
    if charsets.iter().any(|(q, _)| q.is_some_and(|q| q > 0.0)) {
        let mut sorted: Vec<(Option<f32>, String)> = Vec::new();
        for item in charsets.into_iter().filter(|(q, _)| *q != Some(0.0)) {
            let (mut low, mut high) = (0_i64, sorted.len() as i64 - 1);
            while low <= high {
                let mid = low + (high - low) / 2;
                match sorted[mid as usize]
                    .0
                    .unwrap_or(1.0)
                    .total_cmp(&item.0.unwrap_or(1.0))
                    .then_with(|| (sorted[mid as usize].1 != "*").cmp(&(item.1 != "*")))
                {
                    std::cmp::Ordering::Less => low = mid + 1,
                    std::cmp::Ordering::Greater => high = mid - 1,
                    std::cmp::Ordering::Equal => {
                        low = mid + 1;
                        break;
                    }
                }
            }
            sorted.insert(low as usize, item);
        }
        sorted.reverse();
        charsets = sorted;
    }
    let utf16 = charsets
        .into_iter()
        .find_map(|(_, charset)| match charset.as_str() {
            "utf-16" => Some(true),
            "utf-8" | "*" => Some(false),
            _ => None,
        })
        .unwrap_or(false);
    let bytes = if utf16 {
        text.encode_utf16().flat_map(u16::to_le_bytes).collect()
    } else {
        text.into_bytes()
    };
    let mut response = Response::new(Body::from(bytes));
    *response.status_mut() = status;
    let charset = if utf16 { "utf-16" } else { "utf-8" };
    response.headers_mut().insert(
        header::CONTENT_TYPE,
        format!("{media}; charset={charset}").parse().unwrap(),
    );
    response
}

pub(crate) fn json(status: StatusCode, value: serde_json::Value, headers: &HeaderMap) -> Response {
    encoded(
        status,
        value.to_string(),
        media_type(headers, false),
        headers,
    )
}

pub(crate) fn text_error(message: &str, headers: &HeaderMap) -> Response {
    text(StatusCode::BAD_REQUEST, message, headers)
}

pub(crate) fn text(status: StatusCode, message: &str, headers: &HeaderMap) -> Response {
    let media = media_type(headers, true);
    let text = if media == "text/plain" {
        message.to_owned()
    } else {
        serde_json::json!(message).to_string()
    };
    encoded(status, text, media, headers)
}

pub(crate) fn internal_error() -> Response {
    // Exception wording is runtime-specific; never expose stored payloads or credentials.
    let body = serde_json::json!({"Data":null,"Succeeded":false,"errors":"Session cache operation failed"});
    let mut response = Response::new(Body::from(body.to_string()));
    *response.status_mut() = StatusCode::INTERNAL_SERVER_ERROR;
    response
        .headers_mut()
        .insert(header::CONTENT_TYPE, "application/json".parse().unwrap());
    response
}
