use axum::{
    body::{Body, to_bytes},
    http::{HeaderValue, Request, header},
};
use passi_backend::http::app;
use serde_json::Value;
use std::time::{SystemTime, UNIX_EPOCH};
use tower::ServiceExt;
use uuid::Uuid;

fn fixtures() -> Value {
    let data = std::fs::read_to_string(concat!(
        env!("CARGO_MANIFEST_DIR"),
        "/../backend-contracts/http-public.v1.json"
    ))
    .unwrap();
    let value: Value = serde_json::from_str(&data).unwrap();
    assert_eq!(value["version"], 1);
    assert!(!value["cases"].as_array().unwrap().is_empty());
    assert!(!value["correlationCases"].as_array().unwrap().is_empty());
    value
}

fn ticks_now() -> u128 {
    621_355_968_000_000_000
        + SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap()
            .as_nanos()
            / 100
}

#[tokio::test]
async fn public_http_matches_dotnet_contract() {
    for case in fixtures()["cases"].as_array().unwrap() {
        let id = case["id"].as_str().unwrap();
        let mut builder = Request::builder()
            .method(case["method"].as_str().unwrap())
            .uri(case["path"].as_str().unwrap());
        if let Some(value) = case["requestCorrelationId"].as_str() {
            builder = builder.header("X-Correlation-Id", value);
        }
        if let Some(value) = case["accept"].as_str() {
            builder = builder.header(header::ACCEPT, value);
        }
        let before = ticks_now();
        let response = app()
            .oneshot(builder.body(Body::empty()).unwrap())
            .await
            .unwrap();
        let after = ticks_now();
        assert_eq!(
            response.status().as_u16(),
            case["status"].as_u64().unwrap() as u16,
            "{id}"
        );
        assert_eq!(
            response
                .headers()
                .get(header::CONTENT_TYPE)
                .map(|h| h.to_str().unwrap()),
            case["contentType"].as_str(),
            "{id}"
        );
        let actual_allow: Vec<_> = response
            .headers()
            .get_all(header::ALLOW)
            .iter()
            .flat_map(|h| h.to_str().unwrap().split(',').map(str::trim))
            .collect();
        let expected_allow: Vec<_> = case["allow"]
            .as_array()
            .unwrap()
            .iter()
            .map(|v| v.as_str().unwrap())
            .collect();
        assert_eq!(actual_allow, expected_allow, "{id}");
        let correlation = response.headers().get("X-Correlation-Id");
        match case["correlation"].as_str().unwrap() {
            "absent" => assert!(correlation.is_none(), "{id}"),
            "echo" => assert_eq!(
                correlation.unwrap().as_bytes(),
                case["requestCorrelationId"].as_str().unwrap().as_bytes(),
                "{id}"
            ),
            "generated" => {
                let value = correlation.unwrap().to_str().unwrap();
                assert_eq!(
                    Uuid::parse_str(value).unwrap().hyphenated().to_string(),
                    value,
                    "{id}"
                );
            }
            unexpected => panic!("unknown correlation contract: {unexpected}"),
        }
        let body = to_bytes(response.into_body(), 4096).await.unwrap();
        match case["bodyKind"].as_str().unwrap() {
            "empty" => assert!(body.is_empty(), "{id}"),
            "utc-dotnet-ticks" => {
                let ticks: u128 = serde_json::from_slice(&body).unwrap();
                assert!(
                    (before..=after).contains(&ticks),
                    "{id}: {ticks} outside {before}..{after}"
                );
            }
            unexpected => panic!("unknown body contract: {unexpected}"),
        }
    }
}

#[tokio::test]
async fn correlation_header_matches_dotnet_contract() {
    for case in fixtures()["correlationCases"].as_array().unwrap() {
        let mut builder = Request::builder().uri("/passiapi/api/Status");
        if let Some(values) = case["inputValues"].as_array() {
            for value in values {
                builder = builder.header(
                    "X-Correlation-Id",
                    HeaderValue::from_bytes(value.as_str().unwrap().as_bytes()).unwrap(),
                );
            }
        }
        let response = app()
            .oneshot(builder.body(Body::empty()).unwrap())
            .await
            .unwrap();
        let actual = response.headers().get("X-Correlation-Id").unwrap();
        match case["expected"].as_str().unwrap() {
            "echo" => assert_eq!(
                actual.as_bytes(),
                case["inputValues"][0].as_str().unwrap().as_bytes(),
                "{}",
                case["id"]
            ),
            "generated" => {
                let actual = actual.to_str().unwrap();
                assert_eq!(
                    Uuid::parse_str(actual).unwrap().hyphenated().to_string(),
                    actual
                );
                if let Some(values) = case["inputValues"].as_array() {
                    for value in values {
                        assert_ne!(actual, value.as_str().unwrap());
                    }
                }
            }
            unexpected => panic!("unknown correlation contract: {unexpected}"),
        }
    }
}
