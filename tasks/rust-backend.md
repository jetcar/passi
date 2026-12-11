SmartHome schedules checkpoint (2026-12-09): added `smarthome_schedules.rs` + `chrono-tz` IANA timezone validation, PassiAPI routes `POST /passiapi/api/smarthome/homes/{homeId}/devices/{deviceId}/schedule` and `.../schedule/resume`, SignalR `ExchangeSchedule` (64 KiB frame limit), `dashboard` schedule projections, `InvalidateAbsentSchedules` tombstone retention on `Exchange`, cross-operation `command_operation_mismatch`/`command_id_conflict`/`command_in_progress` guards with `power.set`, and WebApp BFF routes `/api/smarthome/homes/{homeId}/devices/{deviceId}/schedule` (64 KiB body limit) and `.../schedule/resume` (4096 body limit) in `http_news.rs`. Startup inspects `information_schema.columns` so legacy contract DBs without `20261124100820_smart_home_schedules` keep passing unchanged while production/migrated DBs run full schedules. Verified: `scripts/test-smarthome-bff-http-parity.ps1` (52/52 .NET & Rust, `smarthome-bff-parity-c61a702f76ea4d38b2d246d3cadea045`), `scripts/test-smarthome-http-parity.ps1 -Suite SmartHomeHttp` (30/30 .NET & Rust, `smarthome-http-parity-1b483e5795d24aa6881e23422204c985`), `SmartHomeAgentCommands` (1/1 .NET & Rust, `smarthome-http-parity-a49ebe5054f0408ba577b7206d4a30b0`), real PostgreSQL 15.5 smoke `end_to_end_schedules_against_real_postgres` (with `20261124100820_smart_home_schedules` schema), plus `cargo fmt --check`, `cargo test --lib` (93 passed / 1 ignored), `cargo test --bins` (1 passed), and `cargo clippy --all-targets -- -D warnings`. Remaining: live WebSocket `ExchangeSchedule` fragmentation parity and physical local-agent schedule smoke.

Post-change regression checkpoint (2026-12-07): after all production-configuration, Mail SMTP, Data Protection, pooling, and observability changes, the full default contract suite and `-SessionInterop` both exit0. Default: OpenIDC119, HTTP109, OIDC176, metadata27, login52, backend10, cargo80passed/6ignored, clippy/fmt clean. SessionInterop adds 844 shared API, 231 OIDC (multiple configurations), live Redis/PostgreSQL/session workflows and 2/1 integration cases. Targeted pairs: Mail Read15, Auth14, Send1, Mutations1, Messages1, ImportSuccess1, ImportControl1; News84; SmartHome30; OIDC logout297; OIDC check97. All identical .NET/Rust cases passed. The Mail parity runner readiness probe was changed from `pg_isready` to a real `psql SELECT 1` because `pg_isready` returned ready while the database was still starting. Logs: `.codex-remote-attachments/{full-regression,session-interop,mail-*,news-parity,smarthome-parity,oidc-check-parity,oidc-logout-parity}-20261207.log`. `cargo build --release` passes. Cutover preparation artifacts: `docs/rust-cutover-runbook.md`, `configs/haproxy/rust-cutover.example.cfg`, `docker-compose.rust-cutover.example.yml`, `scripts/check-rust-cutover-readiness.ps1` (prepared, not applied). Remaining: deployment/staging gates and real cross-issued cookie/load tests.

Structured observability checkpoint (2026-12-07): the final HTTP/TLS router is wrapped with a request middleware that writes one JSON line per request to stderr (timestamp, level, event, method, path, status, latency_ms, correlation_id) and startup events for the listen addresses. `/health` returns `{"status":"ok"}`; `/metrics` serves Prometheus text with request/error/in-flight/latency counters. Query strings are not logged. A real smoke passed: health200, metrics `text/plain; version=0.0.4` with counted requests, and parseable JSON startup/request logs with correlation IDs. `cargo fmt --check`, `cargo test --lib` (65), `cargo test --bins` (1), strict all-target Clippy and build pass. Evidence: `.codex-remote-attachments/structured-observability-20261207/smoke-*.log`. Remaining: log shipping, alert rules, HAProxy health-check wiring, and dashboarding.

Database pooling checkpoint (2026-12-07): `pg_pool::DbPool` provides a bounded set of real tokio-postgres connections (`PASSI_DB_POOL_SIZE`, default10, range1-64) with an exclusive `DbGuard` that returns the client on drop and derefs mutably so existing `.transaction()` call sites stay unchanged. Mail and SmartHome now use the pool instead of `Mutex<Client>`; startup queries and the Mail key load check out a guard. Admin/News retain direct multiplexed clients. The `pool_smoke` example acquired four guards concurrently and observed four distinct PostgreSQL backend PIDs. Mail inbound (plain/STARTTLS/implicit TLS) and SmartHome production smokes were rerun unchanged and pass. `cargo fmt --check`, `cargo test --lib` (64), `cargo test --bins` (1), strict all-target Clippy and build pass. Evidence: `.codex-remote-attachments/database-concurrency-20261207/smoke-*.log`. Remaining: production load/tail-latency tuning and pooling Admin/News if measurements require it.

Data Protection runtime refresh checkpoint (2026-12-07): `admin_cookie::KeyRing` now holds a swappable `Arc<AdminCookieKeys>`, and `spawn_refresh` reloads Mail/News production keyrings from PostgreSQL every `PASSI_DATAPROTECTION_REFRESH_SECONDS` (default60, range1-3600). Failed/empty reloads keep the last complete ring; runtime rings use `from_database_records_for_refresh`, which permits a revoked/expired newest default for decryption but `protect_payload` still fails until .NET generates a new key. Mail now reassembles Data Protection chunked cookies (`.AspNetCore.Cookies=chunks-N`/`C1..CN`); News already did. Admin retains its per-request unknown-key reload. A real PostgreSQL smoke passed: a cookie signed by a key added after startup was rejected before refresh and accepted after; a 3-chunk cookie authenticated; a revocation row made the cookie401 after refresh; the revoked default could not encrypt. Unit tests cover ring replacement, revoked-default refresh semantics, and Mail plain/chunked cookie parsing. `cargo fmt --check`, `cargo test --lib` (64), `cargo test --bins` (1), strict all-target Clippy and build pass; examples `news_cookie`/`smtp_smoke` pass Clippy. Evidence: `.codex-remote-attachments/cookie-dataprotection-runtime-20261207/smoke-*.log`. Remaining: real cross-issued .NET↔Rust cookies, sliding renewal, and live key generation.

Mail inbound SMTP production checkpoint (2026-12-07): the Mail production config now accepts an optional `smtpReceive` block (`ports`, `hostname`, DER certificate/PKCS#8 key) and starts Rust listeners on 0.0.0.0 for each configured port. Port 465 uses implicit TLS and requires material; 25/587 accept plaintext or STARTTLS, with plain mail still accepted on TLS-capable ports to preserve .NET behavior. Optional `authPorts` + `username`/`password` enable AUTH PLAIN/LOGIN on submission ports; AUTH before STARTTLS returns538 and MAIL before AUTH returns530; non-465 auth requires TLS material. The session implements EHLO/HELO, MAIL FROM, RCPT TO, DATA with dot-unescaping, RSET/NOOP/QUIT, a 25MiB message cap, and a 1MiB line cap. MIME parsing uses mailparse for decoded subject/from/to/cc, date, and first non-attachment text/plain and text/html bodies; each known local recipient gets an `INBOX` unread row in `messages`, unknown recipients are accepted but not stored. A real PostgreSQL15.5/TLS smoke with a private CA passed plain, STARTTLS, and implicit-TLS delivery; stored rows had exact subject/body/html/folder/read flags; unknown recipient created no row; port465 without TLS was rejected at startup. `cargo fmt --check`, `cargo test --lib` (65), `cargo test --bins` (1), strict all-target Clippy and build pass. A STARTTLS/AUTH smoke also passed: valid login delivered, missing auth returned530, wrong password535, and no rows were written on denial. Evidence: `.codex-remote-attachments/mail-inbound-smtp-20261207/smoke-*.log`; example: `configs/variables/mailler-config.example.json`. Remaining: per-port routing, Mail UI/auth, and delivery to non-local relays.

Mail send production transport checkpoint (2026-12-07): the Rust SMTP client now supports production `smtp` configuration inside `PASSI_MAILLER_CONFIG`: host/port, `starttls` or implicit TLS, optional AUTH PLAIN/LOGIN with username+password, HELO name, and an optional private-CA DER path. Plaintext is loopback-only; credentials must be paired; invalid hosts/ports/security/HELO/CA paths are rejected. System roots are used unless a CA is supplied; implicit TLS and STARTTLS use rustls. Production mode allows external recipients (the contract-only local-recipient restriction is preserved for contract hosts) and uses the sender domain in Message-Id. The HTTP send path uses `Transport` and still returns503 when no SMTP block is configured. A real STARTTLS smoke with a local private-CA SMTP server passed: AUTH PLAIN, MAIL FROM/RCPT TO/DATA, encoded subject/body captured, and a wrong password rejected before MAIL FROM. `cargo fmt --check`, `cargo test --lib` (59), `cargo test --bins` (1), strict all-target Clippy (including the `smtp_smoke` example) and build pass. Evidence: `.codex-remote-attachments/mail-send-production-20261207/smoke-*.log`; example: `configs/variables/mailler-config.example.json`. Remaining: HTTP send with a real Mail cookie/admin DB, implicit-TLS smoke, provider-specific auth (OAuth2), and inbound SMTP.

MCP production configuration checkpoint (2026-12-07): a shared `mcp_production` config now enables both MCP discovery and read from `PASSI_MCP_CONFIG` (mutually exclusive with the News contract manifest). Production requires a real PostgreSQL URL, HTTPS/loopback origin, issuer exactly `origin/openidc`, nonempty client ID, and uses system-root TLS for discovery/JWKS. Discovery proxies the issuer metadata; read validates the Bearer JWT against the discovered JWKS and configured audience. Synthetic databases, insecure origins, `.example.test` hosts, issuer mismatch, and empty client ID are rejected. A real PostgreSQL15.5 smoke with a controlled issuer and no contract variables passed: discovery paths200, `/mcp` GET/POST401 with Bearer challenge, and all startup rejections. `cargo fmt --check`, `cargo test --lib` (58), `cargo test --bins` (1), strict all-target Clippy and build pass. Evidence: `.codex-remote-attachments/mcp-production-20261207/smoke-*.log`; example: `configs/variables/mcp-config.example.json`. Remaining: authenticated MCP tool calls against a real issuer/JWKS and mutation tools (deliberately not implemented).

SmartHome production configuration checkpoint (2026-12-07): `SmartHomeState` now dispatches on `PASSI_SMARTHOME_CONFIG` versus `PASSI_CONTRACT_SMARTHOME_CONFIG`. Production requires a real PostgreSQL URL, HTTPS/loopback issuer, non-contract audience, absolute DER certificate/PKCS#8 key, and an explicit `tlsListen`; it uses system-root outbound TLS for discovery/JWKS and a public Rust TLS listener. `TlsListener::bind_public` was added while contract `bind` remains loopback-only; `main` uses the configured TLS address instead of an ephemeral loopback port. Synthetic databases, non-HTTPS non-loopback issuers, the contract audience, relative/missing TLS material, and invalid listen addresses are rejected. A real PostgreSQL15.5/TLS smoke with no contract variables passed: status200, anonymous SmartHome access/dashboard401 over TLS, query-string token400, and all startup rejections. `cargo fmt --check`, `cargo test --lib` (56), `cargo test --bins` (1), strict all-target Clippy and build pass. Evidence: `.codex-remote-attachments/smarthome-production-20261207/smoke-*.log`; example: `configs/variables/smarthome-config.example.json`. Remaining: authenticated JWT/owner flow against real issuer/JWKS, SignalR agent hub, and real device/HAProxy routing.

News production configuration checkpoint (2026-12-07): `NewsState` now dispatches on `PASSI_NEWS_CONFIG` versus `PASSI_CONTRACT_NEWS_CONFIG` (both set is an error). Production requires a real `postgresUrl` and `publicUrlBase`, rejects synthetic `passi_contract`/`passi_news_contract_*` databases, `.example.test` hosts, credentials/query/fragment URLs, and OAuth/SmartHome BFF sections (their own phases). `context` remains optional and loads real WebApp Data Protection keys from `DataProtectionKeys`; admin routes are denied without it. Web login/logout stay on .NET, so Rust owns `/api/news`, `/news/rss.xml`, and `/api/Status` only. A real PostgreSQL15.5 smoke with no contract variables passed: public list/detail/RSS and status200, draft detail404, admin read401, anonymous admin write denied with no row created (2 posts retained), and startup rejected production+contract, synthetic database, synthetic public host, and BFF config. `cargo fmt --check`, `cargo test --lib` (54), `cargo test --bins` (1), strict all-target Clippy and build pass. Evidence: `.codex-remote-attachments/news-production-20261207/smoke-*.log`; example: `configs/variables/news-config.example.json`. Remaining: real WebApp cookie interop against live keys, News write smoke with a valid admin cookie, and BFF production transports.

OIDC HAProxy cutover rehearsal (2026-12-07): 21/21 assertions passed through an HAProxy TLS frontend routing `/openidc` to the Rust production binary, with real PostgreSQL15.5 and Redis7.2.3. Verified discovery/JWKS with the configured issuer/kid; authorization-code exchange from a seeded ServiceStack double-JSON record; access/id-token claims; Bearer userinfo; refresh rotation with old refresh key removal and 30-day TTL; PostgreSQL-only client token fallback; check/login through the controlled PassiAPI backend preserving `/passiapi/api/...`; logout GET token/cookie, local and registered redirects; anonymous userinfo401; and a backend-down503 proving the HAProxy route rollback boundary. HAProxy logs confirm token/logout requests were routed. This is a local rehearsal, not the real staging gate: the authorization code was seeded rather than issued by a real device certificate/check, and check/login used the controlled backend. Evidence: `.codex-remote-attachments/oidc-cutover-20261207/cutover-*.log` and `haproxy/`. No production traffic was switched; the .NET `openidc` backend remains the rollback target.

OIDC login production configuration checkpoint (2026-12-07): `PASSI_PRODUCTION=1` now selects a production Login transport; otherwise the original isolated loopback contract transport is unchanged. Production requires `PASSI_OIDC_LOGIN_BACKEND_URL` (HTTP/HTTPS base without credentials/query/fragment) and accepts `PASSI_OIDC_LOGIN_REQUEST_PATH` (default `/api/auth/start`). A no-proxy/no-redirect reqwest client preserves the base path (`/passiapi/api/auth/start`) and caps response bodies at1MiB with a30s deadline. Login start JSON, success payload mapping, generated10-digit nonce, and backend error relay are unchanged. Unit tests cover URL/path validation and base-path join. A real controlled-backend smoke with no contract variables passed: backend received `POST /passiapi/api/auth/start` with exact username/client/return URL/check values/nonce, success returned the session/color/number/nonce/device list, missing nonce generated a10-digit value, and a backend `400` was relayed; anonymous userinfo remained401; startup rejected production+contract, an invalid backend URL, and a non-rooted request path. `cargo fmt --check`, `cargo test --lib` (52), `cargo test --bins` (1), strict all-target Clippy and build pass. Evidence: `.codex-remote-attachments/oidc-login-production-20261207/smoke-*.log`. Remaining: configured staging login through the real PassiAPI/HAProxy and HTTPS/CA policy.

OIDC check production configuration checkpoint (2026-12-07): CheckBackend now dispatches to production when `PASSI_CONTRACT_CHECK_RUN_ID` is absent and both `PASSI_OIDC_CHECK_REDIS_URL` and `PASSI_OIDC_CHECK_BACKEND_URL` are present. Production uses a no-proxy/no-redirect reqwest client with a30s deadline and1MiB cap, preserves the configured base path (`/passiapi/api/...`), and accepts `PASSI_OIDC_CHECK_REQUEST_PATH` (default `/api/auth/check`). Optional `PASSI_OIDC_POSTGRES_URL` remains the RegisteredClients fallback. Validation rejects credentials/query/fragment in the backend URL, non-rooted request paths, synthetic `passi_contract` databases, production-only settings in contract mode, and partial configuration. Contract behavior is unchanged. Unit tests cover the new validators and base-path join. A real PostgreSQL15.5/Redis7.2.3 smoke with a controlled backend and no contract variables passed: cached public client returned `{"continue":true}`200 after the backend received `/passiapi/api/auth/check?sessionId=s`, unknown client and invalid redirect returned400, anonymous userinfo401; startup rejected production+contract, missing backend, and synthetic database. `cargo fmt --check`, `cargo test --lib` (51), `cargo test --bins` (1), strict all-target Clippy and build pass. Evidence: `.codex-remote-attachments/oidc-check-production-20261207/smoke-*.log`. Remaining: configured staging check against the real PassiAPI, HTTPS/CA policy for the backend, and OIDC login production transport.

OIDC logout production configuration checkpoint (2026-12-07): explicit production mode now enables logout without any `PASSI_CONTRACT_*` variable. Required `PASSI_OIDC_LOGOUT_SECRET_PATH` (absolute 64-hex file) and `PASSI_OIDC_LOGOUT_REDIS_URL`; optional `PASSI_OIDC_POSTGRES_URL` for RegisteredClients fallback. The issuer must be HTTPS or loopback HTTP under `/openidc`; Redis db 0; synthetic `passi_contract` identities, query/fragment URLs, malformed secrets, partial config, and contract/production mixing are rejected. The per-process random contract HMAC stays unchanged; production uses the file-backed secret, so confirmation tokens survive restarts and replicas. This is not yet ASP.NET Data Protection/antiforgery interop (cookie/Data Protection runtime phase). Four validator unit tests and a real PostgreSQL15.5/Redis7.2.3 smoke passed with no contract variables: GET logout200 with signed cookie/token, anonymous POST400, anonymous userinfo401 Bearer challenge, local and registered post-logout redirects302, unregistered redirect `/`, startup rejected production+contract, missing Redis, and synthetic database. `cargo fmt --check`, `cargo test --lib` (50), `cargo test --bins` (1), and strict all-target Clippy pass. Evidence: `.codex-remote-attachments/oidc-logout-production-20261207/smoke-*.log`. Remaining: .NET-issued antiforgery interoperability, configured staging logout through HAProxy, and OIDC check/login production paths.

Mail messages/auth pairs now pass: Messages65-request workflow `d5609ad48a4d496caa1e361d7e80c235` (.NET4.5s/Rust1.8s), Auth14/17requests `f8ab39ecae704440b78f0e571e343cdf` (.NET3.5s/Rust1.2s). Full SQL state, owned deletion, real cookie identity, unconfigured login and public logout/replay are checked. Corresponding frozen references are0c0672b77cee4dd28c47bd0d3d6d0e03 andea70fb57f60f403ab31aeae8bba78d08. The separate Mail union reproduces **488/1761**; suite Messages346lines/46branches and Auth152lines/12branches, fixed498branch denominator, no branch sums. A prior Message pair9e19568f75bf4ee7b80bb21cb08d19c9 failed container freshness before measurement; retained timestamps do not establish clock skew. Retry preserved the exact bound and passed.

Final bounded Mail completion: Send `mailler-send-parity-a66b674e89f34298b391ea5813ce3a02` (.NET1/1, Rust1/1), import control `mailler-importcontrol-parity-0b9c2c83c277454ab2fc2e855aacd435` (.NET1/1, Rust1/1), and import success `mailler-importsuccess-parity-3b34a4aab7b44f2c8b07828147a19640` (.NET1/1, Rust1/1) pass. The four import routes now use real owned loopback IMAP, SSE progress, background cancellation, folder enumeration, exact MIME mapping and account-scoped dedup. Send20 reference `d334b22544004de7b7b75b224aa5af49` retains 251/1761lines39/498branches; the Rust comparison now passes. Remaining mail transport, concurrent mutation, configured OIDC, full hosting and cookie renewal gaps remain explicit. Address grammar/blank Cc/Bcc, empty MIME bodies, SMTP capability/QUIT failure, detailed binding and concurrent sends remain unverified. Combined strict all-target Clippy and Rust build pass. Canonical PS7 coverage-baseline verification for the three final pairs remains deferred; their retained HTTP TRX pairs are the credit basis.
Verified current checkpoint (2026-12-06): **101/101 bounded controller operations**; the bounded controller migration is complete. Expanded WebLogin32 pair `457c3fba045f4a5b9c234474ea781693` passes (.NET19.8s/Rust2.9s), after frozen reference `fba3ca716c3d4c8ea0777645ecaeb0ec`; prior21 pair239960f717934758929824b63b0f91de remains retained. Controlled owned HTTPS discovery/token/session proof, actual state/PKCE, failed-state recovery, real DP cookies/replay, claim casing, int32/null expires_in and surplus cookie-chunk cleanup have identical assertions. The source custom OIDC client parses ID tokens without signature/issuer/lifetime validation; Rust preserves that observed behavior. Expired-pending pruning is implemented but not proof of actual elapsed expiry; the separate real-time expiry gate remains unexecuted. Transport retries/redirects, response limits, complex claims, memory concurrency, configured production dependencies and full hosting remain unverified. Production cutover plan: [rust-cutover.md](rust-cutover.md). Packaging: `backend-rust/Dockerfile`, pinned `rust-toolchain.toml`, CI `jetcar/passi-rust` image entry, a PassiAPI-only `docker-compose.rust.yml` staging overlay, a loopback-only HAProxy canary, and a local image smoke at `/passiapi/api/status` pass. Production Admin config (`PASSI_ADMIN_CONFIG`) now accepts an external PostgreSQL URL with the fixed PassiApp/Cookies identity, rejects contract `run`/synthetic database/query/fragment, tolerates UTF-8 BOM, and passed a real PostgreSQL smoke (`/passiapi/api/status` 200, anonymous `Admin/GetUsers` 401, no contract variables). Mail HTTP production config (`PASSI_MAILLER_POSTGRES_URL` + `PASSI_MAILLER_CONFIG`) rejects contract run/synthetic database/query/fragment, tolerates UTF-8 BOM, and passed a real PostgreSQL smoke (`/health` 200, anonymous `/api/accounts` 401, no contract variables); production send returns 503 and stays on .NET SMTP. OIDC production config now accepts HTTPS/loopback issuer + JWKS, Redis, absolute PKCS#8 signing key, optional `PASSI_OIDC_POSTGRES_URL`, and `PASSI_OIDC_METADATA_KEY_ID`; a production-mode smoke consumed a real ServiceStack Redis authorization code and returned 200 with access/id/refresh tokens, while discovery/JWKS returned 200 with the configured issuer/key. OIDC logout/check/login remain .NET, and the PostgreSQL client lookup is not yet smoke-tested. `PASSI_PRODUCTION=1` now fails startup on any `PASSI_CONTRACT_*` variable. The production route switch and production configuration for News/SmartHome/MCP plus OIDC logout/check/login remain.

Mail six-operation foundation pairs pass: read15 `1a9595bdcf35485f94160e4962115a03` (.NET3.4s/Rust1.4s), mutation37-request workflow `88a8fb3de1764ad28a4ff12b191df613` (.NET4.8s/Rust1.9s). Health and account list/detail/create/update/delete use real database-backed cookie authentication and identical cloned baselines. All existing rows remain exact; default resets roll back on varchar failure, selected fresh-owned accounts/children are removed, and replay/foreign targets remain protected by fixture ownership checks. No external mail or provider runs. Type-error assertions establish field/content-type/status but not complete malformed-JSON diagnostic equivalence. Cookie renewal/refresh/chunks, body/media edges, account concurrency and production hosting remain gaps.

Core runtime union **3883/5471 (+197 from WebLogin; +226 since3657)** is reproduced in the final32 login pair runtime-source-line-union.json (3805 historical six-assembly hits minus139 migration lines plus217 added-library hits). Mail is **separate488/1761** unique covered lines across its four pairs, baselinev1 **1761lines/498branches**; no cross-service sum. Read170/1761 lines19/498 branches; mutation213/1761 lines33/498 branches. Initial Mail1868/514 reports are preserved; the new denominator excludes schema initializer107lines/16branches and migration sources per user scope. The generic baseline writer's new optional source-root/scope parameters preserve core defaults; both manifests verify unchanged. Artifact audit:45 retained pairs/90TRX, identical target names, all passed/no skips. Context22 post-login regression9313872055e242d2b1bf8d42c7f9e8cd passes; Identity23 post-login regression026251f41410450caac9d0becaa10ce3 also passes. WebLogout24 final regression9bf2445c14504d68889929abb9c92b04 passes after32. One graph refresh follows the coherent final gate; previous clustered reports remain stale.
Historical Mail foundation reference (superseded by the paired evidence above): read15 passes96198c1539a74d5f943cd6185234687b and account mutation workflow37requests passes67d433beed6247d889be7ca158dbd3b0. Real fresh-empty schema initialization, current EF timestamp behavior, real DB-backed Cookies and exact full SQL comparisons pass without production changes. Separate Mail runtime baselinev1 is **1761 lines/498 branches**, excluding DatabaseInitializationService and migrations per user scope; initial1868/514 reports remain historical. Read suite170/1761 lines19/498 branches; mutation213/1761 lines33/498 branches. Core5471/1774 remains separate. These references add no operation credit until identical Rust pairs pass.

Current authentication milestone (2026-12-04): **80/101 bounded operations**, incomplete. OIDC GET/POST logout now have final297 regression `c6fce7084ccb47239f105336df2a4ec6`, residual30 pair `af3ca90e48b740e59f3dc736f8834784` and scalar inbound-mapping298 pair `1047b1a631e740f38327535e1915bbf6`. Real .NET-first cases cover unknown/many claims, exact 17/33-claim tie permutations and UTF-16 ordering, plus all73 pinned IdentityModel8.23 inbound aliases and actual UserInfo projection. Rust uses the comparison-overload .NET introsort and preserves upstream MIT notices. Independent review found no material covered defect. Alias arrays/objects, nested actor JWT, heap equal-key permutation and full hosting remain unverified. Supplemental29 library tests, strict all-target Clippy and package formatting pass; the separate five-test Windows launch denial remains unresolved, not a test assertion failure.

Deterministic DeleteDevice same-secondary-link pair `6956bdd901184043907e92f10731e357` passes one shared workflow: database blocker ancestry proves both requests reached DELETE before release, then one200/one exact EF-style500 and only the owned link is removed. Rust now checks affected rows and rolls back that loser. Existing32 regression `4ab37095ddbd4cbdb5035cf411b742a6` passes; primary-update/physical-cleanup and other races remain gaps. The case adds evidence, not an operation.

WebApp POST logout and GET callback/logout pair `webapp-logout-parity-9ba6a2848ac64486ba8e5f1a9188ac77` passes24 (.NET19.5s/Rust2.2s), after frozen reference `05e0708118cf4d7e99cfad8bfcdd579d`. Real cookie/CSRF validation, exact empty MVC400, local return URL/form fallback, signout cookie/cache headers and callback-without-signout are checked with immutable stores. Retained old cookies remain usable; no server revocation is invented. Actual Startup diagnostic `045abfda2dfd4111a0624a07f81c822f` observes singleton MemoryDistributedCache; selected hosts explicitly register that real provider. The earlier no-cache hypothesis failed and was corrected, not hidden. Cache registration origin/full Startup, aged renewal, multipart/duplicate-form extremes and complete request-principal lifecycle remain gaps.

Available runtime union **3686/5471 (+29 from3657)** is reproduced in the WebLogout pair's `runtime-source-line-union.json`:3608 historical six-assembly hits minus139 migration lines plus217 added-library hits. OIDC/Auth gates themselves left3657 unchanged. WebLogout suite179/5471 lines27/1774 branches; mapping298 suite168/5471 lines51/1774; final297 suite227/5471 lines76/1774; concurrency suite474/5471 lines31/1774. Baselinev2 remains unchanged; branches are not summed. Machine ledger audits37 retained pairs/74 TRX with identical names and no skips. Mail retains a separate unmeasured denominator until its reference gate. Scheduler remains paused; continuous larger batches continue into WebLogin and isolated Mail foundations, with one AST refresh after this coherent batch. All resources/evidence remain retained.

Historical small controller checkpoint (2026-12-04): **76/101 bounded operations** after public Admin GET Logout and WebApp GET Status. Frozen references 164cfb6baba64a6cb454908cb2fca3ac (14) and 4ca1d39030874765a4390f22394ccab3 (15) passed unchanged. Pairs admin-logout-http-parity-15055660429f4b91aa201d06f3488f92 (.NET20.0s/Rust2.6s) and webapp-status-parity-82e5f84324ee4afaa72a7d7ee33c7973 (.NET19.0s/Rust1.9s) pass identical cases. Admin expires only parsed request cookies with Secure/path=/ and redirects to literal /; the same real protected ticket remains usable. Full public-table snapshots remain unchanged. WebStatus is public empty200, with selected legacy-MVC unsupported-method404 and immutable News/key rows.

Existing Admin64 regression6e08c568fa004a028f0b4bcb19a4d8d1 (.NET20.9s/Rust2.9s) and WebIdentity23 regression4e56b3d1f6614cadb4436d88722ce3a5 (.NET19.2s/Rust2.1s) pass. Future Admin runner measurement now uses runtime baselinev2; historical settings/evidence remain intact. Retained failed Web pair2967ac59cfab4bdeafae901f4f6fa363 passed its .NET15 but failed Rust startup before cases because PowerShell SetEnvironmentVariable(name,$null) preserved an empty Admin variable. A direct isolated probe confirmed NullString.Value removes it; runner clear/restore was corrected without changing HTTP expectations. Generic Auth/device/account runners receive the same environment correction at the next reference gate.

Measured Admin14:494/5471 lines46/1774 branches; WebStatus15:83/5471 lines13/1774; Admin64:510/5471 lines50/1774. Available runtime union **3657/5471 (+41 from3616)**, from3579 six-assembly hits minus139 migration lines plus217 additional-library hits. This includes newly measured existing Admin library paths, not solely new endpoint code. Canonical union: webapp-identity-parity-4e56b3d1f6614cadb4436d88722ce3a5/runtime-source-line-union.json. Eleven runtime assemblies exclude migrations; mail/SampleApi remain unmeasured, branches not summed. Independent review found no material covered defect. Malformed/quoted/multiheader cookie parsing, aged-cookie renewal/key refresh, HEAD, full Startup/fallback hosting remain explicit gaps; WebStatus Rust does not currently run cookie authentication. Previous five-test Windows executable launch blocker remains unresolved, not a test assertion failure. Continue deterministic DeleteDevice concurrency and OIDC residual30 as the same larger authentication milestone; one graph refresh follows those final gates. Last completed AST refresh:152861 nodes/413519 edges, no clustering; full clustered reports remain stale.
Auth lifecycle milestone (2026-12-04): five additional bounded operations bring shared-contract evidence to **74/101**; migration remains incomplete. POST Auth/UnlinkDevice, POST Auth/DeleteDevice, DELETE Auth/Delete, POST SignUp/Delete and POST SignUp/DeleteConfirmation operate only on fresh manifest-verified fixture records in isolated PostgreSQL/Redis. Explicit user approval permits those owned removals; baseline rows, sentinels, physical/shared devices unless specifically owned and unused, files and containers remain preserved. No real email, provider or device calls occur.

Device32 reference800ad3c9570142dabd61dc5288634db6 and paira47097278be5454fa67bde4f49e4c464 pass (.NET63.0s/Rust14.8s). Two initial reference failures (2cf599c255e84342b9026c80e39d6f6b,106b710f22654f6a89f5569b11be545b) characterized empty/space UnlinkToken as Required followed by StringLength; only those provisional error arrays changed. SQL/cache assertions stayed exact. Real atomic Redis consumption, token hash/codec/expiry/replay, primary replacement, audit fields, stale links, shared-link/primary-only retention and physical cleanup are covered. Two concurrently dispatched requests consume one grant once; this does not prove simultaneous server-side SQL execution. Supplemental cached-null/property-casing reference795a3aeb4d7942db82af5fd0108f9f60 and pair23b14ab349d0422f84508a1c8b96990b pass (.NET27.5s/Rust2.9s); Rust preserves arbitrary property casing and consumes cached null as invalid.

Account43 reference390c2dc59abf44bdba11b79a6b11669c passes42.5s. Initial pair3304c29568f94e249c9104a3a8e7a872 and final ownership-strengthened pair55574ef2cff94450ad4d37ffd0c6b7e9 pass (.NET27.5s/Rust13.4s). Full public-table/raw-cache snapshots independently verify exact parent/child removal and retained device/sentinel/cache state. Direct deletion preserves four independent bulk statements; confirmation wraps them in a transaction. Confirmation selects the first matching invitation before checking nullable TryCount, without adding purpose/age restrictions, then preserves the source email-to-Guid-to-first-user lookup. A pre-request GUID guard restricts that second lookup to the owned parent. Request-code replacement commits before a separate connection verifies the invitation and publishes a retained local receipt; controlled delivery failure leaves committed state. The chained test consumes the actually delivered code, then proves replay rejection. This local recorder is an explicitly guarded contract adapter, not production email delivery.

Existing ordinary Auth/public regression844 passes both targets in http-parity-791d51e5da304ec0becba43529b2d02c (.NET43.5s/Rust31.0s), excluding all seven destructive test categories outside dedicated modes. Retained first attempt21a043c193764a8db937c6de69a40349 passed843/844 but observed PTTL901112ms against the existing901000ms upper bound; unchanged retry passed. This is an unexplained transient TTL deviation, not an established clock-skew diagnosis; no assertion was widened. New ordinary Auth runs use runtime baselinev2, while historical reports/settings remain intact.

Measured suites: Device32 **618/5471 lines,69/1774 branches**; Account43 **639/5471,33/1774**; cached2 **523/5471,39/1774**; ordinary844 **1277/5471,161/1774**. Reproduced available runtime union **3616/5471 (+338)**:3569 six-assembly hits minus139 migration lines plus186 additional-library hits. The latter includes newly measured existing Auth paths, so the union gain is not a count of newly ported code. Canonical evidence: BackendContractTests/TestResults/http-parity-791d51e5da304ec0becba43529b2d02c/runtime-source-line-union.json; reconciliation script .codex-remote-attachments/reconcile-auth-lifecycle-runtime-coverage.ps1. Baselinev2 remains unchanged; eleven core runtime assemblies exclude migrations, mail/SampleApi are unmeasured, measured fixture execution is included and branches are not summed.

Supplemental verification:34 Rust tests passed and6 store-dependent tests remain explicitly ignored; strict all-target Clippy and formatting passed. Five http_compatibility tests could not execute: Windows denied launch/read of the shared-target executable, then also denied a freshly compiled isolated-target executable (verification-d8da1a9028154771b90c1944d9a28f40). Both builds succeeded; this is a retained OS execution blocker, not a failed test assertion or a full cargo-test pass. No security settings, permissions or unknown processes were altered.

Independent review found no material covered defect. Residual gaps include transient SQL execution-strategy retries, forced partial failures/restoration, same-row DeleteDevice races/EF affected-row concurrency, tied ordering/duplicate GUIDs, malformed cached defaults/coercions/case-colliding duplicates, broader binding/Unicode behavior and production delivery/hosting. Direct account deletion and postcommit device cleanup are not newly claimed atomic. Scheduler remains paused; continuous larger batches use focused gates, one relevant final regression and one AST --no-cluster refresh. Next: Admin logout and WebApp status, then remaining existing-auth gaps and separately scoped mail workflows.
Fixture-owned deletion milestone (2026-12-04): four additional bounded operations bring contract evidence to 69/101; migration remains incomplete. The user's explicit permission covers only freshly created, verified test-owned records in isolated PostgreSQL/Redis. Existing baseline rows, sentinels, files, containers and resources remain preserved. No real provider/device/notification calls occurred.

News reaction DELETE and admin-post DELETE pass17 shared cases, pair92f2b9b2f8cc4a1ea708b0a38ce99433 (.NET20.9s/Rust3.2s), after frozen reference0dfba9f0dcae41a78402fd3a16abd0ee. Both hosts start from the same binary database baseline; per-case ownership manifests and immediate target-ID/absent-slug checks bound removals. Exact full posts/reactions/keyring snapshots verify only the selected tuple or parent/children disappear; replay, draft visibility, admin/anonymous/member and CSRF behavior remain exact. Existing reaction PUT workflow still passesd0dc6450363349fcbd70b96295e22185 (.NET20.6s/Rust3.0s).

Direct registered-client DELETE passes15 shared cases under Default (df61a9685a3646d7bef183b45b4d3f32), Configured (95ea93df921d4510af39f50634c23a3f), Whitespace (7b59bd596af546a6adf849686fbd3875) and EmptyList (f19ccf65255f406787d54aed974012be). Frozen initial reference68452d13cf7448d39f599b71ee1935c5. Fresh ID/owner manifests protect every pre-existing registration; exact all-column RegisteredClients snapshots verify owned removal/replay, foreign/unknown non-disclosure, authorization and independent-target concurrency. Dedicated mode requires explicit scope and a matching guarded resource record; ordinary inherited categories exclude these cases. Existing client regression 231 cases fcbf2311a00e4cf0bd1b6bd62feedda3 (.NET20.1s/Rust12.1s) passes. Its historical runner retains the legacy411/15840 lines82/1298 branches scope including migrations; that denominator is not the runtime baseline and this report is not added to the new union.

OAuthClients BFF DELETE passes25 focused shared cases, pairdca6679f295840a7ae6f5a8d69e4a853 (.NET65.4s/Rust39.0s), after frozen reference4c3cc7dd4cf7443484ef9d3b47598a00 (56.4s). Owned loopback responders/journals prove bodyless DELETE, escaped IDs, saved-token projection, CSRF/auth order, exact statuses, ten retries,301/302/307/308 preservation,303 conversion to GET and authenticated restart. These are synthetic receipts, not proof of actual provider deletion/idempotency. Full332-case combined regression oauthclients-bff-read-parity-9159ec7fb9cc482886a60ba83e1d66fa (.NET288.6s/Rust272.4s) passes, retaining all prior307 cases. Independent fixture/implementation review found no material covered defect. Rust39 pass/6 ignored, strict all-target Clippy and package formatting pass.

News suite230/5471 lines43/1774 branches; directDefault170/5471 lines34/1774 branches; focusedBFF169/5471 lines40/1774 branches. Reproduced runtime union3278/5471 (+31), from3392 historical six-assembly hits minus139 migration lines plus25 added-library hits; baselinev2 unchanged. Canonical union evidence: oauthclients-bff-read-parity-9159ec7fb9cc482886a60ba83e1d66fa/runtime-source-line-union.json. Eleven core runtime assemblies exclude migrations; mail/SampleApi remain unmeasured, branches are not summed.

Residual gaps: same-row delete/ownership races and EF optimistic concurrency behavior, forced rollback/failure envelopes, exotic route/form/visitor/rate behavior, unrelated Identity tables/Redis and issued-token revocation. Completed snapshots establish parent/child removal, not a proof of cascade mechanism or failure atomicity. BFF transport cookie-jar/deadline/encoding and request-principal lifecycle gaps remain as previously documented. Continue with the fixture-owned unlink/device/account workflows in a larger reference-first batch; no scheduler waits. One AST --no-cluster refresh follows this milestone; existing clustered reports remain the last full snapshot and may be stale.




Independent operation-ledger audit reconciles all101 inventory entries and58 retained target TRX reports (29 passing pairs, zero skips); enrollment was already credited and is not counted again. Noncompiled follow-on fixtures remain staged, not verified. Scheduler remains paused; work continues in larger coherent batches with focused gates, one final relevant regression and one AST refresh per milestone.


SmartHome BFF milestone (2026-12-04): all seven WebApp operations pass52 identical shared HTTP cases, [smarthome-bff-parity-bd2138071592477ea9054c758400e0ee](../BackendContractTests/TestResults/smarthome-bff-parity-bd2138071592477ea9054c758400e0ee) (.NET32.0s/Rust12.9s). Frozen reference6dcdbe6f779d4b4dbf38e014ff659745 passed31.4s. Initial reference392a9c947879418a8641189165c63de9 retained27 passes/25 provisional header failures:24 forwarded ContentResult responses use application/json without charset, and known-length4097 produces empty413 without content type/cache/Pragma/correlation. Corrected exact expectations passed before implementation. Bounded operation credit65/101; migration remains incomplete.

Covered operations: GET /api/smarthome/csrf, /access and dashboard; POST /homes, /homes/{homeId}/enrollment, /revoke and /devices/{deviceId}/power. These are WebApp BFF operations, distinct from earlier direct PassiApi endpoints. Real persisted Cookies/access tokens and independently .NET-validated antiforgery bind all writes. An owned HTTPS stub records exact verbs/Guid normalization/device escaping/raw JSON bytes/content type/saved bearer and omitted browser credentials. Append-only receipt journals and complete database/config snapshots remain unchanged. CSRF issuance requires exactly upstream200; statuses are relayed without retry, redirects become502, abort/ten-second timeout produce one receipt. Monotonic9–20s assertion proves the timeout elapsed; it does not prove whether a real remote write committed. Known-length4096 succeeds and4097 fails; invalid CSRF precedes malformed JSON.

Rust uses a separate HTTPS transport with no proxy/cookies/redirects/retries, a ten-second deadline through response-body read and a configured synthetic certificate as its sole trust anchor. The .NET fixture additionally pins the exact peer leaf; broader chain/leaf equivalence is not established. No global trust changes, real device/provider calls or deletion occurred. Independent review found no material covered defect. The additive antiforgery response shape preserves22 NewsContext cases on both targets: news-context-parity-84ead37766844dcdad385b88adb6e9c1 (.NET22.6s/Rust2.4s). Rust39 pass/6 ignored, strict all-target Clippy and package formatting pass. OAuth transport/binder behavior was unchanged; its prior307-case evidence remains applicable.

Suite132/5471 lines41/1774 branches; reproduced available runtime union3247/5471 (+42), from3361 historical six-assembly hits minus139 migration lines plus25 added-library hits. Baselinev2 unchanged; reconciled evidence files retained with final pair. Eleven core runtime assemblies exclude migrations; mail/SampleApi remain unmeasured, branches are not summed. Source and concise docs are frozen for AST graph refresh using --no-cluster: graph.json relationships/manifest update, while community/HTML/report outputs remain the last full clustered snapshot (validation milestone151656 nodes/402853 edges/2814 communities) and may be stale until a later full rebuild.

Explicit gaps: valid-CSRF malformed/unsupported/empty request bodies in this new controller; broader request/response charset/BOM semantics (HttpContent.ReadAsStringAsync differs from RestSharp); form/chunked limits, exotic route/Guid/device grammar, actual request cancellation and authentication lifecycle, TLS negative/certificate-rotation cases and real remote write atomicity. Next coherent batch covers deletion only of verified fresh fixture-owned News records under the user's narrow approval; existing records/files/containers/resources remain preserved. Continue without scheduler waits, with focused gates and one final regression/AST refresh per milestone.

OAuthClients BFF request-validation milestone (2026-12-04): full307 shared cases pass [oauthclients-bff-read-parity-125e9528189547e3b7073f0320101c0c](../BackendContractTests/TestResults/oauthclients-bff-read-parity-125e9528189547e3b7073f0320101c0c) (.NET252.8s/Rust235.5s). All249 prior cases remain. Frozen34 encoding reference e6ca7ec9b98b49c98be1079367c46d7d and pair83e751b6f433415e989b63781472c056, plus frozen24 binding reference852f8ea713874e408ceb9e2da8cb3a98 and pairbbcd179c30c84e92aa26a4229dfe66a3 establish the added58 cases. Intermediate283 pair a61b536e097e49458a79f39bf5a6092c also passed. Operation credit remains58/101; migration is incomplete.

POST/PUT now preserve raw JSON across supported UTF8/strict UTF16LE and quoted/unicode aliases, strip the characterized initial BOM, reject unsupported encodings before parsing/authentication, and reproduce observed invalidUTF8 validation and unhandled malformedUTF16 responses. MVC's actual configured nesting limit is32, including quoted structural characters; bounded comments/trailing commas/extra roots/escape/leading-zero diagnostics are pinned by literal shared expectations. Initial reference d476c47ba789466f9f53bb3e069abe04 retained16 passes/8 provisional depth64 failures before correcting to observed32. Initial Rust pair c196ddb644a14276add90804b1bffc1a retained20 passes/4 trailing-comma diagnostic failures; generic parser-position/closing-token classification fixed these without changing frozen expectations. Full byte-forwarding/receipt and immutable database assertions remain.

Independent review found no material covered defect. Rust39 tests pass/6 ignored, strict all-target Clippy and package formatting pass. Suite174/5471 lines,42/1774 branches; reproduced available runtime union3205/5471 unchanged (3319 historical hits minus139 migration lines plus25 added-library hits). Baselinev2 verifies unchanged; source-line-union.json and runtime-source-line-union.json are retained in the final evidence directory. Eleven core runtime assemblies exclude migrations; mail/SampleApi are unmeasured and branches are not summed. No line gain or whole-backend completion is claimed.

Residual gaps: combined malformed-and-overdepth streaming error precedence, other syntax diagnostics, complex request charset grammar, eager UTF16 versus streaming exception precedence, form fallback, upstream cookie jar/deadline races and authentication lifecycle. Next substantive batch is all seven WebApp SmartHome BFF operations using real cookies/CSRF and owned pinned HTTPS dependencies; its distinct no-retry/no-redirect transport and response decoding must be established separately.

Execution preference: scheduler remains paused; continue directly in larger coherent milestones, with focused reference/pairs during implementation and one final full regression/graph refresh per milestone. User explicitly authorized deletion of test-owned records only in isolated PostgreSQL/Redis for later delete/unlink suites. Every such test must establish fresh fixture ownership; existing records, files, containers and resources remain preserved. No destructive tests were executed in this milestone. Historical no-delete checkpoint statements remain historical evidence, superseded only by this narrow permission.
OAuthClients BFF whitespace and body-redirect checkpoint (2026-12-04): full249-case pair oauthclients-bff-read-parity-35bdb0cb9a5a4c56956b9b614dff7eec passes (.NET251.4s, Rust234.7s), preserving all213 prior cases. Frozen14 whitespace reference c3592f9cee434358928f10628a993475 passed19.7s and focused14 pair ab4c68bce7ab4276bfe48612bfe775d1 passed both targets. Frozen22 body-redirect reference55bda5b8c07542b18f38a9c612c683a7 passed55.9s. Initial reference d6108a8a03a942fa8fcb205e1213f5c3 retained20 passes and two provisional mixed-chain failures; raw receipt journals and official RestSharp114 source established the corrected expectations before Rust implementation. Bounded operation credit remains58/101; migration is incomplete.

Rotation now reproduces MVC whitespace-to-null argument evaluation after CSRF/form validation and before controller authentication/saved-token checks. ASCII space, NBSP and EM SPACE return the selected reference host's empty500 without content type/correlation, including anonymous/malformed/empty-token identities; invalid CSRF still wins with400. Nonblank spaced identifiers, ZERO WIDTH SPACE and FEFF preserve exact escaped paths. These observations do not establish production exception-handler coupling or every Unicode whitespace case.

Body-bearing POST/create and PUT/update redirects now have independent raw-byte/content-type/method/path/port/authentication oracles and append-only synthetic receipt journals. POST301/302 converts to GET while PUT retains its body;303 converts both,307/308 preserve current methods. Cross-origin forwarding strips the saved bearer, outer retries restore original method/body/authentication,400 stops and503 retries. A mixed307/303/308 chain exposes RestSharp114's per-hop original-content reconstruction: the conversion to GET drops the body, but the subsequent GET-to-GET redirect restores original JSON and its content type. Rust now reproduces this observed behavior rather than permanently dropping content. Exact response status/body/headers and complete unchanged PostgreSQL snapshots remain checked. Journals prove synthetic receipt/repetition, not real provider writes or idempotency.

Independent fixture and implementation review found no material covered defect. Rust39 tests pass,6 ignored; strict all-target Clippy and package formatting pass. Suite coverage remains174/5471 lines and42/1774 branches. Reconciliation reproduces3205/5471 available runtime lines unchanged, from3319 historical six-assembly hits minus139 migration lines plus25 added-library hits. Baselinev2 verifies unchanged; source-line-union.json and runtime-source-line-union.json are retained. Eleven core runtime assemblies exclude migrations; mail and SampleApi remain unmeasured, branches are not summed. Source and six checkpoint documents are frozen for graph refresh.

Known gaps remain request charset/BOM/invalid encoded input, nesting limits/other malformedJSON diagnostics, form fallback, upstream cookie-jar persistence, deadline/failure races, exotic redirect/route grammar and authentication lifecycle. All non-deleting OAuthClients BFF operations are represented, but this is bounded contract-harness evidence using owned loopback upstreams, not production readiness. Next authorized slice characterizes POST/PUT request charset/BOM with exact raw-byte reference assertions, including quoted/unsupported charset and bounded malformed input. No DELETE, real provider calls, notifications or deployment; all data/resources and failed evidence are retained.
OAuthClients BFF update checkpoint (2026-12-04): PUT /api/oauthclients/{clientId} passes38 frozen shared reference cases and full213-case pair oauthclients-bff-read-parity-3b677c33453f42528246047163a7dae3 (.NET214.3s, Rust197.9s). Final reference dc865a2ac6f448f6a105946925ffcca9 passed37.7s. Initial reference9ef8ec70a2844f81b5037b60f0437132 retained36 passes and two provisional whitespace-identifier expectation failures; only those expectations were corrected from source and observed .NET behavior before Rust implementation. Bounded operation credit advances to58/101; migration remains incomplete. No real provider updates, row/resource deletions or deployments occur.

The fixture proves exact PUT method, raw JSON bytes/content type, saved-token forwarding, omitted browser credentials/query, repeated synthetic receipt journals, status/body and unchanged complete PostgreSQL state. Mixed-case/punctuation/Unicode identifiers, preserved uppercase/lowercase encoded slash and invalidUTF8 partial-prefix resumption are checked by literal upstream RawTarget expectations. Null/array/string/large-number/duplicate-key roots preserve original JsonElement text. Authentication/saved-token denials and CSRF-before-binding-before-controller-auth precedence remain asserted, including malformed/empty/unsupported anonymous input. A whitespace-only clientId binds to null in the actual nullable-disabled MVC controller; Uri.EscapeDataString(clientId) is evaluated before Forward, yielding an unhandled500 even anonymously after validCSRF/JSON. The selected reference host returns empty500 with no content type or correlation header; Rust reproduces that characterized host behavior. Production exception-handler/fallback coupling is not established by this strippedhost test.

Rust shares the proven raw JSON binder between create and update, retaining create defaults and choosing PUT plus the escaped bound identifier only for update. Blank-identifier failure occurs after binding and before controller authorization. Independent fixture/implementation review found no material covered defect. The full213 suite preserves all175 prior cases; Rust39 tests pass,6 ignored, strict all-target Clippy and formatting pass. Suite coverage is174/5471 lines and42/1774 branches. Reconciliation reproduces3205/5471 available runtime lines (+1), from3319 historical six-assembly hits minus139 migration lines plus25 added-library hits. Baselinev2 verifies unchanged and runtime-source-line-union.json is retained. Eleven core runtime assemblies exclude migrations; mail and SampleApi remain unmeasured, branches are not summed. Source and six checkpoint documents are frozen for graph refresh.

Remaining gaps include body-bearing PUT/create redirects (PUT301/302 preserves method unlikePOST), requestcharset/BOM/depth/other malformedJSON, formfallback, combined invalid route/body and broader Unicode whitespace, cookie persistence/deadline/authentication lifecycle. Review identified related rotation whitespace behavior as a likely remaining discrepancy: its action also evaluates EscapeDataString before Forward, while current Rust rotation still forwards escaped whitespace. Next work is .NET-first characterization/fix of that bounded rotation edge, then body-bearing redirect cases; no broad parity claim is made. DELETE remains excluded and all evidence/data/resources are preserved.
OAuthClients BFF create checkpoint (2026-12-04): POST /api/oauthclients passes42 shared reference cases and the full175-case BFF regression pair oauthclients-bff-read-parity-5ddd4ac57ce044ebb4f6d25ed7a7fa67 (.NET195.2s, Rust179.2s). Frozen42-case referencec160ce2dbb454edc81e5833f6daf6de6 passed37.5s, with all provisional literal expectations unchanged. Bounded operation credit advances to57/101; migration remains incomplete. Only owned synthetic loopback upstreams receive requests; no real client/provider is created and no data/resource is deleted.

The shared fixture independently verifies JsonElement's acceptance of object/array/string/boolean/null/number roots, raw1e+02/-0/1e400 lexemes, duplicate property names/order, escaped and literal Unicode, interior whitespace preservation and exclusion of outer whitespace. Captured raw request bytes and application/json; charset=utf-8 prove no JSON reserialization. text/json and application/*+json inputs forward as application/json. Real cookie/DP/saved-token and identity-bound antiforgery cases pin CSRF-before-binding-before-controller-auth order: malformed bodies with invalid CSRF get plain400, validCSRF malformed/empty/unsupported bodies fail binding even anonymously, while validJSON with unavailable authenticated saved token gets401. ExactProblemDetails, response headers, status/body and unchanged full database snapshots are checked. Synthetic append-only receipt journals record actual request bodies before responses/aborts, proving exact repeated POST receipts for503 retries and transport exhaustion. These receipts do not assert real provider idempotency.

Rust adds the create route and borrowed RawValue validation, retaining the validated root's original text instead of serializing a generic JSON value. Saved access token is captured before asynchronous body processing; CSRF, media/body binding and controller authorization preserve the characterized order. The existing forwarding loop optionally carries a body, restores it each outer retry and removes it when redirect method conversion changes POST to GET. Existing bodyless callers remain unchanged. Body-bearing redirects are structurally supported but not established by this checkpoint. Independent fixture/implementation review found no material covered defect. The full175 regression preserves all133 prior cases. Rust39 tests pass,6 ignored; strict all-target Clippy and formatting pass.

Measured suite coverage is173/5471 lines and42/1774 branches. Reconciliation reproduces3204/5471 available runtime lines (+2), from3318 historical six-assembly hits minus139 migration lines plus25 added-library hits. Baselinev2 verifies unchanged and runtime-source-line-union.json is retained. Eleven core runtime assemblies exclude migrations; mail and SampleApi remain unmeasured, branches are not summed. Source and six checkpoint documents are frozen for graph refresh. Remaining gaps include request charset/BOM/invalidUTF8,64-level .NET nesting versus serde's default limit, whitespace-only/trailing-root/other malformedJSON diagnostics, forms, body-bearing redirects, upstream cookie persistence/deadline races and authentication lifecycle. PUT /api/oauthclients/{clientId} is the next bounded non-deleting slice; DELETE remains excluded.
OAuthClients BFF POST-redirect checkpoint (2026-12-04): full133-case parity passes oauthclients-bff-read-parity-10c7c521c1d04134bd2074b41f8c140b (.NET177.1s, Rust160.8s), after frozen18-case reference66df82ebd2fb4c0eb5b32cd07d5f825b (66.6s). All new literal expectations passed unchanged. Existing Rust redirect code already matches this bounded reference, so no Rust implementation change was needed. Independent fixture and implementation review found no material covered defect. Bounded operation credit remains56/101; migration is incomplete.

The new shared partial fixture covers301/302/303 converting POST to GET and307/308 preserving POST, on both same-origin relative redirects and a second explicitly owned loopback origin. It checks exact ordered methods, raw paths, ports, omitted bodies/browser cookies/CSRF, bearer removal after the first hop, shared trace, retry restart with original authenticated POST, terminal400/503 behavior, unsupported300/missing-Location302, the50-follow limit with510 POST receipts across ten attempts, and a mixed307/303/308 chain preserving the current GET method and query. Exact status/body/content type, correlation, absent response Location/Set-Cookie and unchanged complete PostgreSQL snapshots remain asserted. Append-only retained journal attachments independently record and verify every synthetic POST receipt, including retries; this proves repeated stub effects, not real provider secret mutation or idempotency. Only owned loopback dependencies are contacted; nothing is deleted.

The full133 suite retains all115 prior cases. Its measured coverage is171/5471 lines and41/1774 branches. Reconciliation reproduces3202/5471 available runtime lines unchanged (3316 historical six-assembly hits minus139 migration lines plus25 added-library hits); runtime-source-line-union.json is retained and baselinev2 verifies. Eleven core runtime assemblies exclude migrations; mail and SampleApi remain unmeasured, and branches are not summed. Rust build passed in the pair; unchanged implementation retains prior39-pass/6-ignored unit and strict Clippy/fmt evidence rather than claiming a new run. Source and six checkpoint documents are frozen for graph refresh.

Remaining gaps: upstream cookie-jar persistence, actual redirect-chain deadline/failure races, other encoding/URL edge cases, rotation form fallback/malformed forms/duplicate CSRF and authentication lifecycle. Redirect forwarding of a nonempty POST body is not established by this bodyless rotation suite. Real external destinations, real secret rotation and its idempotency are outside contract-harness evidence. Next smallest non-deleting operation is BFF POST /api/oauthclients create with JsonElement body binding and controlled synthetic upstream receipts; PUT update remains later. No DELETE or real provider action is authorized by this checkpoint.
OAuthClients BFF route-decoding checkpoint (2026-12-04): full115-case parity passes oauthclients-bff-read-parity-9de3ce0aa1f044b1b33d540a4943c226 (.NET131.8s, Rust114.6s), after frozen41-case rotation referencecbbcff0d85864bc299e159589f8b78a8 (55.6s). Initial40-case referenceb6c35fbbbf9247e7bb3773cb9966b97e passed56.1s. All twelve new raw-path expectations passed unchanged before Rust implementation. This closes the prior rotation checkpoint's encoded-slash and invalidUTF8 escape differences for the characterized paths; bounded operation credit remains56/101.

Cases distinguish uppercase/lowercase encoded slashes, once-decoded literal percent escapes, invalid leading bytes, overlong encodings, invalid continuation followed by valid ASCII, UTF16-surrogate and above-Unicode scalar encodings, truncated multibyte prefixes, and later valid UTF8 both immediately after an invalid lead and after a partially valid prefix. The fixture supplies the encoded route segment directly and asserts the exact captured upstream RawTarget,200 body/content type, request correlation, saved-token POST/no-body/no-browser-cookie behavior and unchanged database state. Rust now decodes only complete UTF8 scalar sequences while preserving encoded slashes and invalid escapes as literal route text, then performs the controller's component escaping exactly once. Failed prefixes do not prevent subsequent valid sequences from decoding. The decoder is scoped to this BFF operation; no global URL behavior changed. Official Kestrel10 PathDecoder and Shared/UrlDecoder underpin the implementation, and independent fixture/implementation review found no material covered defect.

Remaining route gaps include null escapes and their transport-level response, raw nonUTF8 request bytes, encoded static route segments, dot-segment normalization and malformed-percent normalization by the HTTP client. Form fallback/malformed forms, duplicate CSRF headers, POST redirects, request authentication lifecycle, upstream cookies, actual timeout limits and uncharacterized response encodings remain explicit. No real provider is contacted, no rows or resources are deleted, and client create/update are not credited. Full-suite measured coverage remains171/5471 lines and41/1774 branches; reproduced available runtime union remains3202/5471 unchanged (3316 historical six-assembly hits minus139 migration lines plus25 added-library hits). Baselinev2 verifies unchanged and runtime-source-line-union.json is retained. Eleven core runtime assemblies exclude migrations; mail and SampleApi remain unmeasured, branches are not summed. Rust39 tests pass,6 ignored; strict all-target Clippy and formatting pass. The full115 suite retains all103 prior cases. Evidence/data/containers are preserved; source and six checkpoint documents are frozen for graph refresh.

OAuthClients BFF secret-rotation checkpoint (2026-12-04): POST /api/oauthclients/{clientId}/secret passes29 shared reference cases and the full103-case BFF regression pair oauthclients-bff-read-parity-5c02de41a97845e088dd8769539bc9e6 (.NET131.9s, Rust114.4s). Frozen29-case referencefa51536489f948f38c7631dc450ad242 passed56.1s after initial27-case referencea68046d03ce54c98814bddf9a4015373 passed55.7s. All literal expectations passed unchanged. Bounded operation credit advances to56/101; migration remains incomplete. The operation contacts only the configured owned synthetic loopback stub, never a real provider, and performs no local database mutation or deletion.

The fixture proves real Data Protection cookie/saved-token authentication and real .NET antiforgery binding: anonymous, malformed, expired, unauthenticated, missing/empty saved-access-token and refresh-token-only identities fail without an outbound request after valid CSRF; missing/tampered/empty tokens, missing cookie and mismatched identity fail400 before forwarding. Anonymous or malformed authentication combined with missing CSRF also fails400, establishing rejection order. Legitimate requests use the real context endpoint and independent .NET token validation. Captured upstream requests prove exact POST, escaped mixed-case/punctuation/Unicode client identifiers, saved bearer only, no browser cookie/CSRF/incoming body/query forwarding and one trace across retries. Incoming malformed JSON or plain text is ignored by the route-only action. Exact200/201/204/400/401/403/503 status/body/content-type behavior and ten-attempt transport-exhaustion502 are asserted with bounded elapsed time; repeated requests are explicitly counted rather than assumed idempotent. Complete local database snapshots remain unchanged after every request and teardown.

Rust adds only the rotation route and shares the existing bounded response-decoding/retry pipeline with GET. It captures the saved token before asynchronous form work, checks CSRF before returning token authorization failure, re-encodes the client component, and sends an empty POST body. The generic redirect method transformation follows RestSharp114 source, but POST redirects are not covered by this checkpoint. Independent fixture/implementation review found no material covered defect. Remaining explicit gaps include form-token fallback/malformed forms on this route, duplicate CSRF headers, POST redirects, saved-cookie expiry during request handling, upstream cookie-container/deadline/invalidencoding gaps, and exotic route text. In particular broad percent decoding currently differs from Kestrel's encoded-slash preservation for %2F; invalid UTF8 route text takes an early400 path before the route's correlation insertion. These are known unverified route differences, not claimed parity. Client create/update and DELETE remain outside this slice.

Measured full-suite coverage is171/5471 lines and41/1774 branches. Reconciliation reproduces3202/5471 available runtime lines (+1), from3316 historical six-assembly hits minus139 migration lines plus25 added-library hits. Baselinev2 verifies unchanged and runtime-source-line-union.json is retained with the pair. Eleven core runtime assemblies exclude migrations; mail and SampleApi remain unmeasured, branches are not summed. Rust39 tests pass,6 ignored; strict all-target Clippy and formatting pass. The full103 suite preserves all74 accepted read/redirect/decoding cases. All evidence, synthetic data and containers remain retained. Source and six checkpoint documents are frozen for graph refresh.

OAuthClients BFF Content-Type checkpoint (2026-12-04): full74-case shared read/redirect/decoding parity passes oauthclients-bff-read-parity-eac3a4a3b3124464881f2c3ab15f4f13 (.NET99.5s, Rust77.7s), following frozen35-case decoding reference283ee81a355340409bff36d40df875c0 (19.5s). Initial32-case referencef3fc2abf1c5542f386ac964b1c6402a1 also passed. All thirteen new literal expectations passed .NET unchanged before Rust implementation. Bounded operation credit remains55/101; no endpoint or mutation was added.

The extension compares exact output UTF8 bytes for valid quoted semicolon and escaped-quote bait, quoted bait without a real charset, first duplicate charset precedence in both orders, mixed-case names/values with whitespace, name-only parameters, a name-only or empty quoted first charset followed by another charset, and latin1/ascii/unicode/unicodeFFFE aliases. Each request proves one upstream call and complete unchanged database state. Rust now scans the complete media-type/parameter grammar while retaining raw quoted values and ordered duplicates, replacing the incorrect semicolon split. A separate first-charset flag preserves null-value precedence. Existing mail/MIME normalization was unsuitable because unquoting values or collapsing duplicates changes the observed .NET contract. The four newly evidenced aliases use the existing corresponding decoders. This closes the previously recorded quoted-semicolon discrepancy for the covered cases; it does not claim complete media-type/Encoding compatibility.

The source basis is runtime10 MediaTypeHeaderValue.CharSet and NameValueHeaderValue.Find/GetNameValueLength: the first named parameter wins, quotes remain part of its value, and name-only parameters are accepted. Independent fixture/implementation review found no material covered defect. Remaining uncharacterized cases include malformed header grammar (empty unquoted values, trailing separators, control/nonASCII quoted bytes), duplicate Content-Type headers, other encoding aliases, malformed UTF16/32 data, encoded redirect/error composition, upstream cookie-container behavior, malformed/fragment/percent-encoded redirect semantics, actual deadline boundaries, response-read failures and authentication lifecycle. No write or DELETE behavior is credited.

Measured coverage remains170/5471 lines and41/1774 branches. Reconciliation reproduces3201/5471 available runtime lines unchanged (3315 historical six-assembly hits minus139 migration lines plus25 added-library hits); no coverage gain is claimed. Baselinev2 verifies unchanged and runtime-source-line-union.json is retained with the final pair. Eleven core runtime assemblies exclude migrations; mail and SampleApi remain unmeasured, branches are not summed. Rust39 tests pass,6 ignored; strict all-target Clippy and formatting pass. The full74 suite retains every previously accepted BFF case. All evidence, synthetic data and containers remain retained. Source and six checkpoint documents are frozen for graph refresh.

OAuthClients BFF response-decoding checkpoint (2026-12-04): full61-case read/redirect/decoding parity passes oauthclients-bff-read-parity-bc5d85d32baf47e8aed5a61782e6f02c (.NET94.5s, Rust77.5s), after frozen22-case decoding reference489bc790b5064df9a61afd14463e8e1b (20.9s). Bounded operation credit remains55/101. No endpoint was added, no database state changed, and all traffic remains on owned synthetic loopback services.

The fixture writes controlled raw response bytes without text middleware encoding, then compares the BFF response's exact UTF8 bytes, status and application/json content type. It deliberately does not use a text reader that might hide a leaked leading BOM. Cases cover missing Content-Type and charset, UTF8 BOM removal, BOM override of Latin1, UTF16LE/BE and UTF32LE/BE BOMs with supplementary Unicode, explicit UTF16LE/BE and UTF32LE without BOM, true ISO8859-1 control characters, ASCII high-byte replacement, unknown/quoted/unavailable charset fallback, malformed UTF8 replacement grouping, partial/BOM-only/interior-BOM and empty bodies. The selected UTF16 preamble takes precedence over generic detection: FF FE 00 00 41 00 00 00 with charset=utf-16 becomes NUL/A/NUL rather than UTF32 A. Each case proves a single upstream request and the complete unchanged database snapshot.

Rust now reads response bytes and applies the characterized RestSharp114 Encoding.GetEncoding plus StreamReader semantics, without WHATWG's ISO8859-1-to-Windows1252 substitution. The selected encoding's preamble is stripped first; only otherwise may a different BOM change decoding. The decoder preserves interior BOMs and replaces invalid UTF8 as observed. Initial retained referenceefc0ce3e17a34d6d9604e35c1799aa72 passed21/22: the provisional unavailable-codepage expectation counted two replacement characters for E9 80, but the actual fallback UTF8 decoder treats that truncated sequence as one. The expected literal was corrected before Rust implementation. Independent fixture/implementation review found no material covered defect.

This is bounded decoding compatibility, not complete .NET Encoding or HTTP media-type parsing. Encoding aliases, duplicate/complex quoted Content-Type parameters, malformed UTF16 surrogates/odd bytes, invalid UTF32 scalars/truncated units, and encoded terminal-error/redirect composition remain unverified. The current semicolon-based Content-Type parser is not quoted-string-aware, so a quoted noncharset value containing ';charset=' can differ from .NET; that known limitation is retained explicitly. Inherited upstream cookie-container, malformed redirect/fragment/percent-encoding, actual timeout boundary, response-read failure and request authentication-lifecycle gaps remain. No BFF write or DELETE behavior is credited.

Measured coverage remains170/5471 lines and41/1774 branches; reproduced available runtime union remains3201/5471 (3315 historical six-assembly hits minus139 migration lines plus25 added-library hits), with no coverage gain claimed. Baselinev2 verifies unchanged and runtime-source-line-union.json is retained in the final pair. Eleven core runtime assemblies exclude migrations; mail and SampleApi remain unmeasured, branches are not summed. Rust39 tests pass,6 ignored; strict all-target Clippy and formatting pass. The full61 suite includes all accepted BFF read/redirect cases. Source and six checkpoint documents are frozen for graph refresh; all evidence and synthetic containers are preserved.

OAuthClients BFF redirect checkpoint (2026-12-04): the full39-case read/redirect suite passes oauthclients-bff-read-parity-62438bd321aa4c05a5f02fc726fd1fa3 (.NET94.9s, Rust77.7s), following frozen14-case redirect reference47404862e409411c97bccbfd275ecd90 (55.8s). Initial13-case reference62bec18827c84836a690d4688ef8e88d and full38-case pairf12a3e75e16444c48fb6b799abb292d2 remain retained. Bounded operation credit stays55/101. This supersedes the earlier redirect-disabled discrepancy for the characterized owned-loopback behavior; it does not establish full production upstream compatibility.

The fixture starts two explicitly configured owned loopback servers and records exact raw HTTP request targets, destination ports, methods, authorization, trace, cookie, CSRF and body. It covers301/302/303/307/308 relative redirects, absolute same-origin and second-server redirects, current-hop query inheritance and explicit replacement, terminal400 stopping immediately, terminal503 restarting the original authenticated request ten times, unsupported300 and302 without Location, and the50-redirect limit. The limit case verifies all510 ordered requests (51 per attempt), the terminal hop50 body, original bearer only at each attempt's first request, and one shared trace GUID. Intermediate bodies and Location headers are not forwarded to the browser. The explicit empty-query case observes raw '/empty-query?' after '?keep=1', fixing a reviewer-identified Rust difference that would otherwise inherit the prior query. Every request retains the full unchanged database snapshot and frozen configuration hash.

Rust follows the actual RestSharp114 policy with an explicit redirect loop, removes Authorization on every redirected hop, retains the generated trace, applies current-hop query propagation, and uses one ten-second deadline for the entire chain within each outer retry. Every destination is checked against the configured original/secondary loopback origins before sending; arbitrary loopback or external destinations are rejected. This restriction is contract-host isolation, not a production redirect policy. Independent fixture/implementation review found no material covered defect, including the empty-query fix. The fixture emits no Set-Cookie: intermediate upstream cookie storage/forwarding across retries remains unverified. Charset/BOM decoding, malformed Location, fragments/percent-encoding, HTTPS downgrade, back-and-forth origin chains, actual total-chain deadline expiration, response-body failure and inherited authentication lifecycle gaps remain outside evidence. No new BFF write operation or DELETE is implemented.

The full report remains170/5471 lines and41/1774 branches. Reconciliation reproduces3201/5471 available runtime lines unchanged (3315 historical six-assembly hits minus139 migration lines plus25 added-library hits); no line-coverage gain is claimed. Runtime baselinev2 verifies unchanged, and the final pair retains runtime-source-line-union.json. Eleven core runtime assemblies exclude migrations; mail and SampleApi remain unmeasured, branches are not summed. Rust39 tests pass,6 ignored; strict all-target Clippy and formatting pass. Only the BFF upstream loop changed since the accepted Context22/Identity23 regressions; those unrelated regression results remain applicable. Source and six checkpoint documents are frozen for graph refresh. All evidence and synthetic containers are retained.

OAuthClients BFF read checkpoint (2026-12-04): GET /api/oauthclients/context and GET /api/oauthclients pass 25 identical shared cases in oauthclients-bff-read-parity-2ad1bed10fa14f8bb19940183d98e70f (.NET 71.5s, Rust 41.0s), after frozen .NET reference44cc470a657b41ad86f45e7decb822ce (64.7s). Bounded operation credit advances to55/101; migration remains incomplete. The scope is a selected-controller contract host with a controlled loopback upstream, not production readiness. No upstream client mutation, deletion, real identity service, notification or deployment occurs.

The fixture hosts the real OAuthClientsController and MyRestClient/RestSharp, real Cookies and PostgreSQL-backed Data Protection, with a library NullManagedTracer preventing external telemetry. Prepared tickets and the unchanged database are reused byte-for-byte on both targets. A local Kestrel upstream records every request. Authentication failures and absent/empty saved access tokens make no upstream calls. Context requires an authenticated first identity but not an access token; real .NET antiforgery independently validates both implementations' tokens, including cookie reuse, identity rebinding, malformed cookie repair and request-token-as-cookie rejection. Every request checks the complete unchanged post/reaction/key snapshot.

Forwarding uses only the saved ticket access_token, never incoming bearer headers, browser cookies, CSRF headers, body or query string. The same generated trace GUID is retained across retries. The suite proves one attempt for200/201/204/400, ten attempts for401/403/500, three attempts for503/503/200, and ten captured connection-abort attempts followed by exact502 JSON. Production one-second retry spacing is bounded by the test. The configured ten-second per-attempt timeout matches production, but actual timeout expiration is not characterized. Forwarded body text/status are preserved, with application/json without charset, including204 empty body; generated502 retains application/json; charset=utf-8. Initial retained reference84853f4766004091a20c4e6b0e9deb70 passed17/23 and exposed six identical provisional Content-Type expectation mistakes; the controller's explicit ContentResult and observed response established the corrected assertion before Rust implementation.

Rust adds optional strictly validated loopback configuration, a real HTTP client, saved-token extraction from the authenticated ticket's .Token.access_token property, and an additive discovery-URL response option for the existing real antiforgery issuer. Independent review found no material covered defect. Redirects are deliberately disabled for contract-host isolation whereas RestSharp follows them by default: this is a known parity difference, not verified compatibility. A later controlled-local redirect reference is required. Charset/BOM decoding, response-body failures after headers, saved access-token expires_at handling, expiry across repeated cookie decrypts, upstream timeout expiration, broader route/content negotiation and full production tracing/hosting remain unverified. The expiredToken case expires the authentication cookie, not an independently dated saved access token. Existing cookie chunking/renewal/runtime-key gaps remain. No BFF write or DELETE behavior is credited.

The measured reference covers170/5471 lines and41/1774 branches. Reconciliation reproduces3201/5471 available runtime lines (+48 from3153): historical six-assembly union3315 minus139 migration lines plus25 added-library hits, saved in the pair's runtime-source-line-union.json. Runtime baseline v2 verifies unchanged. Eleven core runtime assemblies exclude migrations; mail and SampleApi remain unmeasured, and branches are not summed. News Context22 regression passes52245f85a5884c2caeb5a79da86ebc79 (.NET19.3s/Rust2.1s); WebApp identity23 passes91bd3a26077045598c708bd6bce68a2b (.NET20.2s/Rust2.1s). Previously accepted News84 read evidence remains applicable because news reads and Markdown are unchanged. Rust39 tests pass,6 ignored; strict all-target Clippy and formatting pass. All evidence and synthetic containers are retained. Source and checkpoint documentation are frozen for graph refresh.

WebApp identity read checkpoint (2026-12-04): GET /api/userinfo and GET /api/userloggedin pass 23 identical shared cases in webapp-identity-parity-786e810188ba408582d0f28f8a392a47 (.NET 19.2s, Rust 2.1s), following frozen .NET reference91859e3e51244593aead0df0ecc245ad (18.8s). Bounded operation credit advances to53/101; full migration remains incomplete. These are nonmutating reads with no outbound dependencies or deletion.

The fixture uses the actual WebApp ApiController, real Cookies authentication, PostgreSQL-backed Data Protection and protected tickets prepared once outside measurement and reused byte-for-byte on both targets. Every request checks the complete unchanged NewsPosts/NewsReactions/DataProtectionKeys snapshot. Successful cases exercise both endpoints: userinfo returns only the first identity's ordered Type/Value pairs, and userloggedin returns that identity's authentication state. Anonymous, malformed, expired and unauthenticated first identities return false and an empty array, even if a later identity is authenticated. An authenticated identity without claims returns true and an empty array. Ordered duplicate/case-distinct claims, empty values, Unicode and escaped text, JSON-looking strings, custom authentication/name types and multiple identities are checked with exact projections, not all-principal flattening.

Route casing, a trailing slash, ignored query parameters, JSON/text-json/XML-Accept fallback, unsupported POST/PUT, case-insensitive cookie names and last-duplicate-cookie precedence are covered. Responses assert status, content type, no redirect, no Set-Cookie/Cache-Control and exact correlation where applicable. Initial reference4d47ceb84bb24442b58c50e1c76dd613 exposed a fixture selector shadowed by OpenIDC's global ApiController; explicitly selecting WebApp.Controllers.ApiController fixed it. Reference3c22707fe2c14e51a688ff85837ac7d5 passed22/23 and established last-cookie-wins, correcting the provisional first-cookie expectation. Both failed artifacts remain retained; the final reference and pair use frozen assertions.

Rust adds only a first-identity projection helper over the existing real WebApp cookie decryptor and two GET dispatch branches under the existing strict synthetic configuration. Existing authentication helpers and policy remain unchanged. Independent review found no material covered defect. Chunked cookies, renewal/runtime key refresh, empty principals without any identities, actor/Windows identity selection, additional malformed-cookie syntax, broader method/encoding negotiation and full production hosting remain unverified; this is not complete cookie middleware parity.

The measured report covers90/5471 lines and15/1774 branches. Reconciliation reproduces3153/5471 available core runtime lines (+10 from3143): historical six-assembly union3277 minus139 migration lines plus15 added-library hits, saved in the pair's runtime-source-line-union.json. Runtime baseline v2 verifies unchanged. Eleven core assemblies exclude migrations; mail and SampleApi remain unmeasured, and branches are not summed. News84 regression passes both targets in news-http-parity-6b83f085b65649239ca5587c2ee2560d. Rust39 tests pass,6 ignored; strict all-target Clippy and formatting pass. Evidence and isolated containers are retained. Source and checkpoint documentation are frozen for graph refresh.

Admin update concurrency checkpoint (2026-12-04): the new identical shared workflow passes in news-admin-update-concurrency-parity-a2a9ab49709940b391aa3ad67531053a (.NET 21.5s, Rust 2.5s), after frozen .NET reference37031d6530804daaa83d1190f795faf4 (20.3s). No Rust change was needed: the previously implemented changed-column UPDATE matches this controlled stale-read behavior. Bounded operation credit remains51/101; this strengthens an existing operation, not endpoint inventory. Initial reference244343f889ca4b2f8c35b9cdf3e38d95 is retained: it failed fixture cleanup because Npgsql keeps Connection non-null after Commit; an explicit committed flag fixed the rollback guard without changing assertions.

The fixture takes a PostgreSQL SHARE table lock, sends a real authenticated/CSRF-protected HTTP update, and observes its UPDATE waiting on the exact fixture blocker PID. That establishes that the endpoint has already loaded its original row and completed any new-slug availability check. The lock-owning fixture transaction then edits competing fields on the synthetic row and commits. Five phases change each of title, summary, body and slug through HTTP, then submit an exact no-op; the competing writer changes every other mutable field. The response is checked against the endpoint's independently expected stale loaded entity, while persisted state must merge only the HTTP-changed fields and UpdatedAt with the competing fields. Every original identity, creation, author and publication field, reaction foreign key, unrelated post and protection key remains checked. Response timestamps are request-bounded and stored microsecond precision is explicit.

A separate real HTTP update is also started while the first is blocked, and both are asserted incomplete before release. This proves overlapping HTTP lifetimes only. Rust's shared PostgreSQL connection may pipeline the second request behind the blocked first UPDATE, so neither simultaneous SQL execution nor two application readers holding stale copies is claimed. The decisive same-row competing writer is an explicit fixture database transaction; no trigger, schema instrumentation or production hook is used. A final phase changes a different synthetic row's slug after the HTTP availability check, forcing a real unique-index conflict: both targets return empty500 with no content type, redirect or Set-Cookie, and the losing update changes no fields. Full state retains the deliberate winning fixture edit.

Independent review found no material false-positive or isolation defect. Locks release in commit/finally rollback; local lock timeout, observed-wait deadline, HTTP timeout and post-release deadline bound the workflow. Exact two-endpoint stale-reader scheduling, competing same-field winner order, other database failures and inherited identity lifecycle/encoded-route gaps remain unverified. No deletion, real publication, notification or deployment occurs. Both targets start from separately restored identical binary PostgreSQL baselines; all evidence and synthetic containers are retained.

Measured reference coverage is179/5471 lines and45/1774 branches. Reconciliation reproduces the unchanged available-evidence runtime union3143/5471: historical six-assembly union3267 minus139 covered migration lines plus15 added-library hits. No line-coverage gain is claimed. The pair retains runtime-source-line-union.json and verifies baselinev2 unchanged. This is eleven core assemblies excluding migrations, not whole-backend coverage; mail and SampleApi remain unmeasured and branches are not summed. Rust source and dependencies are unchanged, so the accepted publication checkpoint's News84/admin-read26 regressions and Rust39-pass/6-ignored/Clippy/fmt evidence remain applicable; only the new shared workflow was run for this test-only slice. Source and checkpoint documentation are frozen for graph refresh.

Admin publication checkpoint (2026-12-04): POST /api/news/admin/posts/{slug}/publish and /unpublish pass the identical stateful workflow in news-admin-publication-parity-cc8cd7d5b5ef4aa6848aed8d52c9c087 (.NET 20.2s, Rust 3.5s), following frozen .NET reference fb47b7e33cc44f2caefbc830efb7acec (20.6s). Bounded operation credit is 51/101; migration remains incomplete. These are isolated synthetic publication-state updates, with no deletion, real publishing, notification or deployment.

Each target starts from an identical binary-cloned PostgreSQL baseline and real protected Cookies/CSRF material. The workflow compares all nine response fields and every stored post, reaction and protection-key row. Only PublishedAt and UpdatedAt may change. It covers draft, published and future-published targets, repeated publication retaining its original timestamp, repeated unpublication still updating UpdatedAt, and later republication receiving a new publication time. Separate clock samples are bounded by the request; PostgreSQL microsecond truncation is explicit. Admin detail, public detail, the complete two-page public list and exact newest-20 RSS verify visibility and ordering after every transition.

Authorization cases cover anonymous, malformed, expired, unauthenticated and non-admin real cookies; exact status, error content type and legacy forbidden redirect are asserted. Missing/tampered/cross-identity/empty-header CSRF fails before action execution, while URLencoded form-token fallback succeeds. Missing and case-changed slugs return exact 404 errors. These route-only actions ignore non-form bodies, including malformed JSON, arrays, null, plain text, XML and forged post properties; they do not bind the create/update DTO. Rust captures identity before awaits, preserves slug case, validates real CSRF and form-provider stages, then performs one parameterized UPDATE of changed publication state plus UpdatedAt, matching tracked EF behavior. Independent review found no material defect in covered behavior.

Concurrent publication transitions, database-failure responses, malformed multipart diagnostics/resource limits, exotic encoded route text and request identity expiry during form-CSRF processing remain unverified. Inherited cookie lifecycle gaps remain. No DELETE behavior is implemented or credited by this slice.

The publication report measures 270/5471 lines and 59/1774 branches. Reconciliation reproduces 3143/5471 available core runtime lines (+12 from 3131): historical six-assembly union 3267 minus 139 covered migration lines plus 15 added-library hits. Evidence is saved in this pair's runtime-source-line-union.json. Runtime baseline v2 verifies unchanged: eleven core assemblies excluding migrations, not whole-backend coverage; mail and SampleApi remain unmeasured and branches are not summed. News84 regression passes both targets in news-http-parity-dd86387d74944322963fa21711de8a5e (.NET 20.8s, Rust 8.0s). Rust 39 tests pass, 6 ignored; strict Clippy and formatting pass. All evidence, dumps and synthetic containers are retained.

Admin post update checkpoint (2026-12-04): PUT /api/news/admin/posts/{slug} passes the identical stateful shared workflow on both targets in news-admin-update-parity-cf747679aff94cdf8d78a7836cb94f65 (.NET 26.9s, Rust 3.6s), after frozen .NET reference b32ffa0eb6ea4628b04471f9d568328f (20.3s). Initial reference 5576ae99c8084f63ad5c50a436735d74 and pair 3fc8fc83efa84283a763c7c6cc459891 are retained. Bounded operation credit is 49/101; full migration remains incomplete. Only fixture-owned synthetic posts are edited; no delete, publish/unpublish, notification or deployment occurs.

The shared workflow starts each target from a binary-cloned identical PostgreSQL baseline and real Cookies/CSRF material. It compares all nine response fields and every stored row after each phase. Successful updates change only slug/title/summary/body/UpdatedAt, preserve Id/CreatedAt/AuthorEmail/PublishedAt exactly, retain actual reaction foreign-key rows, and leave all unrelated posts and protection keys untouched. UpdatedAt is UTC within request bounds with documented PostgreSQL microsecond truncation; an exact no-op repeat still advances it. Published readback keeps publication and reaction state, draft readback stays hidden publicly, and both old routes return 404 after rename.

Reference cases cover anonymous/expired/malformed/member authorization, CSRF before binding, binding before controller authorization, missing/default/null fields, exact content types/errors, UTF-16 limits and trims, body preservation, ignored forged immutable fields, and last case-insensitive property precedence. Validation occurs before target lookup; a missing target is reported before invalid replacement-slug validation. Blank or unchanged slugs are retained without regeneration, renamed slugs reject reserved/malformed/duplicate values including other drafts, and explicit 80-character names succeed. Failures compare unchanged full state, including attempted changes preceding a duplicate/reserved-slug error.

Rust reuses ordered typed binding and captured authorization, loads the real row, validates the requested changes and performs one parameterized atomic UPDATE. Independent review identified that an unconditional SET could overwrite an overlapping writer's changes to fields this request left unchanged. The final implementation mirrors tracked EF changes by writing only properties differing from the loaded row plus UpdatedAt; reviewer verified the correction. Concurrent same-row edits and rename/unique-index races remain untested, including database-failure responses and EF conflict behavior. Broader Unicode trimming, route-encoding edges, malformed JSON/encoding/body-depth limits, form binding and inherited authentication lifecycle behavior remain explicit gaps.

Rust 39 tests pass, 6 ignored; strict Clippy and formatting pass. The update report measures 273/5471 lines and 80/1774 branches. Reconciliation reproduces 3131/5471 available core runtime lines (+18 from 3113): historical six-assembly union 3255 minus 139 covered migration lines plus 15 added-library hits, saved in the initial passing pair's runtime-source-line-union.json. Runtime baseline v2 remains unchanged; eleven core assemblies exclude migrations, mail and SampleApi remain unmeasured, and branches are not summed. Evidence, dumps and synthetic containers are retained.

Admin draft creation checkpoint (2026-12-04): POST /api/news/admin/posts passes the identical stateful shared workflow on both targets in news-admin-create-parity-4d6fbe5696d344adb345bd7666139548 (.NET 21.6s, Rust 5.2s), following frozen .NET reference dac6fa591d004e7b948edbc44b4043e4 (22.5s). Earlier passing pair 3ed5b988c03e4c6ea0cb1397f090ba28 is retained. Bounded operation credit is now 48/101; the migration remains incomplete. This slice only adds synthetic drafts; it does not implement or call update, publish or DELETE.

The write runner saves a binary PostgreSQL baseline and restores it into a separate empty isolated server before either target's workflow. Configuration differs only by database port; both targets start from the same verified row hash and real protected cookie/key material. Every phase verifies all original NewsPosts columns, unchanged NewsReactions and DataProtectionKeys, and only independently expected appended rows. Success compares all nine response fields, version-4 UUID shape/uniqueness, UTC timestamps within request bounds, equal CreatedAt/UpdatedAt, microsecond storage truncation, exact author claim and null PublishedAt. Admin reads return each complete new row; public detail remains 404 and the published list remains unchanged.

Reference cases exercise real Cookies/CSRF authorization and binding order, exact errors/content types, missing/null/whitespace titles, trimmed title/summary UTF-16 limits (200/500), untrimmed body limit (100000), null defaults, ignored forged id/author/publication fields, case-insensitive last-property binding, JSON media types and XML Accept fallback. Slugs cover trimming, explicit 80-character success, malformed/reserved/duplicate values including drafts, automatic ASCII normalization, reserved/empty fallback, existing and skipped suffix collisions, and 76-character auto-base truncation. No seed-specific Rust answers are used; parameterized database queries discover collisions and insert real rows.

Independent review found an author-expiry race in the initial implementation: reauthentication after a blocked slug lookup could lose the author. The final implementation captures authorization and email from one real ticket before asynchronous work, checks that captured authorization after binding, and inserts the captured email. Review confirmed the fix; a timed cookie-expiry/DB-lock HTTP regression has not been added, so complete request-principal caching (including independent CSRF validation) remains an explicit gap. Other gaps include concurrent explicit/generated slug races and unique-index failure responses, suffix growth beyond the demonstrated -2/-3, broader invariant Unicode case mapping, other malformed JSON diagnostics/encodings/size-depth limits, form binding and inherited cookie lifecycle behavior.

Preview73 regression passes both targets in news-admin-preview-parity-fa9d7862377f41a093e69b1c3c510909 (.NET 20.6s, Rust 3.4s). Rust39 tests pass,6 ignored; strict Clippy and formatting pass. The create report measures289/5471 lines and96/1774 branches. The reproduced available-evidence runtime union is3113/5471 (+77 from3036): historical six-assembly union3237 minus139 migration lines plus15 added-library hits, saved in the earlier passing pair's runtime-source-line-union.json. Runtime baseline v2 verifies unchanged. This is eleven core assemblies excluding migrations, not whole-backend coverage; branch counts are not summed. All synthetic data, dumps and containers are retained.

Admin Markdown preview checkpoint (2026-12-04): POST /api/news/admin/preview passes 73 identical shared cases on both targets in news-admin-preview-parity-f1b1c9cc285747a7929e278aa0bde995 (.NET 19.7s, Rust 3.0s), after frozen .NET reference 602715d1c9314166a94d13cb19791450. Bounded operation credit is 47/101; full migration remains incomplete. The endpoint renders supplied synthetic text only; no database mutations, notifications or DELETE actions occur.

The shared fixture uses actual protected Cookies identities and antiforgery cookie/request pairs from the public context endpoint. Anonymous, malformed, expired and unauthenticated-identity cookies receive 401 after valid binding; authenticated non-admins receive the observed empty legacy-MVC 302 AccessDenied redirect. Missing/tampered/cross-identity CSRF is rejected before malformed JSON; malformed JSON with valid CSRF is rejected before member/anonymous authorization. Every request checks complete NewsPosts, NewsReactions and DataProtectionKeys state. Success compares the exact one-field HTML response against the existing 33 literal Markdown corpus entries, not a production-renderer-generated oracle.

Binding cases cover missing/null/empty Markdown, ignored properties, case-insensitive last-property precedence, empty/null request bodies, JSON object/type failures, supported text/json and application/*+json, unsupported or absent Content-Type, and XML Accept fallback. No-body/no-Content-Type is the observed 415; an empty or null application/json body produces the exact non-empty-body validation problem. Errors compare full ProblemDetails fields except the unpredictable nonempty traceId. The initial Rust pair 61e1446d392d46129378251fae92636c retained two array error-position mismatches; general structural-token position handling fixed them without changing reference literals.

Rust reuses existing real CSRF and cookie validation and the verified Markdown renderer. An ordered typed serde visitor retains duplicate property semantics. Other malformed JSON syntax diagnostics remain generic and are not claimed equivalent to .NET; unusual invalid whitespace prefixes, encoding/BOM/charset and body/depth limits, preview form fallback/malformed forms, and unsupported methods remain uncharacterized. Inherited Markdown parser and cookie lifecycle/multi-identity/non-ASCII case-folding gaps remain. Independent review found no material defect in the covered cases.

Admin-read26 regression passes both targets in news-admin-read-parity-9294337d9f4643a8919472593f3b02f2 after factoring the shared denial response. Rust39 tests pass,6 ignored; strict Clippy and fmt pass. The preview report measures194/5471 lines and66/1774 branches. Reconciliation reproduces3036/5471 available core runtime lines (+2 from3034), with historical six-assembly union3160 minus139 covered migration lines plus15 added-library hits. Baseline v2 remains unchanged; migrations are excluded, branches are not summed and this is not whole-backend coverage. Evidence and synthetic containers are retained.
Admin news read checkpoint (2026-12-03): GET /api/news/admin/posts and GET /api/news/admin/posts/{slug} pass 26 identical shared cases on both targets in news-admin-read-parity-93c4e4a7a3f64b73830fdcd0839715cb (.NET 19.2s, Rust 2.2s), following frozen .NET reference e4d24596845148c39bfbd9a1b99a6c5a. Bounded operation credit is now 46/101; full migration remains incomplete. No admin mutation or DELETE was implemented or called.

The fixture uses actual Cookies tickets and database-backed WebApp Data Protection, with full immutable NewsPosts, NewsReactions and DataProtectionKeys snapshots. Anonymous, malformed, expired and unauthenticated-identity cookies receive exact 401 ProblemDetails. Authenticated non-admins receive the observed legacy MVC cookie-handler empty 302 with absolute AccessDenied/ReturnUrl, not an assumed API 403. Allowed email casing/aliases and URI-email precedence are tested. Administrators receive all nine stored fields, including drafts and future-published rows; the list checks all 63 exact rows and production ordering keys without promising order among ties. Detail covers published/draft rows, missing and case-changed slugs, route casing/trailing slash and XML Accept fallback.

Rust reuses real cookie decryption and adds only read dispatch plus parameterized PostgreSQL queries; all state remains unchanged. News84 paired regression e679d0539a874497b1c74fd478a1a85f passes both targets. Rust 39 tests pass, 6 remain intentionally ignored; strict Clippy and formatting pass. Runtime measurement is 127/5471 lines and 31/1774 branches. The source-line reconciliation reproduces 3034/5471 available core runtime lines (+24 from 3010), preserving earlier Context/reaction hits: historical six-assembly union 3158, minus 139 covered migration lines, plus 15 added-library hits. Baseline v2 verifies unchanged; branches are not summed and this is not whole-backend coverage.

Remaining boundaries: admin mutations, nullable/legacy corrupt rows, exotic encoded slugs/redirect queries, forwarded HTTPS/path-base hosting and unsupported methods are not characterized here. Existing cookie multi-identity, non-ASCII case folding, renewal, chunking and runtime key refresh gaps remain. Exact tied-row order is deliberately unspecified. All synthetic containers and evidence are retained.
Reaction concurrency/multipart extension verified (2026-12-03): .NET reference news-reaction-parity-0a60e7f8dae1474fb56ee47641e9e4f7 passes20.4s; identical expanded workflow passes both targets in news-reaction-parity-0e39f7efb82c48068c9b5d5cffcfd891 (Rust2.6s). Operation credit remains44/101. No DELETE or physical actions.

Two prebuilt identical PUT requests are started behind a fixture-owned PostgreSQL SHARE table lock. The test observes a host INSERT waiting on that lock and both HTTP tasks still incomplete, then releases the lock in finally with finite wait bounds. Both exact response DTOs succeed; only one complete reaction row exists, its timestamp lies within request bounds, subsequent replay preserves it, and all unrelated rows remain unchanged. This establishes overlapping in-flight requests, not simultaneous execution of both SQL INSERTs: Rust can pipeline on one connection. The real .NET unique-conflict catch path is now measured.

Nine multipart/header cases cover form-token success, missing/tampered/file-only/duplicate tokens, header precedence, and missing content-type boundary. Initial reference c9016c851f604b1a9c4d03da0427e268 established that a valid CSRF header does not bypass MVC form binding for this action's route parameters: missing boundary returns a five-field validation problem with errors[""] containing "Failed to read the request form. Missing content-type boundary." Missing/invalid CSRF instead returns the separate four-field antiforgery problem. Rust now parses forms after valid header verification and preserves this ordering; the literal expected response came from .NET before implementation.

Measured runtime coverage225/5,471 lines and49/1,774 branches. Reconciliation reproduced3,010/5,471 available core runtime lines (+4 from3,006), with historical six-assembly union3,134/17,901,139 covered migration lines excluded and15 added-library hits. Evidence is runtime-source-line-union.json in the expanded pair; v2 baseline verification passes. Branches are not summed. Rust39passed/6ignored, strict Clippy and fmt pass. Prior unrelated Context22/News84 regressions remain the recorded evidence; this extension changes only PUT form handling. Independent review found no defect in covered behavior.

Remaining parser gaps: valid-header malformed URLencoded bodies, duplicate/over-limit form keys and wire-versus-decoded limits, multipart charset/disposition/resource limits, and malformed forms beyond the characterized missing boundary. Rust uses generic malformed-form errors in those unverified paths, while .NET may emit detailed messages. Rate-window reset/stale cleanup/clock adjustment, non-conflict database failure suppression, multi-process stress and full hosting remain gaps. All synthetic data, binary baselines and containers are retained. Full migration remains incomplete; continuation is active.
Verified additive news reaction checkpoint (2026-12-03): PUT /api/news/{slug}/reactions/{reaction} passes frozen .NET reference news-reaction-parity-ec4fe99794434ba19ff6f25866f24277, then strengthened identical shared workflow on both targets in news-reaction-parity-1ba7ed0dc11b460a9431b8c5896978b9. This earns bounded operation credit44/101, not migration completion. DELETE/unreact is neither implemented nor exercised. Continuation remains active.

The fixture checks every persisted NewsPosts, NewsReactions and DataProtectionKeys column after each request. It covers all five allowed reactions, existing/new idempotent writes and timestamps, anonymous and authenticated-admin success, generated/reused/invalid visitor cookies, exact cookie attributes, unknown reactions, unpublished/missing posts, unbound malformed JSON, XML Accept fallback, unsupported GET/POST routing, CSRF header/form precedence and missing/tampered/cross-cookie/identity failures. A bounded real-time sequence proves30 accepted domain invocations and31st rejection per last nonempty forwarded IP; CSRF failures do not consume permits and a different final IP has its own window. Errors assert exact status/content type and domain or framework problem schema. Preparation creates real DB-backed Data Protection keys and Cookies tickets outside measured coverage.

To compare mutating workloads without deleting or resetting rows, the runner dumps the prepared baseline in PostgreSQL binary format and restores it into a second fresh owned container before .NET writes. Both fixtures verify the same initial full-row snapshot hash. At target switch only PostgreSQL port and HTTP base URL change; normalized configuration equality is checked. The configured container field identifies the retained logical baseline run; the physical clone adds -rust. Both containers, binary dump and reports remain retained. Rust uses actual database queries, real purpose-bound antiforgery validation, CSPRNG visitor IDs and INSERT ON CONFLICT DO NOTHING. No production .NET change, notification, real device or deletion.

Measured runtime coverage is221/5,471 lines and49/1,774 branches. Reconciliation reproduced3,006/5,471 unique runtime source lines (+62 from2,944), recorded in runtime-source-line-union.json in the final pair. It reproduces the historical six-assembly union3,130/17,901, removes139 covered migration lines, and adds15 observed lines from the five newly included libraries. Prior Context added-library hits are a subset of this report. Branches are not summed; migrations remain excluded under baseline v2. This is the available core report union, not the entire backend; Mail/SampleApi stay unmeasured.

Context22 regression passes both targets in news-context-parity-97e21c2d468749f289c68b8b88594ac9; News84 passes in news-http-parity-ee37097eddee43628a5bdd114040fe51. Rust39tests pass/6ignored; fmt and strict Clippy pass. Independent review found no defect in observed behavior. Explicit gaps: multipart antiforgery fallback, form resource-limit boundaries, concurrent idempotent inserts, rate-window reset/10k stale-entry cleanup, wall-clock adjustments (.NET wall clock versus Rust monotonic timer), non-conflict insert failures (.NET catches all DbUpdateException while Rust propagates), and complete production hosting. Existing Context identity/renewal/chunking/key-refresh gaps remain. Next bounded slice is reference-first concurrent additive PUT with a real database lock barrier, plus multipart fallback; no DELETE.
News context graph refresh completed:151,108 nodes,401,194 edges,2,740 communities. Final shared context fixture, Rust context/DP/HTTP modules, baseline writer and both Context runners match manifest hashes. Log:.codex-remote-attachments/news-context-graph.log. Existing88 SQL parser gaps,4 partial parses and416 symbol-less files remain; local labels only, no paid labeling.

Verified news context checkpoint (2026-12-03):22 shared cases pass frozen .NET reference news-context-reference-13f1c6fbbee540f5b0993832b28264f3 (20.0s), then identical runtime-scope pair news-context-parity-e2cd2d5d38024936ae9c851d4670fe96 (.NET19.6s/Rust2.2s). Bounded controller credit advances to43/101 in the existing inventory; this is not full backend completion. Continuation remains active.

The fixture creates one real database Data Protection key and real encrypted Cookies tickets outside measured execution. Both targets receive the same configuration; only HTTP base URL changes. Shared assertions cover exact three-field DTOs, admin/member/anonymous/unauthenticated/malformed/expired tickets, email precedence/casing, raw email claims, ordinal preferred-claim matching, sub precedence/custom issuer, email-only fallback UID, valid antiforgery-cookie reuse with randomized request tokens, malformed/empty/wrong-purpose/wrong-kind replacement, identity transition, cross-pair rejection and tamper rejection. Real .NET IAntiforgery independently validates every issued cookie/token against its identity. Full persisted NewsPosts/NewsReactions/DataProtectionKeys snapshots stay unchanged after preparation. Fresh cookies include Secure/HttpOnly/SameSite Strict/path=/ and X-Frame-Options SAMEORIGIN; reuse emits neither Set-Cookie nor X-Frame-Options. Both paths prohibit caching.

Rust reuses bounded database-key parsing and purpose-aware raw Data Protection operations. Existing admin-cookie entry points retain their historical purposes; News uses WebApp purposes and retains claim issuers for antiforgery UID derivation. No fixture-cookie allowlist or fake authentication is used. Parent review checked crypto boundaries and official preferred-claim matching; three additional shared reference cases were added before final acceptance. The initial16-case reference passed13 and failed3 because it incorrectly expected X-Frame-Options on reused cookies; retained reference evidence established and corrected that expectation before implementation.

Measured Context runtime coverage is127/5,471 lines and26/1,774 branches. Reconciled available shared-API union is2,944/5,471 (runtime-source-line-union.json in the final pair):2,929 runtime lines from the historical six-assembly union plus15 measured lines in the five newly included libraries. Historical six-assembly union is3,068/17,901;139 covered migration lines are excluded from the new runtime numerator. These are explicit scope changes, not lost test coverage. Earlier reports did not measure the added five libraries, so only their current observed hits contribute. Branches are not summed. New suites must use core-runtime-api-coverage.runsettings and verify core-runtime-coverage-baseline.v2.json; migration implementations/history replay are out of scope by user request. Mail/SampleApi remain separately unmeasured.

Regressions pass on both targets: Admin64 in admin-users-http-parity-1f4e31d861b7454abfedca857f01b48f (.NET17.9s/Rust3.3s), News84 in news-http-parity-18f4cce6ab44422aa1cb9428400a9391. Rust39 tests pass,6 ignored; formatting and strict Clippy pass. All fixture containers/data are stopped and retained. No real device, external message, deletion or deployment.

Context gaps: zero-claim authenticated principals, multiple identities/name claim types, duplicate-claim sort ties, cookie renewal/chunking/runtime key refresh, non-ASCII admin-email case folding, concurrency and complete production hosting. Next coherent slice: reference-first additive reaction PUT validation, authorization/antiforgery, rate limits, idempotency and persisted side effects. Do not exercise row-removing DELETE/unreact without separate deletion authorization; existing authorization only covers fixture-owned auth code/refresh-token consumption. Graph refresh is running after frozen source edits.
Measured scope update (2026-12-03): user excludes database migrations from the Rust rewrite. New core runtime baseline v2 measures5,471 lines and1,774 branches across eleven assemblies, excluding12,890 migration-source lines. Baseline creation and Verify pass against news-context-parity-e2cd2d5d38024936ae9c851d4670fe96. Preserve old v1/five/six-assembly evidence as historical; do not compare their percentages directly. Existing schema compatibility stays required. Mail backend and SampleApi remain separately unmeasured, so5,471 is the core runtime target, not a whole-repository total. See backend-contracts/coverage-scope.md and core-runtime-coverage-baseline.v2.json.

Scope correction requested by user (2026-12-03): database migrations do not need to be migrated. Exclude migration implementation/history replay from Rust completion and coverage targets; preserve existing migration files and data. Existing database schema compatibility remains required. New core-runtime-api-coverage.runsettings retains eleven core assemblies and excludes **/Migrations/**. Historical baselines remain preserved; a measured v2 runtime baseline will supersede the18,361-line v1 target. See backend-contracts/coverage-scope.md.

News detail graph refresh completed:151,028 nodes,401,014 edges,2,719 communities. Final shared fixture, corpus, Rust renderer/HTTP module and parser option hashes match the manifest. Log:.codex-remote-attachments/news-detail-graph.log. Existing88 SQL parser gaps,4 partial parses and414 symbol-less files remain; local labels only, no paid labeling.

Verified news detail checkpoint (2026-12-03): 45 shared detail cases pass frozen .NET reference news-http-parity-61a55ac9060648adbcf435c593b5750d and paired news-http-parity-67e557ec718541228f20e37af38c8b73 (.NET18.8s/Rust2.2s). Full news regression passes84/84 on both targets in news-http-parity-16603b5cea0b4fd0be325dd5ffe44a48 (.NET19.2s/Rust2.5s). Only target base URL changes between implementations. Bounded controller credit advances to42/101; full migration remains incomplete and continuation stays active.

The33 literal Markdown bodies cover blocks/extensions, Unicode, escaped HTML/SVG, code, inline/reference/image/angle/bare links, titles, URL entities/controls and whitespace destinations. Additional HTTP cases assert exact six-field DTOs, published/draft/unknown/case-sensitive slugs, future publication, visitor isolation, selected-host routing/content negotiation, concurrent readers and unchanged complete NewsPosts/NewsReactions/DataProtectionKeys snapshots. No real notifications or devices are involved; fixture containers and data are stopped and retained.

Rust uses a custom escaped AST renderer with pinned locally vendored Comrak1.3.0. A documented default-off disable_html parser option removes HTML recognition while preserving angle autolinks. This replaces repeated reparsing: a96KB stress input previously consumed64.14CPU seconds before interruption; the final four renderer unit tests including that stress case complete in0.08s. This is supplementary unit evidence, not HTTP coverage. The first pair f41c7ee3c14349ad8a3c837fc1afb748 passed44/45; whitespace-only destination preservation was fixed without changing frozen expectations. Final Rust39 tests pass,6 ignored; formatting and strict Clippy pass.

Focused .NET coverage is198/17,901 lines and54/1,710 branches; full84 run is229/17,901 lines and59/1,710 branches. Cumulative source-line reconciliation adds61 lines to the prior2,992 baseline, yielding3,053/17,901; historical five-assembly trend remains2,850/15,840. Branches are not summed. Source-line-union.json records reproduction in the final paired evidence directory. Initial reference expectation corrections and the44/45 failed pair remain retained.

Explicit gaps: exhaustive Markdig/CommonMark delimiter and malformed-input equivalence, extreme nesting, reference/source-span whitespace combinations, all Unicode URL whitespace, encoded reserved routes, production SPA/OAuth/MCP startup and historical schema migrations. News context/admin/reaction-write workflows remain unverified. Next coherent slice: establish reference-first public news context and reaction workflow coverage, respecting fixture-owned mutation limits. Knowledge graph refresh is in progress after frozen source edits; its result will be recorded separately.
RSS configuration graph refresh completed:148,120 nodes,395,175 edges,2,749 communities. Final shared fixture hash matches the graph manifest. Log: .codex-remote-attachments/news-rss-config-graph.log. Existing88 SQL parser gaps,4 partial parses and412 symbol-less files remain; local labels only, no paid labeling.

Verified RSS configuration checkpoint (2026-12-03): 39 identical news HTTP cases pass against both implementations under all four explicit synthetic configurations. Paired runs: configured news-http-parity-3be892e90c70477ba7b6a8f76e26e332 (.NET19.9s/Rust2.5s), fallback news-http-parity-5ae068ff38c1426eb79d92b8238da950 (21.3s/2.4s), empty news-http-parity-0d30c4e20f0548d7b32bdb9b20a1d761 (20.8s/2.6s), missing news-http-parity-07a48f58a4a148f5a783ddaf11421cbc (20.1s/2.3s). New-mode .NET references passed first: fallback511c3666d81b42d2a5285fd8c100817b (19.5s), empty39e038c239c54bc488f9914beb8254c8 (19.0s), missingfaf8a0b86d0f423e8f00bcbec6d78814 (19.0s).

The fixture validates explicit input pairs and independently selected expected RSS links. Public URL wins when configured and trims trailing slashes; null public URL falls back to identity and trims its slashes; empty public URL suppresses fallback; both null yield relative /news links. Each configuration runs the same full read suite, changing only target base URL between .NET and Rust, with immutable configuration and database snapshots. These are39 cases repeated across four configurations, not156 distinct cases. No Rust or .NET production changes were required.

Each measured run remains168/17,901 lines and25/1,710 branches. Cumulative source-line union remains2,992/17,901; five-assembly historical trend remains2,850/15,840. Final missing-mode source-line-union.json reconciles all four reports; branches are not summed because reports overlap and Cobertura totals do not identify cross-run branch outcomes. Bounded operation credit remains41/101. Containers and data are stopped and retained. The knowledge graph refresh is running after frozen fixture/runner edits.

Remaining news gaps include XML-invalid controls, tied publication dates, multiple matching reactions, full production routing, historical schema migrations, detail/context/admin/write workflows. Next detail slice must establish exact six-field HTTP DTOs and literal HTML expectations from the real .NET endpoint: published/draft/unknown and case-sensitive slugs, future publication, visitor isolation, Markdown blocks/extensions, escaped raw HTML, safe/unsafe inline/reference/image/autolink destinations, and unchanged persisted state. Existing substring-only Markdown tests do not establish HTTP parity. Full backend migration remains incomplete; continuation remains active.
Graph follow-up completed after final news cookie changes: final source hashes match graph manifest; graph report records148,120 nodes,395,175 edges. Existing88 SQL parser gaps,4 partial parses and412 symbol-less files remain; no paid labeling. Initial refresh log: .codex-remote-attachments/news-read-graph.log. Coverage union reproduction is recorded in final paired news run source-line-union.json.

Final news cookie checkpoint (2026-12-03): 39 shared cases pass .NET reference news-http-parity-c216158388d544ed9ec12010d879ca6a (22.1s) and paired news-http-parity-880062000905425ea745e0127fb5c377 (.NET19.5s/Rust2.2s). Four additional cases establish case-insensitive visitor-cookie names and last-duplicate precedence, including invalid last and valid unknown last values. Rust visitor lookup now matches. Strict Clippy and Rust35 tests pass (6 ignored); formatting/check pass. Coverage remains168/17,901 lines and25/1,710 branches; cumulative union remains2,992/17,901. Additional framework behavior adds no measured application lines. Controller credit remains41/101.

This supersedes the pending cookie gap in the initial news checkpoint below. RSS base fallback/empty/missing configuration, XML-invalid controls, tied publication dates, multiple matching reactions, full production routing, news detail/context/admin/write workflows and historical WebApp migrations remain unverified. Next coherent slice: reference tests for RSS configuration variants, followed by public detail rendering with explicit Markdown sanitization behavior. Full migration remains incomplete; continuation remains active. All fixture data and containers retained.
Verified public news checkpoint (2026-12-03): 35 shared HTTP cases pass clean .NET reference news-http-parity-ed8000c050ed48679334f43eca1bca67 (19.1s) and identical paired suite news-http-parity-d7fc5c795baa4528bc041b255d52da54 (.NET18.8s/Rust2.0s). Bounded controller operation credit advances from39/101 to41/101 for news listing and RSS. Full migration remains incomplete; continuation remains active.

The fixture checks exact DTOs, pagination/clamps/duplicate query values, validation errors, content negotiation, visitor reactions, drafts versus future publication, RSS XML escaping/date/order/top20, concurrent readers and unchanged NewsPosts/NewsReactions/DataProtectionKeys. Fresh synthetic PostgreSQL preparation uses EnsureCreated before measured execution; historical migrations and schema upgrades are not tested. Both implementations reuse the unchanged fixture baseline with only the HTTP base URL changed. Selected real MVC controllers/services are hosted; production SPA fallback, OAuth and MCP startup are excluded. Method-routing evidence is limited to this selected controller host.

Measured news coverage is168/17,901 lines and25/1,710 branches across six assemblies including WebApp. Reproduced cumulative source-line union is2,992/17,901: the prior five-assembly trend remains2,850/15,840, with142 newly covered WebApp lines. Denominators differ deliberately; branch totals are not summed. Source-line-union.json in the paired run records reproduction. Initial d3b04e7cb68c45b396b5977e49a42c03 passed35 reference tests but the runner rejected duplicate identical coverage files; report hashing was corrected before the clean reference. No failed test is hidden.

Rust35 unit tests pass with6 ignored. Token regression remains71/71 on both implementations in oidc-http-parity-16733e5badab471cbf16a413d49ec175 (.NET14.4s/Rust4.6s). No .NET production source changed. Containers and data are stopped and retained. Independent review identified cookie-name casing/duplicate precedence as a missing shared case; follow-up reference tests are in progress. Other gaps: public-base null/empty/fallback, tied publication ordering, XML-invalid controls, multiple matching reactions, complete production routing and news detail/write workflows. Graph refresh is in progress and will be repeated after final cookie changes.
Expanded token-alias checkpoint (2026-12-03): 14 shared claim cases pass reference oidc-http-parity-f7298020d486473f9ba8e4034f1d14ba (13.7s) and pair oidc-http-parity-13d5fb4a97504789af97f8fd03bc8a52 (.NET12.8s/Rust2.4s). Final full token regression passes71/71 against each implementation in oidc-http-parity-8541e773977d4c568ed10c3dc48ab8df (.NET14.4s/Rust4.8s). Rust formatting and strict Clippy pass after adding the mappings. No controller credit increase;39/101 remains bounded verified scope.

The expanded variant independently asserts15 alias inputs on both code and refresh issuance: Name->unique_name, NameIdentifier->nameid, Thumbprint->certthumbprint, Actor->actort, DateOfBirth->birthdate, GivenName->given_name, Surname->family_name, Gender->gender, Webpage->website, Upn->upn, AuthenticationMethod->authmethod, Rsa->certpublickey, SerialNumber->certserialnumber, WindowsAccountName->winaccountname, GroupSid->groupsid. Expected payloads are explicit, not computed from the runtime handler. Source: https://raw.githubusercontent.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/8.23.0/src/Microsoft.IdentityModel.JsonWebTokens/ClaimTypeMapping.cs . Together with email/role cases,17 aliases have bounded shared evidence. Other library mappings and exhaustive combinations remain unverified; this supersedes the earlier four-alias limit.

Measured collision run remains349/15,840 lines and83/1,298 branches; full regression438/15,840 and134/1,298. Reconciled cumulative source-line union remains2,850/15,840; final pair source-line-union.json records reproduction. Final graph refresh completed:148,046 nodes,394,991 edges,2,626 communities; log .codex-remote-attachments/token-alias-final-graph.log. Existing88 SQL parser gaps,4 partial parses and412 symbol-less files remain; local fallback labels, no paid labeling. All test-owned containers stopped and retained. Full migration remains incomplete; continuation remains active.
Verified token claim-collision checkpoint (2026-12-03): 12 shared cases pass expanded .NET reference oidc-http-parity-875879a0366740de9bc3f4e7ed73e33c (13.1s) and identical paired suite oidc-http-parity-dfa8ebff2e2d492e8d942f2a663684a8 (.NET12.8s/Rust2.2s). Full token regression passes all69 cases against both runtimes in oidc-http-parity-f1f9e47ce7344e11821cee9484a6c0fa (.NET15.3s/Rust4.8s). Controller credit remains39/101; full backend migration remains incomplete.

Rust now accumulates duplicate token claims in ordered arrays, maps four outbound URI aliases, inserts ID-token scoped literal claims before custom claims, overwrites claim-supplied issuer/times with descriptor values, and appends descriptor audience. Reference cases cover authorization-code and refresh issuance for reserved subject/JTI/client/scope, issuer/audience/times, nonce/authorized-party, role aliases and email scope filtering. Exact signed payloads, response schemas, JTI uniqueness, double-encoded Redis records, expiry/TTL, fixture-owned source consumption and replay are checked. Roles cases redeem the persisted replacement again, checking collision order and single consumption across another rotation. Independent fixture/implementation review found no material covered defect. No .NET production change was needed.

Collision-run measured coverage:349/15,840 lines;83/1,298 branches. Full token regression:438/15,840 lines;134/1,298 branches. Reconciled cumulative source-line union remains2,850/15,840 (no additional lines); evidence in collision pair source-line-union.json. New semantic checks exercise already-covered application lines and framework behavior, so test count is not presented as coverage growth. Framework internals and WebApp remain excluded; branches are not summed. Initial wrapper category rejections ran no tests and add no parity credit. Containers and data retained.

Remaining token gaps include the other .NET outbound claim aliases (for example thumbprint, actor and date of birth), reversed alias/literal input order at the shared HTTP level (covered only by a focused Rust test), exhaustive alias combinations and exact clock-boundary behavior. These bounded results do not establish complete token compatibility. Continuation stays active.
Verified agent command checkpoint (2026-12-03): SmartHomeAgentCommands passes final reference smarthome-http-reference-02faa9b6be8a4299bb3c9f1bae18b851 (17.4s) and identical paired suite smarthome-http-parity-def49fae1a754bbca8cc8492b362b9ea (.NET16.9s/Rust5.2s). Existing Rust Exchange command branches required no changes. Separate transport evidence leaves controller credit **39/101**. Full backend migration remains incomplete.

Real owner HTTP queues feed a synthetic pinned TLS/WebSocket client. Shared tests verify back-to-back Exchange single delivery, no sent-command redelivery, exact DTOs and request-bound timestamps, confirmed on=true/on=false readback, opposite readback failure, missing/old/future/mismatched observations, missing SentAt, explicit failed/unknown/custom/default errors, and terminal retry immutability. A valid acknowledgement before unknown/foreign/wrong-connection terminal results proves whole-batch rollback, including heartbeat and snapshot; duplicates reject before mutation. Queued acknowledgements are ignored before normal claim. Expired sent commands remain unknown/command_timeout despite confirmation. Six unavailable-device variants settle queued commands without delivery. Every stored home/command field and seven unrelated tables are checked.

Three real owner commands for different synthetic devices are queued without intervening Exchange. Controlled distinct fixture CreatedAt values deliberately differ from insertion order. Tests assert chronological response order, one shared ServerTime/SentAt, no redelivery and one three-result confirmation batch. This proves serialized delivery on one socket, not cross-socket or concurrent queue-versus-Exchange behavior. Independent reviews found no material false positive in the original or expanded workflow. No physical device is connected or operated.

Measured application coverage is **644/15,840 lines;235/1,298 branches**. Reproduced cumulative source-line union is **2,850/15,840** (+27), final pair source-line-union.json. Initial setup/framework internals excluded; measured fixture execution included. Branch totals are not summed. Snapshot regression pairdb31941389194071922a83e137f14c7d passes.NET15.6s/Rust3.5s. No Rust source changed in this slice; preceding34passed/6ignored and Clippy evidence remains applicable. All owned containers stopped and retained.

Remaining SmartHome gaps: cross-socket/owner-queue races, credential rotation during active transport, exact expiry thresholds, duplicate/case-variant JSON binding, malformed typed payloads, size/keepalive/timeout parity and commit-failure recovery. Existing protocol differences remain documented; this is not full SignalR certification. Continuation remains active.
Verified Exchange snapshot checkpoint (2026-12-03): SmartHomeAgentExchange passes expanded reference smarthome-http-reference-0e7f160ddc51408c9178b713782917af (14.6s) and identical paired suite smarthome-http-parity-a4d0bec0838f48879f5ceeff9ad0c763 (.NET14.5s/Rust3.4s). Initial reference9e150b6ce7a640728b7aaa91f0d0499f and initial pairb3beeabfc34545d887a8d697463d8952 also pass. Controller credit remains **39/101**; full migration is incomplete.

Shared real TLS/SignalR tests cover exact invocation/completion schemas, empty/default snapshots, 32 devices, UTF16 name/model and identifier limits, three capabilities, temperature endpoints, false power and null optional fields. Validation rejects null/oversized/stale/future/regressing snapshots, duplicate/null devices, invalid names/identifiers/capabilities/timestamps/temperatures and invalid/duplicate results. Sixty-four valid unknown result IDs pass structural validation then fail lookup; the entire expiry/home update transaction must roll back. Successful exchanges settle overdue commands before heartbeat refresh, settle stale connections before renewal, and accept same-snapshot replay. All home/command columns and seven unrelated tables are checked. JSONB contents are compared completely as parsed values, because PostgreSQL normalizes lexical formatting.

Independent review found a valid offset-date normalization gap. Expanded .NET reference proves UpdatedAt=2025-01-01T02:00:00.0000000+02:00 is stored canonically without trailing fractional zeroes while retaining its offset. Rust now matches; focused unit cases also cover tick precision and UTC offset formatting. Online expiry now rechecks token expiry against the sampled Exchange time; the clock-crossing race itself remains unmeasured. No .NET production change was needed.

Measured application coverage is **545/15,840 lines;190/1,298 branches**. Cumulative source-line union is **2,823/15,840** (+66), reproduced in final pair source-line-union.json. Initial setup/framework internals excluded; measured fixture execution included. Branch totals are not summed; overlapping timestamp predicates are not claimed independently covered. WSS lifecycle regression passes pair7ac322164c784440b286ab3b4ef8a5dc (.NET15.0s/Rust2.9s). Rust34passed/6ignored and Clippy all-targets warnings-denied pass. Containers and evidence retained.

Explicit remaining gaps: successful command claim/result/readback/replay branches exist in Rust but have no shared parity credit yet; malformed typed JSON and duplicate/case-variant property ordering, authentication changes during exchange, exact expiry thresholds, multi-host races and commit failures remain unverified. Protocol size/timing still differs:32KiB aggregate records versus64KiB,15s server ping versus5s,30s client timeout versus20s. Text ping/record buffering is implemented but not a full protocol certification. Next slice uses real owner HTTP queues and synthetic WSS exchanges to prove single delivery, terminal outcomes/immutability and batch rollback, without any physical device. Continuation stays active.
Verified WSS lifecycle checkpoint (2026-12-03): SmartHomeAgentWebSocket passes reference smarthome-http-reference-175cf59562ba4bee880c90a666e96e74 (13.9s) and identical paired tests in smarthome-http-parity-a6b9db4568934234bfb35780a0c9ecc1 (.NET14.1s/Rust2.7s). This separate transport gate does not add controller credit: **39/101**. Full backend migration remains incomplete.

The shared pinned local TLS client verifies unknown negotiation token404, unsupported-protocol handshake error without persisted changes, successful JSON handshake, active-token reuse409, connection replacement, old socket remaining open, obsolete disconnect preserving its successor, and current disconnect clearing only its connection plus settling pending commands. Every home/command field and seven unrelated tables are compared. Request-bounded timestamps account for PostgreSQL precision. The obsolete callback is observed waiting on the real advisory lock, then a lock barrier precedes unchanged-state assertions. Initial reference failures exposed a missing await on NUnit5 Assert.ThrowsAsync; corrected before any Rust implementation.

Rust captures immutable upgrade identity, revalidates owner/generation/hash/expiry under the advisory transaction, reserves negotiated tokens atomically, and flushes the close reply before disconnect persistence. Independent fixture and implementation reviews found no material covered defect. The scope remains deliberately partial: Exchange invocation/result processing, SignalR text pings and server keepalive, direct upgrades without negotiation, fragmented/coalesced records, timer boundaries, credential-change races and commit recovery remain unverified. Current handshake cap32KiB differs from production64KiB; inactivity30s differs from production20s. Unsupported invocation traffic closes the socket. These gaps prohibit full SignalR compatibility claims.

Measured application coverage: **453/15,840 lines;77/1,298 branches**. Reproduced cumulative source-line union: **2,757/15,840** (+45), final pair source-line-union.json. Framework internals and initial preparation are excluded; measured fixture execution is included. Branches are not summed. Agent HTTP regression passes pair068aa217f32d4e279caab05c9664edc6 (.NET15.0s/Rust3.0s). Rust33passed/6ignored and Clippy all-targets warnings-denied pass. All owned containers stopped and retained. No real device, external notifications, deletion or deployment.

Next coherent slice: reference-first SignalR Exchange heartbeat/snapshot validation and persisted rollback, followed by command claim/results/readback and replay. Use only synthetic socket clients and local fixture rows. Continuation remains active.
# Rust backend migration tasks
Current checkpoint (2026-12-03): 39/101 bounded controller operations have shared HTTP evidence; cumulative measured .NET source-line union is2,712/15,840. Latest completed gate: agent HTTP authentication/negotiation, separate from controller inventory. Pair922e3bfe581743cb8de48ad444672e9f passes both backends. Next: real negotiated WSS handshake/connect lifecycle. Detailed evidence follows; older checkpoints are historical. Full migration is incomplete; continuation remains active.

Verified in-flight renewal checkpoint (2026-12-03): the identical expanded runtime HTTP workflow passes .NET then Rust in `admin-users-runtime-key-refresh-dd1ca75026144d6ea5c2675ee849de1c` (.NET137.7s/Rust126.6s, zero measured test warnings), after final .NET reference `admin-users-runtime-key-refresh-46200a5d990e48e7bd0aef8fc7b8a363`. A finite lock-only Users transaction holds an already-authenticated aged-E request. An independent writer appends G/revokes E; aged-G POST returns405 and renews under G while the first request remains blocked, proving discovery rather than merely routing. After releasing the lock, the E response succeeds and renews under G, while preserving the original authentication-time issued/expiry interval. G activation is strictly after the observed block and renewed E issued time is no later than that block. Full serialized-ticket comparison (apart from renewed timestamps), cookie/cache headers, real.NET unprotection and replay pass. Fresh/aged E are then rejected. Earlier failure/recovery, expiry-during-discovery and fixed-window assertions remain in the same workflow. Final19 key rows preserve every prior record; all six application tables remain unchanged; no deletions or external device traffic.

Rust separates key loading from endpoint queries using a second fixed PostgreSQL connection to the same validated isolated database. PendingRenewal captures the decision, serialized ticket and renewal timestamps before endpoint execution; protection occurs afterward using the latest cached ring and response-time key eligibility. Already-authenticated tickets are not reauthenticated after concurrent revocation. Independent review found no material scoped defect. Rust33passed/6ignored, Clippy warnings-denied and formatting pass. Static64 regression passes both targets in `admin-users-http-parity-e43aac518b164f3983c2b0668f5bd31a` (.NET15.0s/Rust3.0s), covering existing authorization, validation, renewal and error paths after the refactor. No test or graph runner remains active for this checkpoint.

Measured application coverage remains **384/15,840 lines and41/1,298 branches**; reconciled cumulative source-line union remains **2,366/15,840** in this pair's source-line-union.json. Framework authentication/key management is excluded; instrumented fixture reads/runtime writes are included, initial preparation excluded. Branch counts are not summed. **32/101 bounded operation credits**, full backend incomplete. All32 credited operations have shared HTTP evidence; this does not establish full behavior coverage. Remaining Admin gaps include ordinary cache expiry/background refresh, automatic generation, fallback/future/tied activation, other descriptors/encrypted keys, exact time boundaries, chunked renewal and production hosting. Next coherent application slice: isolated real-HTTPS/JWT SmartHome access and dashboard reference tests, with synthetic-only command-expiry side effects explicitly asserted; see task log design. Continuation stays active. Earlier gap statements below are historical.

Graph refresh completed after final source changes:147,854 nodes,394,450 edges,2,710 communities (`.codex-remote-attachments/admin-inflight-graph.log`). Known SQL/parser gaps remain; community labels use hub fallback where changed, no paid semantic labeling. Evidence and isolated containers retained.

Verified failure/recovery and post-startup-window checkpoint (2026-12-03): the identical expanded shared HTTP workflow passes .NET then Rust in `admin-users-runtime-key-refresh-e9a5b15c89554a499c611c1fcfba3916` (.NET139.2s/Rust126.2s, zero measured test warnings). The final source includes the timing guard after the entire post-window request sequence. Earlier references `admin-users-runtime-key-refresh-f0da058936ec4876b8f4341d36976505` and `admin-users-runtime-key-refresh-8323cb7e884d489194b86cfcbfb16fd7` established failure/recovery and post-window behavior respectively; the latter preceded relocation of that final guard.

A newly appended, fixture-owned revocation record is temporarily given a malformed GUID using an exact optimistic row update, then restored byte-for-byte in finally. Repeated unknown-key requests challenge while cached authentication survives the failed reload; after restoration, discovery and real .NET-validated renewal/replay recover. All other key records and six application tables remain unchanged. After the fixed startup window, another appended key remains undiscovered and a cached key remains accepted despite its externally appended revocation. The final timing guard proves earlier successful discovery did not extend the window. This covers post-window behavior, not an exact deadline or clock-jump boundary. No production Rust or .NET change was needed for these additional cases.

Measured application coverage remains **384/15,840 lines and 41/1,298 branches**; reconciled cumulative source-line union remains **2,366/15,840** in this pair's `source-line-union.json`. Framework key-management coverage is excluded; instrumented fixture reads/runtime writes are included, initial preparation is excluded. Branch counts are not summed. One stateful workflow adds no operation credit: **32/101 bounded operations**, full backend incomplete. Remaining gaps include concurrent revocation during in-flight renewal, ordinary cache expiry/background refresh, automatic generation, future/tied activation/fallback, other descriptors/encrypted keys, exact time boundaries, chunked renewal and production hosting. Next coherent slice is the shared reference for rotation during an in-flight sliding renewal; the task log records its locking and independent-key-connection requirements. Earlier outstanding-gap statements below are historical. Continuation remains active.

Knowledge graph refreshed successfully after the test source change:147,846 nodes,394,430 edges,2,709 communities. Existing SQL/parser limitations remain; no paid semantic extraction. `git diff --check` passes. Evidence and isolated containers are retained.

Final runtime-refresh verification (2026-12-03): **shared workflow passes .NET and Rust**, including expiry during a deliberately blocked key-repository read. Final pair `admin-users-runtime-key-refresh-5f52bc4b3fff41d98aaf3b220636e660` (.NET22.6s/Rust10.7s); strengthened expiry reference `admin-users-runtime-key-refresh-8b06610a14474d8383326e382ccd750e`. A fourth independently appended key is unknown to the running host; a read-blocking PostgreSQL transaction holds discovery until the cookie expires. pg_stat_activity proves the host was waiting while the ticket was valid. After lock release, both targets return the exact401 challenge without renewal; a fresh cookie under that same key succeeds. The lock-only transaction is always released without data writes. Rust now checks ticket time after awaited key discovery, resolving the independent review finding.

Static64 regression passed both targets in `admin-users-http-parity-f4c2a8b02d8b45b8bf812960b7b28741` before the final clock-order correction; the expanded final workflow verifies that correction. Rust33passed/6ignored, Clippy warnings-denied and formatting pass. Runtime measured application coverage remains384/15,840lines;41/1,298branches. Final cumulative line union is reconciled and unchanged at **2,366/15,840**, recorded in the final pair source-line-union.json; branch counts are not summed. Full backend remains incomplete at32/101 bounded operation credits. Next coherent slice: reference coverage for the startup-window boundary and failed key-repository refresh/recovery; ordinary cache expiry/generation and concurrent revocation during in-flight renewal also remain explicit gaps. Continuation stays active. Earlier runtime notes below are historical.

Latest runtime-key refresh checkpoint (2026-12-03): the shared HTTP workflow passes against .NET then Rust in `admin-users-runtime-key-refresh-4166affef1384b6583a4ab1731b3fd8f` (.NET14.4s; Rust2.8s), after strengthened reference `admin-users-runtime-key-refresh-d174c2ad86564c1f98e016ceec610863`. This is one stateful workflow, not an inflated endpoint/test count. `scripts/test-admin-users-runtime-key-refresh-parity.ps1` requires PowerShell7 and prepares two isolated PostgreSQL containers from one retained binary baseline dump. Both targets assert the identical seven-table baseline hash and reuse the exact initial cookies. The runner changes only the database port/container for isolated fixture writes and the HTTP base URL for the target; test behavior and assertions contain no target-specific branches. New runtime keys are generated by the same real IKeyManager workflow AFTER each target is warmed, so this cannot accidentally establish only startup-loading parity.

Covered: eight concurrent requests discover newly appended keyA; external revocation does not immediately invalidate cached knownA; bad-MAC knownA and malformed envelopes do not reload; unknownB triggers refresh and rejects fresh/aged A; agedB renews under B and decrypts/replays through real .NET. A third external rotation revokes B: bad-magic unknownC does not reload, but a valid20-byte header-only C request reloads before ciphertext rejection, after which B is rejected and C authenticates/renews/replays. Every HTTP phase checks unchanged canonical state. Each fixture append preserves all prior Id/FriendlyName/Xml records and all six application tables, and validates exactly the expected new key and revocation records. Config hashes and normalized clone configuration are checked. Containers and dumps remain retained; no production .NET change, deployment, deletion or external notifications.

Rust uses immutable keyring snapshots, a serialized reload gate and an atomic replacement after a complete bounded database load. Known-key requests keep their cached snapshot during a reload; unknown valid-envelope IDs force discovery only within the fixed two-minute startup window. A failed reload retains the prior cache and challenges the triggering request. The latter error path is not yet shared-HTTP verified. Framework source: https://github.com/dotnet/aspnetcore/tree/v10.0.0/src/DataProtection/DataProtection/src/KeyManagement . Existing descriptor/repository bounds remain in force.

Measured runtime-workflow scope: **384/15,840 application lines;41/1,298 branches**. Framework authentication/key-management is excluded; measured setup includes fixture reads and runtime key writes, while initial migrations/seeding/key preparation are outside instrumentation. The prior cumulative union is2,366/15,840; reconciliation and static64 regression are recorded below when complete. Rust tests33passed/6ignored and Clippy with warnings denied pass. No additional operation credit: **32/101 bounded operations**, full backend incomplete. Remaining gaps include fixed-window boundary/after-window behavior, ordinary cache expiry/background reload, failed repository loads/recovery, automatic generation, future/tied activation/fallback, other descriptors/encrypted keys, exact ticket-time boundaries, chunked renewal and production hosting. Historical static-snapshot statements below describe earlier checkpoints. Continuation remains active.

Latest persisted-key lifecycle checkpoint (2026-12-03): **64 identical shared Admin HTTP cases pass .NET then Rust**, final pair `admin-users-http-parity-e1c20a87595b49fa9aa2b3f17deea0a7`; global-revocation reference passed first in `admin-users-http-parity-b3d3fb0eac9d4c38b75b5db8abfda4bd`. Earlier static-specific lifecycle pair62 `admin-users-http-parity-910a7c0528714f74850f720197ff6934` and strengthened reference62 `admin-users-http-parity-d8ef7b21318044ce89ac0a9fd4d954ef` remain retained evidence. Existing58 cases remain, with six lifecycle cases added.

Real .NET IKeyManager APIs prepare four synthetic keys and three revocation records in PostgreSQL before instrumentation. Fresh/aged tickets signed by an expired unrevoked key remain accepted; aged tickets renew under the active key, decrypt with .NET, replay successfully, and the original expired-key cookie remains reusable afterward. Every renewal case now asserts the active envelope key GUID. Fresh/aged tickets under specifically or globally revoked keys produce exact empty401/login challenges without Set-Cookie. Two global cutoffs are persisted newer-first/older-second to prove maximum-cutoff semantics. The surviving expired key's creation date exactly equals the effective cutoff, testing strict creation-date comparison. All seven-table canonical snapshot hashes, including key records, remain unchanged across requests. No exported key list, fake principal, manual fixture cryptography or production .NET change.

Rust loads at most32 XML records of at most16KiB each at startup, applies specific revocations plus the maximum global cutoff after reading all records, and retains expired unrevoked keys for decryption. Global revocation uses creationDate < cutoff (equality survives), independently of row order. Renewal uses the latest activation candidate after validating that it is unrevoked/unexpired; it does not silently select an older key when .NET would require generation. Independent reviews found no material defect in the bounded static-keyring scope. Parser tests supplement HTTP parity and cover malformed inputs, ordering, cutoff equality, union and unsupported default states.

Measured application coverage remains **399/15,840 lines and48/1,298 branches** for this suite. Framework key-management code is excluded from that measurement; setup/migrations/key creation precede instrumentation; fixture reads/model setup remain included. Cumulative source-line union is reconciled separately in the final pair's source-line-union.json (prior2,366/15,840; branches are not summed). Full Rust tests **33 passed/6 ignored**, formatting and Clippy with warnings denied pass. The initial preparation-only failure `admin-users-http-parity-157aec04c9394582ae2a3480c002d28d` is not parity evidence: an expired key created too far in the past was ineligible for .NET fallback issuance; recent expired fixture dates corrected setup.

**32/101 bounded operations** remain credited; the full backend is incomplete. Remaining required gaps include runtime key refresh/revocation after host startup, automatic generation/rotation, future activation/clock skew, tied activation selection, fallback when the preferred key is unusable, encrypted key providers, alternate descriptors, exact expiry/half-life boundaries, malformed protected tickets, chunked renewal and production hosting. Supported specific/global revocation here is a startup snapshot, not live revocation propagation. Existing other endpoint/backend gaps remain. Owned containers are stopped and retained; no deploy/merge, real devices, mail, push or data deletion. Continuation stays active. Next coherent slice: reference tests for key discovery/refresh after startup, with controlled independent key writers and unchanged shared HTTP assertions, before Rust refresh implementation. Earlier checkpoints below are historical.

Latest database-key checkpoint (2026-12-03): **58 identical Admin HTTP cases pass .NET then Rust**, pair `admin-users-http-parity-105561b48784464e862e8e4ed3b5be99`. The database-backed .NET reference passed first in `admin-users-http-parity-48129dc58b5e474a89ab4289794fd42c`; a second reference pass after removing the separate key export is `admin-users-http-parity-b38f97eb36754add85b968e00004360f`. The final pair also verifies the snapshot-hash change.

The shared fixture now uses the real production `PersistKeysToDbContext<PassiDbContext>` repository, PassiApp application name, seven-day key lifetime and automatic key generation in a fresh isolated database before instrumentation. Both targets read the same DataProtectionKeys record. Rust loads XML directly from PostgreSQL at startup; it does not consume keys from configuration or a filesystem. Configuration retains only a SHA256 hash of the canonical seven-table snapshot, including key records. Every case verifies unchanged persisted rows, including renewed-cookie decrypt/replay and concurrent requests. No production .NET code changed in this slice.

Rust accepts one currently active plaintext version1 .NET10 AES-256-CBC/HMACSHA256 key. Its query caps row count and XML size, and the XML parser disables DTD/external entity resolution, limits nodes, validates unique expected elements and rejects unsupported descriptors, encrypted keys and lifecycle states. Five parser tests supplement HTTP parity; they do not prove endpoint behavior for malformed repositories. Parser reference: https://docs.rs/roxmltree/0.21.2/roxmltree/struct.ParsingOptions.html . Independent review of the preceding fixture change identified indirect key export through raw snapshots; canonical snapshot hashing resolves that issue without weakening unchanged-data assertions.

Measured application coverage is unchanged: **399/15,840 lines and48/1,298 branches** for this suite; reconciled cumulative source union **2,366/15,840**, recorded in the final pair's source-line-union.json. Preparation/migration/key generation happen before instrumentation. Framework Data Protection internals are excluded; fixture reads/model setup remain included. Rust tests **27 passed/6 ignored**, formatting and Clippy with warnings denied pass. Owned containers are stopped and retained. Bounded operation credit remains **32/101**; full migration is incomplete and continuation remains active.

Next required slice: shared reference cases for multiple keys, expired-but-unrevoked key decryption, revoked-key rejection, and renewing with the active default key, followed by Rust parity. Runtime reload, key rotation/generation, encrypted-key providers, alternate descriptors, exact time boundaries and production hosting remain unverified. Startup loading a single active synthetic key does not establish lifecycle or production replacement parity. Prior checkpoints below are historical.

Latest Admin renewal checkpoint (2026-12-03): **58 identical shared HTTP cases pass .NET then Rust**, pair `admin-users-http-parity-7450430f3aa54d0cbae8d92e1342d0c9`; reference passed first in `admin-users-http-parity-9ea72ec2267e4fc389ff8eaf4c48a429`.
The existing47 cases remain, with11 renewal cases added. Real synthetic cookies issued18hours ago with6hours remaining exercise persistent/session cookies, nullable/true/false AllowRefresh, renewal on successful200 and denied/error401/403/400/500/405 responses, alternate serialized ticket scheme, and four concurrent requests using the same original cookie. Renewed cookies are parsed and decrypted by the real .NET TicketDataFormat for BOTH implementations, checking claim values/types/issuers/properties, identity metadata, custom authentication properties, scheme, issue-time bounds, unchanged24-hour lifetime, cookie/cache attributes, and successful replay without another immediate renewal. Concurrent renewals must emit four distinct protected cookie values. All persisted table snapshots remain unchanged.

Rust renewal preserves the serialized identities and property order, changes only issue/expiry values, and uses OS randomness for fresh Data Protection modifier/IV plus AES-256-CBC/HMACSHA256 protection. Authentication/renewal occurs before method/authorization dispatch so even denied requests match .NET. Independent review caught the serialized scheme preservation difference; the fix and dedicated shared reference case are included in the final58 pair. Extreme renewed dates outside .NET's representable range fail closed; exact extreme-error envelopes remain unverified. No .NET production code changed.

Measured scope remains **399/15,840 .NET lines and48/1,298 branches**. These renewal internals belong to ASP.NET framework code, outside the five application assemblies, so the extra behavior coverage must not be presented as additional application line/branch coverage. Preparation/migrations stay outside instrumentation. The source-line union is reconciled from the prior2,366-line manifest by `.codex-remote-attachments/reconcile-admin-renew-coverage.ps1`; see the final pair's `source-line-union.json`. Rust unit tests22passed/6ignored, Clippy with warnings denied, and formatting checks pass. The preliminary57 pair `admin-users-http-parity-a0130ea52e7241a48038932c3418edf4` is retained; the initial reference header-format failure `admin-users-http-parity-58dbaad037f943c58f66ed4ef2568dfb` is not parity evidence.

Bounded operation count remains **32/101**. Remaining cookie gaps: production database-backed key loading/default-key activation/rotation/revocation, multi-key issuance (currently fails closed), non-AES256-CBC/HMACSHA256 descriptors, exact half-life/expiry boundaries and controlled clocks, absent/malformed date/refresh properties, multi-identity/actor corpus, large-cookie renewal/chunk-size boundaries and stale chunk cleanup, and renewal outside GetUsers. Chunk-output code exists but has no shared renewal coverage yet. Existing route/content-negotiation/timestamp-tie/database-failure gaps remain. No production deployment, real keys, devices, email or push; owned synthetic containers were stopped and retained.

Next coherent slice: shared reference coverage for key lifecycle and real database-backed Data Protection keys, followed by Rust parity; retain the synthetic isolation guard. The complete backend migration is not verified; continuation remains active. Earlier checkpoints below are historical.

Latest Admin/GetUsers checkpoint (2026-12-03): **47 identical shared HTTP cases pass .NET then Rust**, pair `admin-users-http-parity-130acad97d2440278df8be8ca276b5bd`.
The 47-case .NET reference passed first in `admin-users-http-parity-fc2fa660ccd444eeacbdd4df6da7c823`.
`BackendContractTests/AdminUsersHttpContractTests.cs` uses real Kestrel, the production Admin controller/authorization filter/ObjectMapper/error middleware, real Cookies authentication and AES-256-CBC/HMACSHA256 Data Protection. The Rust target reuses the exact reference-issued protected cookies, synthetic key material and PostgreSQL rows; only the HTTP base URL changes. No bearer/fake-principal shortcut.

Final independent review also caught fractional timestamp formatting and correlation-header validation differences. Rust now trims fractional trailing zeros like System.Text.Json and uses the existing correlation validator. Exact .12/.12345 timestamps across all DTOs plus invalid/65-character/duplicate-header cases pass in the final47 pair. Earlier44-case pair `admin-users-http-parity-218d1fa63dee41ee91ef6fc5d4b5eed1` remains historical evidence.

Coverage includes 101-user pagination/default/duplicate/case/invalid/overflow queries, latest-only certificate/invitation/session and device projection, all DTO fields/nulls with private certificate exclusion, first NameIdentifier authorization, nonadmin/role-only/missing/case-mismatch identities, expired/tampered/truncated/wrong-purpose/wrong-key/unknown-key cookies, complete/incomplete cookie chunks, duplicate/case-insensitive cookie names, forbidden unauthenticated identities, method rejection, route case/trailing slash and eight concurrent reads. Every case verifies unchanged persisted Users/Devices/Certificates/Invitations/Sessions/Admins snapshots. The reference returns 401 plus login Location for invalid cookies, 403 plus error Location for a valid ticket with no authenticated identity, and 401 problem JSON without Location for authenticated non-admins. Rust preserves these distinctions.

Measured .NET scope: **399/15,840 lines and 48/1,298 branches**. Preparation/migrations/seeding now run BEFORE instrumentation; the early 11,824-line setup-inclusive report is explicitly excluded from the API union. Measured scope still includes fixture reads/model setup and excludes WebApp/mail/framework authentication code. Reconciled source union is **2,366/15,840 lines** (+93; branches are not summed), recorded in the pair's `source-line-union.json`; reconstruction helper `.codex-remote-attachments/reconcile-admin-coverage.ps1` reproduces the previous 2,273 lines before adding the new report.

Rust adds isolated `PASSI_CONTRACT_ADMIN_CONFIG` gating, actual Data Protection decryption/ticket parsing and read-only PostgreSQL DTO projection. Synthetic run/database/password/loopback guards remain mandatory. Independent crypto review checked the supported framing/KDF/MAC and found two parser differences (expiry syntax and duplicate claim properties), corrected before the paired run. Rust unit tests:22 passed/6 ignored; final Clippy and formatting checks recorded separately. No production deployment or real keys/devices/notifications were used. All owned containers are stopped and retained.

Bounded operation credit: **32/101** (18 PassiAPI +14 OIDC), not full endpoint or backend parity. Explicit remaining Admin gaps: sliding expiration/renewal and reissued-cookie interoperability, production database-backed Data Protection key discovery/rotation/revocation, other encryption descriptors, protected malformed-ticket corpus, exact expiration boundary/clock skew, encoded routes/content negotiation, malformed cookie headers, multi-identity tickets, ties between creation timestamps, and non-OFFSET database failures. The new route remains synthetic-host-only. Prior checkpoints below retain historical counts.

Next coherent slice: shared Admin cookie renewal/expiration and key-lifecycle reference cases, then Rust parity; do not claim production-cookie hosting parity until those and the production key loader are verified. Continue automation; full backend migration remains incomplete.

Latest declared-body checkpoint: **297 identical shared HTTP cases pass .NET then Rust**
(223 logout plus74 POST-userinfo), pair
`oidc-http-parity-349e81be855547ce92222c915f1c6f3f`.
The fixed .NET reference passed first in
`oidc-http-parity-0e5339afb9124ac2ad5ccebf33f6d00a`, then passed again in the pair.
Twelve added cases use exact Content-Length29,999,999 /30,000,000 /30,000,001,
with/without a valid antiforgery header, on both keep-alive and explicitly closing
HTTP/1.1 connections using Expect:100-continue. Padding values remain below3 MiB;
this isolates the total request limit from form value limits. All responses assert
exact full userinfo projection or empty400; all PostgreSQL/Redis snapshots stay unchanged.

This increment fixes a .NET reference defect. The original oversized header-token
request aborted its response in `oidc-http-parity-e78333dabcbf4bf1a881b2015ccb6111`
(290 passed/one failed). Connection:close alone was insufficient: a temporary291-pass
run `oidc-http-parity-e915544218de42edaaf3659f8a2d4f99` was followed by the same abort in
`oidc-http-parity-a60ddb5d46de4f83936f94dfcbf744f5` (290 passed/one failed).
These failed/intermediate artifacts are retained and are not parity evidence.
Kestrel drains unread bodies after the application response even for non-keep-alive
requests. UserInfo now rejects a declared oversized POST before starting JSON, using
IHttpMaxRequestBodySizeFeature.MaxRequestBodySize rather than a hard-coded .NET limit.
The new empty400 matches the existing form-token rejection and Rust's existing guard.
Authorization/antiforgery precede the action. GET, unknown lengths, absent features and
unlimited host settings retain their previous guard behavior. No Rust code changed.
Independent review found no defect; configured/unlimited host behavior was reviewed
in code only and remains outside measured HTTP parity. Synthetic containers retained.

.NET paired scope is354/15,840 lines and74/1,298 branches. Framework middleware is
excluded, fixture execution included, WebApp/mail excluded; branches are never summed.
Remaining transport gaps: chunked/unknown-length oversized bodies, no-Expect boundary
requests, incomplete/slow uploads, configured/disabled host limits and broader multipart
limits. Production DataProtection/cookie hosting and broader identity/negotiation remain
open. Bounded operation credit remains31/101; full migration is incomplete.
Fresh identity regression176 passes both targets in
`oidc-http-parity-9066e4624982466794aa8f0d745b21c8` (172/15,840 lines,55/1,298 branches).
Fresh metadata regression27 passes both targets in
`oidc-http-parity-9b89056593e6421e8f42cadb1b205572` (110/15,840 lines,14/1,298 branches).
Reconciled aggregate is2,273/15,840 unique lines (previous2,269/15,836). The union
manifest in the297-case pair excludes all historical AuthorizationController positions
and uses fresh logout/userinfo, identity and metadata reports. Four executable guard
lines were added and covered; source positions were not naively merged. Continuation stays active.
AST graph refresh completed:147,670 nodes,393,966 edges,2,713 communities.
Existing SQL dependency/legacy parser gaps remain. Log:
.codex-remote-attachments/userinfo-transport-graph.log.
Next coherent workflow: Admin/GetUsers with real cookie authentication, admin policy,
pagination and nested DTO mapping against isolated PostgreSQL.
Source: [Kestrel response completion and body drain](https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.0/src/Servers/Kestrel/Core/src/Internal/Http/HttpProtocol.cs).

Previous body-size checkpoint: **285 identical shared HTTP cases pass .NET then Rust**
(223 logout plus 62 POST-userinfo), pair
`oidc-http-parity-59ea9bb865734b86a060ad4723b0f33c`.
Reference-only275 passed first in `oidc-http-parity-8487d5f025a4412aa99461386cf1734a`;
expanded285 reference passed in `oidc-http-parity-cf697febf8de4ea08ddcb4b6bb7cd727`.
The initial pair `oidc-http-parity-b95899210fb648b09b5e489ef7e57517` preserved nine
Rust failures (266 passed), after all275 .NET cases passed: seven wrongly rejected
large bodies and two multipart uploads reset while sending with valid CSRF headers.

Twenty-five new API cases cover URL-encoded values around2 MiB and at/above4 MiB,
two3 MiB values in one form, multipart values around2 MiB, keys2048/2049 bytes,
percent-encoded values whose wire length crosses4 MiB, and logout large-body parsing
with/without header tokens. A valid header bypasses userinfo form validation; logout
still parses its body. Success asserts exact claims/redirect and failures assert empty400.
Complete PostgreSQL/Redis bytes/expiry snapshots remain unchanged.

Rust now uses a30,000,000-byte body guard in this isolated validator instead of2 MiB;
URL-encoded keys and values are measured before decoding (2048 and4,194,304 bytes).
Multipart receives an explicit extractor limit. For userinfo headers, the MAC is
verified first, then incoming chunks are discarded without buffering or form parsing,
avoiding reset of an unfinished HTTP upload. No .NET production code changed.
Independent review found no new defect. Rust22 tests pass/six live-store ignored;
formatting and all-target Clippy pass. Synthetic containers stopped/retained.
.NET paired scope350/15,836 lines,67/1,290 branches; framework middleware excluded,
fixture execution included, WebApp/mail excluded. Branch counts are never summed.

Explicit remaining gaps: the30 MB transport boundary, interrupted/slow uploads,
non-UTF8 form encodings, multipart larger-body/section/header limits, production
DataProtection/cookie hosting, broader identity and response negotiation. The bounded
operation credit remains31/101; full backend migration remains incomplete.
Next: characterize transport-edge behavior before claiming body-limit parity, then
continue Admin/GetUsers with real cookie authentication and isolated PostgreSQL.
Sources: [ASP.NET FormPipeReader](https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.0/src/Http/WebUtilities/src/FormPipeReader.cs),
[FormOptions](https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.0/src/Http/Http/src/Features/FormOptions.cs),
[Kestrel limits](https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.0/src/Servers/Kestrel/Core/src/KestrelServerLimits.cs).
These sources guide implementation; only the cases above establish measured parity.
The176-case identity regression passes both targets in
`oidc-http-parity-ff23c8ee7c304d1481fbcccca3f4b1ee` (170/15,836 lines,51/1,290 branches).
Reconciled aggregate remains2,269/15,836 unique lines; source-line-union.json in the
285-case pair records the latest reports. Added boundary tests reach no additional
application lines. Continuation remains active.
AST graph refresh completed:147,666 nodes,393,955 edges,2,631 communities.
Existing SQL dependency/legacy parser gaps remain. Log:
.codex-remote-attachments/userinfo-body-graph.log.

Previous POST-userinfo boundary checkpoint: **260 identical shared HTTP cases pass
.NET then Rust** (219 logout plus41 POST-userinfo), pair
`oidc-http-parity-1824bf3cb7d24b679bfdbdb95ac12dc2`. The260-case reference passed
first in `oidc-http-parity-02445a29abd74a6db35d44c6823da82f`.
Twenty-three new cases cover valid/missing/tampered/file multipart tokens, repeated
header/form tokens with equal or different values, URL-encoded and multipart forms
with1024/1025 total fields, boundary lengths128/129, and rejection of query/JSON/text
body tokens. Valid header tokens skip body parsing, including over-limit forms.
Exact full userinfo projection or empty400 responses are asserted. Full PostgreSQL
rows and Redis bytes/expiry snapshots remain unchanged. No production code changed.
Independent review found no test defect; byte-size limits remain an explicit gap:
Rust's form-body cap is2 MiB and its parity with .NET has not been established.
Next narrow slice: probe body sizes below/above2 MiB with/without valid headers,
then fix any observed discrepancies. Broader identity/negotiation, production
DataProtection/cookie hosting, and Admin/GetUsers remain open.
.NET measured scope remains350/15,836 lines and67/1,290 branches; framework middleware
excluded, fixture execution included, WebApp/mail excluded. Branch counts are not summed.
Reconciled aggregate remains2,269/15,836 unique lines; source-line-union.json in the
260-case pair records the measured reports. No new application lines were reached.
Prior176-case identity and metadata evidence remains applicable because application
source is unchanged. Synthetic containers stopped/retained. Bounded operation credit
remains31/101; full backend migration remains incomplete and continuation stays active.
AST graph refresh completed:147,657 nodes,393,901 edges,2,652 communities.
Existing SQL dependency/legacy parser gaps remain; log is
.codex-remote-attachments/userinfo-post-boundaries-graph.log.

Previous POST-userinfo checkpoint: **237 identical shared HTTP cases pass .NET then
Rust** (219 logout plus18 POST-userinfo), pair
`oidc-http-parity-c2c2441f01e24d3db4c1765e3c44e231`. Reference237 passed first in
`oidc-http-parity-5bcdbe833b2746ce8138d8e0a9e43b18` before Rust implementation.
The new workflow obtains a real antiforgery cookie/token from authenticated logout
GET and uses it on POST /openidc/connect/userinfo. Cases verify exact full claims
projection, form/header/JSON/no-body transports, malformed multipart with valid header,
repeated POST and unchanged GET, subject/anonymous transitions, missing/malformed/wrong-key
bearer challenges before antiforgery, missing/tampered token, header precedence including
empty headers, cookie mismatch, and valid-CSRF identity without subject returning401.
Rust shares logout's cookie/identity/HMAC validator; validation-only mode returns before
redirect/store logic and skips form parsing when a header is present. Authentication
precedes CSRF; subject validation/projection follows it. The route remains restricted to
the explicit isolated antiforgery configuration; no production DataProtection compatibility
is claimed. No .NET production change. Full Redis/PostgreSQL snapshots remain unchanged.
Rust22 tests pass/six live-store ignored; formatting/all-target Clippy pass. Independent
review found no defect. Valid multipart POST and duplicate antiforgery headers on this
specific operation, broader identity/body/negotiation boundaries and production hosting
remain gaps. Synthetic containers stopped/retained.
.NET combined scope350/15,836 lines,67/1,290 branches; framework middleware excluded,
fixture execution included, WebApp/mail excluded, branch counts not summed.
Bounded operation credit is now31/101: POST userinfo gains a successful verified workflow;
source recount corrected the denominator from100 by adding HomeEnrollmentController POST
/passiapi/api/smarthome/agent/homes/{homeId:guid}/enroll. Historical denominators remain
historical. Full backend migration remains incomplete; continuation remains active.
The176-case identity regression also passes both targets in
`oidc-http-parity-2a38cb0613d74cc2b3f6c912c49f23d1` (170/15,836 lines,51/1,290 branches).
Reconciled aggregate remains2,269/15,836 unique lines; source-line-union.json in the
237-case pair records the latest reports. UserInfo action lines already had GET coverage;
this increment adds verified POST workflow coverage, not new aggregate source lines.
Next broader new workflow candidate: Admin/GetUsers with real cookie authentication,
isolated PostgreSQL admin policy, pagination and nested DTO mapping; bearer-only tests
would not establish its production cookie-authentication behavior.

Latest complex-claim logout checkpoint: **219 identical shared HTTP cases pass .NET
then Rust**, pair `oidc-http-parity-5d7f997afcd24cc7872c71f68268d74e`.
The219-case reference passed first in `oidc-http-parity-4d67fd5e84044d1ab07e931e5b0d4e93`.
Fourteen additional cases cover null versus absent/empty claims, empty outer arrays,
boolean/string equivalence and changes,1.5/string equivalence, integer negative zero,
object/string JSON equivalence, changed object values/property order, nested arrays,
and null/mixed array element conversion. JWT timestamps stay fixed across each pair.
Reference behavior confirms integer -0 maps to claim string0. Review identified Rust's
serde negative-zero floating representation would preserve -0. Rust now parses signed
integer wire text before the existing floating path; decimals/exponents and out-of-range
integers retain prior handling. No .NET production change. Independent review found no
collateral defect in this narrow fix. Full PostgreSQL/Redis snapshots remain unchanged.
Rust22 tests pass/six live-store ignored; formatting and all-target Clippy pass.
Synthetic containers stopped/retained. .NET scope319/15,836 lines,49/1,290 branches.
Framework middleware is outside this denominator; fixture execution included; WebApp/mail
excluded; branches not summed. Operation credit30/100. Broader decimal/exponent spelling,
large-number precision, JSON whitespace/escaping, deeper nesting, other inbound aliases,
larger fallback sets, cookie identities and production hosting remain unverified.
The176-case identity suite also passes both targets in
`oidc-http-parity-5a7ff403887e459c8000620722234584` (170/15,836 lines,51/1,290 branches).
Reconciled aggregate remains2,269/15,836 unique lines; source-line-union.json in the
219-case paired evidence directory records current reports. Added behavior cases reach
no additional application lines. The fallback known-key and16-claim bounds remain.
Full backend migration is incomplete; continuation remains active.

Latest fallback-identity logout checkpoint: **205 identical shared HTTP cases pass
.NET then Rust**, pair `oidc-http-parity-3a072f4a763f4443aa3326b1e933c066`.
The205-case reference passed first in `oidc-http-parity-6367717b3d344d108500eff910232104`.
Twelve new cases cover identities without preferred nameidentifier/UPN: unchanged or
changed custom/name/role claims, distinct-key ordering, mapped name alias equivalence,
role-array ordering, preferred/fallback transitions, and changed token timestamps.
JWT timestamps are fixed per GET/POST pair except the explicit timestamp-change case.
Rust now binds fallback antiforgery to every mapped type/value plus validated issuer,
sorted by ordinal UTF16 claim type. The isolated fallback is deliberately limited to
known keys and at most16 mapped claims (matching stable insertion-sort tie behavior).
Other keys/larger sets remain501. Shared claim enumeration also serves preferred lookup.
No .NET production change. Full Redis/PostgreSQL snapshots remain unchanged.
The176-case identity regression passes both targets in
`oidc-http-parity-c373725eb3914c379700d8cf18bf9beb`. The initial overlapping attempt
`oidc-http-parity-c8877752d4b84d5abacfd35dd069d79b` passed176 .NET tests but failed to
collect coverage: Coverlet could not instrument locked OpenIDC.dll. The sequential
retry above passed with coverage. Do not run these coverage runners concurrently:
they instrument the same BackendContractTests/bin assemblies.
Rust22 tests pass/six live-store ignored; formatting and all-target Clippy pass.
Independent review found no defect in this slice. Synthetic containers stopped/retained.
.NET logout scope319/15,836 lines,49/1,290 branches; identity scope170/15,836 lines,
51/1,290 branches. Framework middleware is outside this denominator; fixture execution
included; WebApp/mail excluded; branch counts not summed. Operation credit30/100.
Remaining gaps include other inbound aliases, larger fallback collections, complex/null/
boolean/float claim values and precision, duplicate properties, cookie identities and
production hosting. Complex values under allowed keys are not explicitly rejected;
these12 cases do not establish their parity. Full backend migration remains incomplete.
Reconciled aggregate remains2,269/15,836 unique lines; source-line-union.json in the
205-case pair records the latest logout and regression reports.
Reference algorithm: ASP.NET Core10 DefaultClaimUidExtractor.GetUniqueIdentifierParameters.

Latest array-identity logout checkpoint: **193 identical shared HTTP cases pass .NET
then Rust**, pair `oidc-http-parity-5a9e066e0b5842ab81973b54371350d1`.
The reference193 passed first in `oidc-http-parity-2b41354f8db34e3293cbb088c9aaed94`.
Eight new cases cover nameid and UPN arrays: first-element selection, reordered values,
ignored later values, empty-array/empty-first fallback to UPN, and integer-to-string
identity equivalence. These use genuine signed JWTs and unchanged shared assertions,
with full PostgreSQL/Redis snapshot checks. Existing Rust behavior passes; no backend
implementation change was required. Independent review found no concrete defect.
Reconciled aggregate remains2,269/15,836 unique lines; source-line-union.json in the
193-case pair records the latest logout report and retained identity/metadata evidence.
Both synthetic containers stopped and retained. Measured .NET scope remains319/15,836
lines and49/1,290 branches. Framework middleware is outside this denominator; fixture
execution included; WebApp/mail excluded; branches not summed. Operation credit30/100.
This does not establish complete array compatibility: null/boolean/object/nested-array
items, mixed array/alias ordering, pure all-claims fallback, large numeric precision,
duplicate JSON properties, cookie identities and production hosting remain gaps.
Full backend migration remains incomplete; continuation remains active.

Latest preferred-identity logout checkpoint: **185 identical shared HTTP cases pass
.NET then Rust**, pair `oidc-http-parity-b868e39226d44fa58da93b9d4954be10`.
The frozen185-case reference passed first in
`oidc-http-parity-dd70af711ca840bdaab03b86db3c8cde` before implementation.
Twenty-three additional cases cover mapped sub/nameid/full-nameidentifier aliases,
integer/string subjects, UPN aliases, claim-type binding, first-claim ordering,
nameidentifier priority over UPN, ignored secondary/display claims, and empty-first
nameidentifier falling back to UPN. Genuine local RSA/JWT validation is used.
Rust now binds logout antiforgery to the selected preferred claim type/value/issuer;
UPN maps to its full claim URI. First-claim selection precedes the nonempty check.
Full Redis/PostgreSQL snapshots remain unchanged. No .NET production change.
The unchanged176-case identity suite also passes both implementations in
`oidc-http-parity-e13fe56196e2481a8645a2ee7691dc87`.
Rust22 tests pass/six live-store tests ignored; formatting and all-target Clippy pass.
Independent review found no blocker for this bounded slice. Containers stopped/retained.
.NET logout scope:319/15,836 lines and49/1,290 branches; identity regression scope:
170/15,836 lines and51/1,290 branches. Reconciled aggregate remains2,269/15,836 unique
lines; manifest `source-line-union.json` in the185-case paired evidence directory.
Framework middleware is outside this application denominator; fixture execution is
included; WebApp/mail excluded; branch counts are not summed. Operation credit30/100.
Remaining gaps include pure all-claims fallback (unsupported identities return501),
large numeric precision, object/array identities, duplicate JSON properties, broader JWT
boundaries, cookie identities, restart/production hosting, and dependency outages.
Full backend migration remains incomplete; continuation remains active.

Latest authenticated-logout checkpoint: **162 identical HTTP cases pass .NET then
Rust**, pair `oidc-http-parity-9fe4a53f53734ec3a1a2a9225688aa98`; reference162 passed
first in `oidc-http-parity-752b3263cdba4705b7242e47d18f7e2b`.
Sixteen new cases use genuine JwtBearer validation with synthetic local RSA/JWKS and
loopback metadata. They cover valid subject identity, subject/name changes, dropping
or adding authentication, expired/wrong-key/wrong-issuer/malformed tokens, missing or
tampered antiforgery, and repeated registered redirects. Same-subject name changes
remain valid; subject/authentication changes return400; invalid tokens are anonymous
for this AllowAnonymous action. Repeated logout preserves bearer usability and does
not claim token revocation. Full Redis/PostgreSQL snapshots remain unchanged.
Rust reuses its verified JWT identity path and binds the HMAC request token to an
unambiguous tuple of mapped nameidentifier type, subject and issuer after the fixed
32-byte cookie. Anonymous identity has a distinct marker. Only nonempty string sub
with exactly one mapped nameidentifier is enabled; verified unsupported/ambiguous
identity shapes return501 instead of silently becoming anonymous. This remains an
isolated-host feature. Independent review found no blocker for this bounded slice.
No .NET production changes. Rust22 tests pass/six live-store
ignored; formatting and all-target Clippy pass. Synthetic containers stopped/retained.
.NET scope319/15,836 lines,49/1,290 branches; aggregate unique2,269/15,836 unchanged.
Manifest: paired evidence `source-line-union.json`. Framework middleware lines are not
in this measured application scope; fixture execution included; WebApp/mail excluded;
branches not summed. Operation credit30/100. Remaining gaps: fallback/no-sub identities,
claim aliases/collisions/arrays, broader JWT boundaries in logout, restart and production
hosting, cookie identities, remaining cached-client deserialization and dependency outages.
Full backend migration remains incomplete.
Source consulted for identity binding: [ASP.NET Core10 DefaultClaimUidExtractor](https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.0/src/Antiforgery/src/Internal/DefaultClaimUidExtractor.cs).


Latest cached-client parsing checkpoint: **146 identical HTTP cases pass .NET then
Rust**, final pair `oidc-http-parity-00b7ee846cf048069ce0961bfc51a3cd`. Reference146
passed first in `oidc-http-parity-c99464a1ede548c5a4afa18f7ac6f585`.
Nine additional cases cover lowercase/uppercase RedirectUris, positive/negative integer
redirect values, null-only and mixed primitive/null lists, ignored nested unknown
properties, and invalid boolean model/list shapes. Existing repeated-request, local
redirect recovery, healthy-client recovery and full Redis/PostgreSQL snapshots apply.
First pair `oidc-http-parity-a71612e09a7f4b0da88a21a57ffb19c7` confirmed four Rust
mismatches (property casing and integer42/-42). Rust now resolves a single property
case-insensitively and matches signed/unsigned64-bit integer decimal strings, while
retaining complete-list validation before matching. No .NET production change.
Final pair146 passes both targets. Rust22 tests pass/six live-store ignored; formatting
and all-target Clippy pass. Independent review found no blocker. Containers stopped
and retained. Scope319/15,836 lines,49/1,290 branches; reconciled aggregate remains
2,269/15,836 unique lines. Manifest: paired evidence `source-line-union.json`.
Fixture execution included; WebApp/mail excluded; branches not summed. Operation credit
remains30/100. Boolean/float conversion spelling, large integers beyond64-bit,
duplicate/case-colliding properties, invalid unrelated model fields, raw historical
envelopes, dependency outages, exact expiry-boundary races, authenticated logout/cookie
identities and production hosting remain unverified. Mixed-list success does not prove
boolean/float conversion. Next reference slice: authenticated logout with controlled
signing keys or remaining cached-client deserialization. Full migration incomplete.


Latest malformed-cache logout checkpoint: **137 identical HTTP cases pass .NET then
Rust**, final pair `oidc-http-parity-d7ce7a0bc2cb41949950070f2fbe6e97`; reference137
passed before Rust changes in `oidc-http-parity-ca13021d98644c79bc12cc5bdf1baba7`.
Eleven new cases cover malformed JSON, non-object model roots, invalid redirect-list
shapes, nested object/array elements (including after a matching redirect), and empty
or null redirect lists. Every fresh cache key shadows a matching synthetic PostgreSQL
row. Repeated external requests prove no database fallback; local redirects bypass the
corrupt record, and a healthy client still works afterward. All fixture string values,
absolute expiries and PostgreSQL columns/audit timestamps remain unchanged.
First pair `oidc-http-parity-e7e8a70ed0924310a80547cd25141abc` exposed three Rust302
versus .NET500 discrepancies and13 further failures from the ServiceStack6000-request
quota in snapshot checks. Rust now validates the entire redirect list for nested
objects/arrays before matching, mirroring Newtonsoft materialization. Snapshot checks
now use one atomic EVAL_RO with KEYS/GET/PEXPIRETIME instead of per-key round trips;
no assertions were removed. Final pair passes without quota errors. Containers stopped
and retained. Rust22 tests pass/six live-store ignored; fmt and all-target Clippy pass.
Independent review found no blocker. Measured scope319/15,836 lines,49/1,290 branches;
reconciled aggregate2,269/15,836 unique lines, unchanged. Manifest: paired evidence
`source-line-union.json`. Fixture execution included; WebApp/mail excluded; branches
not summed. Operation credit30/100. Remaining gaps include primitive coercion, property
name casing/duplicates, invalid unrelated model fields, raw historical envelopes,
dependency outages, exact expiry-boundary races, authenticated logout/cookie identities
and production hosting. Next reference slice: cached-client deserialization semantics
or authenticated logout with controlled signing keys. Full migration remains incomplete.


Latest logout-expiry checkpoint: **126 identical HTTP cases pass .NET then Rust**,
paired evidence `oidc-http-parity-c167a9b7fcce44e58f8535fe406cc67a`.
Reference126 passed first in `oidc-http-parity-386f03e8138d465bbe8230dceef72ca3`;
final pair increases the fresh synthetic cache TTL from3s to8s for scheduling margin.
Six new cases cover Redis-only and PostgreSQL app/web shadow expiry, sequential and
concurrent reads, rejection of the old Redis redirect, exact PostgreSQL fallback,
and reuse of a confirmation form created before expiration. Expiry is observed with
PTTL=-2 before post-expiry requests. Reads preserve raw bytes/absolute expiry while
live, never recreate the expired key, and leave all unrelated Redis data and all
PostgreSQL columns/audit timestamps unchanged. Only fresh fixture keys expire.
No production code change was needed. Independent review found no correctness blocker;
its timing-margin recommendation was applied. Synthetic containers stopped/retained.
Measured .NET scope remains319/15,836 lines and49/1,290 branches; reconciled aggregate
unique covered lines remains2,269/15,836. Manifest is `source-line-union.json` in the
paired evidence directory. Fixture execution included; WebApp/mail excluded; branches
not summed. Operation credit remains30/100. Exact expiry-boundary races, dependency
outages, malformed historical Redis values, authenticated logout/cookie identities,
remaining multipart boundaries, and production hosting remain unverified.
Next: establish shared reference tests for malformed cached clients or authenticated
logout with controlled signing keys. Full backend migration remains incomplete.


Latest registered-logout checkpoint: **120 identical shared HTTP cases pass .NET
then Rust**, final pair `oidc-http-parity-c3dda54e6a7b4db497d1688b6b38193b`;
reference120 passed before Rust implementation in `c48f4806ca954d2096759539cdb667e9`.
31 added cases cover PostgreSQL app/web/WEB, Redis-only/null/empty redirect lists,
Redis-over-PostgreSQL precedence, raw-null fallback, unknown/empty clients, exact
ordinal redirects (case, query, fragment, slash and port changes rejected), local
redirects, form/query precedence, and repeated/concurrent reads. All cases assert
all registered-client columns/audit timestamps plus every Redis key/raw value and
absolute expiry remain unchanged. No token consumption or notification occurs.
Rust optional LogoutStores validates matching synthetic run IDs, password-protected
loopback Redis and PostgreSQL on nondefault ports before connecting; reads only.
It preserves ClientStore Redis-first fallback and List.Contains semantics, without
Check URI normalization. Store-free external-client redirects remain501; authenticated
requests remain501. New wrapper: `rtk pwsh -NoProfile -File scripts/test-oidc-logout-http-parity.ps1`.
Fresh store-free89 pair `3a16d2df33bb44e4ad87a1297878c48f` also passes. Rust22 tests
pass/six live-store ignored; all-target Clippy and formatting pass. Independent review
found no blocker for this bounded slice. Synthetic containers stopped and retained.
Measured .NET scope319/15,836 lines,49/1,290 branches; aggregate unique covered lines
2,269/15,836 (previous2,267/15,836), using current controller positions and prior
fresh OIDC/metadata reports. Manifest:
`BackendContractTests/TestResults/oidc-http-parity-c3dda54e6a7b4db497d1688b6b38193b/source-line-union.json`.
Fixture execution included; WebApp/mail excluded; branches not summed. Conservative
operation credit remains30/100. Gaps: expiry transitions, dependency outages, malformed
historical Redis payloads, authenticated logout/cookie identities, multipart byte limits
and malformed parameters, restart/production hosting. Next reference slices: read-only
client-expiry transitions and/or authenticated logout using controlled signing keys.
Full backend migration remains incomplete. Historical checkpoints follow.


Latest header-error checkpoint: **89 identical shared logout HTTP cases pass .NET
then Rust**, pair `oidc-http-parity-b0e4534c7b0b4ef282f096893ecd24f1`; corrected
reference89 passed first in `oidc-http-parity-8f182e52cb4a45bd8edf76fe59c992d1`.
Fourteen header-token variants exposed nine .NET500s and one mistaken expectation:
attachment sections are ignored, so valid-header attachment-only requests redirect.
Failure evidence: `5d362d1c623249db937f9b9cab8da0da`; detailed exception evidence
`ae2dca23c07342ebab91e689eb0f360c`. InvalidDataException-only correction left two
truncated/wrong-boundary IOException failures (`bdc9adeaa50d4fffb5d2120d3ba4bb54`).
LogoutPost now maps InvalidDataException/IOException ONLY from ReadFormAsync to400.
Cancellation and downstream store/redirect failures remain outside the catch. This
also maps parser buffering/storage IOExceptions to400 (same exception family).
Rust ignores non-form-data attachment sections without using their values or tokens;
all sections still count toward limits. Every malformed scenario is followed by a
successful valid form in the same browser. Independent review accepted the narrow fix.
Fresh regressions: OIDC176 pair `b6a8020b55074b9e8464abbc55dc6786`, metadata27 pair
`bef2171b91bf4bb5b1cd6e8b20ff981e`; .NET logout unit11 pass as supplemental evidence.
Rust22 pass/six live-store ignored; formatting and all-target Clippy pass.
Measured logout scope62/15,836 lines,32/1,290 branches. Reconciled aggregate source
union is2,267/15,836 (previous2,261/15,830); old AuthorizationController line positions
were excluded before adding fresh logout/OIDC/metadata reports. Manifest:
`BackendContractTests/TestResults/oidc-http-parity-b0e4534c7b0b4ef282f096893ecd24f1/source-line-union.json`.
Branches are not summed; fixture execution included; WebApp/mail excluded; operation
credit remains30/100. Remaining gaps: body/key/value/header byte limits, malformed
or duplicate disposition/boundary parameters, encoding/continuations, cookies/restart,
registered-client redirects, authenticated logout and production hosting. Next coherent
slice: registered-client logout redirect allowlists using isolated Redis/PostgreSQL,
with the same reference-first suite and persisted-side-effect assertions.
Historical checkpoints below retain their original scope; full migration incomplete.


Latest malformed/limits checkpoint: **75 identical shared HTTP cases pass .NET then
Rust** in `oidc-http-parity-541ec44cf959496cafd89b3991a9c4bb`; reference-only75
passed first in `oidc-http-parity-604378014dd64d07ace1d437cbb1fff4`.
Fourteen added cases: six malformed multipart requests (missing/wrong boundary,
truncation, missing/invalid disposition and invalid header), each followed by a
successful valid form in the same browser; inclusive1024/1025 counts for URL-encoded
repeated values, multipart text and multipart files; quoted ASCII boundary128/129.
Pre-fix Rust failed three over-limit cases in `oidc-http-parity-d73de85f7070447a93cf62e7b254cf56`
while .NET73 passed. Rust now enforces1024 URL-encoded values/multipart sections
(including files before skipping them) and128 UTF-16 boundary units. Non-ASCII
boundary parity is not claimed. Independent review found no blocker for this scope.
Rust22 tests pass, six live-store tests ignored, all-target Clippy and formatting pass.
.NET measured coverage stays56/15,830 lines and32/1,290 branches; exact covered
source-line keys match the prior61-case run. Aggregate remains2,261/15,830 and
operation credit30/100. Framework rejection paths increase behavioral coverage,
not measured application-source coverage. No stores/real external effects touched.
Next required reference slice: malformed/over-limit forms WITH a valid antiforgery
header (parsing may move into the .NET action and produce500); do not infer those
results from these body-token tests. Remaining gaps: body/key/value/header byte
limits, duplicate/extended boundary parameters, disposition duplicates/continuations,
charset/encoding errors, multiple cookies, restart, registered-client redirects,
authenticated logout and production hosting. Historical checkpoints follow.


Latest disposition checkpoint: **61 identical shared HTTP cases pass .NET then Rust**
in `oidc-http-parity-50e253becee841ff8ee3721f9a1faa99`. Reference-only61 passed
first in `oidc-http-parity-71c1a5df069d495a96bd7e91d85b285d`.
Twelve added cases establish uppercase/mixed-case NAME, uppercase FILENAME,
UTF-8 filename*, empty filenames, escaped quotes and semicolons in filenames,
for redirect and CSRF file/value separation. Multipart framing/2MB size limiting
remain in Axum; mailparse0.18 parses disposition metadata. The intermediate MIME
media-type parser was replaced after independent review found quoted-value gaps.
Parser source: https://docs.rs/mailparse/0.18.0/mailparse/fn.parse_content_disposition.html
Rust22 tests pass (six live-store tests ignored); formatting and all-target Clippy
pass. Scoped .NET coverage remains56/15,830 lines,32/1,290 branches; exact covered
source-line keys match the preceding49-case run. Aggregate remains2,261/15,830,
operation credit30/100. These are bounded contract results, not full logout parity.
Remaining gaps include malformed/oversize multipart, duplicate disposition parameters,
extended encoding errors and continuations, field charset variants, multiple cookies,
restart, authenticated logout, registered-client redirects and production hosting.
Next: reference-test malformed/limit handling or wire isolated stores for registered
logout redirects; do not infer parser parity from the passing normal-form cases.
Historical checkpoints below retain their original scope.


Latest multipart checkpoint: **49 identical shared HTTP cases pass .NET then Rust**
in `oidc-http-parity-5516c34cdb5c4c6abf253469698b887d`, after reference-only49
passed in `oidc-http-parity-105f7b805322417086d72b364894aeff` before Rust edits.
Twelve added cases cover quoted/unquoted boundaries, missing/invalid/duplicate/file
CSRF tokens, header precedence, absent/empty/duplicate redirect fields and ordinary
file parts excluded from form values. Axum's multipart extractor replaces501 for
this bounded slice; its default2MB body bound is retained. Rust22 tests pass,
six live-store tests remain ignored; formatting and all-target Clippy pass.
Measured .NET scope:56/15,830 lines,32/1,290 branches including fixtures. Covered
source-line keys exactly match the previous37-case pair; aggregate remains
2,261/15,830 and operation credit30/100. No coverage increase is claimed.
Explicit gaps: malformed/oversized forms, charset variants, extended filename*
and uppercase disposition parameter names (multer parser compatibility risk),
multiple Cookie headers, restart, authenticated logout, registered-client redirects
and production hosting. Next reference slice: filename*/uppercase NAME/FILENAME
semantics before broader multipart parity claims. No stores or real notifications
were touched. Historical checkpoints below retain their original scope.


## Current checkpoint (2026-12-03)

Latest logout gate: **37 identical HTTP cases pass .NET then Rust** in
`oidc-http-parity-3c4d9db231aa4db0ae0df867f84999d7`. Thirteen header cases cover
valid/invalid/missing/empty/duplicate/foreign-browser tokens, header-over-form
precedence, and JSON/text/no-body requests. Real .NET rejects an explicitly empty
header even when the form token is valid (initial assumption failed in
`baae0fad7a4241229d1cc104c1a570c0`; corrected reference37 passed in
`0deb90efdbdf4c4ea4a2307249f1bdd9` before Rust changes). Rust now preserves this
presence-based precedence, verifies the same cookie-bound HMAC and ignores
non-form bodies when selecting redirects. Multipart remains explicitly501;
authenticated and registered external-client redirects remain unported.
Measured scope56/15,830 lines and32/1,290 branches (previous30 branches).
The 56 covered source-line keys exactly match the prior logout pair, so the
reconciled aggregate remains2,261/15,830; no line-coverage increase is claimed.
Rust22 tests pass (six isolated live-store tests ignored); all-target Clippy clean.
Independent review found no blocker for this bounded header path. Remaining gaps:
multipart, registered clients/authenticated flows, malformed/oversized forms,
unusual media parameters, duplicate cookies, restart and full production hosting.
Next distinct reference slice: multipart antiforgery and redirect fields, followed
by real isolated Redis/PostgreSQL registered-client redirects. Keep operation30/100.

Prior slice: **24 identical anonymous URL-encoded logout HTTP cases pass .NET
then Rust** in `oidc-http-parity-a0a83e6c679141c1b78ba7e759f26a09`. Reference failures
were reproduced before Rust implementation: GET500 from unregistered Identity UI
services (`28108c52bf684d028558ac38440f15fa`) and POST500 from Bearer SignOutAsync
(`cd8db3be13754b14ba2ecf6999dd2cf8`). The .NET correction uses a standalone Razor
confirmation, whitelists hidden parameters, reads form values with per-key query
fallback, rejects controls in local redirects, and removes unsupported stateless
sign-out. It does NOT revoke bearer tokens or clear a relying party's session.
20-case corrected reference gate: `925004a6aae4471bbd420e3eadaa7464`.
The final shared24 gate includes real antiforgery, cookie binding, forged/missing
tokens, replay/earlier forms, HTML injection, redirect/form precedence and methods.
Rust is opt-in via a fresh PASSI_CONTRACT_LOGOUT_RUN_ID and isolated loopback OIDC
configuration; HMAC-SHA256 protects opaque CSRF values. Authenticated requests and
registered external-client redirects return501 and remain unported. Multipart,
antiforgery headers, duplicate cookies, process-restart behavior and full production
Startup remain gaps. No account/device/token records are removed by this slice.
Measured logout scope: 56/15,830 lines and30/1,290 branches including fixtures.
Existing OIDC176 passes both runtimes in `0c3f41278ca84dcab158bcac32a56aac`;
metadata27 passes both in `a3ecc7dbb1ae4ffbaf46c7c7650c2957`. Logout unit11,
Rust22 (six explicitly ignored live-store tests) and all-target Clippy pass.
Do not count the incomplete logout operations as fully migrated; retain30/100.
Next: extend the same logout suite with real isolated Redis/PostgreSQL registered
redirects, multipart/header antiforgery and authenticated cases before extending Rust.
No no-op authentication or object-store fake may establish this parity.
Reconciled paired source-line union is now **2,261/15,830**. Manifest in the final
logout pair's `source-line-union.json`: the previous2,218 was reproduced, all old
AuthorizationController positions removed, and fresh logout/OIDC/metadata reports
added. Historical repository/service exclusions remain intact. Branches are not summed.

Latest Check gate: **122 identical shared cases pass .NET then Rust**, run
`oidc-http-parity-720adfc0170d4b44aae697428a95b482`. Eight new cache-lifetime
cases cover public/confidential clients, expiring/persistent records and valid/invalid
redirects, each using GET and POST. Redis PEXPIRETIME must remain exactly unchanged
after every request; all SQL columns and retained Redis values/keys are also compared.
Only newly fixture-owned client records receive initial expiry/persistence settings.
Measured scope remains 493/15,825 lines and 106/1,278 branches including fixtures;
no line-coverage gain or aggregate union change is claimed. Operation count stays
30/100. This closes the client-cache lifetime gap for these read paths; it does not
cover actual expiration races, database outages/concurrent mutations or other flows.
Redis-only 97-case pair also passes with no skips in
`oidc-http-parity-490119129ea04dd291e04f021d161dfc`, measured 291/15,825 lines and
101/1,278 branches. Both runs retained and stopped their isolated containers.
Prior next-slice decision (now partially verified above): characterize logout through real HTTP, real antiforgery and
production-equivalent authentication before implementing Rust. Existing logout
unit tests substitute a no-op authentication service; they do not prove sign-out
works with Startup's default Bearer scheme. Resolve any reference failure first;
do not bypass antiforgery or substitute no-op sign-out to claim parity.

Latest Check gate: **114 identical shared cases pass .NET then Rust**, run
`oidc-http-parity-f68fa80d80dd4da3a3f1d3ceea61eaf3`. All 19 registered-client
redirect/precedence scenarios now execute both GET and POST and verify SQL/Redis
preservation after each request. Four additional cases exercise sequential and
concurrent four-request reads for public/confidential PostgreSQL clients, checking
every response, controlled backend calls and unchanged stored data. Concurrent
client mutation remains untested. Measured scope is unchanged: 493/15,825 lines,
106/1,278 branches (includes fixture execution); no aggregate increase claimed.
Operation count remains 30/100. Account/device deletion is outside the authorized
fixture-token consumption exception; continue nondestructive coverage first.

Full migration remains incomplete. The .NET concurrent client update/secret rotation
fix is verified. Shared Login52, Check89, Discovery/JWKS27 and token57 cases pass
both runtimes. Latest token57 pair: 5ad4d9fe83ef44589867726e2645ff16, measured
438/15,825 lines and134/1,278 branches. Refresh handling/store100% line/branch;
code handler100% lines94.44%branches; Token action95.23%/93.33%.
Bounded operation count30/100. Historical pre-logout paired source-line union2,218/15,825;
manifest in registered-client pair ae1432c3d99f4d4482afdc51342d59cb. Rust22 ordinary tests pass; six explicit
live-store tests ignored outside isolated harnesses. No production enablement.

The user explicitly authorized consuming only newly fixture-owned synthetic codes
and refresh tokens in isolated Redis on2026-12-03. Do not ask again. Preserve all
other data, containers and resources. Wrappers require explicit opt-in and fresh
resource records; snapshots verify every retained row/key.

Registered-client token fallback16 also passes both implementations in
ae1432c3d99f4d4482afdc51342d59cb; selected scope581/15,825lines105/1,278branches.
Current union manifest is in that directory. Redis-first exact PostgreSQL lookup,
secret re-read, full SQLcolumn/audit preservation and no cachewrites are verified.
Token57 postfallback regression also passes5ad4d9fe83ef44589867726e2645ff16.
Default regressions72748 passed with invalid inherited token settings.

Check fallback strengthened: 110 identical cases pass both runtimes in
`oidc-http-parity-b273af417d3849b2aba2e536350b9eab`, after standalone .NET reference
`cabf8a3a37ee46cc97d98155f9cdf087`. The 19 added cases cover app/web and exact
case-sensitive type mapping, redirect scheme/host/path/port boundaries, empty URI
lists, conflicting Redis/PostgreSQL registrations and raw-null cache fallback.
Every case now snapshots all registered-client rows/columns (including timestamps)
as well as retained Redis bytes and key membership. Rust raw-null fallback was
fixed after reference success; snapshots use raw MGET to avoid per-key quota exhaustion.
Measured scope remains 493/15,825 lines and 106/1,278 branches, including fixture
execution; no aggregate coverage increase is claimed. Operation count stays 30/100:
this extends existing Check operations. Earlier 91-case claims of precedence and
SQL/audit preservation were unsupported and are superseded by this evidence.
Redis-only 89-case pair `0b34bd290bfa4296a6d43012239d9d22` also passed; optional
registered cases are explicitly excluded in that mode, rather than skipped.
Remaining gaps: database failure/concurrent changes, cache expiration races,
broader historical payload formats and full production hosting.
Check89/defaultClient231 regressions16328 also passed. Latest AST graph refresh
completed after POST-userinfo: 147,650 nodes,393,857 edges,2,612 communities;
log `.codex-remote-attachments/userinfo-post-graph.log`. Final logout/userinfo/reference/regression pairs and graph run
have exited successfully. Existing SQL-parser, legacy syntax and symbol-less extraction gaps
remain; curated graph backups retained. The continuation automation remains active.
Remaining destructive Auth operations (Delete, DeleteDevice, UnlinkDevice) require
separate authorization even for disposable fixtures; no implementation or API parity
yet. Continue nondestructive coverage. Other remaining gaps include full production Startup, antiforgery
flows, logout, reserved JWTclaim collisions, historical DTOs and broader protocol limits.

Fresh full regression completed at 09:06 on2026-12-03: shared public HTTP109/109
and OIDC176/176 passed on both .NET and Rust (`http-parity-2baf8bc3a296439a8cc4ce44fdddcb9e`,
`oidc-http-parity-b712bfb19f0d4ee3b03dd70d6ea6abbc`). Rust22 tests, six ignored
live-store checks and Clippy all-targets remain green.

## Foundation

- [x] Inventory runtime modules and establish migration scope.
- [x] Run existing OpenIDC baseline: 90 tests passed before new tests.
- [x] Capture shared Redis and OAuth primitive vectors against .NET.
  - Verify: focused OpenIDCTests compatibility tests; actual serializers, no object-store fake.
- [x] Characterize public HTTP status/time behavior with real MVC controllers.
  - Verify: BackendContractTests; local only, no database or outbound service calls.
- [x] Implement Rust compatibility primitives against shared fixtures.
  - Verify: Cargo tests including malformed/negative values and constant-time comparisons.
- [x] Implement and run first Rust HTTP endpoints.
  - Verify: shared HTTP contracts, local listener smoke test, formatting and Clippy.
- [x] Independent review; corrected missing Redis application-key prefixes and expanded HTTP contracts.
- [x] AST graph refresh completed: 145,691 nodes, 388,057 edges; curated graph backed up.
  - Existing SQL parser dependency and unrelated legacy syntax gaps remain; semantic labels/docs were not regenerated.

Verified 2026-12-02 with `./scripts/test-rust-backend.ps1 -RedisInterop`:
119 OpenIDC tests (90 existing + 29 added), 34 HTTP characterization tests,
9 .NET Redis interoperability cases, 10 ordinary Rust tests and 2 explicit Redis
integration tests. Formatting and Clippy passed. Live local HTTP smoke covered
status, correlation echo, time and rejection of the unimplemented token endpoint.
Redis 8 was also exercised earlier; the complete scripted verification used Redis 7.

An initial Redis 7 expiry check failed after a fixed host-side 2.2-second wait.
The exact failure was not reproducible. Command capture confirmed `SET PX 2000`;
diagnostics showed differing host/Redis clock advancement. Tests now assert PTTL
and observe server-side expiry within a bounded monotonic timeout, without retrying
writes. Full verification passed after that test correction.

Test containers were stopped and retained, not removed. No deployment, database
migration or live-device operations were performed. Only the foundation and Redis
transport are implemented; the following capability gates remain open.

## Persistence and device API (requires foundation)

- [x] Capture PostgreSQL account/device/certificate/session tables/types/constraints.
  - Current EF schema fixture and real migration catalog agree for five tables,
    including identity generation, nullability, primary/foreign keys and indexes.
- [x] Add Rust PostgreSQL storage primitives and cross-language integration tests.
  - Transactional insert, audit-preserving updates, owner-scoped reads/writes,
    advisory-lock device reuse, rollback and historical duplicate identifiers.
  - Full enrollment/session service behavior remains in the unchecked gates below.
- [x] Port internal session repository workflows after real .NET characterization.
  - Begin/check/cancel/verify; active-session polling; account sync;
    certificate/session ownership filters; shared legacy cache records.
  - Includes no-change audit preservation, TTL refresh, failure ordering,
    malformed cache identity rejection, and linked-device selection.
- [x] Implement Redis storage with legacy keys, TTLs and atomic consume; test races.
  - Verified real .NET→Rust and Rust→.NET storage with exact wire-byte checks.
- [ ] Port account enrollment/email verification and certificate registration.
- [ ] Port device/session polling, approval signatures, cancellation and unlink.
  - Bounded shared HTTP slices now cover check/cancel/session, synchronization,
    active polling, RSA authorization, Start with local notification recording and
    Devices listing. Unlink, remaining operations, production notifications and
    production failure behavior are still open; see latest measured evidence below.
- [ ] Port API authentication, throttling, admin and notifications.
  - Gate: old clients pass against Rust; negative auth/replay/isolation tests pass.

Persistence verification 2026-12-02:
`./scripts/test-rust-backend.ps1 -RedisInterop -PostgresInterop` passed with
166 .NET tests (119 OpenIDC, 34 HTTP, 9 Redis, 4 PostgreSQL) and 15 Rust tests
(11 ordinary plus 4 explicitly enabled integration tests). Formatting and
Clippy passed. Full script used PostgreSQL 15.5, matching the current compose
version; focused tests also passed on PostgreSQL 15.20.

Independent review found a legacy duplicate-device edge case: DeviceId is not
unique on its own. The regression failed before adding deterministic lowest-ID
selection, then passed. Tests also cover unchanged alternate-device audit fields,
platform backfill without replacing notification credentials, rollback of reused
device updates, and concurrent registration sharing one device.

Existing .NET SaveChanges samples modification time before creation time on
inserts. The compatibility check permits that small initial ordering difference;
updates must preserve creation time. Rust uses database statement timestamps.

Only fresh synthetic local databases were migrated. Containers were stopped and
retained; no deployment or live device operations occurred. Storage is not wired
to enrollment or approval endpoints and does not replace their security policies.
AST graph refresh completed after this increment: 145,754 nodes and 388,199 edges.
Existing SQL-parser/legacy-syntax gaps remain; semantic labels were not regenerated.

Session repository verification 2026-12-02:
`./scripts/test-rust-backend.ps1 -SessionInterop` passed with 174 .NET tests
(119 OpenIDC, 34 HTTP, 9 Redis, 4 PostgreSQL, 8 session) and 21 Rust tests
(15 ordinary plus 6 explicitly enabled integration tests). Formatting and
Clippy passed. Both SQL and Redis ran in newly created local containers.

The .NET tests reload persisted rows, characterize repeated transitions with a
changed audit actor, check cache TTL and unchanged logical expiry, and deliberately
trigger a synthetic FK failure to establish cache/SQL write ordering. Rust matches
that behavior and additionally verifies failed Begin leaves only a cache orphan,
deterministic creation-time ties and malformed key/payload identity rejection.
Real .NET reads of Rust-created and Rust-updated sessions passed.

Independent review found an audit mismatch in unconditional Rust updates. The
correction uses conditional updates so repeating unchanged cancellation or
confirmation does not alter SQL audit fields, while cache behavior is preserved.
Shared wire fixtures cover null/1/2/3 status and 0/2/6/7 fractional date digits.

This remains internal repository functionality. Signature verification, endpoint
authorization, notification dispatch, concurrent transitions and cross-store
recovery are still required before authentication routes can be exposed. Test
containers were stopped and retained; no production changes were made.
AST graph refreshed after this increment: 145,837 nodes and 388,396 edges.
Existing parser gaps and semantic-label refresh remain unchanged.

## Shared HTTP migration gate (2026-12-02)

User requires one HTTP suite established against .NET and then run unchanged
against Rust, changing only the base URL. Repository/unit tests are supplementary.
`scripts/test-http-parity.ps1` now enforces this for the migrated public endpoints:
88 shared HTTP cases pass against actual .NET Kestrel and the Rust binary.
The public controllers and correlation middleware each report 100% measured
line/branch coverage; across the five included assemblies the same run covers
39/15,814 lines and 14/1,278 branches. This intentionally exposes the remaining
gap instead of presenting the public endpoint slice as broad backend coverage.
Evidence: `BackendContractTests/TestResults/http-parity-f5c7b95dac5d4c619fe562a3e83acacc`.
The inventory is `docs/backend-api-coverage.md`; auth/session HTTP characterization
is the next gate before exposing those Rust routes.

Continuation automation `continue-passi-rust-backend-migration` is ACTIVE on this
task every 10 minutes. Resume the next verified slice, avoid overlapping work,
and pause the automation only when the complete migration is verified or when
the user requests it. No production deployment is authorized by the schedule.

Immediate continuation order:

1. Extend existing-route failure tests to SQL failures after cache writes,
   connection recovery/timeouts and startup configuration checks. Negotiation and
   corrupted-cache error envelopes are covered by the latest shared suite below.
   Keep deployment gated.
2. Session retrieval, SyncAccounts and GetActiveSession now have bounded paired HTTP coverage;
   retain their explicitly documented boundary/concurrency/hosting gaps.
3. Authorize now has real synthetic certificate/signature HTTP coverage. Next:
   Start with recording notification/unlink adapters; follow remaining module gates.

Do not treat current case counts or 100% coverage on selected action methods as
whole-backend coverage. Coverage includes executed fixture seeding code as well
as HTTP handling; API operation/scenario coverage is tracked separately.

## Identity provider continuation (requires device API)

- [ ] Port registered/static clients and ownership/redirect/scope policy.
- [ ] Port authorization code exchange, PKCE, refresh rotation and replay handling.
- [ ] Port signing/JWKS, userinfo, cookies, CSRF and logout.
  - Gate: full existing OAuth suite, persisted token compatibility and independent security review.

## Remaining backend modules

- [ ] Port WebApp BFF/session/OAuth client management and protected sample API.
- [ ] Port news/feed/MCP backend against characterization tests.
- [ ] Port smart-home persistence, authorization and SignalR protocol (no real device writes).
- [ ] Port mail API, import/sync, SMTP send/receive using isolated test servers.
  - Gate: preserve all existing backend consumers and persisted data.

## Delivery

- [ ] CI builds/tests Rust and shared .NET contracts.
- [ ] Container and observability parity; staged routing and rollback procedure.
- [ ] Validate complete login with authorized test account after any deployment.
- [ ] Production cutover only after all module gates pass; retain old implementation/data.

Session HTTP verification 2026-12-02:
`./scripts/test-rust-backend.ps1 -SessionInterop` passed after independent review.
The identical 131 HTTP cases (88 public + 43 session) passed on .NET and Rust.
Check/Cancel action methods each measured 100% lines/branches; the five-assembly
aggregate is 416/15,814 lines and 35/1,278 branches, not whole-backend coverage.
Evidence: `BackendContractTests/TestResults/http-parity-dc6455e34bb14e8abe2c0462777cce9b`.
The complete run also passed 119 OpenIDC, 10 supplemental/offline contracts,
9 .NET Redis, 3 live PostgreSQL, 7 live session repository tests, and 21 Rust tests
(15 ordinary plus 6 explicitly enabled storage integration tests). Formatting and
Clippy passed. Both new test containers were stopped and retained.
Four of 99 inventoried controller operations now have shared HTTP scenario
coverage. Full service replacement, production hosting and remaining scenarios
are still incomplete. The continuation priorities above remain the next work.
AST graph refresh completed after this slice: 145,935 nodes, 388,650 edges and
2,621 communities. Existing SQL-parser/legacy-syntax gaps remain; no paid semantic
label refresh was run. Curated graph backup retained by graphify.


HTTP negotiation/failure extension 2026-12-02:
The same 180 HTTP cases passed against .NET and Rust, including 49 new scenarios.
Evidence: `BackendContractTests/TestResults/http-parity-493bf573031a41aca981c8ecfdf3c0cf`.
Coverage: 437/15,814 lines and 38/1,278 branches across the existing five-assembly
scope. Four operations remain covered; this is not complete backend coverage.
The real production error middleware is included in the reference host. Cache
corruption failures preserve persisted state; runtime exception wording alone is
normalized. A broader regression exposed poisoned fixture bytes surviving into
later Redis scans; tests now restore original valid bytes/remaining TTL in finally.
Full regression after fixture restoration passed:
`./scripts/test-rust-backend.ps1 -SessionInterop` (exit 0), including 119 OpenIDC,
10 supplemental/offline contracts, 9 live .NET Redis, 3 live .NET PostgreSQL,
7 live .NET session repository cases and 21 Rust tests (15 ordinary + 6 explicitly
run storage integration cases). Formatting and Clippy passed. Synthetic containers
`passi-rust-postgres-e05e75434d1846e98e24530eb67626a9` and
`passi-rust-contract-c9c4139c18ba41f0a604a56ad6398ffb` were stopped and retained.
Next increment in progress: .NET-first GET Auth/session shared HTTP reference
cases; do not treat this route as ported until paired verification is recorded.

GET Auth/session increment verified 2026-12-02:
34 .NET-first API cases passed unchanged on Rust; combined 214/214 on each runtime.
Evidence: `BackendContractTests/TestResults/http-parity-938780ff35894ec8a5c597aca56a770f`.
Full `-SessionInterop` regression passed (exit 0), including the same OpenIDC,
repository/interoperability suites, formatting and Clippy. Latest containers
`passi-rust-postgres-e86f281a2dfd410198d359140469d659` and
`passi-rust-contract-dc1f62c0e50a40c49bdedb555bcdc282` stopped and retained.
Five of 99 inventoried operations now have shared HTTP scenario coverage.
Measured scope: 450/15,814 lines, 45/1,278 branches. Session action 100% lines,
83.33% branches; the post-lookup missing-certificate branch remains untested.
Ownership matching includes null-email owners and first-value query binding;
status/expiry are intentionally not tightened. Cache corruption is read only after
SQL ownership succeeds. Read-only independent review found no actionable issue.
Next route gates: SyncAccounts and GetActiveSession; keep current hosting/failure
recovery gaps visible. GetActiveSession fixtures must use lowercase color names
(blue/red/green/yellow); uppercase Blue is a negative case, not a valid fixture.
Final AST graph refresh completed: 145,983 nodes, 388,797 edges, 2,661 communities.
Known missing SQL parser and four legacy syntax warnings remain; semantic labels
were not regenerated. Curated graph backups retained. No test containers running.
Continuation automation remains active; complete backend migration is not verified.

POST Auth/SyncAccounts increment verified 2026-12-02:
47 .NET-first cases passed unchanged on Rust; combined 261/261 on each runtime.
Evidence: `BackendContractTests/TestResults/http-parity-230b64c3fadc4b0eb770c7462aa1b480`.
Full `./scripts/test-rust-backend.ps1 -SessionInterop` passed (exit 0): 119 OpenIDC,
10 supplemental/offline contracts, 9 live .NET Redis, 3 live .NET PostgreSQL,
7 live .NET session repository cases and 21 Rust tests (15 ordinary + 6 explicitly
run storage integration cases). Formatting and Clippy passed.
Six of 99 inventoried operations have shared HTTP scenario coverage. Measured
five-assembly scope: 465/15,814 lines and 45/1,278 branches; fixture seeding is
included. SyncAccounts action and repository method each cover all measured
lines; neither contains an instrumented branch (branch-rate 1 is not extra proof).
Reference cases cover linked-device membership, exact GUID strings, nullable
fields, typed duplicate properties, JSON media/encoding, exact validation keys,
32-level depth boundary, output negotiation, wrong methods and persisted effects.
The first paired run found a malformed-root error path discrepancy ($.? vs $);
segment-based error paths fixed it without relaxing the shared assertion.
Independent review led to additional .NET-first depth and UTF-16 alias cases.
Physical null device-ID/email fixtures, oversized/disconnected bodies, malformed
encoding, exotic charset aliases and full production hosting remain explicit gaps.
Next route: GetActiveSession; then Authorize with real synthetic certificates.
Synthetic containers `passi-rust-postgres-bf9842701b2949eaaf689fe47e4aec8f` and
`passi-rust-contract-0a2054fa691c49279b23597e69f64d0a` stopped and retained.
Complete backend migration remains unverified; continuation automation stays active.
Final AST graph refresh completed: 146,026 nodes, 388,937 edges, 2,646 communities.
Known missing SQL parser and four legacy syntax warnings remain; semantic labels
were not regenerated. Curated graph backups retained. No test containers running.

POST Auth/GetActiveSession increment verified 2026-12-02:
73 .NET-first shared cases passed unchanged on Rust; combined 334/334 per runtime.
Evidence: `BackendContractTests/TestResults/http-parity-28452e8f1b57482ebefb68ee45497f7c`.
Full `./scripts/test-rust-backend.ps1 -SessionInterop` passed (exit 0), including
119 OpenIDC, 10 supplemental/offline contracts, 9 live .NET Redis, 3 live .NET
PostgreSQL, 7 live .NET session repository cases and 21 Rust tests (15 ordinary
plus 6 explicitly run storage integration cases). Formatting and Clippy passed;
Clippy was rerun successfully after the final URI validation correction.
Measured five-assembly scope: 501/15,814 lines and 49/1,278 branches. Includes
fixture seeding; excludes WebApp/mail. GetActiveSession action and repository
method each measured 100% lines and 2/2 branches. Seven of 99 controller operations
have shared HTTP scenario coverage; full backend replacement remains incomplete.
Verified explicit links, SQL status/expiry/order, newest missing-cache no fallback,
cache status/expiry divergence, mismatched cached Guid, exact notification fields,
nulls, Int32/comma-name colors, URI host/fallback, DTO binding/depth, methods,
negotiation and unchanged SQL/cache bytes/TTL. Independent review identified
invalid IPv6 scheme/port and backslash URI issues; .NET-first regression cases
confirmed the fixes without weakening assertions.
Remaining gaps: exact HTTP cutoff equality without an injectable clock, concurrent
selection/link/cache changes, creation-time ties, physical null device-ID rows,
complete URI grammar, malformed cache/transport failure scenarios, production
startup and dependency recovery. Internal cutoff-equality tests are supplemental.
Next route: Authorize with real synthetic certificates/signatures, then Start with
recording notification adapters. No real notifications or device actions authorized.
Containers `passi-rust-postgres-12e6df50c6b04bc8861fdb23e204a640` and
`passi-rust-contract-8442ddbec6e54bcea75f76ac8d5e8db8` stopped and retained.
Continuation automation remains active; complete migration is not verified.
Authorize preparation (read-only handoff): use ServicesTests/CertHelperTests.cs
RSA/EC CertificateRequest examples and RSA 2048 synthetic certificates. Legacy
proof is SHA-512 over Encoding.ASCII challenge bytes with RSA PKCS#1 v1.5; do not
copy the existing API test UTF-8 signer for non-ASCII cases. Certificate lookup
uses cached session email plus submitted thumbprint. Expected first reference
gates: missing session precedes proof checks; missing/invalid proof, wrong account,
key/challenge/digest/padding, malformed certificate/base64, non-RSA certificate;
non-ASCII ASCII-vs-UTF8 proofs, base64 whitespace, empty/null challenge and null
public certificate; canceled/expired/repeated/cache-only behavior, exact success
fields (sessionId plus registeredDevices empty array), persisted TTL/audit effects,
model binding/media and negotiation. Establish behavior on .NET before porting.
Cached identity mismatch needs explicit characterization against the existing
Rust mutation guard; do not weaken that safeguard silently to make tests pass.
Final AST graph refresh completed: 146,058 nodes, 389,067 edges, 2,516 communities.
Known 88 missing-SQL-parser files and four legacy syntax warnings remain;
semantic labels were not regenerated. Curated graph backups retained.

Start next-slice preparation (read-only): inject real UserRepository with the
existing scoped PassiDbContext and retain real SessionsRepository. Replace
IFirebaseService with a controlled local recorder; never construct the production
FirebaseService (delayed outbound Task.Run). Prefer real DeviceUnlinkService.Issue
on synthetic Redis to cover token/grant issuance; do not invoke TryUnlink. Use a
common local recording sink available to the unchanged HTTP assertions on both
runtimes (in-memory .NET-only capture cannot establish Rust notification parity).
Characterize unknown username, missing certificates/devices, linked-device/primary
fallback and case-sensitive deduplication, blank IDs/tokens, token deduplication,
display-name length/platform fallback, exact pending SQL/cache session and recorded
notification/grant, null/blank/type/enum/default/integer body boundaries, replay and
concurrent distinct sessions, and controlled notification failure after persistence.
No external notification transport or real-device operation is authorized.

POST Auth/Authorize increment verified 2026-12-02:
60 .NET-first shared cases passed unchanged on Rust; combined 394/394 per runtime.
Evidence: `BackendContractTests/TestResults/http-parity-cb90e4763f544c2bbf0b8b152cb0e502`.
Full `./scripts/test-rust-backend.ps1 -SessionInterop` passed (exit 0): 119 OpenIDC,
10 supplemental/offline contracts, 9 live .NET Redis, 3 live .NET PostgreSQL,
7 live .NET session repository cases and 21 Rust tests (15 ordinary + 6 explicitly
run storage integration cases), formatting and Clippy. Independent review found
no additional issue within the characterized authorization slice.
Measured five-assembly scope: 569/15,814 lines and 71/1,278 branches, including
fixture seeding; excludes WebApp/mail. Authorize action 13/13 lines and 10/10
branches, TryVerifySignature 10/10 lines/no instrumented branches. VerifySession
16/16 lines, 5/6 branches; missing-cache race between reads is not covered.
CertHelper.VerifyData 25/28 lines, 7/8 branches: null signedData helper branch is
unreachable through this endpoint because the controller rejects it first.
Eight of 99 controller operations have shared HTTP scenario coverage; full
backend replacement remains incomplete. Synthetic RSA2048/EC certificates cover
proof/error/ownership/null handling, ASCII and Base64 boundaries, DER/PEM wrappers,
expired/canceled/repeated/concurrent/cache-only behavior and persisted TTL/audit.
Known intentional difference: Rust rejects cached identity mismatch before any
mutation. RSA >4096, broader BER/certificate grammar, adversarial state races,
cross-store failures/recovery and full production Startup remain explicit gaps.
Next route: Start, using the recording-adapter handoff above. Containers
`passi-rust-postgres-ca484c532f9f48179712112e9b50541b` and
`passi-rust-contract-e0ad06d81e654cd39577c3a898e5a28b` stopped and retained.
Continuation automation remains active; complete migration is not verified.
Final AST graph refresh completed: 146,102 nodes, 389,227 edges, 2,560 communities.
Known missing SQL parser and four legacy syntax warnings remain; semantic labels
were not regenerated. Curated graph backups retained. No test containers running.

Start increment verified 2026-12-02:
61 .NET-first shared Start cases pass unchanged on Rust; combined 455/455 per runtime.
Evidence: `BackendContractTests/TestResults/http-parity-5180d50d215e4169968ae435ec33775e`.
Full `./scripts/test-rust-backend.ps1 -SessionInterop` passed (exit 0): 119 OpenIDC,
10 supplemental/offline contracts, 9 live .NET Redis, 3 live .NET PostgreSQL,
7 live .NET session repository cases and 22 Rust tests (16 ordinary + 6 explicitly
run integration cases), formatting and Clippy. Public-only runner also passed with
an inherited stale recorder value, verifying public-startup configuration isolation.
Measured scope: 689/15,814 lines, 100/1,278 branches across the same five assemblies,
including fixture seeding; excludes WebApp/mail. Start action 48/48 lines, 16/16
branches; GetDeviceDisplayName 9/9 lines, 4/4 branches; Issue 15/15 lines, no
instrumented branches. GetRegisteredDevices 15/15 lines, 7/8 branches: null linked
Device navigation is unreachable with required FK plus eager loading in this host.
GetUser 8/8 and IsUsernameTaken 3/3 lines, no instrumented branches.
Expanded reference exposed quoted CheckNumber "+42" acceptance; Rust corrected.
Covered UTF16 split-surrogate replacement, case-sensitive identifiers, invalid
primary-identifier notification fallback, four concurrent starts, pending lifecycle,
exact grant/notification data and partial synchronous notification failure state.
Independent review also found/fixed inherited recorder settings breaking public-only
startup. Same-token distinct devices cannot be seeded under the existing unique
notification-token index; constraints were not bypassed. Production Firebase,
notification filesystem failures, concurrent account/device mutation and cross-store
failure/recovery remain gaps. Nine of 99 controller operations have bounded shared
HTTP coverage; full backend migration remains incomplete. The continuation is active.
Test containers stopped and retained: `passi-rust-postgres-fd14ea9a5a924ec7b172935d6e2ab52d`
and `passi-rust-contract-ea2703f6fdc44af282e46d0c63c4baa8`. Start AST graph refresh
completed: 146,170 nodes, 389,484 edges, 2,590 communities; known extractor gaps remain.

Next coherent slice, read-only preparation: POST Auth/Devices. Existing selected
host dependencies suffice. ManageDevicesDto has default-empty AccountGuid and
nullable Thumbprint/CurrentDeviceId, no Required attributes. GetUserByAccount
requires exact account Guid plus a certificate owned by that account; missing or
foreign ownership throws ClientException("Account not found"), producing 400
application/json without charset and the fixed Data/Succeeded/errors envelope.
GetAccountDevices returns links only, excluding primary-only devices, without ID
or token filtering/deduplication. Sort by Device.CreationTime descending (not link
creation time); equal-time ordering remains a gap until characterized. IsCurrent
uses exact string equality, including nullable semantics. Tests should cover
ownership, empty/default/malformed DTOs, duplicates, blank fields, sorting, current
selection, nonmutation and formatter/error envelopes. No delete/unlink operation
is needed for this slice.

Devices increment verified 2026-12-02:
46 .NET-first shared cases pass unchanged on Rust; combined 501/501 per runtime.
Evidence: `BackendContractTests/TestResults/http-parity-824bab6738d64f47a868ee3d82217bed`.
`./scripts/test-rust-backend.ps1 -SessionHttpOnly` passed (exit 0), as did Rust
ordinary tests (16), Clippy and formatting. The complete storage/OpenIDC regression
passed immediately before this read-only HTTP increment (Start evidence above).
Measured same five-assembly scope: 722/15,814 lines and 103/1,278 branches. Devices
action 12/12 lines, GetAccountDevices 7/7 lines, no instrumented branches in either;
GetUserByAccount 11/11 lines and 2/2 branches. Fixture seeding remains included,
WebApp/mail excluded. Ten of 99 controller operations have bounded shared coverage.
One SQL snapshot covers ownership and membership. Empty owned account, primary-only
exclusion, invalid certificate contents (lookup only), wrong ownership, duplicate and
blank identifiers, nullable platform, current-ID equality, device-vs-link ordering,
UTC fractions and HTTP input/output boundaries all pass. No persisted changes.
Independent review found no concrete discrepancy in the characterized slice.
Equal device creation-time ordering and concurrent mutations remain explicit gaps;
null DeviceId cannot be inserted under the schema's NOT NULL constraint.
Retained stopped stores: `passi-rust-postgres-295692fb2a6e4d928f6af80ba8dd5a57`
and `passi-rust-contract-011a3ed52df1445a8e2da5ef938414ae`.
Final AST graph refresh completed: 146,204 nodes, 389,596 edges, 2,593 communities.
Known gaps remain: 88 SQL files without the optional parser, four legacy syntax
warnings and 404 symbol-less files. Curated graph backups retained; semantic labels
were not regenerated. Continuation remains active; migration is not complete.

Next safe coherent slice: GET Certificate/Public. Read-only preparation found that
CertificateController.PublicCert delegates to CertificateRepository.GetUserCertificate
(exact username plus thumbprint ownership) and returns CertificateDto.PublicCert,
including null when no match. Extend selected-controller reference host to include
CertificateController and real CertificateRepository; unused write-service/validator
dependencies can remain absent. Characterize null/blank/missing query bindings,
duplicate/case/encoding behavior, ownership, nullable certificate value, negotiation
and nonmutation before implementing Rust. Do not invoke UpdatePublicCert or any
delete/unlink flow while establishing this read-only slice.

Certificate/Public increment verified 2026-12-02:
36 .NET-first shared cases pass unchanged on Rust; combined 537/537 per runtime,
zero skipped. Evidence: `BackendContractTests/TestResults/http-parity-e4dfd48382dc4c45b819d6dd312eb51f`.
`./scripts/test-rust-backend.ps1 -SessionHttpOnly` passed; Rust ordinary tests (16),
Clippy and formatting passed. Six live-store Rust tests remain excluded from this
ordinary test command; prior full storage regression is recorded above.
Measured five-assembly scope: 742/15,814 lines, 105/1,278 branches. PublicCert action:
7/7 lines, 2/2 branches; GetUserCertificate: 4/4 lines, no instrumented branches.
Fixture seeding included, WebApp/mail excluded. Eleven of 99 controller operations
have bounded shared coverage; full backend migration remains incomplete.
Exact username/thumbprint ownership, null/blank/duplicate/encoded query binding,
nullable/empty/malformed public values, six-field DTO defaults (unspecified MinValue),
private/parent/audit omission, methods/negotiation and nonmutation all pass.
Concurrent certificate mutation and dependency failures remain gaps. Independent
read-only review found no concrete discrepancy in the characterized slice.
The first combined .NET run failed an existing PTTL monotonicity assertion (120030
versus 119995 ms). Evidence retained: `http-parity-9d2c1c9f57f74539bd19e1e8e68a63f6`.
Replaced that assumption with exact absolute PEXPIRETIME equality, which detects
renewal despite server wall-clock adjustment; complete paired rerun passed.
Retained stopped stores: `passi-rust-postgres-897952ca143549e98fb0d8a8ba0a8a11`
and `passi-rust-contract-4065aec6f7664788b8d3761b28de746e`.

Next slice in preparation: POST Token/update. Reference tests first, real
UserRepository. Required Token/DeviceId/Platform strings; select first DeviceId OR
NotificationToken match, preserve existing platform, allow token-match rename,
retain audit on idempotent repeats, and verify persisted changes and collisions.
Do not reuse the account-scoped Rust update_notification primitive (different policy).
Use a dedicated request connection/transaction, not BEGIN on the shared HTTP client.
EF creates savepoints inside explicit transactions; failed first inserts can roll
back their savepoint and re-read once. Whole-request transient retries and ambiguous
commits need separate characterization. No real notification delivery is involved.

Token/update increment verified 2026-12-02:
39 .NET-first reference cases pass unchanged on Rust; combined 576/576 per runtime,
zero skipped. Full `./scripts/test-rust-backend.ps1 -SessionInterop` passed (exit 0).
Evidence: `BackendContractTests/TestResults/http-parity-e41d4661d03a435696096b8bc2d38658`.
Measured five-assembly scope: 790/15,814 lines and 109/1,278 branches. UpdateToken
13/13 lines, no instrumented branches; UpdateNotificationToken 25/25 lines, 4/4
instrumented branches. Fixture seeding included; WebApp/mail excluded. Twelve of
99 attributed controller operations have bounded shared contracts. No full-backend
completion claim. Internal suites supplement HTTP evidence: 119 OpenIDC, 10 offline,
9 live .NET Redis, 3 live .NET PostgreSQL, 7 live .NET session repository cases;
16 ordinary Rust plus 6 explicitly run live-store tests, formatting and Clippy pass.
Required fields, exact Unicode/padded/case-sensitive values, duplicate JSON binding,
UTF16/depth/media/method checks, device/token match and rename, immutable platform,
replay audit, uniqueness/length rollback, and four concurrent identical inserts pass.
Dedicated request connections isolate native transactions from shared reads. Nested
savepoint rollback enables one failed-insert retry; only actually changed columns
are updated. Existing platform and idempotent audit remain untouched. Independent
review found no concrete discrepancy in the scoped implementation.
Gaps: provider transient retries/ambiguous commits, unordered ambiguous matches,
differing concurrent updates, exact maximum valid lengths, pooling/admission,
authentication/production startup and transport failure envelopes. Existing generic
500 error text is checked for nonempty shape, not database/provider-specific wording.
No email/push/device traffic, deletion or deployment. Retained stopped stores:
`passi-rust-postgres-5c3884c1997440678c47b7d17d4331e7` and
`passi-rust-contract-dfa3555a89bf4b608879148784b65657`.
Continuation automation remains ACTIVE every ten minutes. Final graph refresh passed:
146,271 nodes, 389,853 edges and 2,640 communities. Known omissions: 88 SQL files
without the optional parser, four legacy syntax warnings and 404 symbol-less files.
Curated graph backups retained; no paid semantic relabeling. All runs are complete.

Next coherent slice: POST Certificate/UpdatePublicCert, .NET reference first.
Wire real CertificatesService + CertValidator instead of the selected host's nulls.
All dependencies are local SQL/crypto; no notification transport. Required fields:
PublicCert, ParentCertThumbprint, ParentCertHashSignature, DeviceId. Parent RSA proof
is SHA512/PKCS1 over ASCII of the exact incoming base64 text (not DER hash). Then
validate child dates and issuer SimpleName against parent issuer SimpleName with
@ removed. Parent validity/trust is unchecked; characterize rather than harden.
Success inserts child under parent's owner, sets ParentCertId, reassigns primary
device and creates/reuses by exact identifier. No UserDevice link or parent proof
is stored. Response has public certificate plus three null defaults. Missing
parent/malformed crypto ->500; invalid proof/date/name ->400 specific messages.
Prioritize synthetic happy paths, RSA/EC child, expired parent, exact base64 proof,
existing/new devices, ownership inheritance, proof/date/name failures, duplicate
child/second-child unique rollback and concurrent distinct parents sharing device.
Use existing CertificateRequest helpers. No real signup, deletion or unlink.
Next-slice implementation caution: existing Rust signature::verify intentionally
maps malformed certificates/proofs and unsupported keys to false for Auth/Authorize
(where its caller catches crypto exceptions). Certificate/UpdatePublicCert invokes
CertHelper directly, so these failures must remain 500, distinct from a well-formed
false proof's 400. Do not reuse the lossy Boolean helper without preserving this
error distinction. Child NotAfter < now is expired; NotBefore > now is not started.
Repository AddCertificate uses pg_advisory_xact_lock(hashtext(deviceId)::bigint)
before device lookup; preserve this lock namespace for cross-runtime concurrency.

Certificate/UpdatePublicCert increment verified 2026-12-02:
54 .NET-first cases pass unchanged on Rust; combined 630/630 per runtime, zero
skipped. Full `./scripts/test-rust-backend.ps1 -SessionInterop` passed (exit 0).
Evidence: `BackendContractTests/TestResults/http-parity-cb5dd80e22564773ac2457dffbaf0166`.
Same five-assembly coverage scope: 877/15,814 lines, 123/1,278 branches. Fixture
seeding included; WebApp/mail excluded. Thirteen of 99 controller operations have
bounded paired HTTP coverage. Full backend migration remains incomplete.
Method measurements: UpdatePublicCert 22/22 lines, 1/2 branches; AddCertificate
26/27 lines, 3/4 branches; CertificatesService.UpdateCertificate 5/5 lines, no
branches; renewal ValidateCertificate 14/15 lines, 7/8 branches; chain validator
7/7 lines, 2/2 branches. Missing parent between lookups and native-loader-null
branches remain gaps (loader throws). The string/email validator overload is still
uncovered and belongs to signup confirmation.
The full run also passed 119 OpenIDC, 10 offline, 9 real .NET Redis, 3 real .NET
PostgreSQL and 7 real .NET session repository cases; 16 ordinary plus 6 explicitly
run live-store Rust tests, formatting and Clippy. These supplement HTTP parity.

Renewal verifies parent RSA SHA512/PKCS1 proof over exact submitted ASCII text,
then child dates/issuer; computes legacy uppercase SHA1 DER thumbprint. Dedicated
request transaction and existing advisory-lock namespace preserve device reuse,
owner inheritance and primary-only update. No UserDevice link or stored parent
proof; existing device audit remains untouched. Shared cases cover RSA/EC child,
expired parent, proof/format failures, exact whitespace-bearing base64, issuer
versus subject, asymmetric @ removal, CN/OU/O/fallback priorities and repeated CN,
Unicode, replay/unique rollback, three concurrent parents sharing a device, and
HTTP validation/media/method/formatter behavior. Independent review found no other
concrete discrepancy in the characterized slice.

First run: .NET630 passed, Rust629 passed; Unicode issuer CN=É😀 failed500.
Evidence retained: `http-parity-75fc1b0c1fdd4947a38fa61ab5233a60`. Native .NET emits
BMPString tag1E with UTF16BE 00C9 D83D DE00; der::BmpString rejects non-BMP chars.
Decoded this tag using strict UTF16BE with valid surrogate pairs; odd lengths and
unpaired surrogates still fail. Unchanged full suite then passed630 on both.
Time boundary tests confirm FLE Standard Time +02:00 quirk: starts-30min rejects,
starts-180min accepts, expired-30min accepts, expired-180min rejects. Rust preserves
local X509 fields versus UtcNow comparison; this is not UTC validity hardening.

Gaps: broader T61/ASN.1 name encodings, empty issuer/IAN cases, duplicate extensions,
pre-1970 times, noncanonical DER reencoding, PEM/trailing child and EC parent cases,
other OS/timezone/DST settings, exact instant boundaries, parent races, transient
retries and ambiguous commits. Auth/Authorize retains its existing catch-to-false
behavior; renewal distinguishes malformed crypto500 from valid false proof400.
New sha1 0.11.0 dependency is for legacy thumbprint identity only. Sources/decisions
recorded in docs/decisions/0004-rust-backend-migration.md.
Retained stopped stores: `passi-rust-postgres-e4096bb50bc345bea2f3906514b7d3bb`
and `passi-rust-contract-c69230455ceb4d0396cdd4e193781b51`. No deployment, deletion,
real email/push/device traffic. Continuation remains ACTIVE every ten minutes.
First graph refresh completed (146,322 nodes, 390,041 edges, 2,637 communities).
Refresh after the Unicode fix completed as exec session96797: 146,322 nodes,
390,041 edges and 2,637 communities.

Next coherent slice: POST SignUp/check, .NET reference first. Add selected
SignUpController with existing real IUserRepository; IUserService can remain null
(unused), existing CertValidator/settings acceptable. Required Username and Code;
trim username only; case-sensitive exact code. ValidateConfirmationCode takes first
matching email/code/unconfirmed invitation, then tests TryCount<10 in memory.
Null/10+ fail; negative/0/9 pass. Delete flag and invitation age ignored; no expiry
or attempt increment or mutation. Unknown/wrong/confirmed/exhausted ->400 fixed
Code not found; success empty200. Seed synthetic UserDb/UserInvitationDb directly,
never invoke signup/mail. Cover duplicates (unordered first row may shadow valid),
required/binding/media/method/negotiation and complete invitation/user snapshots.
SignUp/Code is separate configuration-sensitive work: false DoNotSendMail returns
literal test without querying; true trims email and returns newest-ID eligible
unconfirmed invitation. SignupDto requires DeviceId and nullable UserGuid but Email
only has EmailAddress, so missing Email may reach Trim and500 when enabled. No mail
is sent by Code itself. Do not select delete/unlink endpoints without resolving
explicit no-deletion constraints; preserve all existing data/resources.

SignUp/check increment verified 2026-12-02:
42 .NET-first cases pass unchanged on Rust; combined 672/672 per runtime, zero
skipped. `./scripts/test-rust-backend.ps1 -SessionHttpOnly` passed (exit 0).
Evidence: `BackendContractTests/TestResults/http-parity-8e20d6bb46904d60b278252695733560`.
Same five-assembly scope: 894/15,814 lines, 127/1,278 branches. Fixture seeding
included, WebApp/mail excluded. Check 6/6 lines and 2/2 branches; repository
ValidateConfirmationCode 4/4 lines and 2/2 instrumented branches. Fourteen of 99
attributed controller operations have bounded shared coverage; migration incomplete.
Ordinary Rust16 tests, Clippy and formatting passed. Six live-store tests excluded
from that ordinary command passed in the full renewal regression immediately before
this read-only slice (630-case full evidence above).

Exact username/code matching, username-only trim, nullable/min/max/negative attempt
counts, confirmed filtering, ignored Delete flags/old age, first duplicate selection,
required/typed/duplicate JSON, methods/media/negotiation pass. Success empty200;
failure fixed400 Code not found. SQL snapshots prove no user/invitation mutation,
including TryCount and audit on failed checks. Independent review found no concrete
discrepancy. Unordered duplicate physical/index-plan changes, concurrent mutation,
dependency failures and production hosting remain gaps. No signup/mail/confirm/
delete endpoint invoked. Retained stopped stores:
`passi-rust-postgres-e14d29c7b2054380849d0f4ecc7f244d` and
`passi-rust-contract-64b6975ed5854ea0ae7c1e49a520810d`.
Graph refresh96797 completed before the final SignUp/check refresh. Final AST
refresh82549 completed successfully: 146,350 nodes, 390,141 edges, 2,567 communities.
Backups retained. Known extraction gaps: 88 SQL files lack tree_sitter_sql, four
legacy syntax errors, 404 symbol-less files. Community names use hub fallbacks;
no paid semantic labeling was invoked. Automation remains
ACTIVE every ten minutes; do not pause until full migration is verified.

Next coherent slice: SignUp/Code, .NET reference first, both DoNotSendMail modes.
Use two paired configurations: false in normal full suite; true in focused
SignupCodeHttp category. Each pair uses identical config/cases/assertions against
.NET and Rust, changing only target URL. Record counts separately. Save/restore
configuration env and restart hosts between configurations; separate evidence dirs.
New SignupCodeHttpContractTests.cs; selected host maps explicit env setting to
AppSetting:DoNotSendMail with PrefferAppsettingFile=true; Rust reads same setting;
runner accepts configuration/optional category filter. No new mail/service transport.
False: valid input returns test regardless of invitation; missing Email may succeed.
True: newest-ID eligible unconfirmed invitation, exclude TryCount null/10+, include
negative/9, ignore Delete/creation time. Newest eligible null Code returns null
without older fallback (characterize204); empty Code/string negotiation separately.
Unknown/no eligible returns null. Email trim/case, null Email Trim500 onlyenabled,
EmailAddress validation, required DeviceId and nullable UserGuid (null vs zeroGuid),
malformed/duplicate JSON, methods/media, full user/invitation nonmutation snapshots.
Do not send mail or invoke signup/deletion. All stores remain synthetic and isolated.

SignUp/Code increment verified 2026-12-02:
66 shared cases frozen against .NET in both DoNotSendMail modes, then identical
cases/assertions pass on Rust. False full738/738 each; true focused66/66 each;
zero skipped. Scripts save/restore both configuration variables, retain configuration
and filter metadata, and offer ReferenceOnly for the initial gate.
Reference evidence false: http-parity-bb12662239c74a3296a577bd7f8cc7c2;
true: http-parity-bf06a0d9524842b6b7f220c1f2cea89a.
Paired final false: http-parity-e4599c78b1754e3c9158d12e899c1d4b,
898/15,814 lines and128/1,278 branches. Paired true:
http-parity-2c8eb62076714056864199efef42a3a9,354/15,814 lines and19/1,278 branches.
All evidence under BackendContractTests/TestResults. Deduplicated source-line union
908/15,814 (assembly + source filename + line, any nonzero hit); do not add branch
totals because partial Cobertura paths are not identified. Same five assemblies,
fixture seeding included, WebApp/mail excluded. Code method false4/9lines1/2branches,
true8/9lines1/2branches; both arms and union9/9lines covered. GetCode4/4lines enabled,
no instrumented branches. Fifteen of99 attributed operations have bounded coverage.

Shared tests cover newest eligible ID, ignored age/Delete, nullable/min/max attempt
counts, null-code no fallback, null204/empty200, exact/trimmed/case email, permissive
EmailAddress boundaries, missing email500 only enabled, required nullableGUID,
GUID formats, combined validation, duplicate typed properties, media/method/string
negotiation and unchanged user/invitation snapshots. Independent review found no
concrete discrepancy in tested modes. Invalid/empty configuration remains an explicit
gap (startup rejection/default versus .NET request-time errors), alongside concurrent
mutation, dependency outages/retries and production hosting. No mail sent or real
device activity. Rust16 ordinary tests, Clippy and formatting passed; six live tests
remain covered by the preceding full renewal regression, not rerun this read-only slice.
Retained stopped final false stores: passi-rust-postgres-5fcaa076308e4b0ca39fa3e6669f159e,
passi-rust-contract-920d568ddfaf43ccb98b76a2b9663903; true stores:
passi-rust-postgres-fad73c9092fe47b0bcec9be70793e6c0,
passi-rust-contract-bd5d8a8db3504862848ba9ada30f6c68.
AST refresh77646 completed: 146,387 nodes, 390,319 edges, 2,594 communities.
Backups retained; known88 missing SQL-parser files, four legacy syntax errors,
404 symbol-less files and hub-fallback community names remain. No paid semantic
labeling invoked. Automation remains ACTIVE every ten minutes; migration incomplete.
Run harness via `rtk pwsh -NoProfile -File scripts/test-rust-backend.ps1 ...`.
An initial Windows PowerShell5 reference invocation stopped on RTK informational
stderr, before HTTP tests; its synthetic Redis container was stopped and retained.
PowerShell7 runs above passed. This was a harness shell issue, not endpoint failure.

Next coherent slice: POST SignUp/confirm, .NET reference first. Wire real UserService
with fail-closed unused randomness/email dependencies: ConfirmUser calls only
ConfirmInvitation. Seed synthetic invitations and local RSA/EC certificates directly.
Cover successful certificate/primary-device/link persistence; canonical nonempty
account GUID overriding even malformed submitted Guid; empty canonical GUID requires
parsing. Invalid-code IncreaseFailedRetryCount occurs within transaction before throw,
so verify whether rollback preserves attempts. Eligibility excludes confirmed rows,
but ConfirmInvitation reselects first email/code without that filter: characterize
duplicate confirmed/unconfirmed invitations. CertValidator email overload compares
issuer SimpleName with trimmed Email.Replace('@',''); no parent signature required.
Characterize dates/local-time, malformed cert, existing-device reuse, duplicate-cert
rollback, replay and concurrent enrollment, exact DTO/middleware/validation behavior.
No signup email/push, deletion, unlink or production dependencies are required.

Confirmation work in progress 2026-12-02:
59 new .NET-first cases passed and were frozen in
http-parity-ebb7a25d31264d82b6b102065292a387. Rust implementation added dedicated
transactional confirmation, required-string DTO, shared certificate issuer decoding
with email-overload date policy, conditional GUID adoption and device/link/audit behavior.
Independent review found no concrete discrepancy in the bounded source behavior.
First full regression stopped in the .NET reference on an existing relative Redis
TTL assertion (30,066ms observed after setting30,000ms), evidence
http-parity-f00c8255ee71416196aba816e7279e54. Rejected/canceled authorization now
asserts identical absolute PEXPIRETIME before/after, detecting renewal exactly
without assuming a monotonic wall clock. No application behavior changed for this fix.
Second full run passed .NET797, then Rust791 plus six fixture setup failures:
http-parity-5101877b21134e52a066aa9d833b5f68. The .NET empty-GUID failure case
correctly retained Guid.Empty, blocking the next runtime's unique-GUID fixture.
The shared fixture will retire only its own failed-case empty GUID after rollback
assertions, preserving every row. Do not edit the failed retained stores or weaken
endpoint assertions. Re-establish reference before the paired retry.
Graph refresh36752 started before this fixture correction; await it and then refresh
final code, without concurrent graph runs. Full migration remains incomplete.

Confirmation verified 2026-12-02:
Shared teardown now releases only its own Guid.Empty after asserting rollback,
preserving every row. Corrected reference59 passed:
http-parity-9f379c58421b4c4399dd4b8a278dfe0b.
Full SessionInterop run14530 exited0. Identical797 API cases passed on .NET and Rust,
zero skipped: http-parity-942badb54e024366a19abc6274e83160. Public109 pair also passed:
http-parity-5361c700c2fa4662b68c93d44b767159. OpenIDC119, compatibility10, Rust16,
Clippy/format and all explicit Redis/PostgreSQL/session interoperability checks passed.
Coverage1004/15814lines154/1278branches in five assemblies, fixture seeding included,
WebApp/mail excluded. Union with earlier enabled Code report1013/15814 source lines;
branch counts not added. Method counts and remaining gaps recorded in coverage ledger.
Sixteen of99 operations bounded; full backend remains incomplete.
Final test stores stopped and retained:
passi-rust-postgres-a5781ef68bcf4ad6a104c632359f09ab,
passi-rust-contract-5c376f5300f3469a932ca18d62544b7f.
Graph36752 completed146433nodes390524edges2686communities; final refresh18766
started after fixture correction; await completion before starting any further refresh.

Next coherent slice: POST SignUp/signup, reference first. Use real RandomGenerator
and guarded local IEmailSender recorder, never SMTP/Sendgrid. Record exact trimmed
email and generated code matching persisted invitation. Controller commits before
Task.Run delivery: bounded poll recorder, assert no delivery-before-response guarantee.
Cover fresh unique owners, existing owners with zero invitations, duplicate-GUID
rollback, shared-device enrollment, input errors and recorded delivery failure.
Existing-account PrepareSignupCode removes all old invitations. Explicit no-deletion
constraint prevents running replacement/repeat/concurrent-same-email cases with old
invitations without further authorization for deleting only synthetic fixture data.
Preserve rows; do not silently weaken that behavior or claim complete signup coverage.
Missing gaps also include same-invitation confirmation races, EF tracked snapshot
versus fresh lookup under mutation, native certificate/Guid grammars and provider recovery.
Automation remains ACTIVE every ten minutes; do not pause until full verification.
Final AST refresh18766 completed exit0:146433nodes390525edges2593communities.
Curated backups retained; known88 missing SQL-parser files, four legacy syntax
errors and404 symbol-less files remain. Community labels use hub fallback;
no paid semantic labeling. No graph/test run remains active for this increment.
Final TRX counters verified797/797 executed and passed per runtime, zero failures
or not-executed cases. Cobertura root counts verified1004/15814lines154/1278branches.

Signup increment started 2026-12-02T21:27Z heartbeat:
No preceding runner was active. compat_tests owns shared signup HTTP tests and
.NET reference execution; backend_inventory independently reviews source constraints.
Rust implementation waits for passing reference. Existing local notification
capability will guard an emails/ recorder subdirectory with invitation/email/code/
failed records, contract-fail- synthetic failure prefix, no external email transport.
Tests must not replace any existing invitation; only fresh accounts or asserted
zero-invitation existing accounts are authorized. Random code uses uniform integer
[100000,1000000), not six independently sampled digits. Existing owner ignores valid
submitted GUID/device, preserving primary/link/audit state. No final parity claim yet.
Signup reference gate passed47/47 and files frozen:
http-parity-c7ce271f4bd248a8876f6ce95d046bfc.
Initial10 established persistence/concurrency/mail-failure before Rust implementation
(http-parity-75c88fe962284aa3a67907ff32750580), expanded40 also passed
(http-parity-9f3fea2ea9f44c6ba6c9a60af0a7e7c3).
Rust signup handler implemented with reused SignupCode DTO, dedicated transaction,
cryptographic rejection sampling, preserved owner/device state, materialized-ID
invitation replacement and post-commit guarded local email recording. Replacement
with existing rows remains deliberately unexecuted. Independent review found no
confirmed discrepancy in the bounded scope. cargo check/test16/Clippy/fmt pass.
Full SessionInterop runner10533 active, expected844 shared cases. Final AST graph
refresh93863 active after frozen code; do not duplicate either active run.
Full runner10533 stopped: .NET844 pass, Rust842 pass plus two existing Authorize
ModifiedTime assertions failed (Error/Confirmed states), no skipped cases. Evidence:
http-parity-d1541345f63246d2a1bf6449e6948333. All47 new signup cases passed Rust.
Measured reference1094/15814lines156/1278branches; not yet a full parity pass.
Read-only diagnosis restarted only retained synthetic PGfcca3d60ce364749aae0ed7104f2f366,
then stopped it again. Stored failing session timestamps:
ecc28030-1b0f-48ad-8e4e-f033350acfda creation21:34:48.979662Z modified21:34:48.926748Z;
7ab0d536-3fb7-468c-8edc-eac045586ec0 creation21:34:48.939275Z modified21:34:48.892808Z.
Difference -52.914/-46.467ms. Source mismatch: .NET PassiDbContext.SaveChanges uses
application SystemClock; Rust used database statement_timestamp/clock_timestamp.
Independent review confirmed mismatch; diagnostic host/DB samples later do not
prove a persistent offset. No assertion weakened or monotonic clamp added.
Corrected all30 existing Rust audit write sites across sessions, postgres_store,
signup create/confirm, token and certificate update to application UTC parameters.
Conditional updates, ownership, actors, expiry and transaction/Redis order preserved.
Independent binding reviews passed; no server-generated audit timestamps remain.
Focused paired authorization runner5745 active, then full regression required.
Graph93863 started before audit correction: await completion and then refresh final
code once; do not treat that graph as final. All rows/containers retained.
Focused unchanged authorization6/6 passed on both runtimes after clock correction:
http-parity-86e4c2a5a7cc414796c1ec8f18d6d168; runner5745 exited0.
Graph93863 completed146472nodes390676edges2595communities before correction.
Final full runner95405 and final graph43571 now active; do not duplicate them.

Next non-deleting slice after this regression: GET /openidc/api/userloggedin with
real JwtBearer middleware, then /connect/userinfo. Keep public discovery unpublished
until advertised flows work. Source: OpenIDC/Startup.cs, Controllers/ApiController.cs,
Controllers/AuthorizationController.cs and Services/TokenService.cs. Selected host
must retain UseAuthentication/UseAuthorization, /openidc and correlation policies.
Copy actual scheme Bearer, issuer/authority IdentityUrlBase+'/openidc',
RequireHttpsMetadata=false, ValidateAudience=false, ValidateIssuer=true,
ValidateIssuerSigningKey=true and remaining defaults/claim mapping. Fresh synthetic
RSA2048 signing credentials only; never inspect/use production certificate paths.
TokenService needs settings+signing credentials. Provide isolated loopback metadata
host as needed, preventing external authority calls; no production discovery route.
UserLoggedIn has no Authorize and ignores antiforgery: characterize absent/invalid
JWT as anonymous200 before assuming401. Cover names/claims, absent names, signatures,
issuer/lifetime/nbf+clock-skew boundaries, ignored audience, malformed/duplicate
headers, GET/POST distinction and negotiation. /connect/userinfo adds authorization
and claim projection; global POST antiforgery behavior must be retained separately.
Admin/GetUsers postponed until actual ASP.NET cookie/DataProtection interoperability
exists: injected principals would bypass required authorization and are not parity.
No code for this next slice has been written yet.
Full95405 stopped before full HTTP suite: historical_devices_have_deterministic_selection_and_transactional_backfill
failed audit >= check. Its historical seed used database clock even after application
writes were corrected. Failure output retained in TestResults/audit-clock-historical-fixture-failure.txt;
PG8f133c88259a4194b33a5b2cb433e89a and Redis9623408b2a804590844582fc4624d0c2
stopped/retained. Fixture now binds application UTC minus one day for both historical
rows and strengthens audit assertion to strict >; CreationTime preservation unchanged.
Independent review passed. No public API assertions changed. Full runner22687 active.
Graph43571 predates this fixture correction; await it, then final refresh after pass.
Runner22687 stopped on fixture parameter-count error in historical-device rollback
setup: shared INSERT gained$4 but its third call had not been updated. Corrected
third binding; focused historical-device test then passed1/1 against retained
synthetic PG6f59c8f5b31e43cfbae7b87412d2d5ef with unique new rows, stopped afterward.
Initial focused launch used Docker's configured ephemeral port0 and safety guard
rejected before DB work; actual published loopback port after restart resolved it.
Output retained TestResults/audit-clock-fixture-binding-failure.txt.
Full runner87742 now active. Graph43571 still active/predates fixture correction;
await completion, then refresh final code after the full regression passes.

Signup and audit correction verified:
Full runner87742 exited0. Same844 shared HTTP cases pass on .NET and Rust,
zero skipped: http-parity-b5798c050701444aaefa3d1d7f45123d. Final public109 pair:
http-parity-e4b80f63260843ae8651571f9983d1be. OpenIDC119, compatibility10, Rust16,
Clippy/format and all explicit Redis/PostgreSQL/session interoperability checks passed.
Final TRX counters verified844executed844passed0failed0notExecuted per runtime.
Cobertura1094/15814lines156/1278branches in five assemblies, fixture seeding included;
WebApp/mail excluded. Union with earlier enabled Code1103/15814 unique source lines;
branch counts not added. Seventeen of99 attributed operations have bounded coverage.
Method measurements, replacement gap and all failures retained in coverage ledger.
No test assertions weakened; historical fixture advancement assertion strengthened.
Final stores stopped/retained: passi-rust-postgres-371d8af3a6d946a3a6026d0d54410559,
passi-rust-contract-53618e027b0d4bbf9bbb0c3029084834.
Graph43571 completed146472nodes390677edges2536communities before fixture correction.
Final graph56790 is active after all verified code/tests froze; await it before any
new graph run. No test runner remains active. Migration incomplete, automation active.
Final graph56790 exited0: no code-graph topology changes detected; outputs left
untouched. Latest retained graph has146472nodes390677edges2536communities.
AST refresh completed with known88missing SQL parser,4legacy syntax and404symbol-less
file warnings; no semantic API used. No test or graph runner remains active.
Inventory correction: POST /openidc/connect/logout was omitted from the earlier99.
Current source inventory is100operations: Passi30/OpenIDC17/WebApp34/mail19;
bounded verified numerator remains17. Historical99 figures describe the old inventory.
Logout was inspected in source only, not invoked. Migration incomplete; automation active.

2026-12-02T23:27Z continuation: prior runners finished; no duplicate test/graph run.
Next increment is GET /openidc/api/userloggedin using real JwtBearer validation.
Reference test author owns BackendContractTests and dedicated local OIDC runner;
root owns Rust implementation only after reference passes. Independent source review
confirmed default300s skew, required signature/expiration, inbound mapping and
TryAllIssuerSigningKeys; do not assume RS256-only or mandatory matching kid.
Synthetic loopback metadata/JWKS and fresh RSA keys; no stores, email or devices.
Rust public-only trust configuration planned: PASSI_OIDC_ISSUER + PASSI_OIDC_JWKS_PATH.
No runtime code implemented yet. Existing844-case checkpoint remains last parity gate.
OIDC first reference73/73 passed before Rust implementation:
oidc-http-parity-2c30fadf212648d6a99432d7ac0271aa. Initial50 reference had49pass:
null unique_name is authenticated empty name, not null; assertion characterized
against.NET before implementation. Frozen73 paired pass:
oidc-http-parity-62b3edf2d1304bc0b470ff70bb3ac0df, runner64395exit0.
Added static public RSA trust, explicit six RSA/PSS algorithms, ordered registered
claim type validation, required issuer/signature/expiry+300s skew, mapped name and
anonymous response on invalid credentials. No new dependency; existing rsa crate.
Clippy all-targets -Dwarnings passes. Full regression36520 active; do not duplicate.
OIDC measured126/15814lines26/1278branches. UserLoggedIn7/7lines(no branches),
GenerateAccessToken24/24lines2/2branches, GenerateIdToken41/42lines12/18branches;
token generation occurs in test fixture and is not issuance-endpoint parity.
Line union1198/15814 with previous844 suite and enabled Code, keyedassembly+file+line.
No branch sum. Independent review found no signature/trust bypass; follow-up shared
reference cases pending for numeric-string grouping and hidden nested JSON depth.
Test author may edit new cases but must not build until runner36520 finishes.
No graph refresh yet; final code after follow-up fixes must be refreshed once.
Full runner36520exit0: existing844/844 shared cases passed, evidence
http-parity-57313c4b22124b14a58c13e9b9c0f245; public109 pair506dd21dc0514b5eb1e54f2b278fe960.
OpenIDC119/internalcompat10/Rust16/all6explicitliveRustchecks and .NETcrossstore phases
passed, Clippy/format pass. Reference coverage remains1094/15814lines156/1278branches.
Stores stopped/retained passi-rust-postgres-a1e2be9609f648d99c9b95379cbc77c5 and
passi-rust-contract-c7ebb3b70c5648b98c293ce51fb8953d. No store process active.
Focused OIDC parser reference29 running33187 under testauthor; do not duplicatebuild.
Full harness now includes dedicated OIDC pair after public tests, before stores;
SessionHttpOnly intentionally remains store/API-only. Final expandedpair stillneeded.
Expanded OIDC reference29 passed before fixes:
oidc-http-parity-b6bfbda1aafb45808424111d70ee9036. Baselinepaired29:
oidc-http-parity-4a2bc89da58b4db990f8f58e4a621db5, .NET29/Rust21pass8fail.
Failures were nested duplicate hiding earlier overdepth, grouped numeric date string,
and six RSA/PSS URI algorithm aliases. Fixed wire-depth scan before JSON collapse,
invariant integer-part grouping, and exact alias dispatch; assertions unchanged.
Full102/102 pair26551exit0: oidc-http-parity-079ec517113141498bd0f7a15c6ed9c7;
Clippyall-targets passes. Independent fix review passed; culture/name-format variants
and static metadata refresh remain bounded gaps. Known key-size policy gap found
by source review; testauthor focused2 configuredmetadata RSA512/2048 reference39107
active. No graph update until key-size gate and final tests complete.
Key-size source-review suspicion was disproved by HTTP characterization: actual
Microsoft.IdentityModel.Tokens8.23.0.0 accepts metadata-provided RSA512 RS256 tokens.
Fixture asserts key.KeySize512, modulus64bytes/topbit and exact key equality.
Initial expected-rejection referencefailed1/2 in d8a83225a3994d37ba0faa64091b2a6d;
corrected2/2 gate0f850f6f8dff4de996d1faf0e4773e07. Metadata-only RSA2048 also accepted,
proving real discovery trust beyond direct IssuerSigningKey. No keyminimum behavior
change introduced; source default map alone did not establish runtime enforcement.
Final104 shared OIDCcases frozen. Final integratedfull86079 and graph85333active;
code/tests frozen. Awaitboth; do not duplicate or pauseautomation. No privatekey
read by Rust; all syntheticfixturesretained. Wholebackend stillincomplete.
Next coherent slice after final gates: AuthorizationController.UserInfo GET+POST
/openidc/connect/userinfo. Preserve realJwtBearer+[Authorize], issuer/key config,
subject/name/email precedence, null output fields, Thumbprint/sessionId exact case,
role/roles mapping and ordered repeated roles. Characterize401 challenges separately
from authenticated-no-subject Unauthorized result. POST has global real antiforgery
filter (this controller has no IgnoreAntiforgeryToken); no synthetic principal/filter
bypass. Start with GET and POST missing/malformed CSRF; successfulPOST is separate
prerequisite requiring real token/cookie/DataProtection compatibility.
Source suggests GETconnect/logout could emit form token without signout, but DO NOT
assume it works: actual shared _Layout includes _LoginPartial injecting
SignInManager<IdentityUser>/UserManager<IdentityUser>, while OpenIDC Startup has no
AddIdentity registration. Characterize real rendering/dependency behavior before
using this as token issuance; do not silently add services or replace the view to
make tests pass. Never submit logout form; POSTlogout deletes auth state outside
current scope. No next-slice implementation written while graph85333 runs.
Final integrated runner86079exit0.104/104 OIDC pair:
oidc-http-parity-13227c83562b4bc99557ce9dc10d16eb;844/844 store/API pair:
http-parity-73609d68ffbf4b639b92748e211764f1. Public109 pair:
http-parity-460be4449dfa4c1d87e3bc260b8f943d. OpenIDC119/internalcompat10/Rust16,
Clippy/format and all6explicitRustlivechecks + .NETcrossstore phases passed.
No API cases skipped. Distinct shared cases948 across two configurations;
do not add separately repeated public109. Bounded operations18/100.
Finalstores stopped/retained passi-rust-postgres-0daf5c5463fa49e993b6aca8f89b9306,
passi-rust-contract-13a52cd1c1044bdaaa9ce1e800fa8b5d. No testrunner active.
Eight invalid OIDC startup configurations independently failed before listening:
oidc-startup-878cca268ab644a191967cdb05192ab1 (internal process checks, not API parity).
Initial ad-hoc verification command had a PowerShell parse error before execution;
corrected command passed8/8. No runtime code/assertion changes from this check.
Final coverage JSON saved in OIDC evidence directory: 126/15814lines26/1278branches;
storeAPI1094/15814lines156/1278branches; deduplicatedunion1198/15814 includingenabledCode.
TokenService generation is fixture coverage, not issuance endpoint verification.
Finalgraph85333 stillactive after AST1194files; awaitcompletion, no newcodeedits.
Post-run inspection found no passi-backend/testhost/coverage process. Unrelated bank
containers remain running and untouched. Graph85333 community recomputation reached
2628communities; oldlabels preserved wherepossible and1267hubfallback labels used;
not a paid semantic labeling run. Await final exit before claiming graph complete.
Final graph85333exit0:146559nodes390913edges2628communities; graph.json/html/report
updated, curated graph backups retained in2026-12-03. Known missing SQL parser,
4legacy syntax errors and405symbol-less files remain extraction limitations.
No semantic API call. No active migration runner remains. Current verified scope:
18/100 attributed operations;104OIDC+844store/API identical cases passed on both
runtimes. Eight invalidconfigprocess checks supplement API parity. Docs updated.
Migration incomplete; continuation automation remainsactive. Resume next UserInfo
reference slice from handoff above; preserve antiforgery and actualview dependencies.

## 2026-12-03 UserInfo continuation
No active migration runner at start; graph query found current AuthorizationController.
Added actual controller to isolated realJWT reference host, no principal/filter bypass.
Reference44passed3345d4156bac478fbab6f2133a923639. Expanded55 referencepassed
in d1812c4a7ce043ff826336ce6bfcc13b, but newcoverage extraction then rejected duplicate
collector attachment copies. Fixed SHA256 deduplication (same as store runner).
Focused10 passed26579ab3f5e44e94ae01e632fd18c095; final65 referencepassed
332f78390378488c8aca075a6fbc26df. Exact dates derive from signedtoken UTC fields.
Initial full169/169 pair2bd9fb3cb26d4ab9b9da75311f17158a passed. Review identified
empty-signature diagnostic and unknownkid failure precedence.7referencecases passed
c90ad3665a3f4a1e9de6fb8f6b69b00c before corrections. Rust now uses Result authfailure,
shared joinedheaders classification, ordered mappedclaims and exact diagnostic dates.
Unknownnonemptykid+badverification checks lifetime/issuer beforekeynotfound; matching
andmissingkid retain their distinct precedence. No failedverification can authenticate.
Final176/176pair ed0e9b1cc37a4d1db383d9496e61df11 passed. Rust16ordinary tests and
Clippy passed earlier; independent review found no remaining defect in bounded cases.
UserInfo31/31lines25/26branches, OIDC170/15814lines51/1278branches. Deduplicatedunion
1242lines with storeAPI73609d68ffbf4b639b92748e211764f1 + enabled2c8eb62076714056864199efef42a3a9.
GET adds one boundedfunctional operation=>19/100. POSTnegativechecks do not complete
anoperation: Rust rejects allauthenticatedPOST; realantiforgeryissuance unimplemented.
Fullintegrated19045 and graph37393 active; codefrozen. Await both, do notduplicate.
Next prerequisite: real GETlogout Razor rendering with exact production dependencies,
then genuine antiforgery issuance/validation if possible. _LoginPartial injects missing
Identity managers; do not silentlyaddIdentity/fakeviews to force success. No logoutPOST,
no deletion, no discoverypublication beforeflows work. Preserve all artifacts/stores.
Integrated19045failed in .NET reference844:843pass, CancelPersistsAndRepeatedCancelKeepsSqlAudit(Confirmed)
PTTL120535 exceeded120000. Evidence792b139ba8994170823d198c82653af8. No Rustphase
for thatstorepair. OIDC176 passed ea8102eca7a146bdbe91ebab995befc1, OpenIDC119/public109/
internal10/Rust16/Clippyformat and initialinterop phases passed beforefailure.
Storeddata/artifacts retained; containers98e1540e6f19493caf1c964a83d6fd00 and
7ba61e71aff34fa08c4c8d3a9730fc06 stopped. TTLsourceinspect: RedisService uses exactly
120s TimeSpan; currentServiceStack source uses SETPX and RedisPTTL uses wallclock.
Backwardserverclockstep is plausible, NOT established by retainedPTTL alone; do not
claim provenrootcause. No productioncode/testassertion changed or tolerance widened.
Focused unchanged3/3pair66588exit0: ca46da7e537f4f1eb8d049f9038764d9. Containers
postgres-efb2a307cd6c4da6b485facbf663d2b9 and contract-cc2807ac480142e1b350dafb5dc48936
stoppedretained. Fullregressionretry started; graph37393 stillactive. If TTLfailure
recurs capture RedisTIME/PEXPIRETIME/PTTL + monotonicelapsed; dedicatedsynthetic
MONITOR can establish actualSET expiry and serverclock, filter to uniquekey only.
Fullretry68314active. OIDC176pair749a115c17f640d9a9cc84402825e4e7 passed;
public109pairc87019c1aa4745a08aec52c1bce9c38e passed; internal119/10/Rust16,
Clippy/format passed again. Storephases pending; graph37393 recomputing2640communities.
Current graph run is AST-only; oldlabels preserved wherepossible,1330hubfallbacknames.
No codechanges sincegraphstart. Keep timingfailure visible even ifretry passes.
Graph37393exit0:146593nodes391045edges2640communities; graph.json/html/report updated,
curatedbackup2026-12-03 retained. KnownSQLparsermissing,4legacy syntaxerrors and405
symbol-less files remain. No paidsemanticlabels. Fullretry.NET844passed; Rust844pending.
PinnedServiceStack10.2.0 nuspec commitbeaa68e01ce5341c88f7aca01e9c5a7d870cb75b
source confirms Set<T>(TimeSpan) forwards exact expiryMs=(long)TotalMilliseconds:
https://raw.githubusercontent.com/ServiceStack/ServiceStack/beaa68e01ce5341c88f7aca01e9c5a7d870cb75b/ServiceStack.Redis/src/ServiceStack.Redis/RedisClient.ICacheClient.cs
This strengthens clockhypothesis but does notreplace missingwire/timefailureevidence.
Fullretry68314exit0:176/176OIDC749a115c17f640d9a9cc84402825e4e7 and844/844storeAPI
38089894411f46d78872cdf6863fa9f9. Distinct1020sharedcases across twoconfigurations;
do notadd separatelyrepeated109publiccases. Allsix explicitRustlive integrationtests,
.NETcrossstorephases,119OpenIDC/10internal/Rust16,Clippyformat passed. Containers
postgres-a9653440005b401190f0e4fc30ff6fa0 and contract-1332bd676db24e488bdbb6664326113a
stoppedretained. Timingfailure fromfirstintegratedrun remains unresolvedlimitation.
Source-lineunion JSON saved with finalpaired artifacts;1242/15814, noaddedbranches.
Next prerequisite now assignedcompat_tests: standalone.NET-only GETlogout actualRazor
rendering test, fullcompiledparts and isolatedDataProtectiondirectory. Not partof176
pairedcases; no Rustlogoutimplementation. Awaitreference beforeclaimingviewblocker.
Standalone actualRazor prerequisite1/1passed andfrozen:
oidc-http-parity-0febb8a16f784459b909e12e000f0985. Initialobservation
f30c0b8f051342908d986490453ca2bd retained. All10compiledviews loaded, exactUserManager
missingregistration exception, GET500empty/noContentType/noSetCookie/noformtoken.
No logoutPOST/fakeIdentity/view/token; isolatedDataProtectiondirectoryretained.
Independentread-onlyreview passed. This is.NET-onlyselected-host research, notfull
Startup orRustparity, and notaddedto176/19operationcounts. Its20/15814lines12/1278
branches areseparate frompairedcoverage. SuccessfulUserInfoPOST remains blockedon
realissuance; do notrepairlegacy.NETunasked orpresentnegativecasesasfullPOSTparity.
Graphrefresh56868active afternewfixture; nootherbuild/testrunneractive. Awaitit.
Next independent functional slice can be GET/openidc/api/clients with actualBearer
andtrusted client_id policy, owner-subjectmapping/blankrejection, real
RegisteredClientService/RegisteredClientRepository/OpenIdcDbContext and isolated
Postgres. This OpenIDC schema is not yet inRust/testfixtures. Use actual
AddRegisteredClients migration in a newdedicatedIdentityDB; avoid mixing its
__EFMigrationsHistory withPassiDB or touchingexistingdatabases. Seedonlysynthetic
owned/foreign records; verify readnonmutation, CreatedAt ordering, text[] redirect
URIs andsecretomission/null. ClaimsNameIdentifier isnottrimmed (whitespaceonlyrejects).
ClientManagementClientIds defaultsSampleApp; configuredsplittrim/ordinalcallercheck
needsreference characterization. NoDelete/Rotate/Create/Update requests untiltheir
ownreferencegates andauthorizednondeletingscope. Do notpublishdiscoverywhileadvertised
flowsremainunverified. Do notrepeatunchangedtestssolelyforcountgrowth.
Final graph56868exit0:146810nodes391495edges2654communities; graph.json/html/report
refreshed after prerequisitefixture.1333hubfallback labels, curatedbackup2026-12-03
retained; no paidsemanticcall. KnownmissingSQLparser/4legacysyntaxerrors/405symbol-less
files remain. All migration runners finished. Currentverifiedscope176OIDC+844storeAPI
identicalcases acrossbothruntimes;19/100boundedfunctionaloperations;1242/15814paired
source-lineunion. Separate.NET-only realRazor prerequisite1passed, notparity. ValidCSRF
UserInfoPOST remains blockedbyactualmissingUserManagerregistration; legacyrepairnot
performed. EarlierRedisTTLfailure didnotrecur inunchangedfocused/fullreruns butcause
unproven; preserveevidence. Migrationincomplete, continuationnotpaused. Resume next
independentClientsGET reference slice above; do notduplicatefinishedruns.

2026-12-03 03:27 heartbeat continuation: prior runners finished; resumed independent
GET /openidc/api/clients reference slice. Graph query resolved current controller,
service, repository and Identity schema (archived copies ignored). compat_tests
owns shared reference fixture and separate isolated Identity PG runner; root owns
Rust after reference gate. backend_inventory reviewed fixture/isolation, suggested
fixed lowercase owner prefix to eliminate random case-test nondeterminism. No write
HTTP endpoints or business-data deletion authorized/performed. Pending specs/ADR
record exact owner/caller rules and separate runtime Identity connection settings.
Passi-only parity harness now saves/clears/restores OIDC runtime environment to
avoid inherited trust/Identity connections; PowerShell syntax verified, paired
regression pending. Do not duplicate an active reference runner.
Verified registered-client GET: all50 identical cases passed .NET/Rust in four
configurations. Evidence Default783fe0d7562b40d29e30a7cfe6898617,
Configureddf0f4e93004942e1a015714a56469706,
Whitespaceba62d1fbc130458d9e30cac2136827fc,
EmptyList3e9fa50f05cc4369b66c40997472836b (oidc-http-parity prefix).
Default/Configured/Whitespace265/15814lines24/1278branches; EmptyList228/15814,
16/1278. Fixture includes actual Identity migration/seeding. Source-line union
with preceding OIDC/store/SignupCode1481/15814; no branch summation.20/100bounded
operations. Default evidence includes source-line-union.json. All four synthetic
Identity containers stopped and retained. Rust check/build/16ordinarytests/clippy
passed; six explicit store integrations not rerun by ordinarycargo command.
Existing176OIDC pair passed ff74e3d05e6d4659b459786aa77f9e46 after commonchallenge
refactor. Public109 regression with inherited-invalid-OIDC sentinel active32590;
checks envclear/restoration. Graphupdate84779 active. No .NETbusinesscode edits.
Independent finalreview found no substantive defect. POSTclients intentionally404
until creationreferencegate; legacyAllowGETPOST metadata not successfulPOSTparity.
Next authorized slice POSTclients Create delegatedcompat_tests, currently read-only
preparing until root releases .NET runner. Do not duplicate active tests/graph.
Public109 pair633276aebfed492eb49ed601b0a0da16 passed with intentionally invalid
inherited OIDC settings; script cleared them and restored sentinels afterward.
Graph84779 completed146868nodes391614edges2661communities,1343hubfallback labels;
known SQLparser/4syntax/406symbol-less gaps retained. That graph predates Create.
Create initial8reference3ab4084bb0714f16abfa8dec65248c36 passed, then48gate
756278d7a4c04c7b90c6875e5d73ec19,68gate75a9fca828de49cebae8a8b7546d0620,
79gate10e15b88266949d4a52aa44921e37938. ImplementedOSRNG IDs/secrets, hashonlystorage,
100nsresponse/microsecondSQL timestamps, exactnormalization/validation/quota order,
bodybindingbeforecallerpolicy butafterauthentication. Default129combinedGET+Create
pairpassed a06a008168544804b1d534660cd2a423,348/15814lines65/1278branches. Alladdsare
synthetic; no Delete/Update/Rotate endpoints. Createexistinguntrackedcode preserved.
Review identified WHATWG encodedhost/backslash/control normalization gaps; actual
.NET rejectedall4 beforeRustguardsadded. Another fiveURIreferencecases nowactive
98926 (fullwidthHTTP/HTTPS hosts andIPv6mappedloopback); do notstartpairedruns until
compat_tests releases. FinalCreateparity/coverage pending thoseboundaries andother
allowlistconfigurations; do notreportcompleteyet. No actualdevices ornotifications.
Final Create reference gates: e0c9f26507f54a0c978462aac61683cd (26 URI),
e3dd48aa202d4c3495daebd1f458543b (28 URI),
a0af692576944096a6a1e3b265f65176 (30 URI). Initial mapped-loopback expectation
failure9513549706ee435fb9c7935699550b26 is retained; .NET accepts exact mapped
127.0.0.1. Rust now checks raw host before IDNA, exact IPv6 mapped/compatible
localhost, and rejects empty authorities. Final138 Default pair passed
984ec883ba3946b88b7118db8801c0ed, 348/15814 lines and65/1278 branches.
Configured pair51570 active; other policies pending. Independent review completed;
no remaining finding within frozen cases. Cargo16ordinarytests andclippy passed
before last empty-authority guard; six live tests remain separately measured.
compat_tests prepares Update tests in a separate file without builds until release.
Final138 client list/create pairs all passed: Default984ec883ba3946b88b7118db8801c0ed,
Configured194aee041ee348c7b3f80fea8ce517bd,
Whitespace54e8213192a646dc98ad5e1977373fe4,
EmptyList5aa3c2f68ef049359e62653516450abf. Firstthree348/15814lines65/1278branches;
EmptyList232/15814lines16/1278branches. Source-line union1564/15814, manifest in
Default directory; fixture migration/seeding included, branches not summed.
21/100 boundedoperations. Containers stopped/retained. Update reference46cases
now delegatedcompat_tests after runnerrelease; no Rustupdate implementation yet.
Update reference46passed34fc71e2d1684cebb4caaa9d92206a18, expanded56passed
31ed65d5624e4d6a984a04c83bbe1c0f. Root implemented independent ClientUpdate DTO,
case-preserving ID routing, ownership lookup before shared name/URI validation,
partial-column SQL write withaffectedrowcheck, redacted DTO andstoredCreatedAt.
Default194sharedpair passed034272a69f474d4bab48a60249cb1fbd,
381/15814lines76/1278branches. Configured79550 active; otherpolicies pending.
Independent read-only review no findings withinfrozen56; exoticencodedslash IDs
andcross-rotation detachedEFoverwrite race remainexplicitgaps. Clippyalltargets
passed. Graph7811stillactive (startedbeforeUpdateimplementation).
compat_tests preparesrotationtests withoutbuilds; no runnerduplication.
Update final194allfourpolicy pairs passed: Default034272a69f474d4bab48a60249cb1fbd,
Configureded58e154264847a7b1861dc17fd152b8,
Whitespacefec0c95d7ad64387a4c40ee93264de3e,
EmptyListae8cc63e0950444da2cf0840ebbb9ae0. Firstthree381/15814lines76/1278branches;
EmptyList235/15814lines16/1278branches. Source-line union1597/15814 retainedin
Defaultmanifest.22/100 boundedoperations. Containers stopped/retained.
Rotation31reference nowdelegatedcompat_tests after runnerrelease; no Rustrotation
implementation yet. Same-row row-lock barrier would require .NETtwoDBbackends,
notportable toRustsinglemultiplexedconnection; no fabricatedracecoverage.
Rotation reference31passed2305f07f4662453e99e470c01a10c9a5, expanded35passed
7ff7300da1214ca1a02029781cc94225. Rootimplemented ownedexactwebtypecheck,OSRNGsecret,
SHA256hashonlystorage, affectedrowcheck, preservedhistoricalDTOfields, ignoredbody,
secret routecase/iddecoding. Default229pairedpassed9ad408484904447190084230d1666768,
394/15814lines80/1278branches. Configured3611 active; finalpolicies pending.
Independentreviewnofrozen35defect butreachablecrossUpdate/Rotate detachedEFwrite
mismatch requires actual.NETdiagnostic before advancing. compat_tests preparing
standalone reference-only fixture categoryOidcClientsReferenceRace (notinherited
OidcClientsHttp): syntheticrowlock andtwo.NETblockedUPDATEbackends, rejectexternal
baseURL, nofake service. No buildsuntilrootreleasesrunner. Do notinclude diagnostic
inpairedoperationcounts. Graph7811completed146941nodes392037edges2665communities;
finalgraph12455activeafterrotationcode. No deployment/deletion/realnotifications.
Rotation final229allfourpolicy pairs passed: Default9ad408484904447190084230d1666768,
Configureddace3d517b344d39886230c03c9b9fa7,
Whitespacea337cc641e8f467090ae4974e5eb933d,
EmptyList5c74eef08fc24f8c8b03fbb3eced45b8. Firstthree394/15814lines80/1278branches;
EmptyList236/15814lines16/1278branches. Source-line union1610/15814,manifestDefault.
Containers stopped/retained.16ordinaryRusttests andclippyalltargets passed.
Same-row Update/Rotate mismatch under.NET-only diagnostic now runningcompat_tests;
do notclaimcompleteoradvanceRustnextendpoint untilresolved. Independent preparation
of OIDCLoginHTTP referencefiles delegatedbackend_inventory (no buildsuntilrelease).
176OIDC commonrouting regression pending runnerrelease. Graph12455stillactive.
BLOCKING BEHAVIOR DECISION: .NET-only race1/1passed15b9817453494723b6c76327899ed4ab,
firstattempt confirmedprevioushash restoredafterRotate200+Update200. Retained
registered-client-reference-race.json withactualblockedSQL/hashcomparison. Rust
partialwritesavoidthis. Userasyncquestion pending: fixboth(recommended) vsstrict
legacybugparity. Do not silentlychange.NETreference orreplicatevulnerability; no
Rustnextsliceimplementationuntildecision. Cancontinueindependentreference tests.
Root176OIDCregression78421active. Login41provisionalcases/newwrapper preparedby
backend_inventory, no builds/referencegates yet; releaserunnerafter78421.
Existing176OIDC commonrouting regression passed onboth runtimes afterallclient
routes: b14708ba76d140f78e414b772a3851ab (170/15814lines51/1278branches).
Graph12455 completed146969nodes392193edges2665communities,1328hubfallbacklabels;
retained SQLparser/legacy syntax/symbol-less gaps. ThisgraphpredateslatestLogin
referenceadjustments. backend_inventory runningLoginreferenceonly now; noRustlogin.
Userbehaviorquestionremains pending; no.NETproductionchanges made.
Pending user decision was asked via async input with options fix.NET+Rust(recommended)
or strictlegacybehavior. Do not repeat this question on unchanged heartbeats or
rerun the establishedrace just toreportunchanged. Do not markcomplete orpause the
continuationautomation. Independent referencecoverage canproceed; no furtherRust
featureadvance untiltheconfirmeddiscrepancy isresolved.
Login initial41gate had36pass; fivefailures wereexpectedcorrelationecho on real
unhandled500 (actualheadercleared). backend_inventorycorrectedassertions andmoved
newfixture toIHost toremove6newdeprecationwarnings; rerun30476active. Actualmissing/
empty/whitespace nonceproduced10digits; sourceoverflowhypothesisdisproven, notabug.
Login fixture cleanup: CreateDefaultBuilder inheritedcopiedKestrelsettings andtried
occupied5005; no requestsran. Agentchangedbothhosts tobareHostBuilder +explicit
loopbackURLs; baseline23warnings only, no newfixturewarnings.41rerun54184active.
BeforefutureRustLoginwiring, addexplicit LoginApi passthrough/clear/restoration for
PASSI_OIDC_LOGIN_BACKEND_URL inOIDCandPassi runners; currentouterwrapper restores
itsownvars butgenericrunners do not yetclear inheritedLoginconfig. Runtime does
not consume thisnewvariable yet, so no currentoutboundcapabilitywasenabled.
Login reference41passed5abded50efd64dc5861db7c8cc873851,
156/15814lines42/1278branches (notpairedunion/count). Actualnonce10digitshape,
malformedsuccess500clearscorrelation, retry503->200samePOST, errorcoercion observed.
backend_inventory addingonepermanent503exhaustioncase forfinal42referenceonly,
noRustimplementation. Need finalgraphrefresh afterfilefreeze. Userdecisionpending.
FinalLogin42/42.NETreferencepassedc0573bdd0070482193dc94f4ca04235f,
157/15814lines43/1278branches. Exactly10identicalattempts onpermanent503 then400
errorsdependencyunavailable;22.1s,23baselinewarnings. NoRustimplementation.
Retainedevidence: f1f5ebc3c15f4a06859b476daf0c5e36 initial36/41(fivecorrelation
expectations);0ecefcca3bd141428e618bf836c21ab4 genericdefaulthost5005setupfailure;
5abded50efd64dc5861db7c8cc873851 corrected41/41;246d8336bcc94a7fbea1d74729e93bbf
legacyWindowsPowerShellRSACngpretestfailure(usepwsh). Filesfrozen, noactiverunners.
FinalASTgraphrefresh40301activeafterlatesttestfileedit. Checkthisexistingprocess
beforestartinganothergraphupdate. Bothsubagentscompleted. Behaviorquestionremains
pending. Nextdependentstep: resolve .NETstale-secret write contract, notnewRustlogin.

2026-12-03 user explicitly authorized fixing.NET. Pendingbehaviorchoice isresolved.
Productionrepository splitsUpdateDetailsAsync/UpdateSecretAsync, EF Attach plus
explicit IsModified fields, retainingSaveChanges concurrencychecks. Servicecalls
updated; testfakeinterfaceupdated. No Rustbehaviorchange/schema/deploy/delete.
OpenIDCTests119passed(initialbuild); independentreview no requireddefect. RealPG
regression2queueorders andportableconcurrent2cases preparedbycompat_tests; itowns
reference2 thenallfourpolicy231pairedrunners. Do not duplicateactivebuilds. Old
source-lineunion is historical; denominator/sourcepositions changed, remeasure
freshreports andexcludechangedsourcefiles fromhistoricalunion ratherthannaively
combininglinepositions. Graphrefresh runningaftertestfilefreeze.
2026-12-03 fix.NET verified: deterministic real-PG blocked-write orders 2/2 passed
4ca338f5f33d43b8aaf1a358463d9864, SQL confirms separate owned columns. Shared231
passed both runtimes allfour policies: Default3351542d9e264232905810a011fd7cdd,
Configuredb83fae028dba409db605c338be9963d1, Whitespace8a7cc8b6eaed49ca8e165a9aaeebdbbb,
EmptyList7fede980036b4b4684c789b0f90d6e86. Firstthree411/15825lines82/1278branches;
Empty237/15825lines16/1278branches. Old1610/15814union remains historical, not merged
across changed source positions. Final internal119/119 passed, twoexistingwarnings.
All test runners released, containers stopped/retained. No Rust production change,
schema change, deployment, deletion or real notifications. Decision blocker resolved.
Next migration slice is prepared42-case login reference; implement guarded transport
and runner environment isolation before paired verification. Full migration incomplete.
Graph refresh86536 completed:147035nodes392369edges2694communities;1268hub-fallback
labels, existing SQL-parser/legacy-syntax/symbol-less gaps. No active runners remain.
Harness syntax and git diff --check passed. Current fix.NET request is complete;
continuation automation remains active for the unfinished backend migration.
2026-12-03 continuation: no previous active runner; resumed guarded OIDC login slice.
Fresh42.NETreference passed61b5110aad3f4454b4e954fbdd02cfd0,157/15825lines43/1278
branches. Generic runners now clear/restore login dependency config; wrapper opts
in explicitly. External dependency guard rejected before helper startup. Rust agent
owns backend-rust implementation; compat_tests owns additional Newtonsoft edge
reference cases and current reference runner. Root owns docs/final paired runner.
Do not duplicate active runs. No production transport/device/notification enabled.
Login expanded52.NETreference passes5e4bb6cf4feb4503bda4bb9132a329ec,
157/15825lines43/1278branches. Frozen edge outcomes include lowercase bool strings,
numeric errors, eager malformed duplicateGUID, nullGUID/204empty500, ignoredbadbearer.
.NET runner released; backend_inventory adapts Rust parser and cancellation-safe
connection cleanup, owns cargo check. Root will own paired52 and genericregressions.
Login52 shared paired PASS26179d2071ca4649968e83fd44affcc5; reference157/15825lines,
43/1278branches. Generic regressions pass with invalid inherited login sentinels:
OIDC176 pair6d8c9b152eb4432c8ddd89d67bfb50be170/15825lines51/1278branches;
public109 paird5130fb3c8404885b171e305e487d37339/15825lines14/1278branches.
OrdinaryRust18passed,6livecasesignored(expected); focusedconfig/cancel2included;
Clippyalltargetsdenywarn/format/checkpassed. No dependenciesnewversions (existing
Hyper/http-body-util/hyper-util nowdirect). Same52testnames+assertionsbothruntimes.
Retain initial52reference1d8d4f2af6374a1d8819152076c245be(50pass, two boolspelling
expectations correctedagainstactual.NET). Final52reference5e4bb6cf4feb4503bda4bb9132a329ec.
Next Check reference-only delegatedcompat_tests with realRedisService/ClientStore,
controlleddependency, noPGfallback/cert/codeissuanceyet. Itowns.NETrunner whenready.
Graph86408active forLogin; newCheckfiles mayrequire followuprefresh afterfreeze.
Source-lineunionreconciliation3422active; excludeschanged.NETfilesfromhistorical
reports and reintroduces onlyfreshhits. No fullbackendcompletionclaim.
Reconciled union completed:1737/15825, manifest inLoginpaired26179d2071ca4649968e83fd44affcc5; historical changed-source exclusions recorded. Login adds2boundedoperations,25/100 total, not fullbackendverified.
Next Check reference44 passed692ae3fd40034887a780caa4633ee6d7,180/15825lines74/1278
branches; actualRedisService/ClientStore+HTTP, all rawstoredbytesunchanged. NoPGfallback,
cert/proof/codeissuanceorTTLclaim. Backend_inventory nowimplements gatedpartialCheck;
compat_tests prepares CheckApi opt-in/clear/restore wrappers andindependentreview.
Root owns paired44 afterbothready. Nonnullthumbprint unsupported501isexplicitgap,
notfabricatedwaiting/success. No production route/outboundpublication.
Login graph86408completed147072nodes392445edges2603communities;1318hubfallbacklabels, existing parsergaps. Check code still being prepared; run a new graph refresh only after its filefreeze.
Check44 header-strengthened.NETreference passede40c5886ee4046e3a3bd38b4cf084796,
180/15825lines74/1278branches. OutgoingGET has noContent-Type; Rust sharedtransport
wasunconditionallyJSON, implementerfixingGETonly beforepairedgate. No assertionweakened.
EmptyCHECKenvnormalizedtoabsent afterindependentreview; otherwisegenericstartupcouldfail.
Root owns paired44+52whenfixfrozen; nootheractiverunners orgraphcurrently.
Check44 shared pairedpassed a5edeb48b521408e88f8c1700d5c3a5d, realRedis bytesunchanged,
180/15825lines74/1278branches. Login52 aftersharedtransportrefactor passed
f86310dc0d474d81af9be4b453178be5 with invalidinheritedCHECKsentinels. Source-line
reconciliation1814/15825manifest inCheckpairedfolder. Rust19passed,6liveignored;
Clippy/formatclean. Generic176passed17b26de6015341509a27577da9245758;
public109passed91dd281e3d834f27b90033344aa0e13e;Defaultclients231stillrunner5401.
Graph54923active. Continue fullCheck certificate/proof/codeissuance: compat_tests
ownsreferenceextensions andwillrunafter5401release; backend_inventory read-only
implementationprep, noRustchangesbeforeexpandedreferencegate. NoPGfallbackclaim.
Default231 regression completed7030875ac8d049bd939fe39d48e61a06,411/15825lines82/1278branches. All root test runners released.
Full Check reference69/69 passed b4de533168f04b4aa226db05632cb8b7,291/15825lines101/1278branches. Real AuthorizationCodeStore writes double-JSON with exact claims, five-minute expiry/TTL; retained replay codes distinct in sequential/parallel calls. Server proof differs from browser nonce; expired returned session timestamp is ignored by legacy controller. No .NET production change. Backend_inventory owns Rust implementation; root owns pair once frozen; compat_tests independently reviews reference. Graph54923 remains active and predates issuance tests; final refresh still required.
Full Check initial pair1fbbd465b7cb48dbb18230221f920242: .NET69pass; Rust48pass21fail. Failures are early certificate-stage500 on valid cert inputs; backend_inventory diagnosing parser, no assertion changes. Container stopped/retained. Graph54923completed147135nodes392607edges2658communities;1316hubfallbacklabels. New issuance source still needs final graph refresh.
Full Check69 pairedPASS c7714499ae7246d9abd5ff9ed7995def,291/15825lines101/1278branches. Check94/96lines31/34branches; creation100%, consumptionoutsidegate. Fixed PEM64-column restriction by Base64DER decode, no assertionweakening. Code branch replaces501 under same syntheticguard. All existing bytes preserved except individually asserted newcodes; replay generatesdistinctcodes. Next20-case DTO duplicate/coercion/unusedtypedfield reference delegatedcompat_tests; itowns.NET runner. Root union99512active. Fullbackendincomplete.
Current paired source-line union1905/15825 manifest in c7714499ae7246d9abd5ff9ed7995def; changed-source historical exclusions retained. OrdinaryRust20pass6liveignored. No active root runners.
Next DTOgate89.NETreferencepassed a7dbd290bde941f0a21bb766974b4ffa,291/15825lines101/1278branches. Same measuredbranches but20additional meaningful boundary inputs: eager duplicatevalidation, lastaliases, primitivecoercion, unusedtypedfield errors. Backend_inventory owns orderedRustDTOparser; rootpairedrunnerpending; compat_tests read-onlynextsliceinventory. No active.NET runner.
Check89pairedPASS dca724bedc854ffab8691854018070ed,291/15825lines101/1278branches. OrderedDTO parser fixes lastalias/eagerrecognizedvalidation; actual.NET20boundarycases unchanged. Independentreview norequireddefect in89scope. Reference.NET runnerreleased to compat_tests for actualDiscovery/JWKS (existingmetadatahelper not endpointcoverage). Metadata safe/read-only; tokenexchange consumesRediscode/token records and is not authorized by current explicit no-deletion constraint. No consume tests run. Graph refresh still needed after nextsourcefreeze.
ActualMetadata27.NETreferencepassed be608e21733a47a8909df157ef0bbe87,110/15825lines14/1278branches. Discovery/Jwks actions100%; TokenService.GetJsonWebKeySet74.07%lines40%branches, RSAonly. Totalincludesfixturetokengeneration. Backend_inventory owns gatedsinglekeypublicationRust; compat_tests owns wrappers/environmentisolation+review. Rootfinalpairedrunnerpending; no.NETrunneractive. No tokenexchange/consumption executed.
Metadata27pairedPASS d45d55c7ca994f529a8177322b7b7a63,110/15825lines14/1278branches. Bounded29/100operations; reconciledunion1949/15825manifest inpairfolder. OrdinaryRust22pass6liveignored; clippy/formatpassed; independentreviewnorequireddefect in27scope.
Postmetadata invalidinheritedpublication regressionspassed: OIDC176 07d4a477532d408987a8dc40d4c06bb0; Check89 74559fd91b574dd3b2d85d406b501177; Login52 aa67769559ea4e75a77910774d968927. Public109runner42027active. Graph48762active. compat_tests prepares codeexchangefixture/wrapper for reviewONLY; consumption prohibitedpendingexplicitpermission, no automaticrunnerintegration. Mustcompile/reviewbeforepermissionrequest; neverexecuteconsumptionunderheartbeatwithoutauthorization. Sourcefreezeafterpreparedfixture requiresfollowupgraphupdate.
Final public109pair passed7541d92c16e740739f034e56b7205080 with invalidinheritedmetadataoptins. All rootbuild/testrunnersreleased. Tokenpreparedsuite permissionguard and namespaceoverwrite checks reviewed; pending author compile+wrapper guard validation. Graph48762stillactive.
Graph48762completed147231nodes392864edges2643communities;1289hubfallbacklabels, existingSQL/legacyparsergaps. Tokenprepared19fixture compiled0errors23existingwarnings; missingpermissiongate19skipped0executed0failed withallconfigcleared. No tokenHTTP/consumptionrun. AuthorfixinggenericTOKENauthorizationisolation via dedicatedReferenceOnlyoptin; wrapperpeerreviewpending. Runfollowupgraphaftertheseeditsfreeze. Permissionstillnotgiven.
Token19 preparation frozen: new OidcTokenExchangeHttpContractTests.cs and test-oidc-token-exchange-reference.ps1; genericTokenReferenceApi requiresexactstandalonecategory+ReferenceOnly+permissionmarker+isolatedRedis+matchingfreshwrapperrecord. NormalrunnerssaveclearrestoreTOKENvars. Compile0errors23existingwarnings; missingpermissionTRX19NotExecuted,0executed,0failed. Denied/conflictingwrapperguards passed before resources. Independentreview fixesbothclientkeyabsencebeforewrites; no remainingconcretedefect. No tokenrequests/consumption/Dockerallocationforpreparedsuite.
User permission question presented: allow consumption onlyof newlyfixture-ownedsynthetic authorizationcodes/refresh tokens inisolatedRedis as exceptionto explicit no-deletion instruction. Awaitanswer; elapsedtime/heartbeat isnotapproval. Do notrepeatquestionwhileunchanged. Fullmigrationnotcomplete; continuationautomationremainsactive. Finalgraph74621runningafterallsourcefreeze.

User explicitly answered Allow fixture-owned code/token consumption on2026-12-03. Exception applies onlynewsyntheticauthorizationcodes/refreshtokens inisolatedtestRedis. Earlierpendingpermissionnotes superseded. Rootreference66272running authorized19cases; finalgraph74621stillactive.


2026-12-03 authorized token reference: initial eb67be98555a41cd9fe4abe8e1997678
failed11pass8fail due to an assertion assuming ID-token aud was a scalar. Actual
TokenService emits exactly [clientId,clientId]; access aud remains scalar. Corrected
shared assertions pass19/19 in34b9561b2b054796947b00a19c388b79,375/15,825 lines,
104/1,278 branches. This reference-only measurement is not paired parity and is not
added to the paired source-line union. Refresh/protocol expansion is owned by
compat_tests; Rust token implementation by backend_inventory. Root prepares paired
harness with fresh private signing PEM and isolated runtime configuration.



Token57 paired checkpoint ec98422ff81145a5be5d26a9921e0b83:
- Actual.NET57 and exactsame Rust57 pass; 438/15,825lines134/1,278branches.
- First pair efe3e06f2c5245a4bf96b1baef2c45f7 failed Rustsetup because clientIDs
  reused runID. Fresh perfixtureUUID now retains referenceclientdata unchanged.
- Second pair ab6e1622187747939ef6a4393a9810f4 had51Rustpass6snapshotquota failures.
  Raw batchMGET replaces perkeyGET, preserving exact allkey/byte snapshots and
  avoiding redundant requests; no license bypass or deletion.
- RustRS256 signing is gated by fresh privatePKCS8 path/keyID matching exactlyone
  trustedpublickey, loopbackissuer/listener, isolatedRedis, explicitpermission/run.
- Ordinary Rust22pass6ignored; fmt/check/clippyalltargets passed. Missingtrust and
  partialconfig guards reject startup before stores/listener.
- Known gaps: PostgreSQLfallback (nextslice), reservedclaimcollisions, malformed
  historicalrecords, broaderMVCcharset/formlimits and productionStartup.

Registered16 actual.NET gate a33e114d36c64107a86ef2074c68059e passes;
581/15,825lines105/1,278branches (fixture migrations/seeding included). First
reference d5ca6664ec3643d4a9ae85f596c32161 had13pass3fixtureRSA-lifetime500;
retaining percaseRSA untilfinalteardown fixed cachedsigningprovider lifetime.
backend_inventory now owns Rusttokenfallback implementation; root owns pairwhenready.



Registered16 Rustpaired ae1432c3d99f4d4482afdc51342d59cb verified. Reconciled
source-line union2,218/15,825, manifest retained in that pair directory; no branch
addition. Actual FindByClientIdAsync repository reaches100%line/branch; ClientStore
FindByClientIdAsync88.88%lines87.5%branches, ValidateClientAsync87.5%/75%.
Startup guards manually verified: missingtrust, partialconfig, missingpermission,
private/publickeymismatch and nonloopbacklistener reject before store/listener use.

Default regression72748 completed after tokenfallback with deliberately invalid
inherited token runtime settings: OpenIDCTests119, offlinecontracts10 and Rust22
pass (sixlivechecksignored); format/clippy clean. Sharedpairs Public109
3f8ee4a3fe88411cad0d916f430b2685, OIDC176 67ee926fa86e4e05bcd78ee0bada7dd4,
metadata27 777dd301db85482293eaf9b5210d1847, Login52
9b7cef4f1cca4930bb0bac810dc63cc3 allpass. Confirms generalrunners isolate token
signingconfiguration. Root16328 now runs Check89 then defaultClient231 regression
for sharedrouting/harnesschanges. Graph8637 remains active; sourcefrozen.


Final regression16328: Check89 paired dbf2edad169647828c8bbdcce576aa62 and
DefaultClient231 paired15e645555e80417da18576bb9ee84e72 bothpass. Independent
read-only review found no required defect in current57+16scope; malformedRedisDTOs,
reservedJWTcollisions, widerformencoding/limits and cross-requestclientchanges
remain explicit gaps. All test containers stopped/retained. Graph8637 finishing;
no active implementation/build/test runner. Next API slice is CheckPGfallback.

Final AST graph8637 completed after tokenfallback sourcefreeze:147,487nodes,
393,427edges,2,640communities; curated5filebackup retained. Known88SQLparser
omissions,4legacy syntaxwarnings and411symbol-lessfiles remain; no semantic/API
label regeneration claimed. All root/agent work for token57+registered16 checkpoint
finished; no active runners. Continue with .NET-first CheckPGfallback next. Full
backend incomplete; leave continuationautomation active.










Validation details for the Admin checkpoint: public-route regression `http-parity-0b990f4fad0f41708f11bbccbf5cf1ad` passes109 identical cases per runtime (scope39/15,840 lines;14/1,298 branches). Admin coverage reports GetUsers9/9 lines, Admin constructor/static setup6/6, authorization filter12/12 lines with75% branch coverage, and ObjectMapper66/85 lines with65.78% branch coverage. Admin/Logout remains0/7 and was not invoked. Final `cargo clippy --all-targets -- -D warnings` and formatting check pass. These figures supplement, not replace, the recorded full-scope gaps.

Final Admin graph refresh completed after the fractional-date/correlation fixes; evidence `.codex-remote-attachments/admin-users-final-graph.log`. Focused independent recheck confirmed both fixes resolved. Graph extraction retains the existing SQL-parser and archived-source warnings; no semantic/API labeling was requested. No active suite or graph run remains for this checkpoint.

Next-slice storage facts verified from production sources: `PassiApiStartup.cs` sets application name PassiApp, AutoGenerateKeys=true, NewKeyLifetime=7days, and PersistKeysToDbContext<PassiDbContext>. `Repos/Migrations/20221207184259_protectionKeys.cs` defines DataProtectionKeys(Id integer identity, FriendlyName text nullable, Xml text nullable). The isolated follow-up should use that actual XML repository and snapshot its rows; create fixture-owned expired/active keys and revocation records without deleting keys. First rerun the same58 HTTP cases using database-backed .NET protection, then test expired-but-unrevoked-key decryption, revoked-key rejection, and renewal under the active default key. Runtime reload and automatic generation are separate required gaps; do not infer them from startup loading. No key-loader implementation or lifecycle parity is claimed yet.

Renewal checkpoint closure (2026-12-03): reconciled application source-line union remains **2,366/15,840**; branches are not summed. Graph refresh completed successfully: **147,790 nodes, 394,281 edges, 2,714 communities**, log `.codex-remote-attachments/admin-renew-graph.log`. Graph extraction retains known gaps: missing SQL parser (88 files), four partially parsed files, and 412 symbol-less files. Full backend parity remains incomplete; continuation remains active.

Independent database-key review found no material defect in the single-active-key fixture scope. Key-state rejection occurs only during startup; cached keys do not observe later revocation or rotation. Runtime refresh remains an explicit gap.

Next-fixture design (not yet executed): use real IKeyManager.CreateNewKey with automatic generation disabled during isolated preparation; create a recently-created but already-expired key and a fresh provider to issue fresh/aged tickets, asserting the cookie envelope key GUID. Create a second active key and issue fresh/aged tickets with a new provider, then create the final active key and append RevokeKey for the second key. Final host/provider and both targets read the same three key rows plus revocation record; snapshot only after preparation. Four proposed shared cases: expired-key fresh ticket accepted without renewal; expired-key aged ticket renewed using final active key and .NET-decrypted/replayed; revoked-key fresh and aged tickets rejected with login challenge and no renewal. Retain the existing58 assertions. This is a proposed reference fixture, not verified behavior. Framework sources: https://github.com/dotnet/aspnetcore/tree/v10.0.0/src/DataProtection/DataProtection/src/KeyManagement (IKeyManager, XmlKeyManager, KeyRingProvider, DefaultKeyResolver). No lifecycle code or test parity is claimed yet.

Database-key checkpoint closure: graph refresh completed successfully (147,800 nodes, 394,300 edges, 2,673 communities), evidence `.codex-remote-attachments/admin-dbkeys-graph.log`. Known extraction gaps remain:88 SQL files without parser,4 partially parsed files,412 symbol-less files. Final diff whitespace check passes. No active suite or graph run remains for this checkpoint.

In-progress key-lifecycle reference (2026-12-03): 62 .NET shared cases passed in `admin-users-http-parity-62909fd93f454132b3df22dfaebe2d95`. Four cases add expired-key fresh/aged acceptance and revoked-key fresh/aged rejection; all renewal cases assert the final active key GUID. Real IKeyManager APIs prepared three keys plus a specific revocation before instrumentation; all seven tables are compared using canonical snapshot hashes. The initial preparation-only run `admin-users-http-parity-157aec04c9394582ae2a3480c002d28d` failed because the expired key's creation date was outside .NET's fallback propagation window; adjusted recent expired key dates fixed setup. No Rust lifecycle parity is claimed until the paired run passes.

Static key-lifecycle checkpoint (2026-12-03): 62 identical shared Admin cases passed .NET and Rust in `admin-users-http-parity-910a7c0528714f74850f720197ff6934`, after strengthened .NET reference `admin-users-http-parity-d8ef7b21318044ce89ac0a9fd4d954ef`. Expired-key cookies remain accepted, old cookies remain reusable after renewal, and renewed tickets use the active key and decrypt/replay through real .NET. Specific revoked-key fresh/aged cookies return exact empty login challenges without renewal. Rust reads a bounded static keyring and applies specific revocations independent of record order; expired keys remain in the decryption catalog. Latest activation is selected before revoked/expiry checks, avoiding unsafe fallback. Unsupported future activation, tied latest activation, global revocation and automatic-generation states still fail startup at this checkpoint. Independent review found no material defect in the bounded scope. Full Rust tests30passed/6ignored, Clippy and formatting passed. Coverage399/15,840lines;48/1,298branches; reconciledunion2,366/15,840. All owned containers stopped/retained. Global-revocation reference cases are the next active slice; no global parity is claimed yet.

Global-revocation reference (2026-12-03): 64 shared .NET cases passed in `admin-users-http-parity-b3d3fb0eac9d4c38b75b5db8abfda4bd`. Four real keys and three revocation records are created only in preparation. Two global records are written with the newer cutoff first, older cutoff second; the expired-but-valid cookie key's creation date exactly equals the effective cutoff and must survive. Fresh and aged cookies under the older globally-revoked key return the same empty401/login challenge without Set-Cookie as specific-key revocation. These extend the existing62 cases unchanged. Rust global parity is pending the paired run.

Runtime-refresh investigation (design only, not executed): .NET10 KeyRingProvider opens a two-minute startup auto-refresh window. KeyRingBasedDataProtector forces a keyring reload during that window only for an unknown envelope key GUID. A cached known key externally revoked in the database continues to authenticate until refresh; an independent writer provider does not cancel the host provider's cache token. Proposed dedicated shared workflow: warm baseline; independently append keyA and issue/requestA (forces discovery); append keyB plus revokeA; knownA remains accepted from cache; unknownB triggers reload; A is then challenged; agedB renews/decrypts/replays. Do not mix this with the static64 suite because mutations change its fixed key-ID/snapshot expectations.

Fixture isolation requirement for that follow-up: the current sequential runner starts Rust after .NET's whole suite, so replaying the .NET-created dynamic keys would falsely test startup loading rather than reload. Each target must get freshly generated keys after its own startup through the same fixture logic, with preexisting-row preservation and explicit expected appended rows; this shares the behavioral workflow but not an identical complete initial keyring. Stronger initial-state equivalence requires separate fresh synthetic databases with identical baseline rows/key material. Decide and document the fixture design before claiming runtime parity. No runtime refresh code or evidence exists yet. Source: https://github.com/dotnet/aspnetcore/tree/v10.0.0/src/DataProtection/DataProtection/src/KeyManagement (KeyRingProvider, KeyRingBasedDataProtector).

Persisted-key lifecycle closure: final64-case pair source-line union is confirmed unchanged at **2,366/15,840**. Graph refresh completed successfully: **147,820 nodes,394,363 edges,2,672 communities**, log `.codex-remote-attachments/admin-keylife-graph.log`. Known extraction gaps persist (88 SQL files without parser,4 partially parsed files,412 symbol-less files). Final whitespace check passes. No active suite or graph run remains. Full backend completion is not claimed; continuation remains active.

Runtime refresh slice design (2026-12-03, reference pending): a dedicated workflow will clone the prepared synthetic PostgreSQL baseline into a second retained isolated container. Both initial canonical snapshots and protected baseline cookies must match. Each target then runs the same fixture-owned IKeyManager append/revoke operations only after its own host/cache is warmed. This prevents startup key loading from masquerading as runtime discovery. The static64 suite remains separate and unchanged. Expected owned key appends are recorded; all preexisting rows and all HTTP-only snapshots must remain unchanged.

The scoped implementation will preserve a cached immutable keyring and force an atomic replacement only for an unknown GUID in a valid Data Protection envelope header during the fixed two-minute startup window. A known GUID with a bad MAC or a subsequently revoked database record must not force refresh. A valid20-byte header can trigger discovery before ciphertext validation. Failed loads must retain the old cache and fail authentication for the triggering request. Ordinary background cache expiration, automatic key generation and behavior after the startup window remain separate unverified requirements. Reference: https://github.com/dotnet/aspnetcore/tree/v10.0.0/src/DataProtection/DataProtection/src/KeyManagement . No runtime parity is claimed by this design note.

Runtime checkpoint verification follow-up: static64 regression passes both targets in `admin-users-http-parity-f4c2a8b02d8b45b8bf812960b7b28741`. Runtime pair `admin-users-runtime-key-refresh-4166affef1384b6583a4ab1731b3fd8f` reconciles to unchanged2,366/15,840 source lines (branches not summed). Independent review found a concrete delayed-reload expiry bug: Rust captured the authentication clock before awaiting repository I/O. Time is now sampled after discovery, matching CookieAuthenticationHandler.ReadCookieTicket. A controlled table-lock expiry regression is being added .NET-first; the above pairs precede that final guard/fix verification. Concurrent rotation/revocation during an in-flight renewal remains an explicit semantic gap: Rust protects using its request snapshot before users-query completion, while .NET FinishResponse protects using the then-current ring. No full cache-lifecycle parity is claimed.

Next reference fixture design (not executed): extend runtime workflow after D is cached by creating independent keyE/cookies without requesting E, then use real IKeyManager.RevokeKey on an absent random GUID. Save the exact new revocation XML, and parameterized-update ONLY that newly fixture-owned row to a well-formed revocation with invalid GUID metadata. .NET XmlKeyManager treats revocation parsing failure as fatal (unlike malformed key metadata that may be skipped). Assert unknownE401/cachedD200 twice; restore the exact original generated XML using optimistic Id/FriendlyName/currentXml matching and require one row affected. Then E200/agedE renewal+replay and D200. Preserve every prior row/application-table snapshot and assert the two owned appends (13to15 rows); no deletion, real keys or key-material rewriting. This tests refresh-failure cache retention and recovery within the original startup window. Sources: https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.0/src/DataProtection/DataProtection/src/KeyManagement/XmlKeyManager.cs and KeyRingProvider.cs; EF repository skips empty XML, so corruption must be nonempty. This remains a proposed .NET-first follow-up, not verified coverage.

Runtime-refresh checkpoint closure: final pair `admin-users-runtime-key-refresh-5f52bc4b3fff41d98aaf3b220636e660` reconciles to unchanged **2,366/15,840** application source lines; branches are not summed. Final AST graph refresh completed: **147,846 nodes,394,430 edges,2,709 communities**, log `.codex-remote-attachments/admin-runtime-graph.log`. Known extraction gaps persist (88 SQL files without parser,4 partially parsed files,412 symbol-less files); no semantic/API labeling was requested. All owned test containers are stopped/retained. No active test or graph process remains for this checkpoint. Full backend is not complete; continuation stays active, with failed-refresh recovery as the next coherent reference-test slice.

In-progress failure/recovery reference (2026-12-03): shared runtime workflow reference `admin-users-runtime-key-refresh-f0da058936ec4876b8f4341d36976505` passes23.2s. After cachedD, it creates unknownE and a real harmless revocation for an absent GUID, corrupts only that newly owned revocation GUID using an optimistic parameterized update, and checks E401/D200 twice. A finally block restores the exact XML; every other row and application table is preserved. RepairedE authenticates, renews under E, decrypts/replays through .NET, and cachedD still authenticates. Independent review found no actionable defect. No Rust change is currently required; paired verification is pending.

The follow-up extends the same workflow past124seconds from fixture start, appends F/revokes E, then requires cachedE200/unknownF401/cachedE200. The whole closure probe must finish before two minutes since successful E discovery, distinguishing a window incorrectly reset by refresh. This is post-window coverage, not an exact boundary/clock-jump test. Source is frozen for the paired runner, whose .NET phase will validate the final placement of that timing assertion. Full backend remains incomplete; no new operation credit or line-coverage increase is claimed.

Next concurrency fixture design (read-only investigation, not implemented): test rotation during an in-flight sliding renewal before the124s cutoff probe. Save E's original aged ticket/metadata before revocation; lock synthetic Users in a finite lock-only transaction; send agedE GET and observe its blocked Users query, proving authentication/refresh request has already run. An independent key-only writer appends newerG/revokesE; a freshG POST to GetUsers must return405/AllowGET without renewal and force key discovery before the original GET finishes. Release lock in finally; original GET should return200 and renew under G, with full real.NET decrypt/metadata/lifetime/replay assertions. FreshE should then401. All application snapshots must run after releasing the Users lock; current AppendKey helper reads Users and cannot be called inside the lock. Separate renewal request sending from validation to retain originalE ticket evidence before revocation. Subsequent cutoff probe must use/revoke G, not E.

Confirmed Rust architecture concern for that future reference slice: AdminState currently uses one tokio_postgres::Client for Users queries and key loading; a locked Users statement queues the freshG key SELECT behind it on the same connection. A separate bounded key-repository connection/pool will be needed to allow concurrent discovery. Rust also currently protects renewal before the Users query using the request snapshot, whereas .NET FinishResponse protects using the then-current ring. These remain explicit unverified gaps, not completed implementation. Source: CookieAuthenticationHandler.FinishResponseAsync and existing shared agedPost405 behavior. Do .NET reference first; no additional permissions/deletions/production interaction are needed for this isolated lock-only scenario.

In-flight renewal slice in progress (2026-12-03): shared .NET reference is being extended with a Users-lock barrier and independent G rotation/revocation. Independent Rust review confirms the required separation: preserve authentication/request time for sliding eligibility and renewed issued/expiry, but validate/select the protection key at response time. Newly created G activates after the pending E request, so using the initial clock for G eligibility would incorrectly return500. Do not reauthenticate the already accepted E ticket against the refreshed ring. A separate fixed key-repository PostgreSQL connection avoids queueing discovery behind the locked Users query. No implementation or parity is claimed yet. Framework source verified: https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.0/src/Security/Authentication/Cookies/src/CookieAuthenticationHandler.cs (RequestRefresh and FinishResponseAsync).

In-flight renewal reference verified: `admin-users-runtime-key-refresh-46200a5d990e48e7bd0aef8fc7b8a363` passes .NET137.3s with final strict timing and aged-G POST probe. Initial reference `admin-users-runtime-key-refresh-03065f66df5942f484d2ec0727e16d9c` passed137.3s before those strengthening assertions. The aged-G POST renews under G before releasing Users, making authentication/discovery observable despite its405 status. Original E renewal uses G but retains issued time no later than the observed block, and real.NET whole-ticket serialization matches except timestamps; fresh/aged E are rejected afterward. Final repository19rows; all prior records and application tables preserved. Rust now has an independent fixed key database connection and a prepared renewal carrying initial timestamps/serialized ticket, protected after endpoint completion with the latest cached ring and response-time key validation. Independent review found no material scoped defect; Rust33passed/6ignored and Clippy warnings-denied pass. Shared paired verification and static renewal regression remain pending; no parity claim yet.

Next-slice inventory review (read-only,2026-12-03): all32 currently credited migrated operations have shared HTTP evidence (18Passi+14OIDC); LogoutGET/POST have partial shared evidence without operation credit. This is operation-level coverage, not proof of every implementation branch. After the Admin in-flight slice verifies, prefer SmartHome GET /passiapi/api/smarthome/access and GET /passiapi/api/smarthome dashboard to broaden application coverage; retain outstanding Admin framework lifecycle gaps explicitly. Scope real JWT authorization and owner resolution, synthetic confirmed invitations/certificates/owner pin/homes/commands, projection/sorting/limits/validation/errors. Use real isolated local HTTPS and fixture-specific trust, not fake HTTPS/principals or global trust changes. Do not connect any real hub/agent or invoke power/device actions. Dashboard GET performs queued/sent-command expiry and offline connection_lost updates: assert exact synthetic row updates and no deletion rather than calling it read-only. Source areas: SmartHomeController, SmartHomeRegistration, SmartHomeAuthorization, SmartHomeService(GetDashboardAsync/ResolveOwnerAsync/Expire/Online/Fresh/Devices). Synthetic owner-pin bootstrap insertion can be a separate case. This is proposed next work, no SmartHome API parity claimed. Historical ledger paragraph31/101 is superseded by current32/101 checkpoint.

SmartHome reference slice started (2026-12-03): first target is access/dashboard over a real loopback TLS listener, production AddSmartHome JWT handler/policy and selected production controller/service with migrated isolated PostgreSQL. Metadata/JWKS are served by a controlled local TLS dependency using a synthetic RSA key; trust is pinned only in fixture-owned handlers, never system-wide. Initial preparation runs outside coverage. Shared cases must use identical assertions/fixture seed for .NET and Rust and target selection only for base address. Startup/setup measurements do not count as endpoint parity. Prior32operations retain evidence; SmartHome remains unimplemented/uncredited until both targets pass. No real device/hub/power/email operations are in this slice.

Verified SmartHome access/dashboard checkpoint (2026-12-03): 30 identical shared HTTP cases pass .NET then Rust in `smarthome-http-parity-c0b91577fed84d6b9785067a5dc7439f` (.NET16.0s/Rust2.9s, zero measured warnings). Initial reference24 passed in `smarthome-http-reference-3886d6f7e2ba403c8d8951f37732cae6`; six further reference cases cover case-sensitive raw claims, double-slash audiences and duplicate Authorization headers. Real loopback HTTPS, pinned synthetic metadata/JWKS and RS256 signatures exercise production .NET authentication/policy/controller/service. Two isolated PostgreSQL databases share an identical prepared binary baseline; target selection changes the HTTP base URL, with database port/container adjusted only for isolated fixture writes. No real device, notifications, deletion or system trust changes.

Covered: ten initial invalid/missing-token variants, eight owner-policy denials, forged owner-claim replacement, query-token rejection, required/control-character name validation, empty and populated dashboards, owned/foreign home isolation, exact nested response fields, device projection, ordering, queued/sent offline expiry and unchanged completed commands. Exact persisted command rows and nine-table snapshots are checked; repeated dashboard reads preserve settled state. Added raw-claim casing, audience and duplicate-header cases pass both targets. Rust uses a loopback-only TLS listener, dedicated pinned HTTPS client, real signature validation and advisory-lock PostgreSQL transactions. Valid home creation remains explicitly501; no create-operation parity is credited. Independent review corrections are verified; precise10s expiry boundary lacks a dedicated test.

Measured application coverage: **480/15,840 lines;86/1,298 branches**. Reconciled cumulative source-line union: **2,559/15,840**, increased193lines, recorded in this run's `source-line-union.json`; branches are not summed. Initial preparation is excluded; measured fixture execution is included. This establishes bounded access/dashboard evidence, raising the operation ledger from32to34of101; it does not establish full SmartHome or backend coverage. Rust33tests pass/6ignored; Clippy warnings-denied and formatting pass. Failed earlier paired attempts stopped before Rust HTTP tests because PowerShell preserved an empty Admin environment variable; the runner now removes absent configuration via NullString and restores original environment values. All owned containers and evidence are retained and stopped.

Remaining SmartHome gaps: live online/fresh/stale boundaries, online command_timeout and100-command limit, owner bootstrap/races, insecure transport/forwarding/rate limits, exact clock boundaries, metadata rollover/failures, additional JWT shapes/algorithms, model-binding/error variants, home creation/enrollment, hub/agent protocol and device commands. TLS handshakes are sequential with bounded timeout and intended only for the isolated contract host. Next coherent slice: extend the same shared dashboard suite with online freshness, command timeout and result-limit cases against .NET first. Full migration remains incomplete; continuation remains active.

Next dashboard reference design (not implemented): extend the existing stateful dashboard workflow after offline/replay, preserving its initial empty assertion. Capture T at microsecond precision and require both new requests before T+10s. Append distinct-name owned homes for fresh (token T+1h,lastSeen/snapshot T,connected T-1m), awaiting snapshot, old snapshot(T-2m), snapshot before connection, stale heartbeat, expired token, absent connection and absent token. On fresh home seed overdue queued/sent, future pending and terminal commands; only overdue pending become expired/unknown with command_timeout and response serverTime completion. Separate fresh limit home has101 uniquely timestamped commands; oldest omitted pending command must still expire in PostgreSQL while response includes newest100. Assert alphabetical homes, exact nested projections/immutable fields, unchanged non-command/foreign rows and repeat-read settled state. No sleeps or threshold-equality claims; exact20s/30s equality remains separate controlled-clock coverage. This is a design, not verified evidence.

Post-integration Admin regression: all64 shared cases pass both targets in admin-users-http-parity-bf1d74e182ad4bc2a3c8867296c5885c (.NET15.6s/Rust3.0s). Retained container stopped; no regression found in the covered existing Admin behavior.

SmartHome checkpoint graph refresh completed:147,965nodes,394,705edges,2,772communities; log .codex-remote-attachments/smarthome-access-graph.log. Existing extraction gaps:88SQLfiles missing parser,4partialparse files,412symbol-less files; community names use hub fallback, no paid semantic labeling. Final whitespace check passes. No active suite or graph run remains. Full migration is incomplete; continuation remains active.

Dashboard-state slice started (2026-12-03): extending the existing shared workflow with live freshness/null prerequisites, overdue versus future commands, and newest100 projection with an omitted oldest command still expired. .NET reference must pass before Rust verification; no new parity/coverage credit yet. Prior30-case pair and34bounded operations remain the verified baseline.

Dashboard-state checkpoint (2026-12-03): expanded30-case suite passes.NETreference smarthome-http-reference-d335287d356f411ea26af83656c6d2f1, then both targets in smarthome-http-parity-35a8e61253e44b0c8f86adfcafbec716 (.NET14.3s/Rust3.1s).13synthetic homevariants exercise online/fresh/stale, nullableheartbeat/tokenexpiry/snapshot/connectiontime, expiredtoken and missingconnection/token. Overdueonline queued/sent become expired/unknown with command_timeout; futurepending and terminal rows remain unchanged. Offlinefuturepending becomes connection_lost; foreignqueued/sent remain unchanged. Newest100 projection excludes oldestof101 but PostgreSQL proves the omittedoldest still expires. Exactallcolumn comparisons permit only fiveexpectedcommandupdates; noncommandtables unchanged; repeatedreads preservecompletiontimestamps andstate. Bothrequests finishwithinT+10s, safely awayfrom20s/30s thresholds; exactequality untested. Initialreference failed syntheticuniqueTokenHashconstraint; variant-specific hashes fixedseed. NoRustimplementationchange needed.

Measured488/15,840lines;104/1,298branches. Reconciledcumulativeunion2,567/15,840 (+8lines), branchesnotsummed, initialpreparationexcluded; measuredfixtureexecutionincluded. Operationcreditremains34/101. Containersstopped/retained; no realdeviceornotification activity. Nextactive slice is a separate freshbaseline shared homecreation workflow so the dashboard's13homefixture cannotmaskthetenhomelimit. No homecreation parity claimed yet.

Home-creation slice started (2026-12-03): a separate SmartHomeCreateHttp category uses the same real HTTPS host and a fresh isolated database baseline. It will establish name validation and UTF-16 length, trimming, enrollment secret shape/hash/expiry, exact stored fields, owner-scoped ten-home capacity and concurrent final-slot behavior. The existing thirty-case SmartHomeHttp category remains separate because its dashboard fixtures deliberately exceed the creation limit. Runners now accept a validated Suite parameter and record the selected category in coverage evidence. Reference verification is pending; no new operation credit or implementation is claimed.

Verified SmartHome creation and dashboard checkpoint (2026-12-03): creation workflow passes .NET then Rust in `smarthome-http-parity-10c6877cac5a43d29ecee408f634ea24` (.NET15.5s/Rust4.6s, zero measured warnings), after final reference `smarthome-http-reference-908f3a3a454a48aaa67a5c83d917f507`. The separate `SmartHomeCreateHttp` category uses fresh cloned baselines; the existing thirty-case `SmartHomeHttp` category remains separate. This supersedes earlier notes that valid creation returns501. POST `/passiapi/api/smarthome/homes` now has bounded shared evidence, increasing operation credit to **35/101**. Full backend completion is not claimed.

Creation checks missing/invalid authentication and foreign-owner denial without writes, required/oversized/control-character names, trimming, an80-UTF16-unit emoji name, and three exact/mixed-case duplicate-name permutations. Only the final name value is used, including repeated identical keys separated by another casing. Rust uses a streaming object visitor rather than a deduplicated JSON map. Ten successful responses each contain a unique nonempty GUID and unique43-character base64url secret decoding to32bytes. Exact persisted rows contain the uppercase SHA256 hash, ten-minute expiry within request-time bounds, generation1 and untouched nullable/default fields; plaintext secrets are absent. Foreign homes do not consume owner capacity. Both final-slot requests are prepared before sending, held behind a fixture-owned PostgreSQL advisory lock, observed pending together with a real host database waiter, then released in finally: exactly one200 and one409/home_limit, exactly ten owned homes, no changes to prior rows or other tables. Further capped requests preserve state. Dashboard projects the created homes without secrets and uses database name collation.

Rust generates secrets with OsRng and holds the shared advisory transaction across owner recheck, owner-only capacity check and insert; response follows commit. Independent review found no material defect in the characterized creation behavior. Initial reference exposed a test assumption about emoji ordering; PostgreSQL en_US.utf8 sorts it before Latin names. The corrected test separately checks database ordering and exact DTOs by ID. Reviewer also strengthened actual request overlap and found the duplicate-field binding defect, now covered and fixed. Rust33tests pass/6ignored; warnings-denied Clippy passes. No .NET production change was needed.

Creation measurement: **482/15,840 lines;73/1,298 branches**. Expanded dashboard measurement: **488/15,840 lines;104/1,298 branches**, pair `smarthome-http-parity-35a8e61253e44b0c8f86adfcafbec716`. Cumulative source-line union is **2,586/15,840**, up27 from the prior2,559 checkpoint; its manifest reproduces the2,567 dashboard baseline before adding creation. Branches are not summed; setup is excluded and measured fixture execution is included. All isolated containers and evidence are retained; no real devices, notifications, deployment or deletions.

Remaining gaps include malformed/type/content-type JSON error bodies, additional validation combinations, exact clock boundaries, owner bootstrap/races, multiple-host capacity stress, metadata rollover/failures, insecure transport/forwarding/rate-limit behavior, enrollment consumption/expiry/replay, re-enrollment/revocation, hub/agent protocol and device commands. Creating a home only generates synthetic enrollment material; no agent is contacted. Next coherent slice: shared reference coverage for anonymous synthetic enrollment, token/hash persistence, expiry, replay and concurrent consumption. Continuation stays active.

Post-creation regression passes all30 shared SmartHomeHttp cases on both targets in smarthome-http-parity-f6d677fdf66740dba3d49d4c344732ab (.NET15.9s/Rust4.0s). Category separation preserved all prior cases. Final Rust33passed/6ignored, Clippy warnings-denied, formatting and git diff --check pass. Containers stopped/retained.

Next enrollment reference design (not implemented): separate SmartHomeEnrollHttp category on a fresh baseline; select HomeEnrollmentController alongside owner controller, retain real TLS and production middleware/rate limiter. Create three homes through authenticated HTTP, seed expired and foreign-owner enrollment records synthetically. Anonymous sequence: required-secret400, short-secret400, unknown-home401/invalid_enrollment, wrong-secret401, expired401, valid foreign-owner403/forbidden, successful enrollment200, replay401, then two demonstrably overlapping enrollments for another home yielding one200/one401. These ten requests consume the per-IP ten-per-minute permits; an eleventh otherwise-valid request must429 without writes. Do not mix extra enrollment calls into the sequence. Successful response token must be unique43-character base64url/32bytes with request-bound90-day expiry, exact uppercaseSHA256 persistence and no plaintext. Only enrollment hash/expiry nulling and token hash/expiry population may change; preserve all other rows/columns. Reuse prepared-request/advisory-lock barrier for concurrency. No hub or real device; clearing fixture-owned credential columns updates rows, it deletes no resources. Null/exact expiry, malformed routes/body limits and rate-window reset remain later gaps. Verify actual reference response headers/status and rate-policy registration before implementation; this is a design, not coverage evidence.

Creation/dashboard checkpoint closure: AST knowledge graph refresh completed successfully with147,977nodes,394,748edges,2,726communities; log .codex-remote-attachments/smarthome-create-graph.log. Existing limitations remain88SQLfiles missing parser,4partialparse files and412symbol-less files; community names use hub fallback, no paid semantic labeling. Final whitespace check passes. No active HTTP runner or graph process remains. All owned test containers are stopped/retained. Full migration remains incomplete; continuation stays active.

Enrollment slice started (2026-12-03): extending the shared fixture with a fresh-baseline SmartHomeEnrollHttp category and real HomeEnrollmentController/rate limiter. Reference tests precede Rust implementation. Scope includes anonymous secret consumption, expiry/replay, a controlled concurrency barrier, exact token persistence and the eleventh-request rate rejection. No agent connection or real device is involved; only synthetic credential columns may be updated. Prior verified operation count35/101 and source-line union2,586/15,840 remain unchanged pending verification.
Verified anonymous enrollment checkpoint (2026-12-03): SmartHomeEnrollHttp passes against .NET reference `smarthome-http-reference-1266495299884a3f954ef8e779a37fb7` (14.1s), then identical cases/assertions against both implementations in `smarthome-http-parity-e74afcc1c414415088a5eb892421edb5` (.NET14.3s/Rust2.7s). Fresh cloned PostgreSQL baselines and real local HTTPS are used. POST `/passiapi/api/smarthome/agent/homes/{homeId}/enroll` earns bounded operation credit, bringing the ledger to **36/101**. Full migration remains incomplete.

The shared workflow covers required/short-secret validation, unknown home, wrong secret, expired invitation, foreign-owner denial, successful consumption, replay, and two demonstrably overlapping enrollments yielding exactly one200/one401. Real owner-created invitations issue unique32-byte base64url tokens with90-day expiry within request bounds. Complete persisted-row comparisons permit only the two enrollment fields to become null and the two token fields to hold the uppercaseSHA256 hash/expiry; all other fields/tables and failed invitations remain unchanged. Ten anonymous requests, including validation failures, consume the production limiter permits; an otherwise-valid eleventh receives empty429 with correlation but no cache/content-type/Retry-After headers, without writes. The workflow completes within50seconds to avoid window rollover.

Rust uses the same advisory transaction for expiry/hash/owner checks and credential consumption, constant-time hash comparison, OsRng token generation and commit before success. Anonymous routing precedes owner authentication. Rate limiting uses actual TLS/plain peer addresses before the HTTPS boundary and validation; plain listeners now supply SocketAddr connection info. Independent fixture/implementation review found no material defect in covered behavior. No .NET production change was required.

Measured application coverage: **468/15,840 lines;77/1,298 branches**. Reconciled cumulative source-line union: **2,610/15,840**, +24 from2,586; manifest in the paired run reproduces prior checkpoints. Branches are not summed; setup is excluded and measured fixture execution is included. All owned containers are stopped/retained. Remaining gaps include null/exact expiry, malformed/type/content-type bodies and4096-byte boundaries, duplicate enrollment fields, unsupported methods/routes, rate-window reset and per-IP variation, owner changes, and actual agent authentication. Limiter entries lack eviction in this isolated host; production hosting is not verified. Next slice is shared owner re-enrollment/revocation with exact credential invalidation and pending-command side effects; no parity is yet claimed for those operations.


Post-enrollment regression: all30 SmartHomeHttp cases pass both targets in smarthome-http-parity-cf3e829884f347e280cae492f91b8dc7 (.NET14.9s/Rust3.1s). Rust33tests pass/6ignored and Clippy warnings-denied passes. Containers stopped/retained. Owner lifecycle reference category is being implemented; no new lifecycle parity credit yet.
Owner lifecycle reference established (2026-12-03): SmartHomeOwnerLifecycleHttp passes in smarthome-http-reference-1c26b4f607694cd6ba8da910a9c94554 (14.7s), after adding final revocation of a nonnull issued token/expiry and synthetic connection. Earlier reference1e2258e0ac164eecbb3261acde2e0b56 passed but only revoked an invitation after re-enrollment cleared token fields. Independent review confirmed the additional transition was necessary. Rust lifecycle implementation is pending; no additional parity credit yet.
Verified owner lifecycle checkpoint (2026-12-03): the identical SmartHomeOwnerLifecycleHttp workflow passes .NET then Rust in `smarthome-http-parity-62fff1d730a44e25950fd3baa791c7e8` (.NET15.0s/Rust3.3s), after final reference `smarthome-http-reference-12bb98898b634d048c466bd91f891406` (15.1s). POST `/passiapi/api/smarthome/homes/{homeId}/enrollment` and `/revoke` earn bounded operation credits: **38/101**. This follows the verified anonymous enrollment slice below; full backend migration remains incomplete.

Shared tests cover both routes' missing/malformed authentication, nonowner denial, unknown/foreign home404 and unchanged persisted state. Re-enrollment rotates secrets, invalidates issued token/hash/expiry and connection, increments generation, and terminates all queued/sent commands regardless of past/future expiry as expired/unknown with connection_lost and request-bound completion timestamps. Terminal/foreign commands, device snapshots, connection history and all other columns/tables remain unchanged. Repeated re-enrollment invalidates the first replacement secret; only the newest enrolls. Revocation clears pending invitations and separately clears an actual issued token/expiry plus synthetic connection; repeating revocation increments generation while preserving settled command timestamps. Two prepared requests held behind the real advisory lock both re-enroll successfully, increment generation twice, and issue distinct secrets; the database hash identifies the surviving secret, independent of response order. Losing secret fails and surviving secret enrolls. Six anonymous calls remain below the limiter budget.

Independent review found the initial revoke test only exercised already-null token fields; the final suite adds live synthetic credentials before revocation. Review also found PostgreSQL bigint increment differs from unchecked .NET at Int64.MaxValue. A new shared reference case proved wrap to Int64.MinValue, and Rust now uses an explicit CASE for that boundary. The final paired workflow verifies the fix. All owner checks and state mutations use one advisory transaction, with fresh clock samples after locking and commit before success. No .NET production change was needed.

Measured application coverage: **511/15,840 lines;89/1,298 branches**. Reconciled cumulative source-line union is **2,644/15,840** (+34 from enrollment's2,610, +58 from this continuation's2,586 baseline), reproduced in the final pair's source-line-union.json. Branches are not summed; setup is excluded and measured fixture execution is included. Rust33tests pass/6ignored and Clippy warnings-denied passes. All isolated containers and evidence are retained. No real device, notifications, deployment or deletions.

Remaining lifecycle gaps include malformed routes/methods, concurrent owner-pin/user changes, revoke-versus-enroll races, multi-process stress, commit-failure recovery and actual rejected use of old agent tokens (storage invalidation is verified). Broader gaps remain in rate-window reset/per-IP behavior, exact expiry/freshness boundaries, production hosting and hub/agent protocol. Next coherent slice: shared reference tests for synthetic power-command queueing, idempotency/conflicts and transaction rollback before Rust implementation. No actual agent or device will be connected. Continuation stays active.

Final post-lifecycle regression: all30 SmartHomeHttp cases pass both implementations in smarthome-http-parity-317d8ebcb8cd4dedaae3980a4196f6bd (.NET15.2s/Rust3.2s). Final Rust33passed/6ignored and Clippy warnings-denied pass; formatting and whitespace checks pass. Both owned PostgreSQL containers stopped/retained.

Next power-command reference design (not implemented): separate SmartHomePowerHttp category on a fresh isolated baseline. Use real owner routes plus synthetic owned/foreign homes and device snapshots; connect no agent. Cover missing/invalid/nonowner authorization, unknown/foreign home, missing On JsonRequired, empty command GUID and invalid device identifiers. Establish expired/offline/stale/null home prerequisites, unsupported/missing capability/device and offline/null-power/stale device responses. For each domain rejection, seed a pending command that Expire would otherwise change and prove the failed transaction rolls it back. Refresh synthetic timestamps immediately before each freshness-sensitive phase and bound requests away from20s/30s thresholds; never assert exact clock boundaries without controlled clocks.

For success, seed a fresh home/device with both power.read and power.set and a synthetic connection; assert exact queued DTO and complete stored row, request-bound CreatedAt and ExpiresAt=CreatedAt+30s, connection capture and no other writes except characterized expired pending commands. Reuse the same command GUID/body and assert exact idempotent response/state; change on/device/home and assert409 command_id_conflict without writes, including a foreign-owned existing command ID. With active queued/sent same-device commands, new IDs must409 command_in_progress; terminal/expired commands do not block. Demonstrate overlap behind advisory lock: same-ID requests both return the same command, different-ID same-device requests produce one queued success and one409. Existing-command replay invokes Expire before returning, so explicitly verify offline/overdue replay settles the stored command while fresh replay preserves timestamps. Check all command/home columns and unrelated tables after every phase. This design creates only synthetic queued records; no physical operation or notification is sent. Reference must pass before implementation; current38/101 credit and2,644-line union remain unchanged.
Enrollment/lifecycle checkpoint graph refresh completed successfully:147,992nodes,394,809edges,2,670communities; log .codex-remote-attachments/smarthome-enroll-lifecycle-graph.log. Existing limitations remain88SQLfiles missing parser,4partialparse files and412symbol-less files; local hub fallback names, no paid semantic labeling. No active HTTP runner or graph process remains for this checkpoint. All owned test containers are stopped/retained. Full migration remains incomplete; continuation remains active.
Power-command slice started (2026-12-03): building shared SmartHomePowerHttp reference workflow on a fresh isolated baseline. Synthetic queue records only; no agent/device connection. Prior38/101 operation credit and2,644-line union remain the verified baseline; new functionality awaits reference and parity.
Power reference established (2026-12-03): SmartHomePowerHttp passes.NETreference427c0f219c8b4342929a076f4462214c (15.3s). Initial seed attempt2d2dfef6e82c47db93defce635fa6fb1 violated unique TokenHash; per-home hashes corrected it. Nextattempta0aac3177dab49468a53ef04368d9680 captured exact missing-on problem response (only errors.$, without request/path/position additions); assertions now match measured behavior. Added successful on=false queueing. Rust implementation pending; no new parity credit yet. Failed-run containers stopped and retained.

Verified power-command checkpoint (2026-12-03): SmartHomePowerHttp passes the final .NET reference smarthome-http-reference-f7624ed84ee347c5820d017b78146320 (15.2s), then identical cases/assertions against both backends in smarthome-http-parity-84631aa9f1c94f3caaead4d97e57df72 (.NET15.5s/Rust4.1s). POST /passiapi/api/smarthome/homes/{homeId}/devices/{deviceId}/power earns bounded operation credit: **39/101**. Earlier initial pair e290e30745eb4420a0572a012ad7a05b also passed (.NET15.3s/Rust4.0s). Full backend migration remains incomplete.

Shared workflow verifies missing/malformed/nonowner auth, unknown/foreign homes, empty command GUID, invalid device identifiers, exact required-on problem body, offline/stale/null home prerequisites, missing device/read/set capabilities, offline/null-power/stale devices and active queued/sent conflicts. Every failed domain request proves transaction rollback with overdue pending sentinels and complete persisted-state comparisons. Successful on=true and on=false requests return exact queued DTOs, retain the case-sensitive once-decoded device ID, capture connection ID, and persist request-bound creation plus exactly30s expiry. Only characterized pending-expiry rows may change; terminal, foreign and unrelated rows remain unchanged.

Replay preserves existing stored fields, bypasses freshness checks, and returns newly settled status/completion when offline or overdue. Conflicting IDs across on/device/owned-home/foreign-home return409 before expiry writes. Two prebuilt requests overlap behind the real PostgreSQL advisory lock: same-ID requests both200 with one row; different-ID same-device requests produce one200 and one409. All response/storage timestamps account only for PostgreSQL submicrosecond truncation. No agent or real device is connected; queued records are synthetic only.

Independent review found two untested differences. Expanded reference proved that an omitted persisted Capabilities property defaults to an empty list (400unsupported), and .NET's identifier regex accepts one final newline (then400unsupported for missing device); two final newlines remain400invalid_command. Rust now matches both, and the final paired suite verifies unchanged database state. Other malformed JSON/schema/body-binding cases remain gaps. No .NET production change was needed.

Measured application coverage is **497/15,840 lines;129/1,298 branches**. Reproduced cumulative source-line union is **2,679/15,840** (+35), recorded in the final pair's source-line-union.json. Branches are not summed; setup is excluded and measured fixture execution is included. This is bounded endpoint evidence, not full behavior coverage. Remaining power gaps: broader malformed/type/content-type/duplicate-field bodies, encoded routes, exact20s/30s boundaries, malformed/duplicate/null snapshot records, multi-host stress, owner changes, commit failure and actual agent delivery/acknowledgement.

Next coherent slice is a shared synthetic WSS SignalR agent lifecycle at /passiapi/api/smarthome/agent/hub: exact authentication failures, connection persistence/replacement, Exchange heartbeat/snapshot and disconnect rollback/side effects, followed by queued-command claim/result/readback. This is a separate transport inventory, not an extra credit against101 controller operations. Use a real local TLS connection and the same client/assertions on both implementations; no physical agent. Existing transport-test examples use destructive cleanup and must not be run or copied wholesale. Rust currently lacks this protocol; no hub parity is claimed. Continuation remains active.
Final power regression: all30 SmartHomeHttp cases pass both implementations in smarthome-http-parity-8a5cc0ee477c480eb9a7ea2fc6b4b7a7 (.NET14.9s/Rust3.1s). Final Rust33passed/6ignored and Clippy all-targets warnings-denied pass. All owned suite containers stopped and retained. No real device, external notifications, deletion or deployment.
Power checkpoint graph refresh completed successfully:148,001nodes,394,842edges,2,703communities; log .codex-remote-attachments/smarthome-power-graph.log. Existing extraction limitations remain88SQLfiles missing parser,4partialparse files and412symbol-less files; local hub fallback names, no paid semantic labeling. Formatting and whitespace checks pass. No active HTTP runner or graph process remains for this checkpoint. Full migration remains incomplete; continuation remains active.
Agent transport gate started (2026-12-03): first shared SmartHomeAgentHttp slice maps the actual production HomeAgentHub with WebSockets-only transport in the isolated HTTPS reference host. Scope is HTTP negotiation, header-token authentication and direct non-upgrade requests with unchanged PostgreSQL state. Actual WebSocket connection/Exchange/disconnect remains the following slice. No physical agent or device. Existing39/101 and2,679-line union remain verified baseline; new gate awaits reference and parity.
Agent HTTP reference established: smarthome-http-reference-8f395eec859743519529f639a5a4d25a passes14.1s. Initialreference eb7c9e344eb048089f40f5db7c76d247 captured actual parsed Cache-Control ordering no-store,no-cache for non-upgradeGET; assertion corrected. Authmatrix, negotiationversions, pendingtokenlookup and unchangednine-table snapshots pass. Rustimplementation underway; no new parity/transport credit yet. Containers stopped/retained.

Verified agent HTTP gate (2026-12-03): SmartHomeAgentHttp passes .NET reference smarthome-http-reference-8f395eec859743519529f639a5a4d25a (14.1s) and the identical workflow against both targets in smarthome-http-parity-922e3bfe581743cb8de48ad444672e9f (.NET14.1s/Rust2.6s). The reference host maps the actual production HomeAgentHub with WebSockets-only transport and production size limits. This is a separate transport gate; controller operation credit remains **39/101**. Actual WSS upgrade, handshake, Exchange and disconnect remain unimplemented/unverified.

Shared tests exercise POST hub/negotiate and direct GET authentication: missing/malformed/42-44character/oversized tokens, wrong hash, exact Bearer casing, invalid characters, expired/null-expiry tokens, foreign owner, duplicate Authorization and rejected owner JWT. A valid43-character token includes both '-' and '_'. Query access_token is rejected before authorization. Responses assert exact status/body/content/cache headers, correlation, no cookies/location/challenge and no token echoes. No owner metadata/JWKS requests occur.

Successful default/v0/v1/repeated/above1 negotiations verify the exact schema, only WebSockets Text/Binary transports, distinct cryptographically generated16-byte base64url identifiers and versioned token behavior. Invalid and negative versions return characterized JSON errors. Direct GET distinguishes absent ID400, unknown/public ID404 and allocated token404 unsupported LongPolling; cache headers include no-store,no-cache, pragma and epoch expiry. Every request compares all nine application tables, including pre-existing synthetic connections and expired queued/sent sentinels, proving negotiation does not connect, expire or otherwise mutate persisted state. Initial reference eb7c9e344eb048089f40f5db7c76d247 established actual parsed cache-header ordering; final assertions use it.

Rust validates opaque credentials under the same advisory PostgreSQL transaction, with current expiry checked after locking, and maintains a real pending-token registry. Independent review found no material covered-behavior defect. Explicit implementation limits: lazy15s pending expiry differs from framework one-second scanning, a4096-entry cap returns503, and direct non-GET transport/WSS upgrade returns501. These limits prevent a full SignalR compatibility claim. Additional gaps: owner-pin/user changes, expiry while waiting for lock, extra whitespace/duplicate/overflow query parsing, timer boundaries, capacity, identity linkage and negotiated-token reuse across transport lifecycle. No .NET production change was needed.

Measured application coverage is **397/15,840 lines;53/1,298 branches**. Reproduced cumulative source-line union is **2,712/15,840** (+33), recorded in the final pair's source-line-union.json. Initial setup is excluded; measured fixture execution is included. Framework SignalR internals are excluded. Branches are not summed. Final Rust33passed/6ignored and Clippy all-targets warnings-denied pass. Containers and evidence are retained; no real device, external notifications, deletion or deployment.

Next slice: use the same local pinned TLS client against both implementations for real negotiated WebSocket upgrade and SignalR JSON handshake, then connect/replacement/disconnect persisted effects. Reuse the production client package version10.0.13 already present in PassiWebApiTests if needed; do not copy its destructive cleanup. Seed only isolated synthetic homes/commands. Assert opaque connection IDs, request-bound timestamps, precise pending settlement, old disconnect preserving replacement, and all unrelated columns unchanged. Follow with reference-first Exchange snapshot validation, command claim/result/readback and replay. No transport completion claim yet; continuation stays active.

Framework implementation reference: https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.0/src/SignalR/common/Http.Connections/src/Internal/HttpConnectionDispatcher.cs and HttpConnectionManager.cs; actual installed.NET10.0.13 shared tests remain authoritative for observed behavior.
Final agent-gate regression: all30 SmartHomeHttp cases pass both implementations in smarthome-http-parity-ab360b3803c74c42994771588cee7dfe (.NET19.0s/Rust3.2s). Formatting and git diff --check pass. All owned suite containers stopped and retained. Final graph refresh is running; no HTTP runner remains active.
Next WSS implementation notes (not implemented): axum0.8.9 WebSocketUpgrade requires ws feature (https://docs.rs/axum/0.8.9/axum/extract/ws/struct.WebSocketUpgrade.html); current axum::serve TLS listener already supports HTTP upgrade plumbing. Agent authentication must return immutable HomeId/OwnerId/TokenHash/Generation identity for Connect/Exchange validation, not only current bool. Reference should establish when successful SignalR handshake triggers persisted Connect, and prove malformed handshake leaves existing home/commands unchanged. Negotiate itself does not bind persisted home connection. Revalidate identity under advisory lock before Connect; retain stale connection identity so old disconnect cannot mutate successor. Verify these observations against the reference before implementation.
Agent HTTP checkpoint graph refresh completed successfully:148,008nodes,394,866edges,2,767communities; log .codex-remote-attachments/smarthome-agent-http-graph.log. Existing extraction limitations remain88SQLfiles missing parser,4partialparse files and412symbol-less files; local hub fallback names, no paid semantic labeling. No active HTTP runner or graph process remains for this checkpoint. Full migration remains incomplete; continuation remains active.
WSS lifecycle slice started: shared SmartHomeAgentWebSocket reference will use real pinned local TLS and SignalR JSON handshake, assert connection/replacement/disconnect and command settlement with complete persisted-state comparisons. Invalid protocol handshake must leave state unchanged. No Exchange or physical-device action in this bounded slice. Existing2,712-line union and39/101 controller credit unchanged until paired verification.
WSS lifecycle reference established: smarthome-http-reference-175cf59562ba4bee880c90a666e96e74 passes (13.9s). Initial unknown-upgrade failures came from an unawaited NUnit5 Assert.ThrowsAsync; await now ensures the HTTP response exists before status assertions. Full lifecycle, unsupported handshake, replacement and observed obsolete disconnect pass against actual .NET hub. Rust implementation underway; no new parity credit. Failed and passing containers retained.
Independent WSS fixture review found no material false positive: persisted connection polling and old-disconnect advisory-lock observation/barrier establish callback completion. Reference measured453/15,840 lines and77/1,298 branches; no cumulative parity union update yet. Explicit gaps remain fragmented/coalesced records, timer/automatic-close behavior, credential-change races and direct WSS without negotiation.
WSS checkpoint graph refresh completed successfully; log .codex-remote-attachments/smarthome-ws-lifecycle-graph.log. Existing extraction gaps:88 SQL files missing parser,4 partial parses,412 symbol-less files; local hub fallback names, no paid labeling. No active runner remains for the verified lifecycle checkpoint.
Exchange snapshot reference established: SmartHomeAgentExchange passes smarthome-http-reference-9e150b6ce7a640728b7aaa91f0d0499f (14.8s). Initial5be213b194594aeebbd264beb56e9a79 failed because PostgreSQL jsonb normalizes persisted DevicesJson formatting; comparator now compares full parsed JSON values, all other columns exact, with column diagnostics. Shared suite verifies framed completion errors, snapshot/device/result validation, 32-device/64-result boundaries, rollback after expiry/home writes, stale heartbeat settlement and replay. Rust implementation underway; verified parity union remains2,757/15,840 and39/101.
Next command delivery test design (not yet implemented): establish valid snapshot on a synthetic WSS connection; queue through real owner HTTP. Send two back-to-back Exchange invocation IDs, proving each queued command occurs once across responses, stored SentAt matches response ServerTime, and later Exchange does not redeliver sent commands. Verify matching readback confirms/null error; opposite readback fails/device_rejected; absent or inconsistent observation becomes unknown/unconfirmed_result; explicit failed/unknown/custom errors preserve defaults. Retry terminal results with conflicting syntactically valid outcomes and prove terminal rows unchanged. Submit a valid acknowledgement before an unknown/foreign or wrong-connection result and assert whole-batch rollback, including heartbeat/snapshot and first result. Duplicate-result validation must reject before any updates.
For delivery suppression, use newly owner-queued commands then missing/offline/stale/null-power/missing-capability snapshots and verify device_unavailable expiry without delivery. Controlled fixture-only connection mismatch is needed because actual replacement already settles pending. Result lookup precedes connection mismatch; even terminal wrong-connection results reject. Results against queued rows are ignored before normal claim, which needs explicit coverage. Add separate readback predicates (missing Power/ObservedAt, earlier than SentAt, future observation, missing/offline device, stale device observation, mismatching device.Power) rather than assuming one unknown outcome covers every branch. Keep exact clock boundaries and broad multi-host stress explicit gaps. All queues and sockets are synthetic; no physical operation or deletion.
Exchange checkpoint graph refresh completed successfully; log .codex-remote-attachments/smarthome-exchange-graph.log. Existing limitations remain88 SQL files missing parser,4 partial parses and412 symbol-less files; local hub fallback names, no paid labeling. All verification runners completed and owned containers stopped/retained. Full migration remains incomplete; continuation remains active.
Command delivery slice started: shared SmartHomeAgentCommands reference under construction using owner HTTP and synthetic WSS only. Existing2,823-line union and39/101 controller credit unchanged. No overlapping runner detected; no real device or deletion.
Initial command delivery reference795fea5f19e2406ab510218d3d0fe9b8 passes16.4s; identical pair8c4068be0cc34753ae7ba8da6a016b5d passes.NET16.3s/Rust5.0s. No Rust change required for these cases. Independent review found no material false positive. Expanding with on=false and missing-SentAt readback before final coverage reconciliation; cross-socket/queue races remain gaps.
Expanded command reference608969e8846d44fdbc591397cc78c4ed andpairf8f53eae2e334f8a8af10a571b647a30 pass.NET16.6s/Rust5.0s, including on=false confirmation and missing-SentAt unknown outcome/terminal retry. Next bounded addition is multi-device ordered claim and one response timestamp; no Rust edits or live device operations.
Command checkpoint graph refresh completed successfully; log .codex-remote-attachments/smarthome-command-graph.log. Existing88SQL missing-parser,4partialparse and412symbol-less limitations remain; local fallback labels, no paid labeling. All owned HTTP runners completed and containers retained/stopped.

Token checkpoint validation: Rust35passed/6ignored, cargo fmt and Clippy all-targets warnings-denied pass. Test module moved to EOF after lint flagged items-after-test-module; no behavior change. Final graph refresh pending.

Next bounded slice: public WebApp GET /api/news and GET /news/rss.xml, reference-first. Use a fresh isolated PostgreSQL database initialized from the current EF model with EnsureCreated; do not run the historical destructive migration chain. This does not verify migration compatibility. Match legacy MVC routing and global antiforgery; register only selected controllers and real NewsService, NewsAdmins, NewsReactionRateLimiter, AppSetting and antiforgery/correlation dependencies. Exclude full Startup/OAuth/MCP/SPA. Seed >50 synthetic posts/reactions, snapshot every application row, and prove pagination/binding, drafts versus future publication, descending order, reaction counts/cookie selection, no cookies on reads, exact RSS newest20/escaping/date/base URL behavior and concurrent nonmutating reads. Separate expanded WebApp-inclusive coverage denominator from existing five-assembly trend. Defer article renderer and writes. Existing token outbound alias gaps remain queued.



Admin-read26 regression also passes both targets in news-admin-read-parity-67a25b89679c4a71a16e4bd68c47013e after the captured-identity refactor. Final source and checkpoint documents are frozen for graph refresh.


Update regression verification: create workflow69306676c3004781bbee8c1f6a26f54e passes both (.NET21.5s/Rust4.8s), preview73 b1b4e600bbbd4beb91cbda32b244ba90 passes both (.NET19.9s/Rust2.9s), and admin-read26 33ae4ee014544537a6a220e53aa269ea passes both. All owned HTTP runners are complete; containers and data are stopped/retained. Source and checkpoint documentation are frozen for graph refresh.

Publication regression verification: admin-read26 passes both targets in news-admin-read-parity-1579a3fc0b244c128e1114789f3ac104. All owned HTTP runners are complete; source and checkpoint documentation are frozen for graph refresh.







## Staging environment (2026-12-07)

Deployed a disposable full stack in GCP project `passi-165ca`
(`e2-standard-2`, `us-central1-a`, `https://136.116.90.181.sslip.io`) from
`deploy/staging/`. The bundle contains Caddy, PostgreSQL 15.5, Redis 7.2.3,
the .NET reference services, and `jetcar/passi-rust:staging`.

Caddy routes `.NET` for `/passiapi/api/SignUp/*`, `/passiapi/api/Auth/Start*`,
the OpenIDC Vue login page/assets, and Mail UI/auth. Rust owns the OIDC
metadata/JWKS/login/check/token/userinfo/logout endpoints and the PassiAPI
check/authorize/session/status routes.

Synthetic full canary passed on the deployed host:
- .NET signup -> code -> confirm (generated RSA device certificate);
- .NET `Auth/Start` -> Rust `Auth/Authorize` -> Rust `Auth/check`;
- Rust `/openidc/api/check` issued an authorization code;
- Rust token exchange returned access/id/refresh tokens;
- userinfo returned the email/thumbprint/session;
- refresh rotation returned a new access token.

Also verified: WebApp `/` 200, OpenIDC Vue page/assets 200, JWKS 200,
`/metrics` 200, `/health` 200, SMTP 25 banner, 465 implicit TLS (self-signed),
587 STARTTLS. Reusable canary: `scripts/test-rust-staging-e2e.ps1`.

Remaining manual gate: a physical device/Firebase push, the real app redirect
URI/certificate storage, and signup email delivery. Staging has
`DoNotSendMail=true`, so `SignUp/Code` returns the code. The OpenIDC login page
and PassiAPI signup/start are still .NET; Mail UI/auth is still Node/.NET.

Security/cost: the staging VM is public and contains a staging copy of the GCP
service-account key and identity PFX; external SendGrid/SMTP credentials were
sanitized. Stop/delete the VM after use. The external IP is ephemeral, so the
`sslip.io` hostname changes after stop/start.

Cleanup (2026-12-07): the `passi-staging` VM and its boot disk were deleted
from `passi-165ca`; no staging instance, disk, address, or snapshot remains.
The generated deployment bundle under `E:\repo\passi-staging`, temporary build
context/image tar/smoke scripts, and the local `jetcar/passi-rust:staging` image
were removed. The repository keeps only the reusable deploy/runbook sources.

Multi-device command delivery checkpoint (2026-12-07): the existing SmartHomeAgentCommands workflow now also proves three-device ordered claim and one response timestamp. Paired suite `smarthome-http-parity-c30c0027b36249edaf1cb98d2d791c05` passes 1/1 on both targets (.NET 13.6s, Rust 5.2s; prepare 3.6s). The test deliberately separates insert order from CreatedAt order, requires delivery in `CreatedAt` order, one `serverTime` for the batch, every `SentAt` equal to that timestamp at PostgreSQL microsecond precision, then settles all three commands from batch acknowledgements with no unrelated row changes. No Rust source change was needed; existing Exchange implementation matched. No physical device, external notification or deployment occurred.

PassiAPI Auth/Start and signup production transports (2026-12-07): added Rust Firebase Cloud Messaging for `Auth/Start` and SendGrid delivery for `SignUp/signup`.

- `firebase_push.rs` builds a Google service-account OAuth JWT, caches the access token, and sends the legacy data-only push (`title`/`body`, Android high priority) through FCM HTTP v1. The three-second fire-and-forget behavior matches `FirebaseService`; a send failure re-reads the still-live Redis session and sets status `Error` with a 256-character message.
- `signup_email.rs` sends the existing SendGrid dynamic template (`code`) after the PostgreSQL transaction commits.
- `SessionHttpState` now has optional production Firebase, SendGrid and API-base capabilities. Contract recorder still wins in contract mode, `PASSI_DO_NOT_SEND_MAIL=true` enables signup without mail, and the route remains absent when no delivery capability is configured.
- `PASSI_FIREBASE_CREDENTIALS_PATH` + `PASSI_API_BASE_URL` are paired and must use HTTPS in production; `PASSI_SENDGRID_API_KEY` + `PASSI_SENDGRID_TEMPLATE_ID` + `PASSI_EMAIL_FROM` are required for real signup mail. Contract variables remain forbidden in production.

Verification: `cargo fmt --check`, 72 lib tests + 1 bin test, strict Clippy and `cargo build` pass. New unit tests exercise OAuth-token caching, exact FCM data-only payload, failure redaction, SendGrid bearer/template payload and production URL rejection via local fake servers. Full `test-rust-backend.ps1` passes (109/109 shared API; 176 OIDC; etc.) and `-SessionInterop` passes (844/844 shared API). Existing contract `Auth/Start`/signup evidence is unchanged.

Not verified: real Firebase project/device token and real SendGrid account; the staging VM was deleted before this change, so no post-change staging canary ran. The .NET PassiAPI fallback remains the deployment default until those real credentials/device gates pass. No commit/deployment.

Cross-socket command checkpoint (2026-12-07): the SmartHomeAgentCommands workflow now also replaces the agent connection and proves a newly queued command is claimed and acknowledged through the replacement socket exactly once. Paired evidence `smarthome-http-parity-97f21977ea104ea6945c98896326d5c3` passes 1/1 on both targets (.NET 13.8s, Rust 5.4s; prepare 3.2s). The test sends a snapshot on the replacement, queues after replacement, validates the command DTO and `SentAt`, acknowledges it, and verifies close leaves no pending mutation. No Rust source change was needed. This closes the basic cross-socket claim gap; concurrent Exchange on the obsolete socket and broad multi-host stress remain explicit gaps.

Obsolete-socket Exchange checkpoint (2026-12-07): the same SmartHomeAgentCommands workflow now races an Exchange on the replaced socket against an Exchange on the replacement. The obsolete socket receives the exact `connection_replaced` HubException and performs no mutation; the replacement applies the snapshot. Paired evidence `smarthome-http-parity-b986760c112e436b941e356b5552d65a` passes 1/1 on .NET (13.7s) and Rust (5.4s). No Rust source change was needed. This closes the concurrent obsolete-socket Exchange gap; broad multi-host stress and fragmented/coalesced frame behavior remain explicit gaps.

Fragmented/coalesced-frame checkpoint (2026-12-07): the same SmartHomeAgentCommands workflow now sends two complete SignalR records in one WebSocket message and one Exchange split across two WebSocket fragments. Both targets execute each logical Exchange exactly once, apply the snapshot, and return empty command batches. Paired evidence `smarthome-http-parity-53976afc3b134d339fc7de4736eda7b9` passes 1/1 on .NET (14.2s) and Rust (5.6s). No Rust source change was needed. Basic record framing is now covered; timer/automatic-close behavior, credential-change races and direct WSS without negotiation remain explicit gaps.

Rust OIDC Vue login page checkpoint (2026-12-08): Rust now serves the existing OpenIDC Vue build from `PASSI_OIDC_WWWROOT` (`/openidc/login` and `/openidc/assets/*`), with bounded path traversal checks, canonical-root containment, content types and GET-only semantics. The image copies `OpenIDC/wwwroot` to `/app/openidc`; staging Caddy routes `/openidc/*` to `openidc-rust`. The .NET OpenIDC container remains for client seeding/schema and rollback UI.

Verification: 75 lib tests pass (including static-page/asset middleware and traversal tests), 1 bin test, strict Clippy, fmt and build pass. Full `test-rust-backend.ps1` passes (109/109 shared API; 176+27+52 OIDC cases). No staging deploy; no real device/Firebase/SendGrid smoke.

Staging redeploy with Rust PassiAPI/OIDC (2026-12-08): temporary GCP e2-standard-2 `passi-staging` was created at `https://35.239.234.169.sslip.io`; it has since been deleted. Caddy routed `/passiapi/*` to `passi-rust` and `/openidc/*` to `openidc-rust`; `.NET passiwebapi` remained for schema/rollback, `.NET openidc` for client seeding, Node/.NET Mail for UI/send.

Full synthetic E2E passed against the Rust endpoints: Rust SignUp -> Code -> Confirm; Rust Auth/Start with Firebase credentials configured; Rust Auth/Authorize/check; Rust OIDC static login/assets; /api/check authorization code; token, userinfo and refresh rotation. Healthchecks for passi-rust, openidc-rust and mailler-rust are healthy; SMTP 25/465/587 is up. `init/02-mail-keys.sql` was fixed to strip PostgreSQL base64 newlines before Rust key parsing.

Still manual: physical-device Firebase push, real app redirect URI/certificate storage, and real SendGrid email (DoNotSendMail=true on staging). The temporary VM was deleted on 2026-12-08 (see cleanup below).

FCM staging smoke (2026-12-08): on `https://35.239.234.169.sslip.io` the Rust `Auth/Start` path obtained a Google service-account OAuth token and reached FCM HTTP v1. A deliberately invalid device token returned Google `INVALID_ARGUMENT: registration token is not valid`; Rust marked the live Redis session `Status=3` with a truncated 256-character error. This verifies credentials, OAuth/JWT, FCM endpoint and session error handling without sending a real push. Physical-device delivery remains the manual gate. Mail Rust key parsing was fixed by stripping PostgreSQL base64 newlines in `init/02-mail-keys.sql`; all Rust healthchecks are green.

Android emulator staging canary (2026-12-08): `Codex_Phone_Test` (API 37, x86_64, WHPX, `emulator-5554`) ran the real Android app against `https://35.239.234.169.sslip.io/passiapi`. The visible-flow instrumentation test now fetches the signup code from staging `SignUp/Code`, selects only clickable number-pad keys (codes can contain repeated digits), dismisses the overlay-permission prompt, sets the staging provider before Activity launch so no production token registration happens, and uses `createEmptyComposeRule` so an FCM-driven `MainActivity` new-intent does not break teardown. `connectedDebugAndroidTest` passes: 1 test, 0 failures, 21.3 s. Logcat shows staging-only `Token/Update` 200, `SignUp/signup` 200, `SignUp/check` 200, `SignUp/confirm` 200 with canonical account GUID, `Auth/SyncAccounts` 200, `Auth/GetActiveSession` 200, `Auth/Authorize` 200, and a real FCM push that re-delivered `MainActivity` with the `open_pending_session` extra (new-intent flags `0x34000000`, extras present). This closes emulator push delivery and the full app/API UI flow, but not physical-device certificate storage, lock-screen behavior, or real SendGrid mail.

Cleanup (2026-12-08): at the user's request, `passi-staging` and its boot disk were deleted from `passi-165ca` after the emulator canary; no `passi-staging` instance, disk, or address remains. The local `E:\repo\passi-staging` bundle (including the staged GCP service-account key copy) and the `jetcar/passi-rust:staging` image were also removed. The physical-device canary was not run. Redeploy from `deploy/staging/README.md` when a device is available.

SmartHome negotiate-expiry checkpoint (2026-12-08): extracted `pending_agent_is_live` / `prune_pending_agents` from the three lazy cleanup sites. Unit tests cover created-in-future, the just-before boundary, exact `expires == now` (exclusive), and active entries that never expire; a prune test removes only inactive expired entries. This closes the "exact timer boundaries are not covered" note without changing the 15-second framework default. Gates: `cargo fmt --check`, 77 lib tests, 1 bin test, strict Clippy and `cargo build` pass.

SmartHome multi-host reference stress (2026-12-08): added a .NET reference test for ten homes (the per-owner maximum) with concurrent `QueueCommandAsync` and `ExchangeAsync` calls for identical device IDs, followed by a second concurrent Exchange and dashboard checks. It passes with the remaining `SmartHomeMultiServerTests` (10/10, 7 s) and confirms per-home command delivery and snapshot isolation. This is reference-service coverage, not new Rust HTTP parity evidence; broad Rust multi-host stress remains a separate gate.

Production PassiAPI cutover (2026-12-08): staging was skipped at the user's request. The deploy branch is `codex/rust-passiapi-cutover` (current `eee3e81c`); Rust images are pinned by digest. Production now routes `/passiapi` except `/passiapi/api/SignUp/*` (which stays on .NET SMTP), `/openidc`, `/api/news` and `/api/status` to Rust; the remaining WebApp BFF/MCP/Mail domains stay on .NET/Node. `passi-rust` uses the real Passi database, Redis and GCP service-account key; its env is mode 600 and uncommitted. The compose overlay is `docker-compose.rust.yml`; `run.sh` conditionally adds it when `/home/jetcarq/passi_config/rust.env` exists.

HAProxy `is_passiwebapi` now points at `passiwebapi_rust`; the old `passiwebapi` backend and .NET container remain. A rollback rehearsal switched to `passiwebapi`, got `200`, restored `passiwebapi_rust`, and got `200` again. Production canary passed `SignUp/signup` -> invitation code from the production DB -> `SignUp/check` -> `SignUp/confirm` (canonical GUID) -> `Auth/Start` -> `Auth/Authorize` -> `Auth/check`; all canary sessions, invitations, certificates, links, user and device rows were deleted afterwards. `GET /passiapi/api/status`, `Auth/GetActiveSession` and `Auth/SyncAccounts` returned `200`.

Open production issues: production `EmailProvider=Smtp` (Gmail), so `/passiapi/api/SignUp/*` deliberately remains on .NET; a test signup returned `200` via Kestrel with no SMTP error, and the canary row was removed. Rust's SendGrid transport is unused in production. Physical-device FCM delivery was not re-tested. `main` is not updated with the cutover branch, so a future main deploy can restore the .NET `/passiapi` route until the branch is merged.

Production OIDC cutover (2026-12-08): `/openidc` now routes to `openidc-rust` on production; OIDC image digest `sha256:a7b9c0e2f7d1dc8ed587e4f6f09d5dc6afc91e8e7448933d4ad8c3eeb7abcd77`. The Rust image preserves the existing `default-key-20261207` JWKS signer and serves the Vue login page/assets from `/app/openidc`. Discovery now matches the .NET contract (`registration_endpoint`, scopes `openid`,`profile`,`email`, PKCE `S256` only). Dynamic MCP registration deliberately remains on the `.NET openidc` backend via an exact HAProxy route; Rust `oidc_check`/`oidc_token` now fall back to `OpenIDC.Models.OidcClient.oidc:dynamic:<id>` in Redis so those clients still work.

Verification: `cargo fmt --check`, 77 lib tests, 1 bin test, strict Clippy and build pass. A public production canary registered a real dynamic `mcp_…` client, ran PassiAPI signup/check/confirm/Auth/Start/Authorize, then Rust OIDC check -> code -> token -> userinfo -> refresh; all returned 200. Discovery/JWKS/login/assets and path-suffixed discovery returned 200. The canary user/session/certificate/device/link rows and dynamic client key were removed. `/openidc` rollback to .NET and back to Rust was rehearsed successfully. Not verified: browser-level login UI, real device, and physical FCM; the existing signing certificate dates are 2025-03-06 to 2026-03-06 (key preserved, not rotated). Signup stays on .NET SMTP; Rust SendGrid remains unused.

Production WebApp News/status cutover (2026-12-08): moved only `/api/news` and `/api/status` to `webapp-rust` in production; WebApp UI, login/user BFF, OAuth-client BFF, SmartHome BFF, `/news/rss.xml` and `/mcp` remain on .NET. Current deploy branch commit `31877ccd` (WebApp cutover `34aff4c8`; signup SMTP route `eee3e81c`; finance alias `31877ccd`); WebApp image digest `sha256:6ad0815d90826331d53d39e65fc31f2f89f758808419c468bc58662d77eb4f8e`. Production `webapp-rust.env` and `news-config.json` use the real `WebApp` database and Data Protection context; secrets are mode 600/640 and uncommitted.

The production WebApp database had 205 Data Protection keys, while the Rust ring accepted at most 32. All key loaders now select the newest 32 (`ORDER BY Id DESC LIMIT 32`), and a scheduled key with a future `activationDate` is skipped until refresh after activation. This also fixes the shared Admin/Mail loaders. Public `/api/news` matched .NET byte-for-byte; `/api/news/{slug}`, `/api/news/context` and `/api/status` returned 200; admin API returned 401 without a cookie. Rollback to `http_back` and back to `webapp_rust` was rehearsed. `cargo fmt --check`, 78 lib tests, strict Clippy and build pass. Not switched because production Rust support is missing: web login/BFF, OAuth-client BFF, SmartHome BFF, MCP mutations/multi-audience and static UI; live real-WebApp-cookie round trip remains unverified.

Finance network remediation (2026-12-08): a targeted `postgres` recreate used the deploy branch's older `docker-compose.yml`, which lacked the external `finance_private` network and `finance-db` alias. Production was patched manually; the exact compose block is now committed at `31877ccd` (`database` attaches `finance_private` with `aliases: [finance-db]` and the external network is declared). `run.sh` additionally inspects the live postgres endpoint after every recreate and reconnects it with `finance-db` if the alias is missing. Verified: `finance-gateway` resolves `finance-db`, `finance-app` is healthy, and the current postgres endpoint has `aliases=[finance-db ...]`.

Production WebApp login/BFF cutover (2026-12-08): added production constructors for the Rust WebApp login, OAuth-client BFF and SmartHome BFF. `web_login::load_production` uses the public OIDC provider with built-in roots, normalizes `https://passi.cloud/openidc` to the origin, and trusts `X-Forwarded-Proto: https` only when configured; `OAuthBff::new_production` requires an HTTPS `/openidc` upstream and supports a separate public discovery URL; `SmartHomeBff::new_production` requires an HTTPS `/passiapi` upstream. `NewsState` production config now accepts `webLogin`, `oauthBff` and `smartHomeBff` and requires the real cookie context for all three. HAProxy routes `/login`, `/logout`, `/callback/login/*`, `/callback/logout/*`, `/api/userinfo`, `/api/userloggedin`, `/api/oauthclients` and `/api/smarthome` to `webapp_rust`.

Verification: production `news-config.json` was extended with the three blocks and backed up as mode 600; `webapp-rust` was recreated on digest `sha256:edd69933153146c214aa1422f8c980f13e6ee4bf246c4ffa31770cd3693751ac`; HAProxy reloaded. Public checks: `/api/userinfo` 200 `[]`, `/api/userloggedin` 200 `false`, `/api/oauthclients` 401, `/api/smarthome` 401, `/login` 302 to the public OIDC authorization endpoint, OIDC login page 200, `/api/news` 200, `/api/status` 200, `/` 200 on .NET. Rollback to .NET for the WebApp routes and restoration passed. Local gates: `cargo fmt --check`, 82 lib tests, strict Clippy and build. Browser login/callback, authenticated BFF writes and `/mcp` remain unverified.

Production SmartHome API cutover (2026-12-08): Rust `SmartHomeState` production config now supports `trustForwardedProto: true` with no TLS listener, because HAProxy terminates TLS and forwards `X-Forwarded-Proto: https`. In that mode the enrollment limiter uses the rightmost `X-Forwarded-For` client address; contract mode still requires the pinned loopback TLS listener. The OIDC JWKS check now accepts both `/jwks` (contract) and `/.well-known/jwks` (real production discovery). The production config is a mode-600 `/home/jetcarq/passi_config/smarthome-config.json` with the real `Passi` DB and `audience: SampleApp`; `PASSI_SMARTHOME_CONFIG` is in `rust.env`; compose mounts the file read-only. HAProxy now routes `/passiapi/api/smarthome` to `passiwebapi_rust`; the .NET `passiwebapi` backend remains for rollback.

Verification: `passi-rust` is on digest `sha256:9a994077689046dee3efc29b2554e7d76aad7c158cf806bbeda0c51671129334`; direct and public `/passiapi/api/smarthome` return 401 without a token and 400 without forwarded HTTPS; invalid tokens return 401. A read-only authenticated canary minted from the existing production OIDC signer and the sole owner account returned 200 with 2 homes and `/access` 200 on both direct and public paths; no SmartHome state was mutated. Rollback to .NET and restoration passed; gates: `cargo fmt --check`, 83 lib tests, strict Clippy and build. Still unverified: SmartHome writes/power/enrollment, agent hub, live WebApp-cookie BFF round trip, browser OIDC callback and `/mcp`.

Production OIDC dynamic registration cutover (2026-12-08): added `oidc_dynamic.rs` and Redis atomic helpers matching the production .NET limiter/bounded-index scripts. Rust now serves `/openidc/connect/register` with the same `mcp_` public-client contract, safe redirect validation, `oidc:dynamic:index` capacity, `OpenIDC.Models.OidcClient.oidc:dynamic:*` values, 30/min global + 5/min per-IP limits and 30-day lifetime. `PASSI_OIDC_DYNAMIC_REDIS_URL` is set in `oidc-rust.env`; HAProxy routes the registration path to `openidc_rust`.

Verification: `openidc-rust` is on digest `sha256:7fc6ee16bfc4964402d90752a27b4d638ff65489b11ccfd5955a4e04b2dc7b25`; direct and public registration returned 201, the stored value decoded with `IsPublicClient/RequiresPkce/IsDynamic=true` and the exact redirect, and Redis key/index cleanup passed. Unsafe `http://example.com` returned 400 `invalid_redirect_uri`; rollback to .NET and restoration both returned 201. Gates: `cargo fmt`, 86 lib tests, strict Clippy and release build. Mail is explicitly out of scope for this migration and has not been changed.

Production MCP cutover (2026-12-09): `http_mcp_read.rs` now serves the full .NET tool surface (`list_posts`, `get_post`, `create_post`, `update_post`, `publish_post`, `unpublish_post`, `delete_post`) with author persistence and 100ns->us timestamp truncation, and hosts the protected-resource metadata document itself. `mcp_production.rs` accepts `clientIds` as a comma/semicolon separated audience list (`clientId` remains a single-value alias) and rejects an empty list. The JWKS loader accepts the production `/openidc/.well-known/jwks` alongside the contract `/openidc/jwks`. `http_mcp_discovery.rs` passes non-discovery paths through in production mode. HAProxy routes `/mcp`, `/.well-known/oauth-protected-resource ` and the path-suffixed authorization-server discovery prefixes to `webapp_rust`; `PASSI_MCP_CONFIG=/run/passi/mcp-config.json` points at a mode-600 file with the real `WebApp` URL, `https://passi.cloud` origin/issuer, the two production `NewsMcpClientIds` and the admin email.

Verification: contract parity read 27/27, write 5/5, discovery 22/22 on both .NET and Rust. `webapp-rust` runs digest `sha256:1d91f686a9112fdfc4af6abb5e44c1927e4ec77a40389280859074119fa01137`; a public HTTPS canary with a minted admin token passed `initialize` 200, `notifications/initialized` 202, `tools/list` 7 tools and create/update/publish/unpublish/delete with zero leftover rows; no token 401 with `Bearer resource_metadata="https://passi.cloud/.well-known/oauth-protected-resource/mcp"`, wrong audience 401, non-admin 403. Metadata body matched .NET. Rollback to .NET by removing the `is_mcp` line returned Kestrel 401, then restoration returned Rust. Gates: `cargo fmt --check`, 87 lib tests, strict Clippy. Mail is explicitly out of scope and has not been changed.

SmartHome schedules & HTTP agent transport checkpoint (2026-12-09): ported weekly schedules (`smarthome_schedules.rs`, WebApp BFF forwarding in `http_news.rs`) and replaced SignalR/WebSocket (`/passiapi/api/smarthome/agent/hub` & `/negotiate`, `axum/ws`, `pending_agents`) with plain HTTP POST endpoints (`/passiapi/api/smarthome/agent/connect`, `/exchange`, `/exchange-schedule`, `/disconnect` via `X-Agent-Connection-Id`), removing `Microsoft.AspNetCore.SignalR.Client` and `tokio-tungstenite` from `e:\repo\xiaomi-local-home` as well (`HttpAgentConnection` in both C# and Rust). Gates: `backend-rust` `cargo fmt --check`, 93 lib tests + ignored real PostgreSQL 15.5 `end_to_end_schedules_against_real_postgres`, 1 bin test, 2 `http_compatibility` tests, strict Clippy, `SmartHomeHttp` (30/30) and `SmartHomeBffHttp` (52/52) parity; `xiaomi-local-home` C# (`LocalHome.Tests`, 2771 checks) and Rust workspace (`cargo fmt --check`, `cargo test`, `cargo clippy --all-targets -- -D warnings`) all pass.

Backend quality follow-up (2026-12-11): independent review confirmed a JWKS cache-lock issue: an unknown-key refresh held the sole cache mutex over issuer I/O and blocked authentication with still-fresh cached keys. Refresh serialization now uses a separate mutex; cache state is released before fetch, and a regression test proves a cached-key lookup completes while the unknown-key fetch is pending. Rust verification: `cargo test --locked` 132 passed/12 ignored, Clippy all-targets with warnings denied, formatting, and `git diff --check` pass. Shared black-box HTTP parity rerun: the exact same 109 public API cases passed against .NET and Rust. Earlier MCP parity evidence remains 28 read and 6 write cases passed against each implementation. Explicit coverage gaps: public API coverage report measured 0/18,054 lines and 0/2,264 branches (instrumentation returned no hits, so it is not meaningful coverage); the separate legacy OIDC login contract runner currently has 52 failing .NET reference cases because its GET/duplicate-query/correlation expectations do not match the current POST login-token and duplicate-parameter protections. MCP's source-line baseline guard also remains stale; its paired suite evidence was produced with only that coverage-baseline guard bypassed. No broader backend coverage claim is made from these results.
