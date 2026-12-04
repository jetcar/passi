# Spec: Rust PostgreSQL persistence increment

## Scope

Capture the existing Users, Devices, UserDevices, Certificates and Sessions
schema before adding Rust storage. Preserve quoted names, generated identities,
UUIDs, nullable status, timestamp precision, foreign keys and uniqueness rules.
Current .NET migrations remain the schema authority. Rust must not create or
alter production tables.

This increment supplies storage primitives for later enrollment and session
services. It does not expose registration or session approval over HTTP and does
not implement certificate validation, authorization policy or Redis/SQL workflow
coordination.

## Acceptance criteria

1. A checked-in schema fixture matches the EF relational model and a fresh local
   PostgreSQL database created through the actual migration chain.
2. .NET writes synthetic account, device, link, certificate and session records;
   Rust reads their values including nullable fields and microsecond timestamps.
3. Rust inserts equivalent records and updates device/session fields; .NET reads
   them through the current models and verifies ownership and audit fields.
4. Account creation is transactional. Device reuse takes the existing transaction
   advisory lock on device identifier. Failure rolls back the entire operation.
5. Updates preserve creation timestamps and assign modification time and actor.
   Parameterized queries preserve identifier/data separation.
6. Cross-account session access is rejected by owner-scoped storage queries.
   Storage methods are internal primitives, not an authentication boundary.
7. Tests run only on a dedicated random loopback PostgreSQL port, with a unique
   database and synthetic identifiers. Test containers are stopped and retained.
8. Existing foundation/Redis tests, formatting and Clippy remain green.

## Verification

`./scripts/test-rust-backend.ps1 -RedisInterop -PostgresInterop` runs both stores.
The default test run uses no external database. PostgreSQL integration tests are
explicitly opt-in. The script creates the database container and runs .NET
migrations/schema checks, .NET seed, Rust interop, then .NET verification.

No deployment, live migrations, device actions or data removal are authorized by
this test increment.
