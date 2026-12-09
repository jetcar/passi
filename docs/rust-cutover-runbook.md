# Rust cutover runbook (PassiAPI + OIDC + WebApp + MCP applied 2026-12-08/09)

Status: **PassiAPI, OIDC (including dynamic registration), WebApp
News/status, login, BFFs, SmartHome API and MCP production cutovers applied.**
Mail is explicitly out of scope for this migration and must not be modified.
`/passiapi`, `/openidc`, `/api/news`, `/api/status`, `/login`, `/logout`,
`/callback/login/*`, `/api/userinfo`, `/api/userloggedin`, `/api/oauthclients`,
`/api/smarthome`, `/passiapi/api/smarthome`, `/mcp` and the
`/.well-known/oauth-protected-resource` plus path-suffixed discovery prefixes
point at Rust. SmartHome trusts HAProxy's `X-Forwarded-Proto: https` because
HAProxy terminates TLS; the separate Rust TLS listener is not used in this
deployment. The .NET backend remains running for rollback and for the static
SPA. OIDC `/connect/register` is served by Rust. Staging was skipped and the
temporary VM was deleted.

## Scope

Switch API prefixes from the .NET services to the Rust image by domain. Mail
HTTP, SMTP, UI and auth are out of scope and must not be changed:

- `/passiapi` -> PassiAPI Rust
- `/openidc` -> OIDC Rust
- `/api/userinfo`, `/api/userloggedin`, `/api/status`, `/api/news`,
  `/api/oauthclients`, `/api/smarthome`, `/mcp`,
  `/.well-known/oauth-protected-resource*` -> WebApp Rust

Static SPA assets, Mail `/auth`/UI and any not-yet-validated route stay on
.NET/Node. Mail HTTP, SMTP, UI, auth and configuration are not part of this
migration.

## Preflight

- [ ] Image `jetcar/passi-rust` built, scanned, pinned by digest.
- [ ] PostgreSQL and Redis backups current; no schema change in this cutover.
- [ ] No `PASSI_CONTRACT_*` variable in any Rust service environment.
- [ ] Each service has its own env file and explicit `PASSI_RUST_LISTEN`.
- [ ] OIDC: issuer/JWKS, token Redis, PKCS#8 signing key, logout secret,
  check/login backend URLs, optional OIDC PostgreSQL. If the Rust image serves
  the login page, verify `PASSI_OIDC_WWWROOT=/app/openidc` and load
  `/openidc/login` plus at least one `/openidc/assets/*` file.
- [ ] PassiAPI start: `PASSI_FIREBASE_CREDENTIALS_PATH` +
  `PASSI_API_BASE_URL` (paired, HTTPS). Signup email is intentionally not on
  Rust: production uses `.NET SmtpEmailSender` (`EmailProvider=Smtp`, Gmail)
  and `/passiapi/api/SignUp/*` stays routed to `passiwebapi`. Do not configure
  Rust SendGrid in production. Mount the service-account JSON read-only.
- [ ] Real FCM delivery to a physical device and a real signup email have been
  observed after the final image build; local fake transports are not a
  substitute.
- [ ] News: `PASSI_NEWS_CONFIG` with real DB/public URL and optional context.
- [ ] SmartHome: `PASSI_SMARTHOME_CONFIG` with DER cert/key and `tlsListen`.
- [ ] MCP: `PASSI_MCP_CONFIG` with origin/issuer, `clientIds` (audience list),
  `adminEmails` and real DB, mounted at `/run/passi/mcp-config.json`.
- [ ] Mail: `PASSI_MAILLER_POSTGRES_URL` + `PASSI_MAILLER_CONFIG` (send and
  receive blocks).
- [ ] TLS material for SmartHome and Mail inbound is mounted read-only.
- [ ] HAProxy config is in version control; rollback lines are recorded below.
- [ ] On-call/approval and observation window agreed.

## Service instances

| Service | Env | Listen | Health |
| --- | --- | --- | --- |
| `passi-rust` | `rust.env` | `0.0.0.0:5088` | `/passiapi/api/status` |
| `openidc-rust` | `oidc-rust.env` | `0.0.0.0:5089` | `/health` |
| `webapp-rust` | `webapp-rust.env` | HTTP `0.0.0.0:5090`, SmartHome TLS `0.0.0.0:5091` | `/health` |
| `mailler-rust` | `mailler-rust.env` | HTTP `0.0.0.0:5092`, SMTP `25/587/465` | `/health` |

The image default healthcheck targets port 5088; override it per service with
the matching port. `docker-compose.rust-cutover.example.yml` shows the shape.

## HAProxy change

See `configs/haproxy/rust-cutover.example.cfg` for the exact backend blocks and
ACLs. Apply one domain at a time; keep the .NET server line available.

| Domain | Current backend | Rust backend | Rollback |
| --- | --- | --- | --- |
| `/passiapi` | `passiwebapi` | `passiwebapi_rust` | restore `server passiwebapi_server passiwebapi:5004` |
| `/openidc` (including `/connect/register`) | `openidc` | `openidc_rust` | restore `use_backend openidc if is_openidc_register` and the `/openidc` backend |
| WebApp login/BFF/News/MCP | `http_back` | `webapp_rust` | remove the `is_webapp_bff`, `is_webapp_login`, `is_webapp_callback`, `is_webapp_news`, `is_webapp_status`, `is_mcp` routes |
| `/passiapi/api/smarthome` | `passiwebapi_rust` | `passiwebapi` | restore `use_backend passiwebapi if is_passiapi_smarthome` |
| Mail | `mailler_backend` | out of scope | do not change |

SmartHome is served over HAProxy's forwarded HTTPS in this deployment; do not
route it to the Rust TLS listener unless that listener is separately configured.

## Cutover order

1. **PassiAPI canary**: keep the existing loopback `rust_canary`; run a real
   device/session smoke. Then allowlist `/passiapi` and observe.
2. **OIDC**: discovery/JWKS first, then token, check, login, logout. Validate a
   real browser/mobile login and one refresh rotation before widening.
3. **WebApp**: reads, login/logout/callback, `/api/userinfo`,
   `/api/userloggedin`, `/api/oauthclients`, `/api/smarthome` BFF and the
   `/passiapi/api/smarthome` API are live.
4. **Mail**: out of scope; do not change Mail HTTP, SMTP, UI or auth.
5. **MCP**: applied 2026-12-09 - seven tools including mutations, multi-audience
   `clientIds`, protected-resource metadata and the .NET-compatible
   `WWW-Authenticate` challenge. Rollback is removing the `is_mcp` route.

## Validation

- PassiAPI: real login, session/active-session, device list, certificate read,
  signup check; compare status/latency/DB rows with .NET.
- OIDC: discovery issuer/JWKS, code exchange, refresh rotation, userinfo,
  logout redirects; check Redis keys/TTLs.
- WebApp: real .NET-issued cookie -> Rust; Rust login/renewal -> .NET UI; News
  read/write; MCP discovery/tools; SmartHome dashboard/power over TLS.
- Mail: folder list/import/progress/stop, send via production SMTP, inbound
  plain/STARTTLS/TLS with AUTH, unknown recipient, dedup.
- Ops: `/health` 200, `/metrics` scraped, JSON logs with correlation IDs, error
  rate/latency within agreed thresholds.

## Rollback

- A domain rollback is a one-line HAProxy backend change; no database rollback.
- Keep previous .NET image tags and containers running during the window.
- Rehearse the rollback line before each domain switch.
- Stop and roll back on auth regression, data-integrity error, or sustained
  latency/error-rate breach.

## Exit criteria

- Real login/logout, cookie round-trip, OIDC token/refresh, Mail send/inbound,
  News and SmartHome checks pass on staging.
- No unexplained 5xx, auth failures, or data divergence during the observation
  window.
- Metrics/logs are collected and alerting is wired.
- Rollback has been executed successfully once per domain.
