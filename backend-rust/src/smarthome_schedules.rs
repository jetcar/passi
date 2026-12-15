//! SmartHome weekly device schedule validation, HTTP commands, and SignalR synchronization.

use crate::http_smarthome::{
    AgentIdentity, SmartHomeState, agent_identifier, date, dotnet_offset_date, empty, optdate,
};
use axum::{
    body::to_bytes,
    http::StatusCode,
    response::{IntoResponse, Response},
};
use chrono::{DateTime, FixedOffset, Timelike, Utc};
use serde::{
    Deserialize, Deserializer,
    de::{self, MapAccess, Visitor},
};
use serde_json::{Value, json};
use std::collections::HashSet;
use subtle::ConstantTimeEq;
use uuid::Uuid;

pub const MAXIMUM_SCHEDULE_VERSION: i64 = 9_007_199_254_740_991;

#[derive(Clone, PartialEq, Eq)]
pub(crate) struct ScheduleInterval {
    pub id: Uuid,
    pub name: Option<String>,
    pub enabled: bool,
    pub days: Option<Vec<i32>>,
    pub start: Option<String>,
    pub end: Option<String>,
    pub on: bool,
}

#[derive(Clone, PartialEq, Eq)]
pub(crate) struct ScheduleConfiguration {
    pub version: i64,
    pub device_id: Option<String>,
    pub enabled: bool,
    pub time_zone: Option<String>,
    pub outside_power: Option<bool>,
    pub intervals: Option<Vec<Option<ScheduleInterval>>>,
}

#[derive(Clone, Copy, PartialEq, Eq)]
pub(crate) struct FixedDate(DateTime<FixedOffset>);

impl<'de> Deserialize<'de> for FixedDate {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        let s = String::deserialize(deserializer)?;
        DateTime::parse_from_rfc3339(&s)
            .map(FixedDate)
            .map_err(|_| de::Error::custom("invalid RFC 3339 date"))
    }
}

fn unwrap_opt_fixed(value: Option<FixedDate>) -> Option<DateTime<FixedOffset>> {
    value.map(|v| v.0)
}

#[derive(Clone, PartialEq, Eq)]
pub(crate) struct ScheduleRuntime {
    pub revision: i64,
    pub state: Option<String>,
    pub desired_power: Option<bool>,
    pub actual_power: Option<bool>,
    pub checked_at: Option<DateTime<FixedOffset>>,
    pub next_check_at: Option<DateTime<FixedOffset>>,
    pub next_boundary: Option<DateTime<FixedOffset>>,
    pub manual_active: bool,
    pub manual_until: Option<DateTime<FixedOffset>>,
    pub error: Option<String>,
}

#[derive(Clone)]
pub(crate) struct ScheduleCache {
    pub device_id: String,
    pub connection_id: Option<String>,
    pub snapshot_at: DateTime<Utc>,
    pub configuration: ScheduleConfiguration,
    pub runtime: ScheduleRuntime,
}

#[derive(Clone)]
pub(crate) struct ScheduleCommandPayload {
    pub expected_version: i64,
    pub expected_runtime_revision: Option<i64>,
    pub configuration: Option<ScheduleConfiguration>,
    pub baseline_configuration: Option<ScheduleConfiguration>,
}

struct ReplaceScheduleRequest {
    command_id: Uuid,
    expected_version: i64,
    configuration: Option<ScheduleConfiguration>,
}

struct ResumeScheduleRequest {
    command_id: Uuid,
    expected_version: i64,
    expected_runtime_revision: i64,
}

struct ExchangeScheduleRequest {
    protocol_version: i32,
    device_id: Option<String>,
    snapshot_at: DateTime<FixedOffset>,
    configuration: Option<ScheduleConfiguration>,
    runtime: Option<ScheduleRuntime>,
    results: Option<Vec<Option<ScheduleCommandResult>>>,
}

struct ScheduleCommandResult {
    command_id: Uuid,
    status: Option<String>,
    observed_at: Option<DateTime<FixedOffset>>,
    applied_version: Option<i64>,
    runtime_revision: Option<i64>,
    error_code: Option<String>,
}

macro_rules! strict_object_deserialize {
    (
        $ty:ident,
        $expecting:literal,
        required: [ $($rfield:ident : $rty:ty => $rjson:literal),* $(,)? ],
        optional: [ $($ofield:ident : $oty:ty => $ojson:literal => $odef:expr),* $(,)? ],
        build: |$ctx:ident| $build:expr
    ) => {
        impl<'de> Deserialize<'de> for $ty {
            fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
                struct ObjectVisitor;
                impl<'de> Visitor<'de> for ObjectVisitor {
                    type Value = $ty;
                    fn expecting(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
                        f.write_str($expecting)
                    }
                    fn visit_map<M: MapAccess<'de>>(self, mut map: M) -> Result<Self::Value, M::Error> {
                        $(let mut $rfield: Option<$rty> = None;)*
                        $(let mut $ofield: $oty = $odef;)*
                        while let Some(key) = map.next_key::<String>()? {
                            if false {
                                unreachable!();
                            }
                            $(else if key.eq_ignore_ascii_case($rjson) {
                                $rfield = Some(map.next_value::<$rty>()?);
                            })*
                            $(else if key.eq_ignore_ascii_case($ojson) {
                                $ofield = map.next_value::<$oty>()?;
                            })*
                            else {
                                return Err(de::Error::custom(format!("Unknown property '{key}'")));
                            }
                        }
                        $(let $rfield = $rfield.ok_or_else(|| de::Error::missing_field($rjson))?;)*
                        let $ctx = ($($rfield,)* $($ofield,)*);
                        let _ = &$ctx;
                        Ok($build)
                    }
                }
                deserializer.deserialize_map(ObjectVisitor)
            }
        }
    };
}

strict_object_deserialize!(
    ScheduleInterval,
    "a schedule interval",
    required: [
        id: Uuid => "id",
        name: Option<String> => "name",
        enabled: bool => "enabled",
        days: Option<Vec<i32>> => "days",
        start: Option<String> => "start",
        end: Option<String> => "end",
        on: bool => "on",
    ],
    optional: [],
    build: |v| ScheduleInterval {
        id: v.0,
        name: v.1,
        enabled: v.2,
        days: v.3,
        start: v.4,
        end: v.5,
        on: v.6,
    }
);

strict_object_deserialize!(
    ScheduleConfiguration,
    "a schedule configuration",
    required: [
        version: i64 => "version",
        device_id: Option<String> => "deviceId",
        enabled: bool => "enabled",
        time_zone: Option<String> => "timeZone",
        outside_power: Option<bool> => "outsidePower",
        intervals: Option<Vec<Option<ScheduleInterval>>> => "intervals",
    ],
    optional: [],
    build: |v| ScheduleConfiguration {
        version: v.0,
        device_id: v.1,
        enabled: v.2,
        time_zone: v.3,
        outside_power: v.4,
        intervals: v.5,
    }
);

strict_object_deserialize!(
    ScheduleRuntime,
    "a schedule runtime",
    required: [
        revision: i64 => "revision",
        state: Option<String> => "state",
        manual_active: bool => "manualActive",
    ],
    optional: [
        desired_power: Option<bool> => "desiredPower" => None,
        actual_power: Option<bool> => "actualPower" => None,
        checked_at: Option<FixedDate> => "checkedAt" => None,
        next_check_at: Option<FixedDate> => "nextCheckAt" => None,
        next_boundary: Option<FixedDate> => "nextBoundary" => None,
        manual_until: Option<FixedDate> => "manualUntil" => None,
        error: Option<String> => "error" => None,
    ],
    build: |v| ScheduleRuntime {
        revision: v.0,
        state: v.1,
        manual_active: v.2,
        desired_power: v.3,
        actual_power: v.4,
        checked_at: unwrap_opt_fixed(v.5),
        next_check_at: unwrap_opt_fixed(v.6),
        next_boundary: unwrap_opt_fixed(v.7),
        manual_until: unwrap_opt_fixed(v.8),
        error: v.9,
    }
);

strict_object_deserialize!(
    ReplaceScheduleRequest,
    "a replace schedule request",
    required: [
        command_id: Uuid => "commandId",
        expected_version: i64 => "expectedVersion",
        configuration: Option<ScheduleConfiguration> => "configuration",
    ],
    optional: [],
    build: |v| ReplaceScheduleRequest {
        command_id: v.0,
        expected_version: v.1,
        configuration: v.2,
    }
);

strict_object_deserialize!(
    ResumeScheduleRequest,
    "a resume schedule request",
    required: [
        command_id: Uuid => "commandId",
        expected_version: i64 => "expectedVersion",
        expected_runtime_revision: i64 => "expectedRuntimeRevision",
    ],
    optional: [],
    build: |v| ResumeScheduleRequest {
        command_id: v.0,
        expected_version: v.1,
        expected_runtime_revision: v.2,
    }
);

strict_object_deserialize!(
    ScheduleCommandResult,
    "a schedule command result",
    required: [
        command_id: Uuid => "commandId",
        status: Option<String> => "status",
    ],
    optional: [
        observed_at: Option<FixedDate> => "observedAt" => None,
        applied_version: Option<i64> => "appliedVersion" => None,
        runtime_revision: Option<i64> => "runtimeRevision" => None,
        error_code: Option<String> => "errorCode" => None,
    ],
    build: |v| ScheduleCommandResult {
        command_id: v.0,
        status: v.1,
        observed_at: unwrap_opt_fixed(v.2),
        applied_version: v.3,
        runtime_revision: v.4,
        error_code: v.5,
    }
);

strict_object_deserialize!(
    ExchangeScheduleRequest,
    "an exchange schedule request",
    required: [
        protocol_version: i32 => "protocolVersion",
        device_id: Option<String> => "deviceId",
        snapshot_at: FixedDate => "snapshotAt",
        configuration: Option<ScheduleConfiguration> => "configuration",
        runtime: Option<ScheduleRuntime> => "runtime",
    ],
    optional: [
        results: Option<Vec<Option<ScheduleCommandResult>>> => "results" => Some(Vec::new()),
    ],
    build: |v| ExchangeScheduleRequest {
        protocol_version: v.0,
        device_id: v.1,
        snapshot_at: v.2.0,
        configuration: v.3,
        runtime: v.4,
        results: v.5,
    }
);

// Internal storage deserializers (flexible field presence for stored JSON)
impl<'de> Deserialize<'de> for ScheduleCache {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        #[derive(Deserialize)]
        #[serde(rename_all = "PascalCase")]
        struct Raw {
            #[serde(alias = "deviceId")]
            device_id: String,
            #[serde(default, alias = "connectionId")]
            connection_id: Option<String>,
            #[serde(alias = "snapshotAt")]
            snapshot_at: FixedDate,
            #[serde(alias = "configuration")]
            configuration: ScheduleConfiguration,
            #[serde(alias = "runtime")]
            runtime: ScheduleRuntime,
        }
        let raw = Raw::deserialize(deserializer)?;
        Ok(ScheduleCache {
            device_id: raw.device_id,
            connection_id: raw.connection_id,
            snapshot_at: truncate_ticks_utc(raw.snapshot_at.0.with_timezone(&Utc)),
            configuration: raw.configuration,
            runtime: raw.runtime,
        })
    }
}

impl<'de> Deserialize<'de> for ScheduleCommandPayload {
    fn deserialize<D: Deserializer<'de>>(deserializer: D) -> Result<Self, D::Error> {
        #[derive(Deserialize)]
        #[serde(rename_all = "PascalCase")]
        struct Raw {
            #[serde(alias = "expectedVersion")]
            expected_version: i64,
            #[serde(default, alias = "expectedRuntimeRevision")]
            expected_runtime_revision: Option<i64>,
            #[serde(default, alias = "configuration")]
            configuration: Option<ScheduleConfiguration>,
            #[serde(default, alias = "baselineConfiguration")]
            baseline_configuration: Option<ScheduleConfiguration>,
        }
        let raw = Raw::deserialize(deserializer)?;
        Ok(ScheduleCommandPayload {
            expected_version: raw.expected_version,
            expected_runtime_revision: raw.expected_runtime_revision,
            configuration: raw.configuration,
            baseline_configuration: raw.baseline_configuration,
        })
    }
}

fn truncate_ticks_utc(value: DateTime<Utc>) -> DateTime<Utc> {
    value
        .with_nanosecond(value.nanosecond() / 100 * 100)
        .unwrap()
}

fn opt_offset_date(value: Option<DateTime<FixedOffset>>) -> Value {
    value
        .map(|v| json!(dotnet_offset_date(v)))
        .unwrap_or(Value::Null)
}

impl ScheduleConfiguration {
    pub(crate) fn canonical(&self) -> Self {
        let mut intervals: Vec<Option<ScheduleInterval>> = self
            .intervals
            .as_deref()
            .unwrap_or(&[])
            .iter()
            .filter_map(|item| {
                item.as_ref().map(|interval| {
                    let mut days = interval.days.clone().unwrap_or_default();
                    days.sort_unstable();
                    Some(ScheduleInterval {
                        id: interval.id,
                        name: interval.name.clone(),
                        enabled: interval.enabled,
                        days: Some(days),
                        start: interval.start.clone(),
                        end: interval.end.clone(),
                        on: interval.on,
                    })
                })
            })
            .collect();
        intervals.sort_by_key(|item| item.as_ref().map(|x| x.id));
        ScheduleConfiguration {
            version: self.version,
            device_id: self.device_id.clone(),
            enabled: self.enabled,
            time_zone: self.time_zone.clone(),
            outside_power: self.outside_power,
            intervals: Some(intervals),
        }
    }

    pub(crate) fn same_as(&self, other: &Self, ignore_version: bool) -> bool {
        let a = self.canonical();
        let b = other.canonical();
        (ignore_version || a.version == b.version)
            && a.device_id == b.device_id
            && a.enabled == b.enabled
            && a.time_zone == b.time_zone
            && a.outside_power == b.outside_power
            && a.intervals == b.intervals
    }

    pub(crate) fn to_pg_json(&self) -> Value {
        let intervals: Vec<Value> = self
            .intervals
            .as_deref()
            .unwrap_or(&[])
            .iter()
            .filter_map(|item| {
                item.as_ref().map(|interval| {
                    json!({
                        "Id": interval.id,
                        "Name": interval.name,
                        "Enabled": interval.enabled,
                        "Days": interval.days,
                        "Start": interval.start,
                        "End": interval.end,
                        "On": interval.on,
                    })
                })
            })
            .collect();
        json!({
            "Version": self.version,
            "DeviceId": self.device_id,
            "Enabled": self.enabled,
            "TimeZone": self.time_zone,
            "OutsidePower": self.outside_power,
            "Intervals": intervals,
        })
    }

    pub(crate) fn to_api_json(&self) -> Value {
        let intervals: Vec<Value> = self
            .intervals
            .as_deref()
            .unwrap_or(&[])
            .iter()
            .filter_map(|item| {
                item.as_ref().map(|interval| {
                    json!({
                        "id": interval.id,
                        "name": interval.name,
                        "enabled": interval.enabled,
                        "days": interval.days,
                        "start": interval.start,
                        "end": interval.end,
                        "on": interval.on,
                    })
                })
            })
            .collect();
        json!({
            "version": self.version,
            "deviceId": self.device_id,
            "enabled": self.enabled,
            "timeZone": self.time_zone,
            "outsidePower": self.outside_power,
            "intervals": intervals,
        })
    }
}

impl ScheduleRuntime {
    pub(crate) fn to_pg_json(&self) -> Value {
        json!({
            "Revision": self.revision,
            "State": self.state,
            "DesiredPower": self.desired_power,
            "ActualPower": self.actual_power,
            "CheckedAt": opt_offset_date(self.checked_at),
            "NextCheckAt": opt_offset_date(self.next_check_at),
            "NextBoundary": opt_offset_date(self.next_boundary),
            "ManualActive": self.manual_active,
            "ManualUntil": opt_offset_date(self.manual_until),
            "Error": self.error,
        })
    }

    pub(crate) fn to_api_json(&self) -> Value {
        json!({
            "revision": self.revision,
            "state": self.state,
            "desiredPower": self.desired_power,
            "actualPower": self.actual_power,
            "checkedAt": opt_offset_date(self.checked_at),
            "nextCheckAt": opt_offset_date(self.next_check_at),
            "nextBoundary": opt_offset_date(self.next_boundary),
            "manualActive": self.manual_active,
            "manualUntil": opt_offset_date(self.manual_until),
            "error": self.error,
        })
    }
}

impl ScheduleCache {
    pub(crate) fn to_pg_json(&self) -> Value {
        json!({
            "DeviceId": self.device_id,
            "ConnectionId": self.connection_id,
            "SnapshotAt": date(self.snapshot_at),
            "Configuration": self.configuration.to_pg_json(),
            "Runtime": self.runtime.to_pg_json(),
        })
    }
}

impl ScheduleCommandPayload {
    pub(crate) fn to_pg_json(&self) -> Value {
        json!({
            "ExpectedVersion": self.expected_version,
            "ExpectedRuntimeRevision": self.expected_runtime_revision,
            "Configuration": self.configuration.as_ref().map(ScheduleConfiguration::to_pg_json),
            "BaselineConfiguration": self.baseline_configuration.as_ref().map(ScheduleConfiguration::to_pg_json),
        })
    }

    fn same_intent(&self, other: &Self) -> bool {
        if self.expected_version != other.expected_version
            || self.expected_runtime_revision != other.expected_runtime_revision
        {
            return false;
        }
        match (&self.configuration, &other.configuration) {
            (None, None) => true,
            (Some(a), Some(b)) => a.same_as(b, false),
            _ => false,
        }
    }
}

pub(crate) fn valid_version(version: i64) -> bool {
    (0..=MAXIMUM_SCHEDULE_VERSION).contains(&version)
}

fn schedule_minute(value: Option<&str>, allow_24: bool) -> Result<i32, &'static str> {
    let Some(value) = value else {
        return Err("invalid_schedule");
    };
    let bytes = value.as_bytes();
    if bytes.len() != 5
        || bytes[2] != b':'
        || !bytes[0].is_ascii_digit()
        || !bytes[1].is_ascii_digit()
        || !bytes[3].is_ascii_digit()
        || !bytes[4].is_ascii_digit()
    {
        return Err("invalid_schedule");
    }
    let h = i32::from(bytes[0] - b'0') * 10 + i32::from(bytes[1] - b'0');
    let m = i32::from(bytes[3] - b'0') * 10 + i32::from(bytes[4] - b'0');
    if m > 59 || (h > 23 && !(allow_24 && h == 24 && m == 0)) {
        return Err("invalid_schedule");
    }
    Ok(h * 60 + m)
}

pub(crate) fn validate_schedule(
    config: Option<&ScheduleConfiguration>,
    device_id: &str,
) -> Result<(), &'static str> {
    let Some(config) = config else {
        return Err("invalid_schedule");
    };
    if !valid_version(config.version)
        || config.device_id.as_deref() != Some(device_id)
        || !agent_identifier(Some(device_id))
    {
        return Err("invalid_schedule");
    }
    let Some(time_zone) = config.time_zone.as_deref() else {
        return Err("invalid_schedule");
    };
    if time_zone.encode_utf16().count() > 100 || time_zone.parse::<chrono_tz::Tz>().is_err() {
        return Err("invalid_schedule");
    }
    let Some(intervals) = config.intervals.as_deref() else {
        return Err("invalid_schedule");
    };
    if intervals.len() > 64 {
        return Err("invalid_schedule");
    }
    let mut ids = HashSet::new();
    let mut periods: Vec<(i32, i32, bool)> = Vec::new();
    for item in intervals {
        let Some(interval) = item.as_ref() else {
            return Err("invalid_schedule");
        };
        if interval.id.is_nil() || !ids.insert(interval.id) {
            return Err("invalid_schedule");
        }
        let Some(name) = interval.name.as_deref() else {
            return Err("invalid_schedule");
        };
        if name.encode_utf16().count() > 80 || name.chars().any(char::is_control) {
            return Err("invalid_schedule");
        }
        let Some(days) = interval.days.as_deref() else {
            return Err("invalid_schedule");
        };
        if !(1..=7).contains(&days.len()) {
            return Err("invalid_schedule");
        }
        let mut unique_days = HashSet::with_capacity(days.len());
        if days
            .iter()
            .any(|&d| !(1..=7).contains(&d) || !unique_days.insert(d))
        {
            return Err("invalid_schedule");
        }
        let start = schedule_minute(interval.start.as_deref(), false)?;
        let mut end = schedule_minute(interval.end.as_deref(), true)?;
        if start == end {
            return Err("invalid_schedule");
        }
        if end < start {
            end += 1440;
        }
        if interval.enabled {
            for &day in days {
                let offset = (day - 1) * 1440;
                periods.push((offset + start, offset + end, interval.on));
            }
        }
    }
    for i in 0..periods.len() {
        for j in (i + 1)..periods.len() {
            if periods[i].2 == periods[j].2 {
                continue;
            }
            for shift in [-10080, 0, 10080] {
                if periods[i].0 < periods[j].1 + shift && periods[j].0 + shift < periods[i].1 {
                    return Err("conflicting_schedule_intervals");
                }
            }
        }
    }
    Ok(())
}

pub(crate) fn invalidate_absent_schedules(devices: &[Value], schedules_json: &str) -> Value {
    let registered: HashSet<&str> = devices
        .iter()
        .filter_map(|d| d.get("Id").and_then(Value::as_str))
        .collect();
    let mut cache: Vec<ScheduleCache> = serde_json::from_str(schedules_json).unwrap_or_default();
    for entry in &mut cache {
        if !registered.contains(entry.device_id.as_str()) {
            entry.connection_id = None;
        }
    }
    Value::Array(cache.into_iter().map(|entry| entry.to_pg_json()).collect())
}

pub(crate) fn schedule_fresh(
    home_fresh: bool,
    home_connection: Option<&str>,
    home_connected_at: Option<DateTime<Utc>>,
    devices: &[Value],
    snapshot: &ScheduleCache,
    now: DateTime<Utc>,
) -> bool {
    if !home_fresh
        || home_connection.is_none()
        || snapshot.connection_id.as_deref() != home_connection
        || home_connected_at.is_none_or(|c| snapshot.snapshot_at < c)
        || snapshot.snapshot_at < now - chrono::Duration::seconds(30)
    {
        return false;
    }
    devices.iter().any(|d| {
        d.get("Id").and_then(Value::as_str) == Some(snapshot.device_id.as_str())
            && d.get("Online").and_then(Value::as_bool) == Some(true)
            && d.get("Power").and_then(Value::as_bool).is_some()
            && d.get("UpdatedAt")
                .and_then(Value::as_str)
                .and_then(|s| DateTime::parse_from_rfc3339(s).ok())
                .is_some_and(|updated| {
                    updated.with_timezone(&Utc) >= now - chrono::Duration::seconds(30)
                })
            && d.get("Capabilities")
                .and_then(Value::as_array)
                .is_some_and(|caps| {
                    caps.iter().any(|c| c.as_str() == Some("power.read"))
                        && caps.iter().any(|c| c.as_str() == Some("power.set"))
                })
    })
}

pub(crate) fn schedule_views(
    home_fresh: bool,
    home_connection: Option<&str>,
    home_connected_at: Option<DateTime<Utc>>,
    devices: &[Value],
    schedules_json: &str,
    now: DateTime<Utc>,
) -> Vec<Value> {
    let cache: Vec<ScheduleCache> = serde_json::from_str(schedules_json).unwrap_or_default();
    cache
        .into_iter()
        .filter(|entry| {
            devices
                .iter()
                .any(|d| d.get("Id").and_then(Value::as_str) == Some(entry.device_id.as_str()))
        })
        .map(|entry| {
            let fresh = schedule_fresh(
                home_fresh,
                home_connection,
                home_connected_at,
                devices,
                &entry,
                now,
            );
            json!({
                "deviceId": entry.device_id,
                "snapshotAt": date(entry.snapshot_at),
                "stale": !fresh,
                "configuration": entry.configuration.to_api_json(),
                "runtime": entry.runtime.to_api_json(),
            })
        })
        .collect()
}

pub(crate) fn command_projection_with_schedule(
    row: &tokio_postgres::Row,
    completed: Option<DateTime<Utc>>,
    operation: &str,
    payload_json: Option<&str>,
) -> Value {
    let payload: Option<ScheduleCommandPayload> =
        payload_json.and_then(|raw| serde_json::from_str(raw).ok());
    json!({
        "id": row.get::<_, Uuid>(0),
        "homeId": row.get::<_, Uuid>(1),
        "deviceId": row.get::<_, String>(2),
        "operation": operation,
        "on": row.get::<_, bool>(3),
        "createdAt": date(row.get(4)),
        "expiresAt": date(row.get(5)),
        "sentAt": optdate(row.get(6)),
        "status": row.get::<_, String>(7),
        "completedAt": optdate(completed.or_else(|| row.get(8))),
        "errorCode": row.get::<_, Option<String>>(9),
        "expectedVersion": payload.as_ref().map(|p| p.expected_version),
        "expectedRuntimeRevision": payload.as_ref().and_then(|p| p.expected_runtime_revision),
        "configuration": payload.as_ref().and_then(|p| p.configuration.as_ref()).map(ScheduleConfiguration::to_api_json),
    })
}

pub(crate) async fn handle_schedule_replace(
    state: &SmartHomeState,
    owner: Uuid,
    home: Uuid,
    device: &str,
    body: axum::body::Body,
) -> Response {
    let bytes = match to_bytes(body, 65536).await {
        Ok(b) => b,
        Err(_) => return empty(StatusCode::PAYLOAD_TOO_LARGE),
    };
    let req: ReplaceScheduleRequest = match serde_json::from_slice(&bytes) {
        Ok(v) => v,
        Err(_) => return empty(StatusCode::BAD_REQUEST),
    };
    match queue_schedule_replace(state, owner, home, device, req).await {
        Ok(resp) => resp,
        Err(_) => empty(StatusCode::INTERNAL_SERVER_ERROR),
    }
}

pub(crate) async fn handle_schedule_resume(
    state: &SmartHomeState,
    owner: Uuid,
    home: Uuid,
    device: &str,
    body: axum::body::Body,
) -> Response {
    let bytes = match to_bytes(body, 65536).await {
        Ok(b) => b,
        Err(_) => return empty(StatusCode::PAYLOAD_TOO_LARGE),
    };
    let req: ResumeScheduleRequest = match serde_json::from_slice(&bytes) {
        Ok(v) => v,
        Err(_) => return empty(StatusCode::BAD_REQUEST),
    };
    match queue_schedule_resume(state, owner, home, device, req).await {
        Ok(resp) => resp,
        Err(_) => empty(StatusCode::INTERNAL_SERVER_ERROR),
    }
}

async fn queue_schedule_replace(
    state: &SmartHomeState,
    owner: Uuid,
    home: Uuid,
    device: &str,
    req: ReplaceScheduleRequest,
) -> Result<Response, Box<dyn std::error::Error + Send + Sync>> {
    let error = |status, code: &str| (status, axum::Json(json!({"error": code}))).into_response();
    if !state.has_schedules_schema() {
        return Ok(error(StatusCode::CONFLICT, "schedule_not_supported"));
    }
    let mut db = state.database_lock().await;
    let tx = db.transaction().await?;
    tx.batch_execute("SELECT pg_advisory_xact_lock(72417022153401)")
        .await?;
    let allowed: bool = tx
        .query_one(
            "SELECT EXISTS (SELECT 1 FROM \"SmartHomeOwners\" WHERE \"Id\"=1 AND \"OwnerId\"=$1) AND EXISTS (SELECT 1 FROM \"Users\" WHERE \"Guid\"=$1)",
            &[&owner],
        )
        .await?
        .get(0);
    if !allowed {
        return Ok(error(StatusCode::FORBIDDEN, "forbidden"));
    }
    let home_row = tx
        .query_opt(
            "SELECT \"ConnectionId\",\"TokenHash\",\"TokenExpiresAt\",\"LastSeenAt\",\"SnapshotAt\",\"ConnectedAt\",\"AwaitingSnapshot\",\"DevicesJson\"::text,\"SchedulesJson\"::text FROM \"SmartHomes\" WHERE \"Id\"=$1 AND \"OwnerId\"=$2",
            &[&home, &owner],
        )
        .await?;
    let Some(home_row) = home_row else {
        return Ok(error(StatusCode::NOT_FOUND, "home_not_found"));
    };
    if req.command_id.is_nil()
        || !agent_identifier(Some(device))
        || req.expected_version < 0
        || req.expected_version >= MAXIMUM_SCHEDULE_VERSION
    {
        return Ok(error(StatusCode::BAD_REQUEST, "invalid_schedule"));
    }
    if let Err(code) = validate_schedule(req.configuration.as_ref(), device) {
        return Ok(error(StatusCode::BAD_REQUEST, code));
    }
    let config = req.configuration.unwrap();
    if config.version != req.expected_version {
        return Ok(error(StatusCode::CONFLICT, "version_conflict"));
    }
    let payload = ScheduleCommandPayload {
        expected_version: req.expected_version,
        expected_runtime_revision: None,
        configuration: Some(config.canonical()),
        baseline_configuration: None,
    };
    queue_schedule_tx(
        tx,
        home,
        &home_row,
        device,
        req.command_id,
        "schedule.replace",
        payload,
    )
    .await
}

async fn queue_schedule_resume(
    state: &SmartHomeState,
    owner: Uuid,
    home: Uuid,
    device: &str,
    req: ResumeScheduleRequest,
) -> Result<Response, Box<dyn std::error::Error + Send + Sync>> {
    let error = |status, code: &str| (status, axum::Json(json!({"error": code}))).into_response();
    if !state.has_schedules_schema() {
        return Ok(error(StatusCode::CONFLICT, "schedule_not_supported"));
    }
    let mut db = state.database_lock().await;
    let tx = db.transaction().await?;
    tx.batch_execute("SELECT pg_advisory_xact_lock(72417022153401)")
        .await?;
    let allowed: bool = tx
        .query_one(
            "SELECT EXISTS (SELECT 1 FROM \"SmartHomeOwners\" WHERE \"Id\"=1 AND \"OwnerId\"=$1) AND EXISTS (SELECT 1 FROM \"Users\" WHERE \"Guid\"=$1)",
            &[&owner],
        )
        .await?
        .get(0);
    if !allowed {
        return Ok(error(StatusCode::FORBIDDEN, "forbidden"));
    }
    let home_row = tx
        .query_opt(
            "SELECT \"ConnectionId\",\"TokenHash\",\"TokenExpiresAt\",\"LastSeenAt\",\"SnapshotAt\",\"ConnectedAt\",\"AwaitingSnapshot\",\"DevicesJson\"::text,\"SchedulesJson\"::text FROM \"SmartHomes\" WHERE \"Id\"=$1 AND \"OwnerId\"=$2",
            &[&home, &owner],
        )
        .await?;
    let Some(home_row) = home_row else {
        return Ok(error(StatusCode::NOT_FOUND, "home_not_found"));
    };
    if req.command_id.is_nil()
        || !agent_identifier(Some(device))
        || !valid_version(req.expected_version)
        || req.expected_runtime_revision < 0
        || req.expected_runtime_revision >= MAXIMUM_SCHEDULE_VERSION
    {
        return Ok(error(StatusCode::BAD_REQUEST, "invalid_schedule"));
    }
    let payload = ScheduleCommandPayload {
        expected_version: req.expected_version,
        expected_runtime_revision: Some(req.expected_runtime_revision),
        configuration: None,
        baseline_configuration: None,
    };
    queue_schedule_tx(
        tx,
        home,
        &home_row,
        device,
        req.command_id,
        "schedule.resume",
        payload,
    )
    .await
}

async fn queue_schedule_tx(
    tx: tokio_postgres::Transaction<'_>,
    home: Uuid,
    home_row: &tokio_postgres::Row,
    device: &str,
    command_id: Uuid,
    operation: &str,
    mut payload: ScheduleCommandPayload,
) -> Result<Response, Box<dyn std::error::Error + Send + Sync>> {
    let error = |status, code: &str| (status, axum::Json(json!({"error": code}))).into_response();
    const COMMAND_SQL: &str = "SELECT \"Id\",\"HomeId\",\"DeviceId\",\"On\",\"CreatedAt\",\"ExpiresAt\",\"SentAt\",\"Status\",\"CompletedAt\",\"ErrorCode\",\"Operation\",\"PayloadJson\"::text FROM \"SmartHomeCommands\" WHERE \"Id\"=$1";
    let existing = tx.query_opt(COMMAND_SQL, &[&command_id]).await?;
    if let Some(ref existing_row) = existing {
        let existing_op: String = existing_row.get(10);
        let existing_payload: Option<ScheduleCommandPayload> = existing_row
            .get::<_, Option<String>>(11)
            .and_then(|raw| serde_json::from_str(&raw).ok());
        if existing_row.get::<_, Uuid>(1) != home
            || existing_row.get::<_, String>(2) != device
            || existing_op != operation
            || existing_payload
                .as_ref()
                .is_none_or(|p| !p.same_intent(&payload))
        {
            return Ok(error(StatusCode::CONFLICT, "command_id_conflict"));
        }
    }

    let now = truncate_ticks_utc(Utc::now());
    let connection: Option<String> = home_row.get(0);
    let last: Option<DateTime<Utc>> = home_row.get(3);
    let snapshot_at: Option<DateTime<Utc>> = home_row.get(4);
    let connected: Option<DateTime<Utc>> = home_row.get(5);
    let online = connection.is_some()
        && home_row.get::<_, Option<String>>(1).is_some()
        && home_row
            .get::<_, Option<DateTime<Utc>>>(2)
            .is_some_and(|v| v > now)
        && last.is_some_and(|v| v >= now - chrono::Duration::seconds(20));
    let reason = if online {
        "command_timeout"
    } else {
        "connection_lost"
    };
    let changed: Vec<Uuid> = tx
        .query(
            "UPDATE \"SmartHomeCommands\" SET \"Status\"=CASE WHEN \"Status\"='queued' THEN 'expired' ELSE 'unknown' END,\"CompletedAt\"=$2,\"ErrorCode\"=$3 WHERE \"HomeId\"=$1 AND \"Status\" IN ('queued','sent') AND (NOT $4 OR \"ExpiresAt\"<=$2) RETURNING \"Id\"",
            &[&home, &now, &reason, &online],
        )
        .await?
        .into_iter()
        .map(|r| r.get::<_, Uuid>(0))
        .collect();

    if existing.is_some() {
        let current = tx.query_one(COMMAND_SQL, &[&command_id]).await?;
        let op: String = current.get(10);
        let pjson: Option<String> = current.get(11);
        let dto = command_projection_with_schedule(
            &current,
            changed.contains(&command_id).then_some(now),
            &op,
            pjson.as_deref(),
        );
        tx.commit().await?;
        return Ok(axum::Json(dto).into_response());
    }

    let home_fresh = online
        && !home_row.get::<_, bool>(6)
        && snapshot_at.zip(connected).is_some_and(|(s, c)| s >= c)
        && snapshot_at.is_some_and(|s| s >= now - chrono::Duration::seconds(30));

    let devices_raw: Value = serde_json::from_str(&home_row.get::<_, String>(7))?;
    let devices = devices_raw.as_array().map(Vec::as_slice).unwrap_or(&[]);
    let cache: Vec<ScheduleCache> =
        serde_json::from_str(&home_row.get::<_, String>(8)).unwrap_or_default();
    let Some(snapshot) = cache.into_iter().find(|x| x.device_id == device) else {
        return Ok(error(StatusCode::CONFLICT, "schedule_not_supported"));
    };
    if !schedule_fresh(
        home_fresh,
        connection.as_deref(),
        connected,
        devices,
        &snapshot,
        now,
    ) {
        return Ok(error(StatusCode::CONFLICT, "schedule_offline_or_stale"));
    }
    if snapshot.configuration.version != payload.expected_version {
        return Ok(error(StatusCode::CONFLICT, "version_conflict"));
    }
    if operation == "schedule.resume" {
        if Some(snapshot.runtime.revision) != payload.expected_runtime_revision {
            return Ok(error(StatusCode::CONFLICT, "runtime_revision_conflict"));
        }
        if !snapshot.runtime.manual_active {
            return Ok(error(StatusCode::CONFLICT, "manual_override_not_active"));
        }
        payload.baseline_configuration = Some(snapshot.configuration.clone());
    }

    let pending: bool = tx
        .query_one(
            "SELECT EXISTS (SELECT 1 FROM \"SmartHomeCommands\" WHERE \"HomeId\"=$1 AND \"DeviceId\"=$2 AND \"Status\" IN ('queued','sent') AND \"ExpiresAt\">$3)",
            &[&home, &device, &now],
        )
        .await?
        .get(0);
    if pending {
        return Ok(error(StatusCode::CONFLICT, "command_in_progress"));
    }

    let expires = now + chrono::Duration::seconds(30);
    let payload_text = serde_json::to_string(&payload.to_pg_json())?;
    tx.execute(
        "INSERT INTO \"SmartHomeCommands\" (\"Id\",\"HomeId\",\"DeviceId\",\"On\",\"Operation\",\"PayloadJson\",\"CreatedAt\",\"ExpiresAt\",\"Status\",\"ConnectionId\") VALUES ($1,$2,$3,FALSE,$4,$5::text::jsonb,$6,$7,'queued',$8)",
        &[&command_id, &home, &device, &operation, &payload_text, &now, &expires, &connection],
    )
    .await?;
    tx.commit().await?;

    Ok(axum::Json(json!({
        "id": command_id,
        "homeId": home,
        "deviceId": device,
        "operation": operation,
        "on": false,
        "createdAt": date(now),
        "expiresAt": date(expires),
        "sentAt": null,
        "status": "queued",
        "completedAt": null,
        "errorCode": null,
        "expectedVersion": payload.expected_version,
        "expectedRuntimeRevision": payload.expected_runtime_revision,
        "configuration": payload.configuration.as_ref().map(ScheduleConfiguration::to_api_json),
    }))
    .into_response())
}

pub(crate) async fn agent_exchange_schedule(
    state: &SmartHomeState,
    identity: &AgentIdentity,
    connection: &str,
    request: &Value,
) -> Result<Result<Value, &'static str>, Box<dyn std::error::Error + Send + Sync>> {
    if !state.has_schedules_schema() {
        return Ok(Err("schedule_not_supported"));
    }
    let req: ExchangeScheduleRequest = match serde_json::from_value(request.clone()) {
        Ok(v) => v,
        Err(_) => return Ok(Err("invalid_request")),
    };
    let mut db = state.database_lock().await;
    let tx = db.transaction().await?;
    tx.batch_execute("SELECT pg_advisory_xact_lock(72417022153401)")
        .await?;
    let row = tx
        .query_opt(
            "SELECT \"OwnerId\",\"Generation\",\"TokenHash\",\"TokenExpiresAt\",\"ConnectionId\",\"ConnectedAt\",\"LastSeenAt\",\"SnapshotAt\",\"AwaitingSnapshot\",\"DevicesJson\"::text,\"SchedulesJson\"::text FROM \"SmartHomes\" WHERE \"Id\"=$1",
            &[&identity.home],
        )
        .await?;
    let Some(row) = row else {
        return Ok(Err("invalid_agent"));
    };
    let hash: Option<String> = row.get(2);
    if row.get::<_, Uuid>(0) != identity.owner
        || row.get::<_, i64>(1) != identity.generation
        || hash
            .as_deref()
            .is_none_or(|h| !bool::from(h.as_bytes().ct_eq(identity.token_hash.as_bytes())))
        || row
            .get::<_, Option<DateTime<Utc>>>(3)
            .is_none_or(|expiry| expiry <= Utc::now())
    {
        return Ok(Err("invalid_agent"));
    }
    let allowed: bool = tx
        .query_one(
            "SELECT EXISTS (SELECT 1 FROM \"SmartHomeOwners\" WHERE \"Id\"=1 AND \"OwnerId\"=$1) AND EXISTS (SELECT 1 FROM \"Users\" WHERE \"Guid\"=$1)",
            &[&identity.owner],
        )
        .await?
        .get(0);
    if !allowed {
        return Ok(Err("forbidden"));
    }
    if row.get::<_, Option<String>>(4).as_deref() != Some(connection) {
        return Ok(Err("connection_replaced"));
    }

    let now = truncate_ticks_utc(Utc::now());
    let mut cache: Vec<ScheduleCache> = serde_json::from_str(&row.get::<_, String>(10))?;

    // ValidateScheduleSnapshot
    if req.protocol_version != 1 {
        return Ok(Err("unsupported_schedule_protocol"));
    }
    let Some(device_id) = req.device_id.as_deref() else {
        return Ok(Err("invalid_device"));
    };
    if !agent_identifier(Some(device_id)) {
        return Ok(Err("invalid_device"));
    }
    let devices_raw: Value = serde_json::from_str(&row.get::<_, String>(9))?;
    let devices = devices_raw.as_array().map(Vec::as_slice).unwrap_or(&[]);
    let device = devices
        .iter()
        .find(|d| d.get("Id").and_then(Value::as_str) == Some(device_id));
    let Some(device_entry) = device else {
        return Ok(Err("unsupported_device_operation"));
    };
    let has_caps = device_entry
        .get("Capabilities")
        .and_then(Value::as_array)
        .is_some_and(|caps| {
            caps.iter().any(|c| c.as_str() == Some("power.read"))
                && caps.iter().any(|c| c.as_str() == Some("power.set"))
        });
    if !has_caps {
        return Ok(Err("unsupported_device_operation"));
    }

    let connected_at: Option<DateTime<Utc>> = row.get(5);
    let last_seen_at: Option<DateTime<Utc>> = row.get(6);
    let home_snapshot_at: Option<DateTime<Utc>> = row.get(7);
    let awaiting_snapshot: bool = row.get(8);
    let online = last_seen_at.is_some_and(|last| last >= now - chrono::Duration::seconds(20))
        && row
            .get::<_, Option<DateTime<Utc>>>(3)
            .is_some_and(|expiry| expiry > now);
    let home_fresh = online
        && !awaiting_snapshot
        && home_snapshot_at
            .zip(connected_at)
            .is_some_and(|(s, c)| s >= c)
        && home_snapshot_at.is_some_and(|s| s >= now - chrono::Duration::seconds(30));
    if !home_fresh {
        return Ok(Err("home_offline_or_stale"));
    }

    let old = cache.iter().find(|x| x.device_id == device_id);
    let req_snapshot_at = truncate_ticks_utc(req.snapshot_at.with_timezone(&Utc));
    if req_snapshot_at < now - chrono::Duration::seconds(30)
        || req_snapshot_at > now + chrono::Duration::seconds(5)
        || connected_at.is_none_or(|c| req_snapshot_at < c)
        || old.is_some_and(|o| req_snapshot_at < o.snapshot_at)
    {
        return Ok(Err("invalid_or_stale_snapshot"));
    }

    if let Err(code) = validate_schedule(req.configuration.as_ref(), device_id) {
        return Ok(Err(code));
    }
    let config = req.configuration.unwrap();
    let Some(runtime) = req.runtime else {
        return Ok(Err("invalid_schedule_runtime"));
    };
    if !valid_version(runtime.revision)
        || !agent_identifier(runtime.state.as_deref())
        || runtime
            .state
            .as_deref()
            .is_some_and(|s| s.encode_utf16().count() > 40)
        || runtime
            .error
            .as_deref()
            .is_some_and(|e| !agent_identifier(Some(e)))
        || (runtime.actual_power.is_some() && runtime.checked_at.is_none())
        || runtime.checked_at.is_some_and(|c| {
            let cu = c.with_timezone(&Utc);
            cu > req_snapshot_at || cu < DateTime::UNIX_EPOCH
        })
        || (!runtime.manual_active && runtime.manual_until.is_some())
    {
        return Ok(Err("invalid_schedule_runtime"));
    }

    if let Some(old) = old {
        if config.version < old.configuration.version
            || runtime.revision < old.runtime.revision
            || old
                .runtime
                .checked_at
                .zip(runtime.checked_at)
                .is_some_and(|(oc, nc)| nc.with_timezone(&Utc) < oc.with_timezone(&Utc))
        {
            return Ok(Err("stale_schedule_version"));
        }
        if config.version == old.configuration.version && !config.same_as(&old.configuration, false)
        {
            return Ok(Err("schedule_version_content_conflict"));
        }
        if runtime.revision == old.runtime.revision
            && (runtime.manual_active != old.runtime.manual_active
                || runtime.manual_until.map(|t| t.with_timezone(&Utc))
                    != old.runtime.manual_until.map(|t| t.with_timezone(&Utc)))
        {
            return Ok(Err("runtime_revision_conflict"));
        }
    }

    let Some(results) = req.results else {
        return Ok(Err("invalid_result"));
    };
    if results.len() > 1 {
        return Ok(Err("invalid_result"));
    }
    let mut parsed_results = Vec::with_capacity(results.len());
    for item in results {
        let Some(r) = item else {
            return Ok(Err("invalid_result"));
        };
        if r.command_id.is_nil()
            || !matches!(
                r.status.as_deref(),
                Some("confirmed" | "failed" | "unknown")
            )
            || r.applied_version.is_some_and(|v| !valid_version(v))
            || r.runtime_revision.is_some_and(|v| !valid_version(v))
            || r.error_code
                .as_deref()
                .is_some_and(|e| !agent_identifier(Some(e)))
        {
            return Ok(Err("invalid_result"));
        }
        parsed_results.push(r);
    }

    // Expire overdue commands
    tx.execute(
        "UPDATE \"SmartHomeCommands\" SET \"Status\"=CASE WHEN \"Status\"='queued' THEN 'expired' ELSE 'unknown' END,\"CompletedAt\"=$2,\"ErrorCode\"='command_timeout' WHERE \"HomeId\"=$1 AND \"Status\" IN ('queued','sent') AND \"ExpiresAt\"<=$2",
        &[&identity.home, &now],
    )
    .await?;

    if old.is_none() && cache.len() >= 128 {
        return Ok(Err("schedule_cache_limit"));
    }
    let snapshot = ScheduleCache {
        device_id: device_id.to_owned(),
        connection_id: Some(connection.to_owned()),
        snapshot_at: req_snapshot_at,
        configuration: config.canonical(),
        runtime,
    };
    cache.retain(|x| x.device_id != device_id);
    cache.push(snapshot.clone());
    let cache_json = serde_json::to_string(
        &cache
            .iter()
            .map(ScheduleCache::to_pg_json)
            .collect::<Vec<_>>(),
    )?;
    tx.execute(
        "UPDATE \"SmartHomes\" SET \"SchedulesJson\"=$2::text::jsonb WHERE \"Id\"=$1",
        &[&identity.home, &cache_json],
    )
    .await?;

    for result in parsed_results {
        let command = tx
            .query_opt(
                "SELECT \"ConnectionId\",\"Status\",\"SentAt\",\"Operation\",\"PayloadJson\"::text FROM \"SmartHomeCommands\" WHERE \"Id\"=$1 AND \"HomeId\"=$2 AND \"DeviceId\"=$3",
                &[&result.command_id, &identity.home, &device_id],
            )
            .await?;
        let Some(command) = command else {
            return Ok(Err("unknown_command"));
        };
        let operation: String = command.get(3);
        if operation != "schedule.replace" && operation != "schedule.resume" {
            return Ok(Err("command_operation_mismatch"));
        }
        if command.get::<_, Option<String>>(0).as_deref() != Some(connection) {
            return Ok(Err("command_connection_mismatch"));
        }
        if command.get::<_, String>(1) != "sent" {
            continue;
        }
        let payload: ScheduleCommandPayload = serde_json::from_str(
            command
                .get::<_, Option<String>>(4)
                .as_deref()
                .ok_or("Missing schedule payload")?,
        )?;
        let sent_at: Option<DateTime<Utc>> = command.get(2);
        let mut proof = sent_at
            .zip(result.observed_at.map(|o| o.with_timezone(&Utc)))
            .is_some_and(|(s, obs)| obs >= s && obs <= snapshot.snapshot_at)
            && result.applied_version == Some(snapshot.configuration.version)
            && result.runtime_revision == Some(snapshot.runtime.revision);
        if operation == "schedule.replace" {
            proof &= snapshot.configuration.version == payload.expected_version + 1
                && payload
                    .configuration
                    .as_ref()
                    .is_some_and(|cfg| snapshot.configuration.same_as(cfg, true));
        } else {
            proof &= snapshot.configuration.version == payload.expected_version
                && payload
                    .baseline_configuration
                    .as_ref()
                    .is_some_and(|cfg| snapshot.configuration.same_as(cfg, false))
                && Some(snapshot.runtime.revision)
                    == payload.expected_runtime_revision.map(|r| r + 1)
                && !snapshot.runtime.manual_active
                && snapshot.runtime.manual_until.is_none();
        }
        let req_status = result.status.as_deref().unwrap();
        let status = if req_status == "confirmed" {
            if proof { "confirmed" } else { "unknown" }
        } else {
            req_status
        };
        let error_code = if status == "confirmed" {
            None
        } else {
            Some(
                result
                    .error_code
                    .as_deref()
                    .unwrap_or(if status == "unknown" {
                        "unconfirmed_result"
                    } else {
                        "schedule_rejected"
                    }),
            )
        };
        tx.execute(
            "UPDATE \"SmartHomeCommands\" SET \"Status\"=$2,\"CompletedAt\"=$3,\"ErrorCode\"=$4 WHERE \"Id\"=$1",
            &[&result.command_id, &status, &now, &error_code],
        )
        .await?;
    }

    let fresh = schedule_fresh(
        home_fresh,
        Some(connection),
        connected_at,
        devices,
        &snapshot,
        now,
    );
    let mut outgoing = Vec::new();
    let pending = tx
        .query(
            "SELECT \"Id\",\"HomeId\",\"DeviceId\",\"On\",\"CreatedAt\",\"ExpiresAt\",\"SentAt\",\"Status\",\"CompletedAt\",\"ErrorCode\",\"ConnectionId\",\"Operation\",\"PayloadJson\"::text FROM \"SmartHomeCommands\" WHERE \"HomeId\"=$1 AND \"DeviceId\"=$2 AND \"Status\"='queued' AND \"Operation\" IN ('schedule.replace','schedule.resume') ORDER BY \"CreatedAt\"",
            &[&identity.home, &device_id],
        )
        .await?;
    for command in pending {
        let id: Uuid = command.get(0);
        let expires_at: DateTime<Utc> = command.get(5);
        let cmd_conn: Option<String> = command.get(10);
        let operation: String = command.get(11);
        let payload_raw: Option<String> = command.get(12);
        let payload: ScheduleCommandPayload =
            serde_json::from_str(payload_raw.as_deref().ok_or("Missing schedule payload")?)?;
        if expires_at <= now || cmd_conn.as_deref() != Some(connection) || !fresh {
            tx.execute(
                "UPDATE \"SmartHomeCommands\" SET \"Status\"='expired',\"CompletedAt\"=$2,\"ErrorCode\"='schedule_unavailable' WHERE \"Id\"=$1",
                &[&id, &now],
            )
            .await?;
        } else if snapshot.configuration.version != payload.expected_version
            || (operation == "schedule.resume"
                && (Some(snapshot.runtime.revision) != payload.expected_runtime_revision
                    || !snapshot.runtime.manual_active))
        {
            let err_code = if snapshot.configuration.version != payload.expected_version {
                "version_conflict"
            } else {
                "runtime_revision_conflict"
            };
            tx.execute(
                "UPDATE \"SmartHomeCommands\" SET \"Status\"='failed',\"CompletedAt\"=$2,\"ErrorCode\"=$3 WHERE \"Id\"=$1",
                &[&id, &now, &err_code],
            )
            .await?;
        } else {
            tx.execute(
                "UPDATE \"SmartHomeCommands\" SET \"Status\"='sent',\"SentAt\"=$2 WHERE \"Id\"=$1",
                &[&id, &now],
            )
            .await?;
            let mut dto = command_projection_with_schedule(
                &command,
                None,
                &operation,
                payload_raw.as_deref(),
            );
            dto["status"] = json!("sent");
            dto["sentAt"] = json!(date(now));
            outgoing.push(dto);
            break;
        }
    }

    tx.commit().await?;
    Ok(Ok(json!({
        "serverTime": date(now),
        "commands": outgoing,
    })))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sample_config() -> ScheduleConfiguration {
        ScheduleConfiguration {
            version: 0,
            device_id: Some("xiaomi-plug".into()),
            enabled: false,
            time_zone: Some("Europe/Tallinn".into()),
            outside_power: Some(false),
            intervals: Some(vec![Some(ScheduleInterval {
                id: Uuid::parse_str("fba85d1a-66a4-4919-9823-41682fd5d90e").unwrap(),
                name: Some("Emulator only".into()),
                enabled: true,
                days: Some(vec![1, 2, 3, 4, 5]),
                start: Some("06:00".into()),
                end: Some("09:00".into()),
                on: true,
            })]),
        }
    }

    #[test]
    fn validator_rejects_invalid_or_contradictory_configurations() {
        let cases = [
            "timezone",
            "windows-zone",
            "same-time",
            "24-start",
            "duplicate-day",
            "bad-day",
            "duplicate-id",
            "oversize",
            "overlap",
            "sunday-overlap",
        ];
        for case in cases {
            let mut cfg = sample_config();
            match case {
                "timezone" => cfg.time_zone = Some("Invalid/Nowhere".into()),
                "windows-zone" => cfg.time_zone = Some("FLE Standard Time".into()),
                "same-time" => {
                    let i = cfg.intervals.as_mut().unwrap()[0].as_mut().unwrap();
                    i.end = i.start.clone();
                }
                "24-start" => {
                    cfg.intervals.as_mut().unwrap()[0].as_mut().unwrap().start =
                        Some("24:00".into());
                }
                "duplicate-day" => {
                    cfg.intervals.as_mut().unwrap()[0].as_mut().unwrap().days = Some(vec![1, 1]);
                }
                "bad-day" => {
                    cfg.intervals.as_mut().unwrap()[0].as_mut().unwrap().days = Some(vec![0]);
                }
                "duplicate-id" => {
                    let first = cfg.intervals.as_ref().unwrap()[0].clone();
                    cfg.intervals.as_mut().unwrap().push(first);
                }
                "oversize" => {
                    cfg.intervals.as_mut().unwrap()[0].as_mut().unwrap().name =
                        Some("x".repeat(81));
                }
                "overlap" => {
                    cfg.intervals.as_mut().unwrap().push(Some(ScheduleInterval {
                        id: Uuid::new_v4(),
                        name: Some("off".into()),
                        enabled: true,
                        days: Some(vec![1]),
                        start: Some("08:00".into()),
                        end: Some("10:00".into()),
                        on: false,
                    }));
                }
                "sunday-overlap" => {
                    let first = cfg.intervals.as_mut().unwrap()[0].as_mut().unwrap();
                    first.days = Some(vec![7]);
                    first.start = Some("22:00".into());
                    first.end = Some("06:00".into());
                    cfg.intervals.as_mut().unwrap().push(Some(ScheduleInterval {
                        id: Uuid::new_v4(),
                        name: Some("off".into()),
                        enabled: true,
                        days: Some(vec![1]),
                        start: Some("05:00".into()),
                        end: Some("07:00".into()),
                        on: false,
                    }));
                }
                _ => unreachable!(),
            }
            let expected = if matches!(case, "overlap" | "sunday-overlap") {
                "conflicting_schedule_intervals"
            } else {
                "invalid_schedule"
            };
            assert_eq!(
                validate_schedule(Some(&cfg), "xiaomi-plug"),
                Err(expected),
                "case={case}"
            );
        }
    }

    #[test]
    fn validator_allows_full_days_overnight_and_same_power_overlap() {
        let mut cfg = sample_config();
        let first = cfg.intervals.as_mut().unwrap()[0].as_mut().unwrap();
        first.start = Some("00:00".into());
        first.end = Some("24:00".into());
        cfg.intervals.as_mut().unwrap().push(Some(ScheduleInterval {
            id: Uuid::new_v4(),
            name: Some("overnight".into()),
            enabled: true,
            days: Some(vec![7]),
            start: Some("22:00".into()),
            end: Some("06:00".into()),
            on: true,
        }));
        assert!(validate_schedule(Some(&cfg), "xiaomi-plug").is_ok());
    }

    #[test]
    fn strict_deserialization_rejects_unknown_and_missing_fields() {
        let mut val = serde_json::to_value(json!({
            "commandId": Uuid::new_v4(),
            "expectedVersion": 0,
            "configuration": {
                "version": 0,
                "deviceId": "xiaomi-plug",
                "enabled": false,
                "timeZone": "Europe/Tallinn",
                "outsidePower": null,
                "intervals": [{
                    "id": Uuid::new_v4(),
                    "name": "Morning",
                    "enabled": true,
                    "days": [1, 2],
                    "start": "06:00",
                    "end": "09:00",
                    "on": true
                }]
            }
        }))
        .unwrap();
        assert!(serde_json::from_value::<ReplaceScheduleRequest>(val.clone()).is_ok());

        let mut with_unknown = val.clone();
        with_unknown["configuration"]["script"] = json!("bad");
        assert!(serde_json::from_value::<ReplaceScheduleRequest>(with_unknown).is_err());

        let mut missing_enabled = val.clone();
        missing_enabled["configuration"]
            .as_object_mut()
            .unwrap()
            .remove("enabled");
        assert!(serde_json::from_value::<ReplaceScheduleRequest>(missing_enabled).is_err());

        val["configuration"]["intervals"][0]
            .as_object_mut()
            .unwrap()
            .remove("on");
        assert!(serde_json::from_value::<ReplaceScheduleRequest>(val).is_err());
    }

    #[test]
    fn canonical_and_same_configuration_ignore_interval_and_day_order() {
        let id_a = Uuid::parse_str("11111111-1111-4111-8111-111111111111").unwrap();
        let id_b = Uuid::parse_str("22222222-2222-4222-8222-222222222222").unwrap();
        let left = ScheduleConfiguration {
            version: 1,
            device_id: Some("plug".into()),
            enabled: true,
            time_zone: Some("Europe/Tallinn".into()),
            outside_power: Some(false),
            intervals: Some(vec![
                Some(ScheduleInterval {
                    id: id_b,
                    name: Some("B".into()),
                    enabled: true,
                    days: Some(vec![5, 3, 1]),
                    start: Some("18:00".into()),
                    end: Some("20:00".into()),
                    on: true,
                }),
                Some(ScheduleInterval {
                    id: id_a,
                    name: Some("A".into()),
                    enabled: true,
                    days: Some(vec![2, 4]),
                    start: Some("06:00".into()),
                    end: Some("08:00".into()),
                    on: true,
                }),
            ]),
        };
        let right = ScheduleConfiguration {
            version: 2,
            device_id: Some("plug".into()),
            enabled: true,
            time_zone: Some("Europe/Tallinn".into()),
            outside_power: Some(false),
            intervals: Some(vec![
                Some(ScheduleInterval {
                    id: id_a,
                    name: Some("A".into()),
                    enabled: true,
                    days: Some(vec![4, 2]),
                    start: Some("06:00".into()),
                    end: Some("08:00".into()),
                    on: true,
                }),
                Some(ScheduleInterval {
                    id: id_b,
                    name: Some("B".into()),
                    enabled: true,
                    days: Some(vec![1, 3, 5]),
                    start: Some("18:00".into()),
                    end: Some("20:00".into()),
                    on: true,
                }),
            ]),
        };
        assert!(!left.same_as(&right, false));
        assert!(left.same_as(&right, true));
    }

    #[test]
    fn invalidate_absent_schedules_retains_tombstones_with_null_connection() {
        let now = Utc::now();
        let cache = vec![
            ScheduleCache {
                device_id: "present".into(),
                connection_id: Some("conn-1".into()),
                snapshot_at: now,
                configuration: sample_config(),
                runtime: ScheduleRuntime {
                    revision: 5,
                    state: Some("active".into()),
                    desired_power: Some(true),
                    actual_power: Some(true),
                    checked_at: Some(now.into()),
                    next_check_at: None,
                    next_boundary: None,
                    manual_active: false,
                    manual_until: None,
                    error: None,
                },
            }
            .to_pg_json(),
            ScheduleCache {
                device_id: "removed".into(),
                connection_id: Some("conn-1".into()),
                snapshot_at: now,
                configuration: sample_config(),
                runtime: ScheduleRuntime {
                    revision: 7,
                    state: Some("active".into()),
                    desired_power: None,
                    actual_power: None,
                    checked_at: None,
                    next_check_at: None,
                    next_boundary: None,
                    manual_active: false,
                    manual_until: None,
                    error: None,
                },
            }
            .to_pg_json(),
        ];
        let raw = serde_json::to_string(&cache).unwrap();
        let devices = vec![json!({"Id": "present"})];
        let updated = invalidate_absent_schedules(&devices, &raw);
        let items = updated.as_array().unwrap();
        assert_eq!(items.len(), 2);
        assert_eq!(items[0]["ConnectionId"], json!("conn-1"));
        assert_eq!(items[1]["DeviceId"], json!("removed"));
        assert!(items[1]["ConnectionId"].is_null());
        assert_eq!(items[1]["Runtime"]["Revision"], json!(7));
    }

    #[tokio::test]
    #[ignore = "requires isolated PostgreSQL with SmartHome schedules schema"]
    async fn end_to_end_schedules_against_real_postgres() {
        use axum::{
            Router,
            body::{Body, to_bytes},
            http::{Method, Request, StatusCode, header},
            routing::get,
        };
        use base64::{Engine as _, engine::general_purpose::URL_SAFE_NO_PAD};
        use crate::os_rng::OsRng;
        use rsa::{
            Pkcs1v15Sign, RsaPrivateKey,
            sha2::{Digest, Sha256},
            traits::PublicKeyParts,
        };
        use tower::ServiceExt;

        let pg_url = std::env::var("PASSI_TEST_SMARTHOME_PG_URL")
            .expect("PASSI_TEST_SMARTHOME_PG_URL is required");
        let parsed = url::Url::parse(&pg_url).unwrap();
        assert_eq!(parsed.host_str(), Some("127.0.0.1"));
        assert_ne!(parsed.port(), Some(5432));
        assert!(
            parsed
                .path()
                .starts_with("/passi_smarthome_schedules_test_")
        );

        let private_key = RsaPrivateKey::new(&mut OsRng, 2048).unwrap();
        let pub_key = private_key.to_public_key();
        let n_b64 = URL_SAFE_NO_PAD.encode(pub_key.n().to_be_bytes_trimmed_vartime());
        let e_b64 = URL_SAFE_NO_PAD.encode(pub_key.e().to_be_bytes_trimmed_vartime());

        let listener = tokio::net::TcpListener::bind("127.0.0.1:0").await.unwrap();
        let addr = listener.local_addr().unwrap();
        let issuer = format!("http://{addr}/openidc");
        let jwks_uri = format!("{issuer}/jwks");
        let issuer_clone = issuer.clone();
        let jwks_router = Router::new()
            .route(
                "/openidc/.well-known/openid-configuration",
                get(move || {
                    let iss = issuer_clone.clone();
                    let jwks = jwks_uri.clone();
                    async move {
                        axum::Json(json!({
                            "issuer": iss,
                            "jwks_uri": jwks,
                            "id_token_signing_alg_values_supported": ["RS256"]
                        }))
                    }
                }),
            )
            .route(
                "/openidc/jwks",
                get(move || {
                    let n = n_b64.clone();
                    let e = e_b64.clone();
                    async move {
                        axum::Json(json!({
                            "keys": [{
                                "kty": "RSA",
                                "kid": "test-kid",
                                "use": "sig",
                                "alg": "RS256",
                                "n": n,
                                "e": e
                            }]
                        }))
                    }
                }),
            );
        let server_task = tokio::spawn(async move {
            axum::serve(listener, jwks_router).await.unwrap();
        });

        let sign_jwt = |sub: &str, thumb: &str| {
            let now = Utc::now().timestamp();
            let header_b64 =
                URL_SAFE_NO_PAD.encode(json!({"alg":"RS256","kid":"test-kid"}).to_string());
            let payload_b64 = URL_SAFE_NO_PAD.encode(
                json!({
                    "iss": issuer,
                    "aud": "PassiSmartHomeTest",
                    "client_id": "PassiSmartHomeTest",
                    "scope": "openid",
                    "sub": sub,
                    "Thumbprint": thumb,
                    "exp": now + 300
                })
                .to_string(),
            );
            let msg = format!("{header_b64}.{payload_b64}");
            let sig = private_key
                .sign(
                    Pkcs1v15Sign::new::<Sha256>(),
                    &Sha256::digest(msg.as_bytes()),
                )
                .unwrap();
            format!("{msg}.{}", URL_SAFE_NO_PAD.encode(sig))
        };

        let owner_guid = Uuid::new_v4();
        let other_guid = Uuid::new_v4();
        let home_id = Uuid::new_v4();
        let agent_token = URL_SAFE_NO_PAD.encode([7u8; 32]);
        assert_eq!(agent_token.len(), 43);
        let token_hash = Sha256::digest(agent_token.as_bytes())
            .iter()
            .map(|b| format!("{b:02X}"))
            .collect::<String>();
        let now = Utc::now();
        let device_id = "xiaomi-plug";

        {
            let (client, conn) = tokio_postgres::connect(&pg_url, tokio_postgres::NoTls)
                .await
                .unwrap();
            tokio::spawn(async move {
                conn.await.unwrap();
            });
            client
                .batch_execute(
                    r#"
                    INSERT INTO "Users" ("Guid","EmailHash") VALUES
                      ('00000000-0000-0000-0000-000000000000', 'empty@test');
                    "#,
                )
                .await
                .ok();
            let row_owner = client
                .query_one(
                    "INSERT INTO \"Users\" (\"Guid\",\"EmailHash\") VALUES ($1,'owner@test') RETURNING \"Id\"",
                    &[&owner_guid],
                )
                .await
                .unwrap();
            let owner_uid: i64 = row_owner.get(0);
            client
                .execute(
                    "INSERT INTO \"Invitations\" (\"UserId\",\"Code\",\"IsConfirmed\") VALUES ($1,'c1',TRUE)",
                    &[&owner_uid],
                )
                .await
                .unwrap();
            client
                .execute(
                    "INSERT INTO \"Certificates\" (\"UserId\",\"Thumbprint\") VALUES ($1,'thumb-owner')",
                    &[&owner_uid],
                )
                .await
                .unwrap();

            let row_other = client
                .query_one(
                    "INSERT INTO \"Users\" (\"Guid\",\"EmailHash\") VALUES ($1,'other@test') RETURNING \"Id\"",
                    &[&other_guid],
                )
                .await
                .unwrap();
            let other_uid: i64 = row_other.get(0);
            client
                .execute(
                    "INSERT INTO \"Invitations\" (\"UserId\",\"Code\",\"IsConfirmed\") VALUES ($1,'c2',TRUE)",
                    &[&other_uid],
                )
                .await
                .unwrap();
            client
                .execute(
                    "INSERT INTO \"Certificates\" (\"UserId\",\"Thumbprint\") VALUES ($1,'thumb-other')",
                    &[&other_uid],
                )
                .await
                .unwrap();

            client
                .execute(
                    "INSERT INTO \"SmartHomeOwners\" (\"Id\",\"OwnerId\") VALUES (1,$1)",
                    &[&owner_guid],
                )
                .await
                .unwrap();
            let future = now + chrono::Duration::days(30);
            client
                .execute(
                    "INSERT INTO \"SmartHomes\" (\"Id\",\"OwnerId\",\"Name\",\"Generation\",\"TokenHash\",\"TokenExpiresAt\",\"SnapshotAt\",\"AwaitingSnapshot\",\"DevicesJson\",\"SchedulesJson\") VALUES ($1,$2,'Test Home',1,$3,$4,$5,FALSE,'[]'::jsonb,'[]'::jsonb)",
                    &[&home_id, &owner_guid, &token_hash, &future, &now],
                )
                .await
                .unwrap();
        }

        let state = crate::http_smarthome::SmartHomeState::test_state(
            &pg_url,
            &issuer,
            "PassiSmartHomeTest",
        )
        .await;
        assert!(state.has_schedules_schema());
        let app = crate::http_smarthome::with_smarthome_arc(Router::new(), state.clone());
        let owner_jwt = sign_jwt("owner@test", "thumb-owner");
        let other_jwt = sign_jwt("other@test", "thumb-other");

        let http_call_with_headers = |method: Method,
                                      path: String,
                                      jwt: Option<&str>,
                                      conn_header: Option<&str>,
                                      body: Option<Value>| {
            let app = app.clone();
            let jwt = jwt.map(str::to_owned);
            let conn_header = conn_header.map(str::to_owned);
            async move {
                let mut builder = Request::builder()
                    .method(method)
                    .uri(path)
                    .header("x-forwarded-proto", "https");
                if let Some(t) = jwt {
                    builder = builder.header(header::AUTHORIZATION, format!("Bearer {t}"));
                }
                if let Some(c) = conn_header {
                    builder = builder.header("x-agent-connection-id", c);
                }
                if body.is_some() {
                    builder = builder.header(header::CONTENT_TYPE, "application/json");
                }
                let req = builder
                    .body(match body {
                        Some(v) => Body::from(v.to_string()),
                        None => Body::empty(),
                    })
                    .unwrap();
                let resp = app.oneshot(req).await.unwrap();
                let status = resp.status();
                let bytes = to_bytes(resp.into_body(), 1_048_576).await.unwrap();
                let json: Value = serde_json::from_slice(&bytes).unwrap_or(Value::Null);
                (status, json)
            }
        };
        let http_call = |method: Method, path: String, jwt: Option<&str>, body: Option<Value>| {
            http_call_with_headers(method, path, jwt, None, body)
        };
        let agent_post = |path: &str, conn: &str, body: Value| {
            http_call_with_headers(
                Method::POST,
                format!("/passiapi/api/smarthome/agent/{path}"),
                Some(&agent_token),
                Some(conn),
                Some(body),
            )
        };

        // SignalR endpoints must be removed (404 even with owner JWT), and agent/connect works over plain HTTP POST
        assert_eq!(
            http_call(
                Method::POST,
                "/passiapi/api/smarthome/agent/hub/negotiate".into(),
                Some(&owner_jwt),
                None,
            )
            .await
            .0,
            StatusCode::NOT_FOUND
        );
        assert_eq!(
            http_call(
                Method::GET,
                "/passiapi/api/smarthome/agent/hub".into(),
                Some(&owner_jwt),
                None,
            )
            .await
            .0,
            StatusCode::NOT_FOUND
        );
        assert_eq!(
            http_call(
                Method::POST,
                "/passiapi/api/smarthome/agent/connect".into(),
                Some("bad-token"),
                None,
            )
            .await
            .0,
            StatusCode::UNAUTHORIZED
        );
        let (st, connected) = http_call(
            Method::POST,
            "/passiapi/api/smarthome/agent/connect".into(),
            Some(&agent_token),
            None,
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        let conn_id = connected["connectionId"].as_str().unwrap().to_owned();
        assert!(!conn_id.is_empty());

        let inv_snapshot = |devs: Vec<Value>, results: Vec<Value>| {
            let ts = date(Utc::now());
            json!({
                "snapshotAt": ts,
                "devices": devs,
                "results": results,
            })
        };
        let plug_dev = |id: &str, power: bool| {
            let ts = date(Utc::now());
            json!({
                "id": id,
                "name": "Emulator plug",
                "model": null,
                "online": true,
                "capabilities": ["power.read", "power.set"],
                "power": power,
                "temperatureCelsius": null,
                "updatedAt": ts,
            })
        };

        // Populate device inventory via POST /agent/exchange
        let (st, ex) = agent_post(
            "exchange",
            &conn_id,
            inv_snapshot(vec![plug_dev(device_id, false)], vec![]),
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        assert_eq!(ex["commands"].as_array().unwrap().len(), 0);

        let interval_id = Uuid::parse_str("fba85d1a-66a4-4919-9823-41682fd5d90e").unwrap();
        let make_cfg = |ver: i64, dev: &str, enabled: bool| {
            json!({
                "version": ver,
                "deviceId": dev,
                "enabled": enabled,
                "timeZone": "Europe/Tallinn",
                "outsidePower": false,
                "intervals": [{
                    "id": interval_id,
                    "name": "Emulator only",
                    "enabled": true,
                    "days": [1, 2, 3, 4, 5],
                    "start": "06:00",
                    "end": "09:00",
                    "on": true
                }]
            })
        };

        // 1. Auth, missing opt-in, bad requests
        let sched_path =
            format!("/passiapi/api/smarthome/homes/{home_id}/devices/{device_id}/schedule");
        let resume_path = format!("{sched_path}/resume");
        let cmd1 = Uuid::new_v4();
        let replace_body = json!({
            "commandId": cmd1,
            "expectedVersion": 0,
            "configuration": make_cfg(0, device_id, true)
        });
        assert_eq!(
            http_call(
                Method::POST,
                sched_path.clone(),
                None,
                Some(replace_body.clone())
            )
            .await
            .0,
            StatusCode::UNAUTHORIZED
        );
        assert_eq!(
            http_call(
                Method::POST,
                sched_path.clone(),
                Some(&other_jwt),
                Some(replace_body.clone())
            )
            .await
            .0,
            StatusCode::FORBIDDEN
        );
        let (st, err) = http_call(
            Method::POST,
            sched_path.clone(),
            Some(&owner_jwt),
            Some(replace_body.clone()),
        )
        .await;
        assert_eq!(st, StatusCode::CONFLICT);
        assert_eq!(err["error"], json!("schedule_not_supported"));

        let mut bad_unknown = replace_body.clone();
        bad_unknown["configuration"]["script"] = json!("nope");
        assert_eq!(
            http_call(
                Method::POST,
                sched_path.clone(),
                Some(&owner_jwt),
                Some(bad_unknown)
            )
            .await
            .0,
            StatusCode::BAD_REQUEST
        );

        // 2. Agent opt-in via ExchangeSchedule + replace + single delivery + confirm + idempotency
        let sched_snap = |ver: i64, rev: i64, manual: bool, enabled: bool, results: Vec<Value>| {
            let ts = date(Utc::now());
            json!({
                "protocolVersion": 1,
                "deviceId": device_id,
                "snapshotAt": ts,
                "configuration": make_cfg(ver, device_id, enabled),
                "runtime": {
                    "revision": rev,
                    "state": if manual { "manual" } else { "disabled" },
                    "actualPower": false,
                    "checkedAt": ts,
                    "manualActive": manual
                },
                "results": results
            })
        };
        let (st, optin) = agent_post(
            "exchange-schedule",
            &conn_id,
            sched_snap(0, 0, false, false, vec![]),
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        assert_eq!(optin["commands"].as_array().unwrap().len(), 0);

        let (st, queued_cmd) = http_call(
            Method::POST,
            sched_path.clone(),
            Some(&owner_jwt),
            Some(replace_body.clone()),
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        assert_eq!(queued_cmd["operation"], json!("schedule.replace"));
        assert_eq!(queued_cmd["expectedVersion"], json!(0));
        assert_eq!(queued_cmd["status"], json!("queued"));

        // Exchange v1 must NOT deliver schedule commands
        let (st, v1_ex) = agent_post(
            "exchange",
            &conn_id,
            inv_snapshot(vec![plug_dev(device_id, false)], vec![]),
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        assert!(v1_ex["commands"].as_array().unwrap().is_empty());

        // ExchangeSchedule delivers it once
        let (st, deliv) = agent_post(
            "exchange-schedule",
            &conn_id,
            sched_snap(0, 0, false, false, vec![]),
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        assert_eq!(deliv["commands"].as_array().unwrap().len(), 1);
        assert_eq!(deliv["commands"][0]["id"], json!(cmd1));

        // Second ExchangeSchedule does not re-deliver
        let (st, deliv2) = agent_post(
            "exchange-schedule",
            &conn_id,
            sched_snap(0, 0, false, false, vec![]),
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        assert!(deliv2["commands"].as_array().unwrap().is_empty());

        // Cross-operation ack via Exchange v1 must fail 409 command_operation_mismatch
        let (st, cross_ack) = agent_post(
            "exchange",
            &conn_id,
            inv_snapshot(
                vec![plug_dev(device_id, false)],
                vec![json!({"commandId": cmd1, "status": "confirmed", "power": false, "observedAt": date(Utc::now())})],
            ),
        )
        .await;
        assert_eq!(st, StatusCode::CONFLICT);
        assert_eq!(cross_ack["error"], json!("command_operation_mismatch"));

        // Reusing schedule commandId for power.set must fail 409
        let power_path =
            format!("/passiapi/api/smarthome/homes/{home_id}/devices/{device_id}/power");
        let (st, err) = http_call(
            Method::POST,
            power_path.clone(),
            Some(&owner_jwt),
            Some(json!({"commandId": cmd1, "on": false})),
        )
        .await;
        assert_eq!(st, StatusCode::CONFLICT);
        assert_eq!(err["error"], json!("command_id_conflict"));

        // Confirm schedule.replace
        let obs = date(Utc::now());
        let (st, _) = agent_post(
            "exchange-schedule",
            &conn_id,
            sched_snap(
                1,
                0,
                false,
                true,
                vec![json!({
                    "commandId": cmd1,
                    "status": "confirmed",
                    "observedAt": obs,
                    "appliedVersion": 1,
                    "runtimeRevision": 0
                })],
            ),
        )
        .await;
        assert_eq!(st, StatusCode::OK);

        let (st, dash) = http_call(
            Method::GET,
            "/passiapi/api/smarthome".into(),
            Some(&owner_jwt),
            None,
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        assert_eq!(
            dash["homes"][0]["schedules"][0]["configuration"]["version"],
            json!(1)
        );
        assert_eq!(
            dash["homes"][0]["schedules"][0]["configuration"]["enabled"],
            json!(true)
        );
        assert_eq!(
            dash["homes"][0]["commands"][0]["status"],
            json!("confirmed")
        );

        // Idempotent retry returns confirmed; modified intent returns 409
        let (st, retry_dto) = http_call(
            Method::POST,
            sched_path.clone(),
            Some(&owner_jwt),
            Some(replace_body.clone()),
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        assert_eq!(retry_dto["status"], json!("confirmed"));

        let mut modified = replace_body.clone();
        modified["configuration"]["enabled"] = json!(false);
        assert_eq!(
            http_call(
                Method::POST,
                sched_path.clone(),
                Some(&owner_jwt),
                Some(modified)
            )
            .await
            .0,
            StatusCode::CONFLICT
        );

        // 3. Resume checks both version & runtimeRevision and preserves newer manual pause on retry
        let (st, _) = agent_post(
            "exchange-schedule",
            &conn_id,
            sched_snap(1, 1, true, true, vec![]),
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        let cmd2 = Uuid::new_v4();
        let resume_body = json!({
            "commandId": cmd2,
            "expectedVersion": 1,
            "expectedRuntimeRevision": 1
        });
        let (st, res_cmd) = http_call(
            Method::POST,
            resume_path.clone(),
            Some(&owner_jwt),
            Some(resume_body.clone()),
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        assert_eq!(res_cmd["operation"], json!("schedule.resume"));

        // Single in-flight limit blocks power.set while schedule.resume is queued
        let (st, err) = http_call(
            Method::POST,
            power_path.clone(),
            Some(&owner_jwt),
            Some(json!({"commandId": Uuid::new_v4(), "on": true})),
        )
        .await;
        assert_eq!(st, StatusCode::CONFLICT);
        assert_eq!(err["error"], json!("command_in_progress"));

        // Deliver & confirm resume
        let (st, res_deliv) = agent_post(
            "exchange-schedule",
            &conn_id,
            sched_snap(1, 1, true, true, vec![]),
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        assert_eq!(res_deliv["commands"].as_array().unwrap().len(), 1);
        let (st, _) = agent_post(
            "exchange-schedule",
            &conn_id,
            sched_snap(
                1,
                2,
                false,
                true,
                vec![json!({
                    "commandId": cmd2,
                    "status": "confirmed",
                    "observedAt": date(Utc::now()),
                    "appliedVersion": 1,
                    "runtimeRevision": 2
                })],
            ),
        )
        .await;
        assert_eq!(st, StatusCode::OK);

        // Newer manual pause (revision 3) must NOT be cleared by retrying cmd2
        let (st, _) = agent_post(
            "exchange-schedule",
            &conn_id,
            sched_snap(1, 3, true, true, vec![]),
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        let (st, retry_res) = http_call(
            Method::POST,
            resume_path.clone(),
            Some(&owner_jwt),
            Some(resume_body),
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        assert_eq!(retry_res["status"], json!("confirmed"));
        let (_, dash2) = http_call(
            Method::GET,
            "/passiapi/api/smarthome".into(),
            Some(&owner_jwt),
            None,
        )
        .await;
        assert_eq!(
            dash2["homes"][0]["schedules"][0]["runtime"]["manualActive"],
            json!(true)
        );

        // 4. Removal & re-addition preserve version/revision tombstones
        let (st, _) = agent_post("exchange", &conn_id, inv_snapshot(vec![], vec![])).await;
        assert_eq!(st, StatusCode::OK);
        let (_, dash3) = http_call(
            Method::GET,
            "/passiapi/api/smarthome".into(),
            Some(&owner_jwt),
            None,
        )
        .await;
        assert!(
            dash3["homes"][0]["schedules"]
                .as_array()
                .unwrap()
                .is_empty()
        );

        let (st, _) = agent_post(
            "exchange",
            &conn_id,
            inv_snapshot(vec![plug_dev(device_id, false)], vec![]),
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        let (_, dash4) = http_call(
            Method::GET,
            "/passiapi/api/smarthome".into(),
            Some(&owner_jwt),
            None,
        )
        .await;
        assert_eq!(dash4["homes"][0]["schedules"][0]["stale"], json!(true));
        let (st, stale_err) = agent_post(
            "exchange-schedule",
            &conn_id,
            sched_snap(0, 3, true, true, vec![]),
        )
        .await;
        assert_eq!(st, StatusCode::CONFLICT);
        assert_eq!(stale_err["error"], json!("stale_schedule_version"));
        let (st, _) = agent_post(
            "exchange-schedule",
            &conn_id,
            sched_snap(1, 3, true, true, vec![]),
        )
        .await;
        assert_eq!(st, StatusCode::OK);

        // 5. 64-interval max schedule fits HTTP 64 KiB boundary
        let intervals_64: Vec<Value> = (0..64)
            .map(|_| {
                json!({
                    "id": Uuid::new_v4(),
                    "name": "界".repeat(80),
                    "enabled": true,
                    "days": [1, 2, 3, 4, 5, 6, 7],
                    "start": "00:00",
                    "end": "24:00",
                    "on": true
                })
            })
            .collect();
        let cmd64 = Uuid::new_v4();
        let body64 = json!({
            "commandId": cmd64,
            "expectedVersion": 1,
            "configuration": {
                "version": 1,
                "deviceId": device_id,
                "enabled": true,
                "timeZone": "Europe/Tallinn",
                "outsidePower": false,
                "intervals": intervals_64
            }
        });
        let (st, dto64) = http_call(
            Method::POST,
            sched_path.clone(),
            Some(&owner_jwt),
            Some(body64),
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        assert_eq!(
            dto64["configuration"]["intervals"]
                .as_array()
                .unwrap()
                .len(),
            64
        );

        // 6. Replacing connection via POST /agent/connect invalidates old connectionId with 409, then /agent/disconnect takes home offline
        let (st, reconnected) = http_call(
            Method::POST,
            "/passiapi/api/smarthome/agent/connect".into(),
            Some(&agent_token),
            None,
        )
        .await;
        assert_eq!(st, StatusCode::OK);
        let conn_id2 = reconnected["connectionId"].as_str().unwrap().to_owned();
        assert_ne!(conn_id2, conn_id);
        let (st, replaced_err) = agent_post(
            "exchange",
            &conn_id,
            inv_snapshot(vec![plug_dev(device_id, false)], vec![]),
        )
        .await;
        assert_eq!(st, StatusCode::CONFLICT);
        assert_eq!(replaced_err["error"], json!("connection_replaced"));
        let (st, _) = http_call_with_headers(
            Method::POST,
            "/passiapi/api/smarthome/agent/disconnect".into(),
            Some(&agent_token),
            Some(&conn_id2),
            None,
        )
        .await;
        assert_eq!(st, StatusCode::NO_CONTENT);
        let (st, offline_err) = http_call(
            Method::POST,
            sched_path,
            Some(&owner_jwt),
            Some(json!({
                "commandId": Uuid::new_v4(),
                "expectedVersion": 1,
                "configuration": make_cfg(1, device_id, true)
            })),
        )
        .await;
        assert_eq!(st, StatusCode::CONFLICT);
        assert_eq!(offline_err["error"], json!("schedule_offline_or_stale"));

        server_task.abort();
    }
}
