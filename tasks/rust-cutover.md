# Rust backend production cutover plan

Status: **PassiAPI, OIDC (including dynamic registration), WebApp, WebApp login/BFFs, SmartHome API and MCP applied 2026-12-08/09.** Mail is explicitly excluded from this migration at the user's request and remains .NET/Node. The bounded controller migration is complete at **101/101** operations with paired .NET/Rust HTTP evidence. Staging was skipped at the user's request; the temporary staging VM was deleted. Only static UI (SPA bundles), Mail and the .NET rollback containers remain on the old stack.

Cutover preparation artifacts (prepared, not applied):

- `docs/rust-cutover-runbook.md` - ordered cutover, validation, and rollback.
- `configs/haproxy/rust-cutover.example.cfg` - exact backend/ACL diff.
- `docker-compose.rust-cutover.example.yml` - opt-in Rust service instances.
- `scripts/check-rust-cutover-readiness.ps1` - local env/image/artifact checker.
- `cargo build --release` passes locally; the pinned image build remains the CI
  packaging gate.

Phase 0 progress (2026-12-07): `backend-rust/Dockerfile`, a pinned Rust
toolchain, a `jetcar/passi-rust` CI image entry, a report-only Trivy scan, a
PassiAPI-only compose overlay, an environment template, and a loopback-only
HAProxy canary are in place. The image builds locally and serves
`/passiapi/api/status`; Admin and Mail HTTP have validated production
configuration paths; OIDC token exchange, metadata publication, logout, check,
and login now have production paths with real smoke coverage.
`PASSI_PRODUCTION=1` makes any `PASSI_CONTRACT_*` variable fatal. Mail UI/auth
remains on .NET; both outbound send and inbound SMTP now have production Rust
transports. The cookie/Data Protection runtime, database pooling, observability,
and the production route switch remain open.

## Principle

Cut over by API prefix, not by replacing a whole .NET service at once. Keep the
existing .NET containers available for rollback, static UI, and (for Mail)
inbound SMTP until equivalent Rust pieces exist. The Rust image should carry one
binary; run separate service instances per bounded domain so a bad domain can be
rolled back independently.

The current evidence is contract-host evidence. It is not, by itself, a
production-readiness claim.

## Current verified state

- 101/101 bounded controller operations credited in
  `.codex-remote-attachments/backend-operation-current-101.csv`.
- 45 final pairs / 90 TRX reports in
  `.codex-remote-attachments/backend-operation-current-evidence.csv`; all
  retained rows pass with identical target test names.
- Final Mail pairs:
  - Send `mailler-send-parity-a66b674e89f34298b391ea5813ce3a02`
  - Import control `mailler-importcontrol-parity-0b9c2c83c277454ab2fc2e855aacd435`
  - Import success `mailler-importsuccess-parity-3b34a4aab7b44f2c8b07828147a19640`
- `cargo build`, `cargo fmt --check`, and
  `cargo clippy --all-targets -- -D warnings` pass.
- Admin production config passes eight focused tests and a real PostgreSQL
  smoke: external URL accepted, synthetic identity/run/query/fragment rejected,
  UTF-8 BOM accepted, `/passiapi/api/status` 200, anonymous
  `/passiapi/api/Admin/GetUsers` 401, no contract environment.
- Mail HTTP production config passes four focused tests and a real PostgreSQL
  smoke: `PASSI_MAILLER_POSTGRES_URL` + `PASSI_MAILLER_CONFIG`, no contract
  variables, `/health` 200, anonymous `/api/accounts` 401. Outbound send now
  uses the optional `smtp` block (STARTTLS/implicit TLS + auth); `send` returns
  503 only when the block is absent.
- Mail send production transport passes validator tests and a real STARTTLS
  smoke with AUTH PLAIN, a private CA, and message capture: authentication,
  MAIL FROM/RCPT TO/DATA, subject/body delivery, and a wrong-password rejection
  with no message accepted.
- Mail inbound SMTP production listener passes a real PostgreSQL/TLS smoke:
  plain, STARTTLS, and implicit TLS delivery on configurable ports store MIME
  text/HTML bodies in `INBOX` as unread; an unknown recipient is accepted but
  creates no row; port 465 without TLS material is rejected at startup. With
  `authPorts` configured, valid AUTH PLAIN after STARTTLS delivers, missing auth
  returns `530`, and a wrong password returns `535` without writing a row.
- Data Protection runtime refresh passes a real PostgreSQL smoke: Mail and News
  rings reload from the database on `PASSI_DATAPROTECTION_REFRESH_SECONDS`
  (default 60s). A cookie signed by a key added after startup is rejected until
  the refresh, then accepted; chunked cookies are reassembled; a revocation row
  makes the same cookie `401` after the next refresh, and encryption fails until
  a new default key exists.
- Database pooling passes a real PostgreSQL smoke: Mail and SmartHome use a
  bounded pool (`PASSI_DB_POOL_SIZE`, default 10, range 1-64); four concurrent
  acquisitions used four distinct backends. The existing Mail inbound and
  SmartHome production smokes still pass with the pool.
- Structured observability passes a real smoke: `/health` returns `200`,
  `/metrics` serves Prometheus text with request/error/in-flight/latency
  counters, and stderr emits one JSON line per request plus startup events with
  method, path, status, latency, and correlation ID.
- Post-change regression passes after all production work: default contract
  suite (OpenIDC 119, HTTP109, OIDC176, metadata27, login52, backend10, cargo
  tests/clippy/fmt), `-SessionInterop` (844 shared API, 231 OIDC and live
  Redis/PostgreSQL/session workflows), Mail Read/Auth/Send/Mutations/Messages/
  ImportSuccess/ImportControl pairs, News84, SmartHome30, OIDC logout297, and
  OIDC check97. The Mail parity runner's readiness wait was corrected to use a
  real `psql` probe instead of `pg_isready`.
- OIDC token production config passes four focused validator tests and an
  end-to-end smoke: `PASSI_PRODUCTION=1`, issuer/JWKS, Redis, PKCS8 signing key,
  and a real ServiceStack-encoded authorization code produced `200` with
  access/id/refresh tokens.
- OIDC production metadata passes a unit test and a smoke: discovery `200` with
  the exact issuer, JWKS `200` with the selected `kid`. Check/login production
  paths are described below.
- OIDC logout production config passes four validator unit tests and a real
  PostgreSQL/Redis smoke: `PASSI_PRODUCTION=1`, no contract variables, GET
  `/openidc/connect/logout` `200` with a signed antiforgery cookie/token,
  anonymous POST `400`, anonymous userinfo `401`, local and registered
  post-logout redirects `302`, unregistered redirect falls back to `/`.
  Startup rejects contract mixing, partial config, and synthetic databases.
- OIDC check production config passes validators and a real PostgreSQL/Redis
  smoke with a controlled backend: `PASSI_OIDC_CHECK_BACKEND_URL` base path is
  preserved (`/passiapi/api/auth/check?sessionId=...`), a cached client returns
  `{"continue":true}` `200`, unknown clients/invalid redirects return `400`,
  and anonymous userinfo returns `401`.
- OIDC login production config passes validators and a real controlled-backend
  smoke: the configured base path is preserved
  (`/passiapi/api/auth/start`), the start JSON carries username/client/return
  URL/check values/nonce, success returns the session and device list, and a
  backend error is relayed as `400`.
- News production config passes validators and a real PostgreSQL smoke:
  `PASSI_NEWS_CONFIG` with a real database and public URL starts the Rust
  service with no contract variables. Public list/detail/RSS and `/api/Status`
  return `200`; draft detail returns `404`; admin read returns `401`; an
  anonymous admin write is denied and creates no row. Admin cookie auth uses
  database-backed Data Protection keys when `context` is configured.
- SmartHome production config passes validators and a real PostgreSQL/TLS
  smoke: `PASSI_SMARTHOME_CONFIG` with a real database, HTTPS issuer, production
  audience, DER certificate/PKCS#8 key, and explicit TLS listen address starts
  the service with no contract variables. `/passiapi/api/status` returns `200`;
  anonymous SmartHome access/dashboard over the Rust TLS listener return `401`;
  a query-string access token is rejected with `400`.
- MCP production config passes validators and a real PostgreSQL smoke with a
  controlled issuer: `PASSI_MCP_CONFIG` with a real database, origin, matching
  issuer, and client ID starts the service with no contract variables.
  `/.well-known/oauth-authorization-server` and
  `/mcp/.well-known/openid-configuration` return `200`; `/mcp` GET/POST without
  a Bearer token return `401`.
- MCP production cutover applied 2026-12-09: Rust serves `/mcp`, the
  `/.well-known/oauth-protected-resource` prefix and the path-suffixed
  authorization-server discovery prefixes on `webapp-rust` (digest
  `1d91f686...`). Seven tools (`list_posts`, `get_post`, `create_post`,
  `update_post`, `publish_post`, `unpublish_post`, `delete_post`) use the real
  `WebApp` database; `clientIds` is a multi-audience list; `resource_metadata`
  metadata and the `WWW-Authenticate` challenge match .NET byte-for-byte on the
  same origin. Public canary over HTTPS: `initialize` `200`,
  `notifications/initialized` `202`, `tools/list` 7 tools, create/update/
  publish/unpublish/delete round trip with zero leftover rows, unauthenticated
  `401` with the metadata challenge, wrong audience `401`, non-admin `403`.
  Contract parity: MCP read 27/27, MCP write 5/5, discovery 22/22. .NET
  rollback rehearsed by removing the HAProxy `is_mcp` line (`server: Kestrel`
  `401`) and restored.
- Local OIDC cutover rehearsal passes 21 assertions through HAProxy TLS with
  real PostgreSQL/Redis and a Rust production binary: discovery/JWKS, code
  exchange, access/id claims, userinfo, refresh rotation with old-key removal
  and 30-day TTL, PostgreSQL client fallback, check/login through the controlled
  backend, logout local/registered redirects, and a backend-down `503` proving
  the route rollback boundary. Evidence:
  `.codex-remote-attachments/oidc-cutover-20261207/cutover-*.log`. This used a
  seeded ServiceStack authorization code and a controlled PassiAPI backend, not
  a real device certificate/check flow.
- `PASSI_PRODUCTION=1` is explicit (`1`/`true`), rejects invalid values, and
  fails startup when any case-insensitive `PASSI_CONTRACT_*` variable exists.
  Smoke: a fake contract variable exited 1; without it, `/passiapi/api/status`
  returned 200.
- Canonical PowerShell 7 coverage-baseline verification for the final three
  pairs is still deferred; the retained HTTP TRX pairs are the credit basis.

## Blocking gaps before any production route moves

| Gap | Why it blocks cutover | Required action |
| --- | --- | --- |
| Production configuration mode | Admin, Mail HTTP, all OIDC paths, News, SmartHome, and MCP have explicit, smoke-tested production paths. | Keep completed production paths isolated from contract mode and route them domain by domain. |
| No production deployment wiring | The Rust image, pinned toolchain, CI image job, local smoke, PassiAPI compose overlay, loopback canary, report-only Trivy scan, and production PassiAPI/OIDC/WebApp/SmartHome/MCP route switches exist. Mail production route wiring remains. | Keep the per-domain rollback lines available; validate each remaining domain before switching it. |
| Service composition | Rust is one binary but production has four .NET backends (`passiwebapi`, `openidc`, `webapp`, `mailler-backend`) with different ports and TLS expectations. | Add one compose service per cutover domain (same image, different env/port), or one API gateway service with per-domain route isolation. |
| Mail UI/auth | Rust now has outbound send and inbound SMTP listeners, but the Mail web UI and legacy `/auth` routes remain on `.NET mailler-backend`. | Keep .NET for UI/auth until those surfaces are migrated; SMTP can be routed to Rust independently. |
| Static UI | Rust now serves the OpenIDC Vue login page/assets from `PASSI_OIDC_WWWROOT`; WebApp and Mailler bundles remain on .NET/Node. | Keep .NET/Node containers for the remaining UI; route OpenIDC login/assets to Rust. |
| Cookie/Data Protection runtime behavior | Admin reloads on unknown keys; Mail and News now refresh their database keyring in the background, reassemble chunked cookies, and reject revoked keys. Real cross-issued `.NET <-> Rust` cookies and renewal under a live WebApp still need the staging gate. | Validate real .NET-issued cookies against Rust and vice versa; exercise sliding renewal before WebApp/OIDC/Admin traffic moves. |
| Configured production OIDC | Production token/metadata/logout/check/login/dynamic-registration paths pass on Rust. Browser login UI was not exercised end-to-end. | Run a real browser/mobile login and refresh before retiring .NET OIDC. |
| Mail progress/import semantics | Import sessions and SSE progress are in-memory; `broadcast` has no replay for a progress reader opened after a job starts, and cancellation can lose partial counts. | Decide whether progress must replay from job start, persist sessions across restarts, and return precise partial counts. Test before Mail cutover. |
| Database concurrency | Mail and SmartHome now use a bounded connection pool; Admin/News use direct multiplexed clients. A production load test and pool-size tuning under real traffic are still missing. | Load-test Mail/SmartHome and tune `PASSI_DB_POOL_SIZE`; add pooling where tail latency requires it. |
| Observability | Rust now emits JSON request/startup logs with correlation IDs, serves `/health` and Prometheus `/metrics`; alerting rules, log shipping, and HAProxy health-check wiring remain. | Connect the JSON log stream and metrics to the production pipeline; add HAProxy health checks/alerts. |

## Target topology

Keep existing .NET containers running during the transition:

- `webapp` - UI/static assets and any not-yet-migrated WebApp routes.
- `openidc` - legacy fallback for any not-yet-migrated OIDC routes. The product
  UI is Vue; the only wired Razor page is the logout confirmation, which Rust
  already serves itself.
- `mailler-backend` - Mail UI, `/auth`, and inbound SMTP.
- `passiwebapi` - PassiAPI fallback until the Rust PassiAPI canary is accepted.

The opt-in PassiAPI staging overlay is `docker-compose.rust.yml`; it starts
`passi-rust` only with the `rust-passiapi` profile and reads
`../passi_config/rust.env`. It is not part of the default production compose
invocation and does not change HAProxy routing.

Add Rust API services (one image, separate env/ports):

- `passi-rust-api` on `:5088` for `/passiapi`.
- `openidc-rust-api` on `:5089` for `/openidc` API/discovery paths.
- `webapp-rust-api` on `:5090` for `/api` WebApp/Admin/News/SmartHome/MCP paths.
- `mailler-rust-api` on `:5091` for `/api/messages` and related Mail API paths.

HAProxy routes only the selected API prefixes to Rust. UI paths, static assets,
and Mail SMTP stay on the existing backends. Every new server entry should have
a health check against a known read-only status endpoint.

## Phase 0 - production enablement

1. Introduce explicit production configuration and secrets loading for every
   currently contract-gated state. Production must never accept
   `PASSI_CONTRACT_*`, synthetic database names, or fixture credentials. Admin,
   Mail HTTP, all OIDC, News, SmartHome, and MCP production paths are done and
   routed; `PASSI_PRODUCTION=1` globally rejects contract variables. Mail
   send/inbound SMTP, the Data Protection runtime, pooling, and observability
   remain open.
2. Add `backend-rust/Dockerfile`, image build/push, and a staging compose
   definition. Pin the Rust toolchain and retain third-party notices.
   Dockerfile, toolchain pin, CI image entry, local image smoke, the PassiAPI
   compose overlay, and the loopback-only HAProxy canary are done; the
   production route switch is still open.
3. Add structured startup validation: fail fast on missing DB/Redis/OIDC/Mail
   settings; never partially enable a domain.
4. Add health endpoints or select an existing read-only endpoint per instance.
5. Add a loopback-only staging HAProxy canary with the Rust backend. Production
   routing stays on .NET until the canary passes.

Exit gate: Rust starts on staging with no contract variables, connects to a
staging copy of PostgreSQL/Redis, serves health, and can be rolled back by
changing one HAProxy line.

### Admin production configuration

Admin is enabled by mounting a JSON file and setting `PASSI_ADMIN_CONFIG` to its
path. The file must not contain `run`; `PASSI_CONTRACT_ADMIN_CONFIG` and
`PASSI_ADMIN_CONFIG` are mutually exclusive.

```json
{
  "postgresUrl": "postgresql://passi:CHANGE_ME@database:5432/passi",
  "keySource": "database",
  "applicationName": "PassiApp",
  "scheme": "Cookies",
  "cookieName": ".AspNetCore.Cookies"
}
```

The production validator accepts an external PostgreSQL host, but still
requires the PassiApp identity fields, a database key source, no query/fragment
in the URL, and a non-empty database/user/password. It rejects `passi_contract`
and `passi_admin_contract_*` synthetic identities. A real PostgreSQL instance
with a database-backed `DataProtectionKeys` row started the binary without any
contract variables; `/passiapi/api/status` returned 200 and anonymous
`/passiapi/api/Admin/GetUsers` returned 401. See
`configs/variables/admin-config.example.json`.

### Mail HTTP production configuration

Mail HTTP is enabled by setting `PASSI_MAILLER_POSTGRES_URL` and mounting a JSON
file referenced by `PASSI_MAILLER_CONFIG`. The file must not contain `run`;
contract and production Mail variables are mutually exclusive.

```json
{
  "applicationName": "Mailler.Api",
  "basePath": "",
  "cookieName": ".AspNetCore.Cookies",
  "smtp": {
    "host": "smtp.example.com",
    "port": 587,
    "security": "starttls",
    "username": "smtp-user",
    "password": "CHANGE_ME",
    "helo": "passi.cloud",
    "tlsCaDerPath": "/run/passi/smtp-ca.der"
  }
}
```

Production rejects `passi_contract` and `passi_mailler_contract_*` database
identities, query/fragment URLs, and a BOM-prefixed config is accepted. The
Rust service loads lowercase `data_protection_keys` from the Mail database.

Outbound send is enabled by the optional `smtp` block. `security` is
`starttls`, `tls`, or `none` (loopback-only); `tlsCaDerPath` is optional for a
private CA. Without the block, `POST /api/messages/send` returns 503. Inbound
SMTP ports and Mail UI remain on `mailler-backend`.

A real PostgreSQL smoke with no contract variables returned `/health` 200 and
anonymous `/api/accounts` 401. A STARTTLS/AUTH PLAIN smoke with a private CA
captured the authenticated message and rejected a wrong password before
`MAIL FROM`. See `configs/variables/mailler-config.example.json`.

### Mail inbound SMTP production configuration

Inbound SMTP is enabled by the optional `smtpReceive` block:

- `ports` (default `[25,587,465]`)
- `hostname` (default `mailler`)
- optional absolute DER certificate/PKCS#8 key for STARTTLS and implicit TLS;
  port 465 requires them
- optional `authPorts`, `username`, `password`, `requireStartTls` (default
  true). Submission ports require AUTH PLAIN/LOGIN after STARTTLS; port 25 can
  remain open.

Ports 25/587 accept plaintext and, when TLS material is present, advertise
STARTTLS; port 465 performs implicit TLS. Authentication on non-465 ports
requires TLS material; AUTH before STARTTLS is rejected with `538`, and mail
before AUTH is rejected with `530`. A Rust production run stores MIME
text/html bodies per local recipient in `INBOX` as unread; unknown recipients
are accepted but not stored. The 25 MiB message cap and line cap are enforced.

A real PostgreSQL/TLS smoke passed plain, STARTTLS, and implicit-TLS delivery on
configured ports, stored `INBOX`/unread rows with text+HTML, kept unknown
recipients out of the database, and rejected port 465 without TLS material.

### Data Protection runtime refresh

Admin keeps its per-request unknown-key reload. Mail and News load a bounded
keyring at startup and reload it from their database every
`PASSI_DATAPROTECTION_REFRESH_SECONDS` (default 60, range 1-3600). A failed or
empty reload keeps the last complete ring. Cookies decrypt with any matching
key, including expired keys; revoked keys are rejected immediately. If the
newest default key is revoked/expired, the runtime ring still decrypts but
encryption fails until .NET generates a replacement (no silent fallback).

A real PostgreSQL smoke passed: a cookie signed by a key added after startup
was rejected before refresh and accepted after; chunked cookies were
reassembled; a revocation record made the same cookie `401` after refresh.

### Database pooling

Mail and SmartHome replace their single `Mutex<Client>` with a bounded
`DbPool`: `PASSI_DB_POOL_SIZE` (default 10, range 1-64), one real PostgreSQL
connection per slot, an exclusive guard returned on drop. Admin and News keep
their direct multiplexed clients. Startup queries use a checked-out guard, and
existing transaction call sites work through the guard's mutable deref.

A real PostgreSQL smoke acquired four guards concurrently and observed four
distinct backend PIDs. The Mail inbound and SmartHome production smokes were
rerun unchanged and still pass.

### Structured observability

The final router is wrapped with a request middleware that emits one JSON line
per request to stderr: timestamp, level, event, method, path, status, latency,
and correlation ID (never the query string). Startup emits JSON events for the
listen addresses. `/health` returns `{"status":"ok"}`; `/metrics` serves
Prometheus text with `passi_http_requests_total`,
`passi_http_errors_total`, `passi_http_in_flight`, and
`passi_http_latency_ms_total`.

A real smoke passed: `/health` `200`, `/metrics` text with counted requests,
and parseable JSON startup/request lines containing a correlation ID. Alerting,
log shipping, and HAProxy health-check wiring remain deployment work.

### OIDC token production configuration

OIDC token exchange uses the existing issuer/JWKS state plus:

- `PASSI_OIDC_ISSUER` (HTTPS, or loopback HTTP for staging)
- `PASSI_OIDC_JWKS_PATH`
- `PASSI_OIDC_TOKEN_REDIS_URL`
- `PASSI_OIDC_TOKEN_SIGNING_KEY_PATH` (absolute PKCS#8 PEM)
- `PASSI_OIDC_TOKEN_KEY_ID`
- optional `PASSI_OIDC_POSTGRES_URL` for `RegisteredClients`
- `PASSI_OIDC_METADATA_KEY_ID` to publish discovery/JWKS

Production rejects non-HTTPS issuers (except loopback HTTP), unsupported Redis
URLs, synthetic databases, relative/mismatched signing keys, and missing JWKS
trust. It consumes the existing ServiceStack-encoded Redis authorization codes
and refresh tokens, so only `/openidc/connect/token` needs an HAProxy route
switch.

Metadata publication uses the same issuer/JWKS trust and one explicit
`PASSI_OIDC_METADATA_KEY_ID`. Login remains on .NET. A production-mode
smoke used a real Redis authorization code and returned 200 with access, ID,
and refresh tokens; discovery returned 200 with the configured issuer and JWKS
returned 200 with the selected key. `PASSI_OIDC_POSTGRES_URL` client lookup is
implemented; the logout smoke below exercises the PostgreSQL fallback.

### OIDC logout production configuration

Logout is enabled in production by:

- `PASSI_OIDC_ISSUER` (HTTPS, or loopback HTTP for staging)
- `PASSI_OIDC_LOGOUT_REDIS_URL` (the OIDC client cache; `redis`/`rediss`, db 0)
- `PASSI_OIDC_LOGOUT_SECRET_PATH` (absolute file with exactly 64 hex characters)
- optional `PASSI_OIDC_POSTGRES_URL` for `RegisteredClients` fallback

The issuer must be HTTPS or loopback HTTP with path `/openidc`. Production
rejects synthetic `passi_contract` identities, query/fragment URLs, relative or
malformed secrets, and any mix of `PASSI_CONTRACT_LOGOUT_*` and production
variables. `PASSI_PRODUCTION=1` additionally rejects all `PASSI_CONTRACT_*`
variables globally. The confirmation token is HMAC-signed with the file-backed
secret, so it survives restarts and works across replicas; it is not yet
ASP.NET Data Protection/antiforgery interoperable (tracked by the cookie/Data
Protection runtime phase).

A real PostgreSQL/Redis smoke with no contract variables passed: GET
`/openidc/connect/logout` `200` with `Passi.Logout.Antiforgery` and a hidden
token, anonymous POST `400`, anonymous `/openidc/connect/userinfo` `401` with a
Bearer challenge, local `/dashboard` and registered
`https://client.example/cb` redirects `302`, and an unregistered external
redirect falling back to `/`. Startup rejected contract mixing, partial config,
and a synthetic database.

### OIDC check production configuration

Check is enabled in production by:

- `PASSI_OIDC_ISSUER` (HTTPS, or loopback HTTP for staging)
- `PASSI_OIDC_CHECK_REDIS_URL` (authorization-code store and client cache)
- `PASSI_OIDC_CHECK_BACKEND_URL` (PassiAPI base URL, e.g.
  `http://passiwebapi:5004/passiapi`)
- `PASSI_OIDC_CHECK_REQUEST_PATH` (default `/api/auth/check`)
- optional `PASSI_OIDC_POSTGRES_URL` for `RegisteredClients` fallback

Production uses a no-proxy, no-redirect HTTP client with a 30-second deadline
and a 1 MiB response cap. The configured base path is preserved for the check,
certificate, and session requests (`/passiapi/api/...`). Synthetic
`passi_contract` identities, credentials/query/fragment in URLs, non-rooted
request paths, and contract/production mixing are rejected.

A real PostgreSQL/Redis smoke with a controlled backend and no contract
variables passed: a cached public client returned `{"continue":true}` `200`
after the backend received `/passiapi/api/auth/check?sessionId=s`, unknown
clients and invalid redirects returned `400`, and anonymous userinfo returned
`401`. Startup rejected production+contract, a missing backend, and a synthetic
database.

### OIDC login production configuration

Login is enabled in production by:

- `PASSI_OIDC_ISSUER` (HTTPS, or loopback HTTP for staging)
- `PASSI_OIDC_LOGIN_BACKEND_URL` (PassiAPI base URL, e.g.
  `http://passiwebapi:5004/passiapi`)
- `PASSI_OIDC_LOGIN_REQUEST_PATH` (default `/api/auth/start`)

`PASSI_PRODUCTION=1` selects the production transport; without it the original
loopback contract transport is retained. Production uses the same no-proxy,
no-redirect HTTP client, preserves the configured base path, and rejects
credentials/query/fragment URLs and non-rooted request paths.

A real controlled-backend smoke with no contract variables passed: the backend
received `POST /passiapi/api/auth/start` with the exact username/client/return
URL/check values/nonce, the response exposed the returned session, color,
number, nonce, and device list, a generated 10-digit nonce was used when the
request omitted one, and a backend error was relayed as `400`.

### News production configuration

News is enabled in production by mounting a JSON file and setting
`PASSI_NEWS_CONFIG`; `PASSI_CONTRACT_NEWS_CONFIG` is mutually exclusive and
forbidden under `PASSI_PRODUCTION=1`. The file carries a real `postgresUrl`, a
real `publicUrlBase`, an optional `identityUrlBase`, and an optional `context`
block using the WebApp cookie/Data Protection identity. See
`configs/variables/news-config.example.json`.

Production rejects synthetic `passi_contract`/`passi_news_contract_*` database
identities, `.example.test` public hosts, credentials/query/fragment URLs, and
BFF sections (those need their own production phases). Web login/logout stay on
the .NET WebApp; the Rust service owns `/api/news`, `/news/rss.xml`, and
`/api/Status`. With `context` configured, admin authentication uses the real
`DataProtectionKeys` table and WebApp cookie/antiforgery purposes; without it,
admin routes are denied.

A real PostgreSQL smoke with no contract variables passed: list/detail/RSS and
`/api/Status` `200`, draft detail `404`, admin read `401`, anonymous admin write
denied with no row created, and startup rejected production+contract, synthetic
database, synthetic public host, and BFF configuration.

### SmartHome production configuration

SmartHome is enabled in production by mounting a JSON file and setting
`PASSI_SMARTHOME_CONFIG`; the contract variable is mutually exclusive and
forbidden under `PASSI_PRODUCTION=1`. The file carries a real `postgresUrl`, an
HTTPS (or loopback HTTP for staging) `issuerBaseUrl`, a production `audience`,
absolute DER certificate/PKCS#8 key paths, and an explicit `tlsListen`
address. See `configs/variables/smarthome-config.example.json`.

Production rejects synthetic `passi_contract`/`passi_smarthome_contract_*`
databases, non-HTTPS non-loopback issuers, the contract audience, relative or
missing TLS material, and invalid listen addresses. The TLS listener is served
by Rust (`bind_public`), so HAProxy must route the SmartHome prefix to that
address; the plain HTTP listener does not satisfy the secure-transport check.

A real PostgreSQL/TLS smoke with no contract variables passed:
`/passiapi/api/status` `200`, anonymous `/passiapi/api/smarthome/access` and
dashboard `401` over TLS, query-string access tokens `400`, and startup
rejected production+contract, synthetic database, insecure issuer, contract
audience, and missing TLS material.

### MCP production configuration

MCP discovery, read and mutation tools are enabled in production by mounting a
JSON file and setting `PASSI_MCP_CONFIG`; it is mutually exclusive with the News
contract manifest. The file carries a real `postgresUrl`, `origin`, `issuer`
exactly equal to `<origin>/openidc`, `clientIds` (comma/semicolon separated
audience list; `clientId` is accepted as an alias for one value), and
`adminEmails`. See `configs/variables/mcp-config.example.json`; the live file is
`/home/jetcarq/passi_config/webapp-rust/mcp-config.json` (mode 600) mounted at
`/run/passi/mcp-config.json`.

Production rejects synthetic `passi_contract`/`passi_news_contract_*` databases,
non-HTTPS non-loopback origins, `.example.test` hosts, issuer/origin mismatch,
and an empty client ID. The read host validates the Bearer JWT against the
discovered JWKS (`/openidc/jwks` or `/openidc/.well-known/jwks`) and the
configured audience list; mutations additionally require the token `email` to be
in `adminEmails`. The protected-resource document (`resource` = `<origin>/mcp`,
`authorization_servers` = `{<origin>/openidc}`) and the
`WWW-Authenticate: Bearer resource_metadata="<origin>/.well-known/oauth-protected-resource/mcp"`
challenge match the .NET service.

A real PostgreSQL smoke with a controlled issuer and no contract variables
passed: `/.well-known/oauth-authorization-server` and
`/mcp/.well-known/openid-configuration` `200`; `/mcp` GET/POST without a token
`401` with a Bearer challenge; startup rejected production+contract, synthetic
database, insecure origin, issuer mismatch, and missing client ID. The
production canary (2026-12-09) additionally exercised a signed admin token
through `https://passi.cloud/mcp` for every mutation tool with cleanup, plus
`401`/`403` denial cases.

### Production mode guard

Set `PASSI_PRODUCTION=1` (or `true`) in production. The binary then refuses to
start if any case-insensitive `PASSI_CONTRACT_*` variable is present. Invalid
values fail fast; `0`/`false` leave contract mode available for tests. This is
the global backstop in addition to each domain's mutually exclusive config.

## Phase 1 - staging parity

Deploy all four Rust API instances behind staging HAProxy for allowlisted
internal clients.

Required checks:

- Real login and logout through the existing .NET UI with Rust APIs.
- Real .NET cookie -> Rust API and Rust-issued/renewed cookie -> .NET UI.
- OIDC discovery, JWKS, authorization code, token, refresh, userinfo, logout.
- PassiAPI device/session, signup, account, certificate, and notification reads.
- WebApp identity, news read/write, OAuth client BFF, and SmartHome.
- Mail folders/import with a real test mailbox, SSE progress/stop, send through
  the production SMTP transport, and dedup replay.
- Compare error rate, latency, DB/Redis state, and logs against .NET.

Exit gate: no auth regressions, no unexpected writes, and a tested rollback for
every domain.

## Phase 2 - PassiAPI canary

Route `/passiapi` for an internal allowlist or canary header first. This is the
lowest-risk domain because the API surface is well isolated from UI rendering.

Minimal PassiAPI-only environment (no `PASSI_CONTRACT_*` variables):

```text
PASSI_RUST_LISTEN=0.0.0.0:5088
PASSI_POSTGRES_URL=postgresql://<user>:<password>@database:5432/<database>
PASSI_REDIS_URL=redis://redis:6379
PASSI_SESSION_TIMEOUT_SECONDS=120
```

Use `GET /passiapi/api/status` as the HAProxy health check and do not publish
the Rust port publicly. The staging overlay binds `127.0.0.1:15088` for direct
internal smoke tests only. Watch 4xx/5xx, login/session failures, request
latency, and database/Redis errors. Roll back immediately on any auth,
data-integrity, or sustained latency regression.

The loopback-only canary is wired in `configs/haproxy/haproxy.cfg`:

- `frontend rust_canary` listens on container port `8443`.
- Compose publishes it only as `127.0.0.1:18443`.
- `backend passiwebapi_rust` checks `/passiapi/api/status` on
  `passi-rust:5088`.
- Existing `/passiapi` traffic still uses the .NET `passiwebapi` backend.

Start the staging service and test through an SSH tunnel to
`127.0.0.1:18443`:

```bash
docker compose -f docker-compose.yml -f docker-compose.rust.yml \
  --profile rust-passiapi up -d passi-rust
```

Do not expose `18443` publicly or switch the main `/passiapi` ACL until the
canary passes. A production split needs a deliberate HAProxy map and rollback
procedure.

## Phase 3 - WebApp API canary

Route only the WebApp API prefixes (`/api/userinfo`, `/api/userloggedin`,
`/api/news`, `/api/oauthclients`, `/api/smarthome`) to Rust. Keep the Vue UI and
static assets on `webapp`.

This phase must pass real cookie/antiforgery/Data Protection interoperability
before widening. Admin and news writes should follow reads. News now has a
production configuration; OAuth-client and SmartHome BFF production
configuration remain separate phases.

## Phase 4 - OIDC API canary

Route discovery, JWKS, token, check, and login/logout API paths to Rust. There is
no Razor UI dependency: the Vue app owns the product UI and Rust serves the small
logout confirmation page itself. Validate a real authorization-code flow and at
least one refresh-token rotation. Check Redis bytes/TTL after rotation and logout.

The local rehearsal in `.codex-remote-attachments/oidc-cutover-20261207/`
exercised this path through HAProxy TLS: discovery/JWKS, code exchange,
userinfo, refresh rotation (old key removed, 30-day TTL), PostgreSQL client
fallback, check/login transport, logout redirects, and a backend-down `503`
rollback boundary. It used a seeded ServiceStack authorization code and a
controlled PassiAPI backend; a real device certificate/check and the real
PassiAPI remain the staging gate.

Do not move OIDC until the configured-issuer path has been exercised against
the real PassiAPI; the contract proof is not a substitute.

## Phase 5 - Mail HTTP canary

Route `/api/messages` and SMTP to Rust. Keep .NET `mailler-backend` for `/auth`
and Mail UI. Validate a real account's folder list, import with progress and
stop, a real send, and replay/dedup.

Before widening, verify the in-memory session behavior across a Rust restart and
decide whether import progress must replay events emitted before a reader
attaches. If not fixed, document the operational limitation and avoid claiming
equivalent background-job durability.

## Phase 6 - remove fallbacks only after parity

Do not decommission `mailler-backend` until Mail UI/auth are handled by Rust or
deliberately retained. Inbound SMTP now has a Rust production listener. The
OpenIDC login page/assets are now Rust-hosted, but `.NET openidc` still seeds
clients and runs schema migrations; do not remove it until that is moved. Do not
remove `webapp` while it still serves UI. `passiwebapi` Auth/Start and signup now have production Rust
transports (Firebase FCM and SendGrid/DoNotSendMail) with local transport tests
and unchanged contract evidence, but a real Firebase/SendGrid smoke and physical
device login are still required before routing them away from .NET. Remove
`passiwebapi` only after that canary has held through the agreed observation
window.

## Rollback

- Keep the previous .NET image tags and containers available.
- Keep the HAProxy configuration under version control; rollback is a route
  switch, not a database rollback.
- No schema changes are part of this cutover. If a schema change becomes
  necessary, take a verified backup and define a separate compatibility plan.
- For Mail, rollback means routing `/api/messages` back to .NET while leaving
  inbound SMTP and UI untouched.
- Rehearse rollback before each phase; a rollback that has not been tested is
  not a rollback.

## Production PassiAPI and OIDC cutover (2026-12-08)

`/passiapi` and `/openidc` are switched to Rust. At that time WebApp APIs,
News/MCP/SmartHome and Mail remained on the existing .NET/Node services. The
deploy branch is `codex/rust-passiapi-cutover` (commit `d69bb1f0`); the
production host `passi.cloud` is checked out there.

- PassiAPI image `jetcar/passi-rust` digest
  `sha256:9a994077689046dee3efc29b2554e7d76aad7c158cf806bbeda0c51671129334`
  runs as `passi-passi-rust-1`. OIDC image digest
  `sha256:7fc6ee16bfc4964402d90752a27b4d638ff65489b11ccfd5955a4e04b2dc7b25`
  runs as `passi-openidc-rust-1`; it includes dynamic-client registration and
  fallback. The compose overlay is `docker-compose.rust.yml`; production env
  files are `/home/jetcarq/passi_config/rust.env`, `oidc-rust.env` and the
  read-only `/home/jetcarq/passi_config/oidc` secret directory (mode 600/750,
  not committed). `run.sh` includes the overlay only when `rust.env` exists.
- HAProxy routes `is_passiwebapi` to `passiwebapi_rust`, `is_openidc` to
  `openidc_rust`, and `is_openidc_register` to `openidc_rust`; path-suffixed
  discovery uses `openidc_rust_discovery`. The old `.NET` backends remain
  running for one-line rollback. Dynamic MCP clients are still stored under
  `OpenIDC.Models.OidcClient.oidc:dynamic:*` and read by Rust check/token.
- PassiAPI production canary passed: `/passiapi/api/SignUp/*` via .NET SMTP
  returned `200`; `Auth/Start` -> `Auth/Authorize` -> `Auth/check` via Rust and
  the rest of the PassiAPI session flow returned `200`; all tested rows were
  removed afterwards. `GET /passiapi/api/status`, `Auth/GetActiveSession` and
  `Auth/SyncAccounts` returned `200`.
- OIDC production canary passed through the public host with a real dynamic MCP
  client: registration -> `authorization_endpoint`/`api/check` -> authorization
  code -> `/connect/token` -> userinfo -> refresh rotation. Discovery, JWKS,
  `/openidc/login` and hashed assets returned `200`; the suffix discovery paths
  returned `200`. The canary user, session, certificate, device/link rows and
  dynamic client key were removed afterwards.
- Rollback rehearsals switched `/passiapi` back to `passiwebapi` and `/openidc`
  back to `openidc`, reloaded HAProxy, observed `200`, then restored
  `passiwebapi_rust`/`openidc_rust` and observed `200` again.
- OIDC signing uses the existing `default-key-20261207` JWKS key (the source
  certificate dates are 2025-03-06 to 2026-03-06; the key is preserved, so
  existing access tokens remain verifiable). Logout uses a newly generated
  file-backed secret, so old antiforgery/logout state is not reused.
- Known production state: signup email deliberately stays on .NET because
  production `EmailProvider=Smtp` (Gmail), not SendGrid. `/passiapi/api/SignUp/*`
  routes to `passiwebapi`; a production canary returned `200` through Kestrel
  with no SMTP error. Rust's SendGrid transport is unused in production; remove
  `PASSI_SENDGRID_*`/`PASSI_EMAIL_FROM` from `rust.env` have been removed.
  Physical-device FCM delivery and browser OIDC UI were not re-tested.

## Production WebApp News/status cutover (2026-12-08)

Only `/api/news` and `/api/status` moved to Rust. At that time the static WebApp
UI, `/api/userloggedin`, `/api/userinfo`, `/api/oauthclients`, `/api/smarthome`,
`/news/rss.xml` and `/mcp` remained on the .NET WebApp. The deploy branch is
`codex/rust-passiapi-cutover` at `eee3e81c` (WebApp cutover commit
`34aff4c8`).

- WebApp Rust image digest
  `sha256:6ad0815d90826331d53d39e65fc31f2f89f758808419c468bc58662d77eb4f8e`
  runs as `passi-webapp-rust-1`. Its env is
  `/home/jetcarq/passi_config/webapp-rust.env`; `/api/news` uses
  `/home/jetcarq/passi_config/webapp-rust/news-config.json` with the real
  `WebApp` database and Data Protection context (mode 600/640, not committed).
- HAProxy routes `is_webapp_news` and `is_webapp_status` to `webapp_rust` before
  the existing `http_back` WebApp ACL. At that time `/api/userinfo`,
  `/api/userloggedin`, `/api/oauthclients`, `/api/smarthome`, `/mcp` and the SPA
  remained on .NET.
- Production had 205 Data Protection keys. Rust now loads the newest 32 and
  skips a scheduled key whose `activationDate` is still in the future; refresh
  picks it up after activation. This fixed WebApp startup and applies to the
  shared Admin/Mail key loaders as well.
- Public `/api/news` was byte-for-byte identical to the .NET response;
  `/api/news/{slug}`, `/api/news/context`, `/api/status` returned `200`; the
  admin API returned `401` without an admin cookie. BFF endpoints and `/mcp`
  were checked after the switch and remain served by .NET.
- A rollback rehearsal routed both paths back to `http_back`, observed `200`,
  then restored `webapp_rust` and observed `200` again.
- Deliberately not switched at this step: WebApp login/web BFF (`web_login` is
  still contract-only), OAuth-client BFF, SmartHome BFF, MCP (then read-only with
  a single audience; .NET had multiple `NewsMcpClientIds` and mutations - both
  were ported and switched on 2026-12-09), and the static UI. A live
  real-WebApp-cookie round trip was not exercised; contract cookie tests remain
  the evidence.

## Staging environment (2026-12-08)

A disposable staging stack ran in `passi-165ca` (`e2-standard-2`,
`us-central1-a`) at `https://35.239.234.169.sslip.io` using
`deploy/staging/README.md`. It routed `/passiapi/*` and `/openidc/*` to Rust;
Rust signup, `Auth/Start`, OIDC login page/assets, token, userinfo and refresh
passed the full synthetic E2E. A dummy-token FCM smoke obtained a real Google
OAuth token, reached FCM v1, received `INVALID_ARGUMENT`, and marked the Redis
session error; this verifies the transport, not physical delivery. The Android
emulator canary then passed the full app flow and received a real FCM push. The
2026-12-07 VM and the 2026-12-08 VM/disk were deleted; no `passi-staging`
resources remain. Redeploy for a physical-device canary. It ran Caddy,
PostgreSQL, Redis, the .NET reference services, and the Rust image. The
historical 2026-12-07 Caddy routed
`/passiapi/api/SignUp/*` and `/passiapi/api/Auth/Start*` and the OpenIDC login
page/assets to .NET. The source Caddy now routes the OpenIDC page/assets and API
to Rust and can route PassiAPI signup/start to Rust when the Firebase/SendGrid
environment is configured.

The synthetic full canary passed on the deployed host:
.NET signup/code/confirm -> `Auth/Start` -> Rust `Auth/Authorize` and
`Auth/check` -> Rust `/openidc/api/check` -> authorization code -> Rust
`/openidc/connect/token` -> userinfo -> refresh rotation. SMTP 25/465/587,
WebApp `/`, metrics, and JWKS were also verified. Evidence:
`scripts/test-rust-staging-e2e.ps1`.

This does not close `staging-canary-real-login`. The 2026-12-08 host routed
PassiAPI signup/start and the OIDC login page to Rust, and the synthetic E2E
passed. The emulator canary also passed the full app flow and real FCM delivery,
but it was deleted before a physical-device run. Still required: a physical
device with its own certificate and Firebase push, the real app's redirect URI,
and a real SendGrid/Firebase smoke. `.NET openidc` still seeds clients/schema;
Mail UI/auth is still Node/.NET.

When running, the VM is public and holds a staging copy of the GCP
service-account key and identity PFX. Stop or delete it after testing and do not
treat its credentials as production-safe.

## Go/no-go checklist

- [ ] 101/101 evidence remains reproducible after any production-config changes.
- [ ] `cargo build`, `cargo fmt --check`, strict Clippy, and Rust tests pass.
- [ ] Rust image is built, scanned, versioned, and deployable by digest.
- [ ] No `PASSI_CONTRACT_*` or synthetic database/fixture configuration is
      present in production.
- [ ] Staging real-login, cookie, OIDC and WebApp suites pass (Mail is out of scope).
- [ ] Health checks, logs, alerts, and rollback commands are documented.
- [ ] Database and Redis backups are current; no destructive migration runs.
- [ ] Error-rate/latency thresholds and observation windows are agreed.
- [ ] Android/iOS and key-split remain untouched.

## WebApp login and BFF cutover (2026-12-08)

`/login`, `/logout`, `/callback/login/*`, `/callback/logout/*`,
`/api/userinfo`, `/api/userloggedin`, `/api/oauthclients` and `/api/smarthome`
now route to `webapp_rust`. At that cutover time the .NET WebApp remained
authoritative for the static SPA and `/mcp`; MCP moved to Rust on 2026-12-09 (see
below). The Rust image digest at that step was
`sha256:edd69933153146c214aa1422f8c980f13e6ee4bf246c4ffa31770cd3693751ac`
(deploy branch commit `03d4c349`).

- `webapp-rust/news-config.json` gained `webLogin` (`providerUrl`
  `https://passi.cloud`, `clientId` `SampleApp`, `trustedForwardedProto`),
  `oauthBff` (`https://passi.cloud/openidc`) and `smartHomeBff`
  (`https://passi.cloud/passiapi`). A mode-600 backup is
  `news-config.json.bak-webapp3` on the host.
- The Rust login flow uses the production OIDC provider over public TLS, PKCE,
  and the existing WebApp Data Protection key ring. It trusts
  `X-Forwarded-Proto: https` only because HAProxy terminates TLS for this HTTP
  listener.
- `/passiapi/api/smarthome` now routes to Rust `passiwebapi_rust`. The SmartHome
  production config uses `trustForwardedProto: true` because HAProxy terminates
  TLS; no separate TLS listener is started. The production OIDC metadata exposes
  `jwks_uri` as `/openidc/.well-known/jwks`, and Rust now accepts that alongside
  the contract `/jwks` path.
- A read-only authenticated canary used the existing production OIDC signer and
  the sole owner account: `/passiapi/api/smarthome` returned `200` with 2 homes
  on both direct and public paths; `/access` returned `200`. No SmartHome state
  was mutated. `/passiapi/api/smarthome` rollback to .NET and restoration were
  rehearsed.
- Production checks passed: `/api/userinfo` `200 []`, `/api/userloggedin`
  `200 false`, `/api/oauthclients` and `/api/smarthome` `401` without a cookie,
  `/login` `302` to the public OIDC authorization endpoint, OIDC login page
  `200`, `/api/news` `200`, `/api/status` `200`, `/` `200` on .NET, and
  `/passiapi/api/smarthome` `401` from Rust without a token. Rollback to .NET
  for the WebApp routes and SmartHome API, and restoration, were rehearsed; no
  5xx appeared in the Rust or HAProxy logs.
- Still not verified: a real browser login/callback and cookie round trip,
  authenticated OAuth-client BFF writes, SmartHome writes/power/enrollment, the
  SmartHome agent hub, and `/mcp` (MCP was switched on 2026-12-09 and canaried
  separately). The login callback was previously covered only by contract tests.
- The Rust source is published on the deploy branch (`80530f7a`) so the deployed
  image can be rebuilt from `codex/rust-passiapi-cutover`; `main` still does not
  contain it. `passi-rust` is on
  `sha256:9a994077689046dee3efc29b2554e7d76aad7c158cf806bbeda0c51671129334`
  and `openidc-rust` on
  `sha256:7fc6ee16bfc4964402d90752a27b4d638ff65489b11ccfd5955a4e04b2dc7b25`.

## OIDC dynamic registration cutover (2026-12-08)

`/openidc/connect/register` now routes to `openidc_rust`. The Rust implementation
matches the production .NET contract: `mcp_` client IDs, public PKCE clients,
safe HTTPS/loopback redirect validation, `openid/profile/email` scopes, the
bounded `oidc:dynamic:index`, the existing `OpenIDC.Models.OidcClient.oidc:dynamic:*`
value format, global 30/min and per-IP 5/min limits, and 30-day lifetime.

Verification: direct and public registration returned `201`; the stored value
decoded with `IsPublicClient=true`, `RequiresPkce=true`, `IsDynamic=true` and
the exact redirect URI; the Redis key and index member were removed afterwards.
Unsafe `http://example.com` returned `400 invalid_redirect_uri`. Rollback to the
.NET registration endpoint and restoration both returned `201`. Gates:
`cargo fmt`, 86 lib tests, strict Clippy and release image build pass.

## MCP cutover (2026-12-09)

`/mcp`, the `/.well-known/oauth-protected-resource` prefix, and the
`.well-known/oauth-authorization-server*` / `.well-known/openid-configuration/mcp`
path-suffixed discovery prefixes now route to `webapp_rust`. Static SPA, Mail and
the .NET rollback containers remain on the old stack. The Rust image digest is
`sha256:1d91f686a9112fdfc4af6abb5e44c1927e4ec77a40389280859074119fa01137`
(deploy branch `a4051a41`; feature commit `ab609850`, ops commit `adafef29`).

- Rust now implements all seven .NET tools: `list_posts`, `get_post`,
  `create_post`, `update_post`, `publish_post`, `unpublish_post`,
  `delete_post`, including author persistence and the 100ns -> µs timestamp
  truncation.
- `mcp-config.json` carries `postgresUrl`, `origin` and `issuer`
  (`https://passi.cloud` / `https://passi.cloud/openidc`), `clientIds` (the two
  production `NewsMcpClientIds` as a comma/semicolon list) and `adminEmails`.
  `PASSI_MCP_CONFIG=/run/passi/mcp-config.json` on `webapp-rust`.
- JWKS validation accepts the production `/openidc/.well-known/jwks` path that
  the live OIDC metadata advertises, in addition to the contract `/openidc/jwks`.
- Contract parity: MCP read 27/27, MCP write 5/5, discovery 22/22 on both .NET
  and Rust. Evidence:
  `BackendContractTests/TestResults/mcp-read-parity-258b544f...`,
  `mcp-write-parity-fcac4c97...`, `mcp-discovery-parity-f9daa6bb...`.
- Public HTTPS canary with a minted admin token: `initialize` `200`,
  `notifications/initialized` `202` (empty body), `tools/list` 7 tools,
  create -> update -> publish -> unpublish -> delete round trip, `get_post`
  after delete erroring, zero leftover `NewsPosts` rows. Denials: no token
  `401` with `www-authenticate: Bearer resource_metadata="https://passi.cloud/.well-known/oauth-protected-resource/mcp"`,
  wrong audience `401`, non-admin email `403`.
- Metadata parity observed through the public host:
  `{"resource":"https://passi.cloud/mcp","authorization_servers":["https://passi.cloud/openidc"],"bearer_methods_supported":["header"],"scopes_supported":["openid","profile","email"],"resource_name":"Passi News"}`.
  `/.well-known/oauth-protected-resource` and `/mcp/.well-known/openid-configuration`
  return `200`; `/mcp/.well-known/oauth-protected-resource` returns `404`.
- Rollback rehearsed by deleting the `use_backend webapp_rust if is_mcp` line:
  `/mcp` returned Kestrel `401` with the same challenge, then the line was
  restored and Rust served the request again.

Mail remains explicitly out of scope for this migration: no Mail HTTP, SMTP,
UI, auth, or configuration changes are part of the remaining work.

## SmartHome schedules parity & plain HTTP agent transport (2026-12-09)

- Added `backend-rust/src/smarthome_schedules.rs` (plus `chrono-tz` IANA TZDB validation) implementing `POST /passiapi/api/smarthome/homes/{homeId}/devices/{deviceId}/schedule` and `.../schedule/resume`, `agent_exchange_schedule` (64 KiB body limit), `dashboard` schedule projections, `InvalidateAbsentSchedules` tombstones on `Exchange`, and cross-operation isolation with `power.set`.
- Added WebApp BFF forwarding in `backend-rust/src/http_news.rs` for `/api/smarthome/homes/{homeId}/devices/{deviceId}/schedule` (64 KiB body limit) and `.../schedule/resume` (4096 body limit).
- Removed SignalR and WebSocket from `backend-rust/src/http_smarthome.rs` (`/passiapi/api/smarthome/agent/hub`, `/negotiate`, `axum/ws`) and replaced with plain HTTP POST endpoints (`/passiapi/api/smarthome/agent/connect`, `/exchange`, `/exchange-schedule`, `/disconnect` with `X-Agent-Connection-Id`), updating both the C# and Rust agents in `e:\repo\xiaomi-local-home` (`HttpAgentConnection`). Legacy `.NET` SignalR `SmartHomeAgent*` contract tests no longer apply; `SmartHomeHttp` (30/30), `SmartHomeBffHttp` (52/52), `end_to_end_schedules_against_real_postgres`, and `xiaomi-local-home` C# & Rust suites all pass.
- Schema detection (`detect_schedules_schema`) preserves compatibility with both legacy contract DBs and migrated production DBs (`20261124100820_smart_home_schedules`). Live SmartHome end-to-end verification in production remains open until image rebuild and deploy.

## Explicit non-goals

- No Android or iOS changes.
- No device key-split implementation.
- No production data deletion, migration rewrite, or key rotation as part of
  this cutover.
- No claim that 101/101 bounded operations equals every production behavior,
  transport, failure mode, or concurrency path.
