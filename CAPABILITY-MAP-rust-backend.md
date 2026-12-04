# Rust backend migration

Scope: replace application backend code, preserving Android, iOS and Vue clients,
HTTP contracts, PostgreSQL records and Redis storage. Existing services remain the
deployment default until replacements pass compatibility and integration gates.

| Module | Responsibility | Depends on |
| --- | --- | --- |
| backend-contracts | Shared fixtures and .NET characterization tests | — |
| compatibility-core | Redis encoding, OAuth primitives, certificate signatures | backend-contracts |
| public-api | Status, server time and discovery | backend-contracts |
| persistence | Existing PostgreSQL schema, Redis atomic consumption and TTLs | compatibility-core |
| device-api | Enrollment, devices, approval, cancellation, unlink and administration | persistence |
| identity-provider | Client registration, authorization, tokens, userinfo, logout and JWKS | device-api |
| web-backend | Session/BFF routes, OAuth apps, news, feeds and MCP | identity-provider |
| smart-home | Cloud state, commands and SignalR agent transport | persistence |
| mail-backend | Mail APIs, sending, import/sync and receiving | persistence |
| delivery | Container/CI parity, observability and staged traffic switch | all runtime modules |

Order: contracts → compatibility-core + public-api → persistence → device-api →
identity-provider → web-backend; smart-home and mail follow their own contract captures.
Inventory includes current uncommitted backend features; migration must not discard them.

Initial specification: [SPEC-rust-foundation.md](SPEC-rust-foundation.md).
Persistence increment: [SPEC-rust-persistence.md](SPEC-rust-persistence.md).
Session repository increment: [SPEC-rust-sessions.md](SPEC-rust-sessions.md).
Shared HTTP and session action increments: [SPEC-rust-session-http.md](SPEC-rust-session-http.md).
Progress and remaining acceptance gates: [tasks/rust-backend.md](tasks/rust-backend.md).
