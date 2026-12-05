use passi_backend::{
    redis_codec::{self, AuthorizationCode, RefreshToken},
    redis_store::{RedisStore, StoreError},
};
use serde_json::Value;
use std::{sync::Arc, time::Duration};
use tokio::sync::Barrier;

fn settings() -> (String, String) {
    let url = std::env::var("PASSI_CONTRACT_REDIS_URL").expect("dedicated loopback Redis required");
    let port = url
        .strip_prefix("redis://127.0.0.1:")
        .and_then(|s| s.strip_suffix("/0"))
        .and_then(|s| s.parse::<u16>().ok())
        .expect("requires redis://127.0.0.1:<port>/0");
    assert!(
        port != 0 && port != 6379,
        "do not use a default Redis instance"
    );
    let id = std::env::var("PASSI_CONTRACT_RUN_ID").expect("unique run id required");
    assert!(
        (8..=80).contains(&id.len())
            && id
                .bytes()
                .all(|c| c.is_ascii_alphanumeric() || c == b'-' || c == b'_')
    );
    (url, id)
}

fn fixtures() -> Value {
    serde_json::from_str(include_str!(
        "../../backend-contracts/auth-primitives.v1.json"
    ))
    .unwrap()
}

#[tokio::test]
#[ignore = "requires isolated local Redis; run via scripts/test-rust-backend.ps1 -RedisInterop"]
async fn dotnet_to_rust_and_rust_to_dotnet() {
    let (url, run) = settings();
    let store = RedisStore::connect(&url).await.unwrap();
    for case in fixtures()["redis"].as_array().unwrap() {
        let name = case["name"].as_str().unwrap();
        let (dotnet_id, rust_id) = (format!("{run}:dotnet:{name}"), format!("{run}:rust:{name}"));
        match case["type"].as_str().unwrap() {
            "OpenIDC.Models.AuthorizationCode" => {
                let expected: AuthorizationCode =
                    serde_json::from_value(case["payload"].clone()).unwrap();
                let key = redis_codec::authorization_code_key(&dotnet_id);
                assert_eq!(
                    store.get::<AuthorizationCode>(&key).await.unwrap(),
                    Some(expected.clone())
                );
                assert_eq!(
                    store.consume::<AuthorizationCode>(&key).await.unwrap(),
                    Some(expected.clone())
                );
                assert!(
                    store
                        .consume::<AuthorizationCode>(&key)
                        .await
                        .unwrap()
                        .is_none()
                );
                store
                    .put(
                        &redis_codec::authorization_code_key(&rust_id),
                        &expected,
                        Duration::from_secs(600),
                    )
                    .await
                    .unwrap();
            }
            "OpenIDC.Models.RefreshToken" => {
                let expected: RefreshToken =
                    serde_json::from_value(case["payload"].clone()).unwrap();
                let key = redis_codec::refresh_token_key(&dotnet_id);
                assert_eq!(
                    store.get::<RefreshToken>(&key).await.unwrap(),
                    Some(expected.clone())
                );
                assert_eq!(
                    store.consume::<RefreshToken>(&key).await.unwrap(),
                    Some(expected.clone())
                );
                assert!(store.consume::<RefreshToken>(&key).await.unwrap().is_none());
                store
                    .put(
                        &redis_codec::refresh_token_key(&rust_id),
                        &expected,
                        Duration::from_secs(600),
                    )
                    .await
                    .unwrap();
            }
            unexpected => panic!("unknown model {unexpected}"),
        }
    }
}

#[tokio::test]
#[ignore = "requires isolated local Redis; run via scripts/test-rust-backend.ps1 -RedisInterop"]
async fn concurrent_consumption_expiry_and_malformed_payloads() {
    let (url, run) = settings();
    let store = RedisStore::connect(&url).await.unwrap();
    let expected: AuthorizationCode =
        serde_json::from_value(fixtures()["redis"][0]["payload"].clone()).unwrap();
    let key = redis_codec::authorization_code_key(&format!("{run}:race"));
    store
        .put(&key, &expected, Duration::from_secs(60))
        .await
        .unwrap();
    let barrier = Arc::new(Barrier::new(16));
    let mut tasks = Vec::new();
    for _ in 0..16 {
        let (store, key, barrier) = (
            RedisStore::connect(&url).await.unwrap(),
            key.clone(),
            barrier.clone(),
        );
        tasks.push(tokio::spawn(async move {
            barrier.wait().await;
            store.consume::<AuthorizationCode>(&key).await.unwrap()
        }));
    }
    let mut winners = Vec::new();
    for task in tasks {
        if let Some(value) = task.await.unwrap() {
            winners.push(value);
        }
    }
    assert_eq!(winners, vec![expected.clone()]);

    let expiry_key = redis_codec::authorization_code_key(&format!("{run}:expiry"));
    assert!(matches!(
        store.put(&expiry_key, &expected, Duration::ZERO).await,
        Err(StoreError::InvalidExpiry)
    ));
    store
        .put(&expiry_key, &expected, Duration::from_millis(2000))
        .await
        .unwrap();
    let mut connection = redis::Client::open(url)
        .unwrap()
        .get_multiplexed_async_connection()
        .await
        .unwrap();
    let ttl: i64 = redis::cmd("PTTL")
        .arg(&expiry_key)
        .query_async(&mut connection)
        .await
        .unwrap();
    assert!((0..=2000).contains(&ttl), "initial Redis PTTL: {ttl}");
    // Redis runs in a VM: its clock need not advance exactly like the host timer.
    // Check the server deadline, with a bounded host-side timeout, rather than a fixed sleep.
    let deadline = tokio::time::Instant::now() + Duration::from_secs(5);
    loop {
        let remaining: i64 = redis::cmd("PTTL")
            .arg(&expiry_key)
            .query_async(&mut connection)
            .await
            .unwrap();
        if remaining == -2 {
            break;
        }
        assert!(remaining >= 0, "expiry disappeared: PTTL={remaining}");
        assert!(
            tokio::time::Instant::now() < deadline,
            "expiry deadline exceeded: PTTL={remaining}"
        );
        tokio::time::sleep(Duration::from_millis(50)).await;
    }
    assert!(
        store
            .get::<AuthorizationCode>(&expiry_key)
            .await
            .unwrap()
            .is_none()
    );
    assert!(
        store
            .consume::<AuthorizationCode>(&expiry_key)
            .await
            .unwrap()
            .is_none()
    );

    let bad_key = redis_codec::authorization_code_key(&format!("{run}:malformed"));
    redis::cmd("SET")
        .arg(&bad_key)
        .arg("{invalid-json")
        .arg("EX")
        .arg(60)
        .query_async::<()>(&mut connection)
        .await
        .unwrap();
    assert!(matches!(
        store.consume::<AuthorizationCode>(&bad_key).await,
        Err(StoreError::Encoding(_))
    ));
    assert!(
        store
            .consume::<AuthorizationCode>(&bad_key)
            .await
            .unwrap()
            .is_none()
    );
}
