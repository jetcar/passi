# Spec: Rust backend foundation

## Objective

Start the backend-only migration with executable cross-language contracts, then
implement the first Rust slices against the captured .NET behavior. Do not equate
a passing foundation suite with a complete authentication server.

## Stack and structure

- Existing .NET 10/NUnit suites are the reference implementation.
- `backend-contracts/`: versioned, synthetic JSON vectors shared by both languages.
- `BackendContractTests/`: isolated ASP.NET TestServer characterization of public controllers.
- `backend-rust/`: Rust 2024 crate, Axum/Tokio HTTP runtime, Serde JSON, RustCrypto SHA-256.
- `OpenIDCTests/*Compatibility*`: current model/serializer and OAuth primitive parity.
- `tasks/rust-backend.md`: ordered migration checklist; existing iOS plans are retained.

## Initial success criteria

1. Fixtures pass against real .NET serialization/helpers before Rust implementation.
2. Rust reads existing double-encoded Redis authorization/refresh-token payloads;
   writes retain the outer JSON string layer and existing .NET type key prefixes.
3. OAuth PKCE and client-secret hashing match positive and negative .NET vectors,
   with constant-time comparisons. Endpoint policy still belongs to the identity provider.
4. Status/time HTTP behavior matches captured controller contracts, including
   methods, casing, trailing slash, number format and correlation middleware.
5. Unknown/unported routes fail closed. No forwarding to production or fake success.
6. Tests and lint pass; current .NET baseline stays green. Independent review precedes completion.
7. Real, isolated Redis tests prove .NET→Rust and Rust→.NET reads, expiry and
   single-winner concurrent consumption. Malformed records fail closed.

## Commands

```powershell
rtk dotnet test OpenIDCTests/OpenIDCTests.csproj
rtk dotnet test BackendContractTests/BackendContractTests.csproj
rtk cargo test --manifest-path backend-rust/Cargo.toml --locked
rtk cargo clippy --manifest-path backend-rust/Cargo.toml --locked --all-targets -- -D warnings
rtk cargo fmt --manifest-path backend-rust/Cargo.toml -- --check
rtk cargo run --manifest-path backend-rust/Cargo.toml --locked
./scripts/test-rust-backend.ps1 -RedisInterop
```

## Style and tests

Small modules with explicit error returns, e.g.
`pub fn decode<T: DeserializeOwned>(raw: &str) -> serde_json::Result<T>`.
No custom cryptographic algorithms. Synthetic identifiers/certificates only.
Tests consume one shared fixture file; Rust must not generate its own expected values.
HTTP tests use a local/in-memory server, not passi.cloud. Later persistence tests
must use isolated stores, verify expiry and concurrent single-use consumption,
and test both .NET→Rust and Rust→.NET reads.

## Boundaries

- Preserve existing user edits and data; add the Rust project alongside .NET.
- Keep current deployment configuration unchanged during foundation work.
- Do not delete files, migrate live databases or operate real devices for tests.
- Do not copy a discovered authentication vulnerability into the new server just
  to achieve parity: record the discrepancy and resolve policy before cutover.
- A production switch requires full flow/integration/security gates, not just these tests.
