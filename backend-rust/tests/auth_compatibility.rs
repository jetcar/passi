use passi_backend::{auth, redis_codec};
use serde::{Serialize, de::DeserializeOwned};
use serde_json::Value;

fn fixtures() -> Value {
    let fixture: Value = serde_json::from_str(include_str!(
        "../../backend-contracts/auth-primitives.v1.json"
    ))
    .expect("valid shared JSON fixture");
    assert_eq!(fixture["schemaVersion"], 1);
    fixture
}

#[test]
fn pkce_matches_dotnet_contract() {
    for case in fixtures()["pkce"].as_array().unwrap() {
        assert_eq!(
            auth::validate_code_challenge(
                case["verifier"].as_str(),
                case["challenge"].as_str(),
                case["method"].as_str(),
            ),
            case["valid"].as_bool().unwrap(),
            "{}",
            case["name"]
        );
    }
}

#[test]
fn client_secrets_match_dotnet_contract() {
    for case in fixtures()["clientSecrets"].as_array().unwrap() {
        assert_eq!(
            auth::verify_client_secret(case["secret"].as_str(), case["hash"].as_str()),
            case["valid"].as_bool().unwrap(),
            "{}",
            case["name"]
        );
        if case["valid"] == true {
            assert_eq!(
                auth::hash_client_secret(case["secret"].as_str().unwrap()),
                case["hash"].as_str().unwrap()
            );
        }
    }
}

fn check_redis_model<T: Serialize + DeserializeOwned>(case: &Value) {
    let raw = case["stored"].as_str().unwrap();
    let decoded: T = redis_codec::decode(raw).unwrap();
    assert_eq!(serde_json::to_value(&decoded).unwrap(), case["payload"]);
    assert_eq!(redis_codec::encode(&decoded).unwrap(), raw);
    // Both layers are required: accepting the raw string as a model caused .NET login failures.
    assert!(serde_json::from_str::<T>(raw).is_err());
    let single_encoded = serde_json::to_string(&case["payload"]).unwrap();
    assert!(redis_codec::decode::<T>(&single_encoded).is_err());
}

#[test]
fn redis_models_and_keys_match_dotnet_contract() {
    for case in fixtures()["redis"].as_array().unwrap() {
        match case["type"].as_str().unwrap() {
            "OpenIDC.Models.AuthorizationCode" => {
                check_redis_model::<redis_codec::AuthorizationCode>(case);
                assert_eq!(
                    redis_codec::authorization_code_key(case["payload"]["Code"].as_str().unwrap()),
                    case["key"].as_str().unwrap()
                );
            }
            "OpenIDC.Models.RefreshToken" => {
                check_redis_model::<redis_codec::RefreshToken>(case);
                assert_eq!(
                    redis_codec::refresh_token_key(case["payload"]["Token"].as_str().unwrap()),
                    case["key"].as_str().unwrap()
                );
            }
            other => panic!("Unknown fixture type: {other}"),
        }
    }
}

#[test]
fn malformed_redis_layers_fail_without_panicking() {
    for raw in [
        "",
        "null",
        "{}",
        "[]",
        "42",
        r#""not json""#,
        r#""{""#,
        r#""null""#,
    ] {
        assert!(
            redis_codec::decode::<redis_codec::AuthorizationCode>(raw).is_err(),
            "{raw}"
        );
    }
}

#[test]
fn redis_wrong_model_field_types_are_rejected() {
    let fixture = fixtures();
    let original = &fixture["redis"][0]["payload"];
    for (field, invalid) in [
        ("Scopes", serde_json::json!({"openid": true})),
        (
            "Claims",
            serde_json::json!({"nested": {"unexpected": true}}),
        ),
        ("ExpiresAt", serde_json::json!([2030, 1, 2])),
    ] {
        let mut payload = original.clone();
        payload[field] = invalid;
        let raw = serde_json::to_string(&serde_json::to_string(&payload).unwrap()).unwrap();
        assert!(
            redis_codec::decode::<redis_codec::AuthorizationCode>(&raw).is_err(),
            "{field}"
        );
    }
}

#[test]
fn optional_nonce_and_unknown_fields_preserve_model_compatibility() {
    let fixture = fixtures();
    let original = &fixture["redis"][0]["payload"];
    let mut payload = original.clone();
    payload.as_object_mut().unwrap().remove("Nonce");
    payload["UnrecognizedFutureField"] = serde_json::json!(true);
    let raw = serde_json::to_string(&serde_json::to_string(&payload).unwrap()).unwrap();
    let decoded: redis_codec::AuthorizationCode = redis_codec::decode(&raw).unwrap();
    assert_eq!(serde_json::to_value(decoded).unwrap(), *original);
}

#[test]
fn incomplete_historical_records_fail_closed_until_token_validation_is_ported() {
    // Newtonsoft defaults absent fields (including expiry); matching those defaults is
    // intentionally deferred until token validation exists. This codec must not silently
    // turn incomplete historical records into usable authentication state.
    for payload in [r#"{}"#, r#"{"Scopes":null,"Claims":null}"#] {
        let raw = serde_json::to_string(payload).unwrap();
        assert!(redis_codec::decode::<redis_codec::AuthorizationCode>(&raw).is_err());
    }
}
