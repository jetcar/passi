use passi_backend::{
    redis_codec,
    sessions::{SessionTempRecord, session_key},
};
use serde_json::Value;
use uuid::Uuid;

#[test]
fn session_records_match_actual_dotnet_redis_bytes() {
    let fixture: Value =
        serde_json::from_str(include_str!("../../backend-contracts/session.v1.json")).unwrap();
    assert_eq!(fixture["schemaVersion"], 1);
    for case in fixture["records"].as_array().unwrap() {
        let raw = case["stored"].as_str().unwrap();
        let record: SessionTempRecord = redis_codec::decode(raw).unwrap();
        assert_eq!(
            serde_json::to_value(&record).unwrap(),
            case["payload"],
            "{}",
            case["name"]
        );
        assert_eq!(
            redis_codec::encode(&record).unwrap(),
            raw,
            "{}",
            case["name"]
        );
        assert_eq!(session_key(record.guid), case["key"].as_str().unwrap());
        assert!(serde_json::from_str::<SessionTempRecord>(raw).is_err());
    }
}

#[test]
fn session_key_uses_legacy_model_name_and_hyphenated_lowercase_uuid() {
    assert_eq!(
        session_key(Uuid::parse_str("ABCDEF00-1234-4234-8234-123456789ABC").unwrap()),
        "Models.SessionTempRecord.abcdef00-1234-4234-8234-123456789abc"
    );
}

#[test]
fn unsupported_dotnet_dates_fail_instead_of_changing_precision() {
    let fixture: Value =
        serde_json::from_str(include_str!("../../backend-contracts/session.v1.json")).unwrap();
    for invalid in [
        "0000-01-01T00:00:00Z",
        "+10000-01-01T00:00:00Z",
        "2030-01-02T03:04:05.123456789Z",
        "2016-12-31T23:59:60Z",
    ] {
        let mut payload = fixture["records"][0]["payload"].clone();
        payload["ExpirationTime"] = Value::String(invalid.into());
        assert!(
            serde_json::from_value::<SessionTempRecord>(payload).is_err(),
            "{invalid}"
        );
    }
    let mut record: SessionTempRecord =
        serde_json::from_value(fixture["records"][0]["payload"].clone()).unwrap();
    record.expiration_time = chrono::DateTime::parse_from_rfc3339("2030-01-02T03:04:05.123456789Z")
        .unwrap()
        .with_timezone(&chrono::Utc);
    assert!(redis_codec::encode(&record).is_err());
}
