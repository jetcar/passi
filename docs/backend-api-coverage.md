FCM staging smoke (2026-12-08): on the 2026-12-08 staging host, Rust Auth/Start obtained a Google service-account OAuth token and reached FCM HTTP v1; an intentionally invalid device token returned INVALID_ARGUMENT, and Rust marked the Redis session Status=3 with a truncated error. This proves credentials/OAuth/FCM/session-error handling, not physical-device delivery. The Mail key parser was fixed to strip PostgreSQL base64 newlines; all Rust healthchecks are green. Physical-device push and real SendGrid email remain manual.

Staging integration checkpoint (2026-12-08): temporary GCP passi-staging at https://35.239.234.169.sslip.io routes /passiapi/* and /openidc/* to Rust. Full synthetic E2E passed with Rust SignUp/Code/Confirm, Rust Auth/Start (Firebase configured), Auth/Authorize/check, Rust OIDC static login/assets, authorization code, token/userinfo and refresh rotation; passi-rust/openidc-rust/mailler-rust healthchecks and SMTP are up. .NET passiwebapi remains schema/rollback, .NET openidc client seeding, Node/.NET Mail UI/send. Physical-device Firebase push, real app redirect/certificate and real SendGrid email remain manual; stop/delete the temporary VM after the canary.

Rust OIDC login UI checkpoint (2026-12-08): Rust serves /openidc/login and /openidc/assets/* from PASSI_OIDC_WWWROOT with canonical-root containment, traversal rejection, content types and GET-only handling; the image copies OpenIDC/wwwroot to /app/openidc, and staging Caddy routes /openidc/* to Rust. The .NET OpenIDC remains for client seeding/schema and rollback UI. 75 lib + 1 bin tests, strict Clippy/fmt/build and full contract regression pass (109/109 shared API; OIDC 176+27+52). No deployment or real credential/device smoke.

Fragmented/coalesced-frame checkpoint (2026-12-07): SmartHomeAgentCommands now proves two complete SignalR records in one WebSocket message and one Exchange split across two WebSocket fragments. Each logical Exchange executes exactly once on .NET and Rust, applies the snapshot and returns an empty command batch. Paired suite smarthome-http-parity-53976afc3b134d339fc7de4736eda7b9 passes 1/1 (.NET 14.2s, Rust 5.6s); no Rust source change. Timer/automatic-close, credential-change races and direct WSS without negotiation remain explicit gaps.

Obsolete-socket Exchange checkpoint (2026-12-07): SmartHomeAgentCommands now races an Exchange on the replaced socket against the replacement. The obsolete socket gets exact connection_replaced and makes no mutation; the replacement applies the snapshot. Paired suite smarthome-http-parity-b986760c112e436b941e356b5552d65a passes 1/1 on .NET (13.7s) and Rust (5.4s); no Rust source change. Broad multi-host stress and fragmented/coalesced frame behavior remain explicit gaps.

Cross-socket command checkpoint (2026-12-07): SmartHomeAgentCommands paired suite smarthome-http-parity-97f21977ea104ea6945c98896326d5c3 passes 1/1 on both targets (.NET 13.8s, Rust 5.4s). After connection replacement, a command queued for the replacement is delivered exactly once through that socket, acknowledged, and closed without leaving pending rows; the obsolete socket remains isolated. No Rust source change was needed. Concurrent Exchange on the obsolete socket and broad multi-host stress remain explicit gaps; bounded controller credit stays 101/101 and full production hosting/real-device gates remain separate.

PassiAPI production transport checkpoint (2026-12-07): Rust Auth/Start now has a Firebase Cloud Messaging HTTP v1 transport (service-account OAuth JWT, cached token, data-only high-priority message, legacy three-second fire-and-forget, session error marking) and SignUp/signup has SendGrid template delivery plus a DoNotSendMail path. Config stays explicit and production-only; contract mode still uses its recorder. New unit tests use local fake FCM/SendGrid servers. Full 	est-rust-backend.ps1 and -SessionInterop pass (109/109 and 844/844 shared API); 72 lib + 1 bin tests, strict Clippy, fmt and build pass. Bounded controller credit stays 101/101; real Firebase/SendGrid credentials and a physical-device smoke remain manual, and no deployment/commit occurred.

Multi-device command delivery checkpoint (2026-12-07): SmartHomeAgentCommands paired suite smarthome-http-parity-c30c0027b36249edaf1cb98d2d791c05 passes 1/1 on both targets (.NET 13.6s, Rust 5.2s). It proves CreatedAt-ordered claim across three devices, one serverTime for the batch, exact microsecond SentAt, batch acknowledgements settling all three commands, and unchanged unrelated rows. No Rust source change was needed; bounded controller credit remains 101/101 and full production hosting/real-device gates remain separate.

Verified checkpoint (2026-12-06): **101/101 bounded controller operations**; bounded controller migration complete. Final Mail pairs pass: Send `mailler-send-parity-a66b674e89f34298b391ea5813ce3a02`, import control `mailler-importcontrol-parity-0b9c2c83c277454ab2fc2e855aacd435`, and import success `mailler-importsuccess-parity-3b34a4aab7b44f2c8b07828147a19640` (.NET/Rust 1/1 each). The four import routes use real owned loopback IMAP, SSE progress/cancellation, folder enumeration, MIME mapping and account-scoped dedup. WebLogin32 and Mail health/accounts/messages/auth gates still pass identical .NET/Rust assertions. Core runtime union **3883/5471** remains separate from Mail **488/1761**; migrations/schema initializer excluded and branches not summed. Mail read15 pair1a9595bdcf35485f94160e4962115a03 and mutation workflow pair88a8fb3de1764ad28a4ff12b191df613 retain cloned stores and exact row assertions. [Canonical evidence and residual gaps](../tasks/rust-backend.md). Canonical PS7 coverage-baseline verification for the final three pairs remains deferred; retained HTTP TRX pairs are the credit basis. Production cutover plan: [tasks/rust-cutover.md](../tasks/rust-cutover.md); configured OIDC, full hosting and key-split remain separate. Historical checkpoints follow.

Current bounded checkpoint (2026-12-04): **76/101 operations**, available runtime union **3657/5471 (+41)**; denominator unchanged, migrations excluded. AdminLogout14/WebStatus15 and Admin64/WebIdentity23 regressions pass identical shared cases. Canonical evidence, environment-startup correction and remaining cookie/hosting gaps: [tasks/rust-backend.md](../tasks/rust-backend.md). Mail/SampleApi remain outside this core denominator; no full migration completion claim.

Auth lifecycle milestone (2026-12-04): five bounded operations now verified, **74/101**, incomplete. Device32, Account43 and cached-grant2 pass identical .NET/Rust assertions; final ordinary844 pair791d51e5da304ec0becba43529b2d02c passes. Runtime union **3616/5471 (+338)** reproduced with unchanged baselinev2; ordinary suite1277/5471 lines161/1774 branches. Gain includes newly measured existing library paths, not only new implementation. Only manifest-owned synthetic records may be removed; resources remain retained. [Canonical evidence, retained transient TTL failure and explicit concurrency/transport gaps](../tasks/rust-backend.md). Continuous execution; scheduler paused. AST refresh uses --no-cluster; clustered reports remain the preceding full snapshot.

Fixture-owned deletion milestone (2026-12-04): four additional bounded operations,69/101 total; incomplete. News17, direct registered-client15 under four caller policies, and OAuth BFF25 pass both targets; full332 BFF regression passes9159ec7fb9cc482886a60ba83e1d66fa (.NET288.6s/Rust272.4s), existing231 direct-client and reaction PUT regressions pass. Reproduced runtime union3278/5471 (+31), baselinev2 unchanged; branches are not summed. Removal is limited to verified fresh test-owned records under explicit user approval; all existing data/resources remain preserved. [Canonical evidence, measured scopes and concurrency/failure gaps](../tasks/rust-backend.md). AST refresh uses --no-cluster; clustered reports remain the preceding full snapshot. Next coherent batch is fixture-owned unlink/device removal, reference first.

SmartHome BFF milestone (2026-12-04): seven operations/52 shared cases pass both targets, `smarthome-bff-parity-bd2138071592477ea9054c758400e0ee` (.NET32.0s/Rust12.9s);22 Context regression cases also pass. Credit65/101, incomplete. Suite132/5471 lines41/1774 branches; reproduced runtime union3247/5471 (+42), fixed baselinev2 unchanged. Rust39 pass/6 ignored; strict Clippy/fmt pass. [Canonical evidence, TLS/decoding/atomicity gaps and next fixture-owned deletion scope](../tasks/rust-backend.md). Continuous-run graph updates now use --no-cluster; graph.json/manifest are refreshed, existing clustered reports remain the preceding full snapshot and may be stale.

Request-validation milestone (2026-12-04): full307 OAuthClients BFF cases pass both targets, evidence `oauthclients-bff-read-parity-125e9528189547e3b7073f0320101c0c` (.NET252.8s/Rust235.5s). Suite174/5471 lines42/1774 branches; reproduced runtime union3205/5471 unchanged, baselinev2 unchanged. Rust39 pass/6 ignored; strict Clippy/fmt pass. Operation credit58/101, incomplete. Canonical details, retained failed evidence, residual gaps and continuous larger-batch execution policy: [task checkpoint](../tasks/rust-backend.md). Next: seven SmartHome BFF operations against owned HTTPS. Narrow user approval now permits only verified freshly fixture-owned PG/Redis record deletion in future suites; existing records/files/containers/resources remain preserved.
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
Verified agent HTTP gate (2026-12-03): SmartHomeAgentHttp passes .NET reference smarthome-http-reference-8f395eec859743519529f639a5a4d25a (14.1s) and the identical workflow against both targets in smarthome-http-parity-922e3bfe581743cb8de48ad444672e9f (.NET14.1s/Rust2.6s). The reference host maps the actual production HomeAgentHub with WebSockets-only transport and production size limits. This is a separate transport gate; controller operation credit remains **39/101**. Actual WSS upgrade, handshake, Exchange and disconnect remain unimplemented/unverified.

Shared tests exercise POST hub/negotiate and direct GET authentication: missing/malformed/42-44character/oversized tokens, wrong hash, exact Bearer casing, invalid characters, expired/null-expiry tokens, foreign owner, duplicate Authorization and rejected owner JWT. A valid43-character token includes both '-' and '_'. Query access_token is rejected before authorization. Responses assert exact status/body/content/cache headers, correlation, no cookies/location/challenge and no token echoes. No owner metadata/JWKS requests occur.

Successful default/v0/v1/repeated/above1 negotiations verify the exact schema, only WebSockets Text/Binary transports, distinct cryptographically generated16-byte base64url identifiers and versioned token behavior. Invalid and negative versions return characterized JSON errors. Direct GET distinguishes absent ID400, unknown/public ID404 and allocated token404 unsupported LongPolling; cache headers include no-store,no-cache, pragma and epoch expiry. Every request compares all nine application tables, including pre-existing synthetic connections and expired queued/sent sentinels, proving negotiation does not connect, expire or otherwise mutate persisted state. Initial reference eb7c9e344eb048089f40f5db7c76d247 established actual parsed cache-header ordering; final assertions use it.

Rust validates opaque credentials under the same advisory PostgreSQL transaction, with current expiry checked after locking, and maintains a real pending-token registry. Independent review found no material covered-behavior defect. Explicit implementation limits: lazy15s pending expiry differs from framework one-second scanning, a4096-entry cap returns503, and direct non-GET transport/WSS upgrade returns501. These limits prevent a full SignalR compatibility claim. Additional gaps: owner-pin/user changes, expiry while waiting for lock, extra whitespace/duplicate/overflow query parsing, timer boundaries, capacity, identity linkage and negotiated-token reuse across transport lifecycle. No .NET production change was needed.

Measured application coverage is **397/15,840 lines;53/1,298 branches**. Reproduced cumulative source-line union is **2,712/15,840** (+33), recorded in the final pair's source-line-union.json. Initial setup is excluded; measured fixture execution is included. Framework SignalR internals are excluded. Branches are not summed. Final Rust33passed/6ignored and Clippy all-targets warnings-denied pass. Containers and evidence are retained; no real device, external notifications, deletion or deployment.

Next slice: use the same local pinned TLS client against both implementations for real negotiated WebSocket upgrade and SignalR JSON handshake, then connect/replacement/disconnect persisted effects. Reuse the production client package version10.0.13 already present in PassiWebApiTests if needed; do not copy its destructive cleanup. Seed only isolated synthetic homes/commands. Assert opaque connection IDs, request-bound timestamps, precise pending settlement, old disconnect preserving replacement, and all unrelated columns unchanged. Follow with reference-first Exchange snapshot validation, command claim/result/readback and replay. No transport completion claim yet; continuation stays active.

Framework implementation reference: https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.0/src/SignalR/common/Http.Connections/src/Internal/HttpConnectionDispatcher.cs and HttpConnectionManager.cs; actual installed.NET10.0.13 shared tests remain authoritative for observed behavior.

Verified power-command checkpoint (2026-12-03): SmartHomePowerHttp passes the final .NET reference smarthome-http-reference-f7624ed84ee347c5820d017b78146320 (15.2s), then identical cases/assertions against both backends in smarthome-http-parity-84631aa9f1c94f3caaead4d97e57df72 (.NET15.5s/Rust4.1s). POST /passiapi/api/smarthome/homes/{homeId}/devices/{deviceId}/power earns bounded operation credit: **39/101**. Earlier initial pair e290e30745eb4420a0572a012ad7a05b also passed (.NET15.3s/Rust4.0s). Full backend migration remains incomplete.

Shared workflow verifies missing/malformed/nonowner auth, unknown/foreign homes, empty command GUID, invalid device identifiers, exact required-on problem body, offline/stale/null home prerequisites, missing device/read/set capabilities, offline/null-power/stale devices and active queued/sent conflicts. Every failed domain request proves transaction rollback with overdue pending sentinels and complete persisted-state comparisons. Successful on=true and on=false requests return exact queued DTOs, retain the case-sensitive once-decoded device ID, capture connection ID, and persist request-bound creation plus exactly30s expiry. Only characterized pending-expiry rows may change; terminal, foreign and unrelated rows remain unchanged.

Replay preserves existing stored fields, bypasses freshness checks, and returns newly settled status/completion when offline or overdue. Conflicting IDs across on/device/owned-home/foreign-home return409 before expiry writes. Two prebuilt requests overlap behind the real PostgreSQL advisory lock: same-ID requests both200 with one row; different-ID same-device requests produce one200 and one409. All response/storage timestamps account only for PostgreSQL submicrosecond truncation. No agent or real device is connected; queued records are synthetic only.

Independent review found two untested differences. Expanded reference proved that an omitted persisted Capabilities property defaults to an empty list (400unsupported), and .NET's identifier regex accepts one final newline (then400unsupported for missing device); two final newlines remain400invalid_command. Rust now matches both, and the final paired suite verifies unchanged database state. Other malformed JSON/schema/body-binding cases remain gaps. No .NET production change was needed.

Measured application coverage is **497/15,840 lines;129/1,298 branches**. Reproduced cumulative source-line union is **2,679/15,840** (+35), recorded in the final pair's source-line-union.json. Branches are not summed; setup is excluded and measured fixture execution is included. This is bounded endpoint evidence, not full behavior coverage. Remaining power gaps: broader malformed/type/content-type/duplicate-field bodies, encoded routes, exact20s/30s boundaries, malformed/duplicate/null snapshot records, multi-host stress, owner changes, commit failure and actual agent delivery/acknowledgement.

Next coherent slice is a shared synthetic WSS SignalR agent lifecycle at /passiapi/api/smarthome/agent/hub: exact authentication failures, connection persistence/replacement, Exchange heartbeat/snapshot and disconnect rollback/side effects, followed by queued-command claim/result/readback. This is a separate transport inventory, not an extra credit against101 controller operations. Use a real local TLS connection and the same client/assertions on both implementations; no physical agent. Existing transport-test examples use destructive cleanup and must not be run or copied wholesale. Rust currently lacks this protocol; no hub parity is claimed. Continuation remains active.

Verified owner lifecycle checkpoint (2026-12-03): the identical SmartHomeOwnerLifecycleHttp workflow passes .NET then Rust in `smarthome-http-parity-62fff1d730a44e25950fd3baa791c7e8` (.NET15.0s/Rust3.3s), after final reference `smarthome-http-reference-12bb98898b634d048c466bd91f891406` (15.1s). POST `/passiapi/api/smarthome/homes/{homeId}/enrollment` and `/revoke` earn bounded operation credits: **38/101**. This follows the verified anonymous enrollment slice below; full backend migration remains incomplete.

Shared tests cover both routes' missing/malformed authentication, nonowner denial, unknown/foreign home404 and unchanged persisted state. Re-enrollment rotates secrets, invalidates issued token/hash/expiry and connection, increments generation, and terminates all queued/sent commands regardless of past/future expiry as expired/unknown with connection_lost and request-bound completion timestamps. Terminal/foreign commands, device snapshots, connection history and all other columns/tables remain unchanged. Repeated re-enrollment invalidates the first replacement secret; only the newest enrolls. Revocation clears pending invitations and separately clears an actual issued token/expiry plus synthetic connection; repeating revocation increments generation while preserving settled command timestamps. Two prepared requests held behind the real advisory lock both re-enroll successfully, increment generation twice, and issue distinct secrets; the database hash identifies the surviving secret, independent of response order. Losing secret fails and surviving secret enrolls. Six anonymous calls remain below the limiter budget.

Independent review found the initial revoke test only exercised already-null token fields; the final suite adds live synthetic credentials before revocation. Review also found PostgreSQL bigint increment differs from unchecked .NET at Int64.MaxValue. A new shared reference case proved wrap to Int64.MinValue, and Rust now uses an explicit CASE for that boundary. The final paired workflow verifies the fix. All owner checks and state mutations use one advisory transaction, with fresh clock samples after locking and commit before success. No .NET production change was needed.

Measured application coverage: **511/15,840 lines;89/1,298 branches**. Reconciled cumulative source-line union is **2,644/15,840** (+34 from enrollment's2,610, +58 from this continuation's2,586 baseline), reproduced in the final pair's source-line-union.json. Branches are not summed; setup is excluded and measured fixture execution is included. Rust33tests pass/6ignored and Clippy warnings-denied passes. All isolated containers and evidence are retained. No real device, notifications, deployment or deletions.

Remaining lifecycle gaps include malformed routes/methods, concurrent owner-pin/user changes, revoke-versus-enroll races, multi-process stress, commit-failure recovery and actual rejected use of old agent tokens (storage invalidation is verified). Broader gaps remain in rate-window reset/per-IP behavior, exact expiry/freshness boundaries, production hosting and hub/agent protocol. Next coherent slice: shared reference tests for synthetic power-command queueing, idempotency/conflicts and transaction rollback before Rust implementation. No actual agent or device will be connected. Continuation stays active.
Verified anonymous enrollment checkpoint (2026-12-03): SmartHomeEnrollHttp passes against .NET reference `smarthome-http-reference-1266495299884a3f954ef8e779a37fb7` (14.1s), then identical cases/assertions against both implementations in `smarthome-http-parity-e74afcc1c414415088a5eb892421edb5` (.NET14.3s/Rust2.7s). Fresh cloned PostgreSQL baselines and real local HTTPS are used. POST `/passiapi/api/smarthome/agent/homes/{homeId}/enroll` earns bounded operation credit, bringing the ledger to **36/101**. Full migration remains incomplete.

The shared workflow covers required/short-secret validation, unknown home, wrong secret, expired invitation, foreign-owner denial, successful consumption, replay, and two demonstrably overlapping enrollments yielding exactly one200/one401. Real owner-created invitations issue unique32-byte base64url tokens with90-day expiry within request bounds. Complete persisted-row comparisons permit only the two enrollment fields to become null and the two token fields to hold the uppercaseSHA256 hash/expiry; all other fields/tables and failed invitations remain unchanged. Ten anonymous requests, including validation failures, consume the production limiter permits; an otherwise-valid eleventh receives empty429 with correlation but no cache/content-type/Retry-After headers, without writes. The workflow completes within50seconds to avoid window rollover.

Rust uses the same advisory transaction for expiry/hash/owner checks and credential consumption, constant-time hash comparison, OsRng token generation and commit before success. Anonymous routing precedes owner authentication. Rate limiting uses actual TLS/plain peer addresses before the HTTPS boundary and validation; plain listeners now supply SocketAddr connection info. Independent fixture/implementation review found no material defect in covered behavior. No .NET production change was required.

Measured application coverage: **468/15,840 lines;77/1,298 branches**. Reconciled cumulative source-line union: **2,610/15,840**, +24 from2,586; manifest in the paired run reproduces prior checkpoints. Branches are not summed; setup is excluded and measured fixture execution is included. All owned containers are stopped/retained. Remaining gaps include null/exact expiry, malformed/type/content-type bodies and4096-byte boundaries, duplicate enrollment fields, unsupported methods/routes, rate-window reset and per-IP variation, owner changes, and actual agent authentication. Limiter entries lack eviction in this isolated host; production hosting is not verified. Next slice is shared owner re-enrollment/revocation with exact credential invalidation and pending-command side effects; no parity is yet claimed for those operations.
Verified SmartHome creation and dashboard checkpoint (2026-12-03): creation workflow passes .NET then Rust in `smarthome-http-parity-10c6877cac5a43d29ecee408f634ea24` (.NET15.5s/Rust4.6s, zero measured warnings), after final reference `smarthome-http-reference-908f3a3a454a48aaa67a5c83d917f507`. The separate `SmartHomeCreateHttp` category uses fresh cloned baselines; the existing thirty-case `SmartHomeHttp` category remains separate. This supersedes earlier notes that valid creation returns501. POST `/passiapi/api/smarthome/homes` now has bounded shared evidence, increasing operation credit to **35/101**. Full backend completion is not claimed.

Creation checks missing/invalid authentication and foreign-owner denial without writes, required/oversized/control-character names, trimming, an80-UTF16-unit emoji name, and three exact/mixed-case duplicate-name permutations. Only the final name value is used, including repeated identical keys separated by another casing. Rust uses a streaming object visitor rather than a deduplicated JSON map. Ten successful responses each contain a unique nonempty GUID and unique43-character base64url secret decoding to32bytes. Exact persisted rows contain the uppercase SHA256 hash, ten-minute expiry within request-time bounds, generation1 and untouched nullable/default fields; plaintext secrets are absent. Foreign homes do not consume owner capacity. Both final-slot requests are prepared before sending, held behind a fixture-owned PostgreSQL advisory lock, observed pending together with a real host database waiter, then released in finally: exactly one200 and one409/home_limit, exactly ten owned homes, no changes to prior rows or other tables. Further capped requests preserve state. Dashboard projects the created homes without secrets and uses database name collation.

Rust generates secrets with OsRng and holds the shared advisory transaction across owner recheck, owner-only capacity check and insert; response follows commit. Independent review found no material defect in the characterized creation behavior. Initial reference exposed a test assumption about emoji ordering; PostgreSQL en_US.utf8 sorts it before Latin names. The corrected test separately checks database ordering and exact DTOs by ID. Reviewer also strengthened actual request overlap and found the duplicate-field binding defect, now covered and fixed. Rust33tests pass/6ignored; warnings-denied Clippy passes. No .NET production change was needed.

Creation measurement: **482/15,840 lines;73/1,298 branches**. Expanded dashboard measurement: **488/15,840 lines;104/1,298 branches**, pair `smarthome-http-parity-35a8e61253e44b0c8f86adfcafbec716`. Cumulative source-line union is **2,586/15,840**, up27 from the prior2,559 checkpoint; its manifest reproduces the2,567 dashboard baseline before adding creation. Branches are not summed; setup is excluded and measured fixture execution is included. All isolated containers and evidence are retained; no real devices, notifications, deployment or deletions.

Remaining gaps include malformed/type/content-type JSON error bodies, additional validation combinations, exact clock boundaries, owner bootstrap/races, multiple-host capacity stress, metadata rollover/failures, insecure transport/forwarding/rate-limit behavior, enrollment consumption/expiry/replay, re-enrollment/revocation, hub/agent protocol and device commands. Creating a home only generates synthetic enrollment material; no agent is contacted. Next coherent slice: shared reference coverage for anonymous synthetic enrollment, token/hash persistence, expiry, replay and concurrent consumption. Continuation stays active.

Verified SmartHome access/dashboard checkpoint (2026-12-03): 30 identical shared HTTP cases pass .NET then Rust in `smarthome-http-parity-c0b91577fed84d6b9785067a5dc7439f` (.NET16.0s/Rust2.9s, zero measured warnings). Initial reference24 passed in `smarthome-http-reference-3886d6f7e2ba403c8d8951f37732cae6`; six further reference cases cover case-sensitive raw claims, double-slash audiences and duplicate Authorization headers. Real loopback HTTPS, pinned synthetic metadata/JWKS and RS256 signatures exercise production .NET authentication/policy/controller/service. Two isolated PostgreSQL databases share an identical prepared binary baseline; target selection changes the HTTP base URL, with database port/container adjusted only for isolated fixture writes. No real device, notifications, deletion or system trust changes.

Covered: ten initial invalid/missing-token variants, eight owner-policy denials, forged owner-claim replacement, query-token rejection, required/control-character name validation, empty and populated dashboards, owned/foreign home isolation, exact nested response fields, device projection, ordering, queued/sent offline expiry and unchanged completed commands. Exact persisted command rows and nine-table snapshots are checked; repeated dashboard reads preserve settled state. Added raw-claim casing, audience and duplicate-header cases pass both targets. Rust uses a loopback-only TLS listener, dedicated pinned HTTPS client, real signature validation and advisory-lock PostgreSQL transactions. Valid home creation remains explicitly501; no create-operation parity is credited. Independent review corrections are verified; precise10s expiry boundary lacks a dedicated test.

Measured application coverage: **480/15,840 lines;86/1,298 branches**. Reconciled cumulative source-line union: **2,559/15,840**, increased193lines, recorded in this run's `source-line-union.json`; branches are not summed. Initial preparation is excluded; measured fixture execution is included. This establishes bounded access/dashboard evidence, raising the operation ledger from32to34of101; it does not establish full SmartHome or backend coverage. Rust33tests pass/6ignored; Clippy warnings-denied and formatting pass. Failed earlier paired attempts stopped before Rust HTTP tests because PowerShell preserved an empty Admin environment variable; the runner now removes absent configuration via NullString and restores original environment values. All owned containers and evidence are retained and stopped.

Remaining SmartHome gaps: live online/fresh/stale boundaries, online command_timeout and100-command limit, owner bootstrap/races, insecure transport/forwarding/rate limits, exact clock boundaries, metadata rollover/failures, additional JWT shapes/algorithms, model-binding/error variants, home creation/enrollment, hub/agent protocol and device commands. TLS handshakes are sequential with bounded timeout and intended only for the isolated contract host. Next coherent slice: extend the same shared dashboard suite with online freshness, command timeout and result-limit cases against .NET first. Full migration remains incomplete; continuation remains active.

# Backend API migration coverage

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


Latest logout gate: **37 identical shared HTTP cases pass .NET then Rust** in
`oidc-http-parity-3c4d9db231aa4db0ae0df867f84999d7`; reference-only37 passed first
in `oidc-http-parity-0deb90efdbdf4c4ea4a2307249f1bdd9`. Thirteen added cases verify
header precedence over form tokens (including rejection for an empty header),
duplicates, foreign-browser tokens and JSON/text/no-body handling. Non-form bodies
do not bind redirect fields. Measured scope is56/15,830 lines and32/1,290 branches,
up from30 branches. The56 covered source-line keys are identical to the previous
logout pair; aggregate union stays2,261/15,830. Branches are never added across runs.
Multipart remains501, as do authenticated and registered external-client flows;
malformed/oversized forms, unusual media parameters, duplicate cookies, restart
and production hosting remain explicit gaps. Operation count stays30/100.

Prior logout slice: **24 shared HTTP cases pass .NET then Rust**, run
`oidc-http-parity-a0a83e6c679141c1b78ba7e759f26a09`. Actual Razor, antiforgery and
Bearer authentication exposed and then verified fixes for GET500 (Identity layout
services absent), POST500 (unsupported Bearer sign-out), lost hidden redirect fields
and attacker-supplied duplicate antiforgery fields. Tests cover local/unsafe redirects,
per-key form precedence, missing/forged/cross-browser tokens, replay, HTML escaping
and unsupported methods. No bearer revocation or relying-party sign-out is claimed.
Measured scope56/15,830 lines30/1,290 branches includes fixture execution.
Rust support is anonymous URL-encoded confirmation only and explicitly loopback-gated.
Registered external redirects and Authorization requests return501; multipart/header
antiforgery, duplicate cookies, restart behavior and full Startup remain gaps.
Operation count stays30/100 until the broader logout workflows are verified.
Fresh OIDC176 and metadata27 regressions pass both runtimes in
`oidc-http-parity-0c3f41278ca84dcab158bcac32a56aac` and
`oidc-http-parity-a3ecc7dbb1ae4ffbaf46c7c7650c2957`.
Older measurements using15,825 lines/1,278 branches are historical: the corrected
controller changed the denominator and source positions. Do not mix those positions
with fresh controller coverage or add branch counts across runs.
Current reconciled paired source-line union is **2,261/15,830**, manifest in the
final logout run's `source-line-union.json`. The reconciliation reproduced the old
2,218 union, removed old AuthorizationController positions and added the three
fresh paired reports above, preserving earlier repository/service exclusions.

Latest Check gate: **122 identical cases pass .NET then Rust** in
`oidc-http-parity-720adfc0170d4b44aae697428a95b482`. Eight additional cases test
public/confidential cached clients, expiring/persistent records and valid/invalid
redirects through both GET and POST. Exact Redis PEXPIRETIME is preserved after
each request, alongside all SQL columns and Redis values/key membership. Only
fresh fixture-owned records receive initial expiry settings. Scope remains
493/15,825 lines and 106/1,278 branches including fixtures; operation count and
aggregate source-line union are unchanged. Actual expiry races remain untested.
The Redis-only configuration independently passes 97/97 cases on both runtimes in
`oidc-http-parity-490119129ea04dd291e04f021d161dfc`, with no skipped cases;
measured scope is 291/15,825 lines and 101/1,278 branches including fixtures.

Latest Check gate: **114 identical cases pass .NET then Rust** in
`oidc-http-parity-f68fa80d80dd4da3a3f1d3ceea61eaf3`. The 19 registered-client
redirect/precedence scenarios run both GET and POST, preserving all SQL columns
and Redis bytes after each. Four additional cases verify repeated/concurrent
four-request reads for public/confidential clients, responses and controlled
backend calls. Concurrent mutation remains a gap. Measured scope stays
493/15,825 lines and 106/1,278 branches including fixtures; the aggregate source-line
union is not recomputed and operation count stays 30/100.

Source inventory: 2026-12-02. Scope is current `passiwebapi`, `OpenIDC`, server-side `WebApp`, and `mailler/backend-dotnet/Mailler.Api`; excludes mobile/frontend assets, archived audit copies, and `codex-upstream`. Graph search includes archived copies, so the route inventory below was checked against current controller and startup files.

Latest token checkpoint: **57 identical shared HTTP cases pass both runtimes** in
`oidc-http-parity-ec98422ff81145a5be5d26a9921e0b83`. Bounded operations30/100;
historical pre-logout paired source-line union **2,218/15,825**, manifest in registered-client run ae1432c3d99f4d4482afdc51342d59cb's
`source-line-union.json`. Earlier checkpoints below are historical.
Token scope438/15,825 lines134/1,278 branches includes fixture execution.
Refresh handler/store100% measured line/branch; code handler100%/94.44%;
Token action95.23%/93.33%. Branch measurements are never added across runs.
Cases verify exact signed JWTs, scope claims, code/refresh expiry, replay/concurrency,
Basic/form parsing, validation order, rotated30day records and all retained Redis
bytes. Fresh fixture client IDs and raw MGET snapshots preserve prior reference data.
Another16 registered-client token cases pass both runtimes in
`oidc-http-parity-ae1432c3d99f4d4482afdc51342d59cb`, covering PostgreSQL fallback
and Redis precedence without SQL/audit or cache changes. Check PostgreSQL fallback
is now verified in 110 identical cases in `oidc-http-parity-b273af417d3849b2aba2e536350b9eab`.
The 19 added cases establish public/confidential type mapping, redirect boundaries,
Redis precedence and raw-null fallback. All cases compare complete registered-client
rows including audit timestamps and retained Redis values/key membership before/after.
The earlier 91-case run did not establish Redis precedence or SQL preservation.
Measured scope remains 493/15,825 lines and 106/1,278 branches; fixture execution is
included. Operation count remains 30/100 and the aggregate union is not recomputed.
Database outages/concurrent changes, cache expiration races and broader historical
payload formats remain gaps. Reserved claim collisions, malformed stored DTOs, broader MVC media/charset
limits and production Startup remain explicit gaps.

Latest metadata checkpoint (2026-12-03): **27 identical shared cases pass on .NET
and Rust**, evidence `oidc-http-parity-d45d55c7ca994f529a8177322b7b7a63`. These
exercise the production Discovery/Jwks actions and real TokenService, not the JWT
metadata helper. Bounded coverage now includes29/100 attributed operations; the
full backend remains incomplete. Publication is explicitly gated to synthetic local
configuration and exactly one designated RSA public key, not the full trust set.

Measured scope is110/15,825 lines and14/1,278 branches. Discovery/Jwks actions reach
100%; GetJsonWebKeySet reaches74.07% lines and40% branches. Coverage includes
fixture token generation used to verify published keys. X509, null-kid fallback,
unsupported keys and production Startup remain gaps. Advertising token/login/logout
URLs does not establish those workflows as migrated. Reference27 gate:
`oidc-http-parity-be608e21733a47a8909df157ef0bbe87`.

Current reconciled paired source-line union is **1,949/15,825**, with the source/report
manifest in `oidc-http-parity-d45d55c7ca994f529a8177322b7b7a63/source-line-union.json`.
It excludes changed client repository/service files from historical reports, restores
only current-source hits, and never sums branch counts. Scope includes fixture
execution across five assemblies and excludes WebApp/mail. Rust22 ordinary tests
pass; six live-store checks remain explicitly ignored outside their isolated runner.

Prior Check checkpoint (2026-12-03): **89 identical shared cases pass on .NET and
Rust**, evidence `oidc-http-parity-dca724bedc854ffab8691854018070ed`. GET/POST Check
bring bounded operation coverage to27/100. Actual Redis-backed client lookup and
authorization-code storage, real certificates/proof, and controlled HTTP dependencies
cover issuance, expiry timestamps/TTL, replay, independent concurrency and errors.
Only explicitly asserted new authorization-code keys may be added; all prior bytes
are preserved. This selected host is not full production Startup or a complete login
flow through the real device backend and token exchange.

Measured .NET scope: **291/15,825 lines;101/1,278 branches**. Check reaches94/96
lines and31/34 branches; RedirectUriHelper22/23 lines and32/34 branches.
AuthorizationCodeStore creation reaches100%; consumption remains unexecuted here.
The null transport-content fallback and logging-only null RedirectUris branch remain
unexecuted. PostgreSQL client fallback, wider URI/JSON/PEM parsing and transport
errors remain gaps. Twenty additional cases validate every recognized JSON field
before replacement, last case-insensitive alias precedence, primitive conversions,
and failures for invalid unused integer/date fields. They strengthen input coverage
without changing the measured line/branch totals. Rust now uses ordered DTO parsing.

The initial pair `oidc-http-parity-1fbbd465b7cb48dbb18230221f920242` passed.NET69
but failed21 Rust cases: strict PEM wrapping rejected valid unwrapped Base64.
Decoding the certificate's Base64 into DER fixed the cause; all69 now pass without
changing assertions. Expired session timestamps are ignored by legacy Check;
certificate dates and server-stored challenge signatures are checked. Repeated proofs
issue distinct retained codes. These observations do not establish session expiry
enforcement, replay prevention or certificate trust-chain policy.

Latest regression pairs: Login52 `f86310dc0d474d81af9be4b453178be5`, OIDC176
`17b26de6015341509a27577da9245758`, public109 `91dd281e3d834f27b90033344aa0e13e`,
Default clients231 `7030875ac8d049bd939fe39d48e61a06`. These ran after the shared
transport refactor with invalid inherited opt-in settings to verify isolation.

Prior Check reconciled source-line union is **1,905/15,825**, with its source/report
manifest in `oidc-http-parity-c7714499ae7246d9abd5ff9ed7995def/source-line-union.json`.
It excludes changed client repository/service files from historical reports and
reintroduces only current-source hits. Branch counts are not added. The five-assembly
scope includes fixture execution and excludes WebApp/mail. Rust21 ordinary checks
pass; six live-store checks remain explicitly ignored in this focused run.

Prior login checkpoint (2026-12-03): **52 identical shared cases pass on .NET and
Rust**, evidence `oidc-http-parity-26179d2071ca4649968e83fd44affcc5`. GET/POST login
bring bounded operation coverage to25/100. This uses a guarded loopback transport;
production outbound login and the full backend remain incomplete.

Measured .NET scope: **157/15,825 lines; 43/1,278 branches**. Login itself reaches
41/42 instrumented lines and9/10 branches; the null transport-content branch remains
unexecuted. Selected host uses the real controller, transport and random generator.
Tests cover ignored bodies/auth headers, query defaults/duplicates/casing, generated
challenge consistency,10-attempt exhaustion, stable retry requests, error coercion,
case-insensitive backend properties, eager duplicate validation, malformed/empty
success, output negotiation and route/method handling. Real backend device services
are replaced only at the HTTP dependency boundary by an owned recording listener.

Prior login reconciled source-line union: **1,737/15,825**. The manifest in the login
pair directory lists all reports and excludes RegisteredClientRepository.cs and
RegisteredClientService.cs from pre-fix reports before adding current-source hits.
No shifted source lines are merged for those files. Other production source positions
are unchanged across these checkpoints. Scope includes fixture execution across five
assemblies, excludes WebApp/mail, and does not sum branch counts.

Regression evidence: OIDC176 pair `oidc-http-parity-6d8c9b152eb4432c8ddd89d67bfb50be`
(170/15,825 lines;51/1,278 branches), public109 pair
`http-parity-d5130fb3c8404885b171e305e487d373` (39/15,825 lines;14/1,278 branches).
Both ran with invalid inherited login URLs and passed, verifying harness isolation.
Rust18 ordinary tests pass; six explicit live-store tests remain intentionally
ignored in this focused run. Config rejection and cancellation of a hung real socket
are supplemental Rust checks, not shared HTTP endpoint coverage. Clippy/format pass.

Login gaps: real production Startup, transport failure/timeouts, redirects/TLS/proxy,
compression/charset conversion, bodies over1MiB, permissive Newtonsoft JSON syntax,
depth and floating-point formatting, broader HTML entity malformed grammar, and exact
random-number distribution. No database or email/push/device side effects occur here.
The next check endpoint reference uses separate real synthetic Redis and is not yet
counted as paired parity. Original52 reference expectation corrections are retained
in `oidc-http-parity-1d8d4f2af6374a1d8819152076c245be`; final reference52 passed
`oidc-http-parity-5e4bb6cf4feb4503bda4bb9132a329ec`.

Prior client checkpoint (2026-12-03): the authorized .NET concurrent update/rotation
fix is verified. **231 shared cases (50 list + 88 creation + 56 update + 37 rotation)
pass on .NET and Rust under all four caller-policy configurations**, zero skipped.
Bounded parity covers 23/100 operations; the full backend remains incomplete.

| Policy | Evidence (`BackendContractTests/TestResults/`) | .NET lines | .NET branches |
| --- | --- | --- | --- |
| Default | `oidc-http-parity-3351542d9e264232905810a011fd7cdd` | 411/15,825 | 82/1,278 |
| Configured | `oidc-http-parity-b83fae028dba409db605c338be9963d1` | 411/15,825 | 82/1,278 |
| Whitespace fallback | `oidc-http-parity-8a7cc8b6eaed49ca8e165a9aaeebdbbb` | 411/15,825 | 82/1,278 |
| Comma-only denies all | `oidc-http-parity-7fede980036b4b4684c789b0f90d6e86` | 237/15,825 | 16/1,278 |

A separate .NET-only real PostgreSQL row-lock regression forces both detached reads
before writing in both queue orders: **2/2 pass**, evidence
`oidc-http-parity-4ca338f5f33d43b8aaf1a358463d9864`, 334/15,825 lines and 42/1,278
branches. Recorded SQL modifies only details or the secret hash, plus UpdatedAt.
Both final states preserve new metadata and the returned secret hash, reject the
old secret, and preserve unrelated rows. These two tests supplement shared parity;
the portable cases do not impose database connection counts or forced scheduling.
Internal OpenIDCTests also pass 119/119, with two existing build warnings.

The prior 1,610/15,814 source-line union is **historical**, retained with
`oidc-http-parity-9ad408484904447190084230d1666768`. Repository source positions and
the denominator changed; no current union is claimed by merging shifted line numbers.
Current measurements above cover five assemblies and include fixture migration/seeding;
WebApp/mail are excluded. Branch counts are separate, never added across runs.

Original failing diagnostic `oidc-http-parity-15b9817453494723b6c76327899ed4ab` is
retained. The user authorized fixing .NET rather than preserving its stale full-row
write. Separate repository operations now update only their owned columns. Rust
already used selective writes and needed no production change for this correction.

Remaining gaps include actual token exchange with old/new rotated secrets, deletion,
encoded-slash historical IDs, external changes between lookup/write, deletion races,
database faults/reconnection/TLS and full Startup. Same-operation last-writer-wins and
application-clock audit ordering are unchanged. No deployment or real notifications.

The following checkpoints are historical and their pending items may be superseded
by the current checkpoint above.

Previous update checkpoint:
Latest update increment: **194 shared cases (50 list + 88 creation + 56 update)
pass on .NET and Rust in all four caller-policy configurations**, zero skipped.
PUT `/openidc/api/clients/{clientId}` brings bounded parity to **22/100 operations**.
Source-line union is **1,597/15,814**; the manifest is retained with the Default run.
Five-assembly scope includes fixture migration/seeding; no branch summation.

| Policy | Evidence (`BackendContractTests/TestResults/`) | .NET lines | .NET branches |
| --- | --- | --- | --- |
| Default | `oidc-http-parity-034272a69f474d4bab48a60249cb1fbd` | 381/15,814 | 76/1,278 |
| Configured | `oidc-http-parity-ed58e154264847a7b1861dc17fd152b8` | 381/15,814 | 76/1,278 |
| Whitespace fallback | `oidc-http-parity-fec0c95d7ad64387a4c40ee93264de3e` | 381/15,814 | 76/1,278 |
| Comma-only denies all | `oidc-http-parity-ae8cc63e0950444da2cf0840ebbb9ae0` | 235/15,814 | 16/1,278 |

| Update path method | Lines | Branches (Default) |
| --- | --- | --- |
| ClientsController.Update action | 1/1 | none instrumented |
| ClientsController.OkOrNotFound | 1/1 | 2/2 |
| RegisteredClientService.UpdateAsync | 11/12 | 3/4 |
| RegisteredClientService.FindOwnedAsync | 7/7 | 6/6 |
| RegisteredClientRepository.FindByClientIdAsync | 5/5 | none instrumented |
| RegisteredClientRepository.UpdateAsync | 6/6 | none instrumented |

The unexecuted null-request throw is blocked by MVC binding. Shared assertions cover
exact owner/identifier matching, no existence disclosure, lookup before business
validation, immutable fields and hash preservation, UTC modification times, replay,
independent-owner concurrency, quota-independent updates, normalization/boundaries,
wrongly typed unknown fields, media/negotiation, route casing, trailing slash,
percent-decoded unreserved/literal-percent identifiers and full unrelated snapshots.

Explicit remaining gaps include encoded-slash historical IDs, same-row update versus
rotation races, external changes between lookup/write, deletion races, database
faults/reconnection/TLS and full Startup. A fixture row-lock barrier requiring two
blocked database backends would impose the .NET connection architecture on Rust,
so it was not used as a portable HTTP contract. No broad race outcome assertion is
claimed as coverage. Rotation and deletion are not yet verified.

Previous creation checkpoint:
Latest client-management increment: **138 shared cases (50 list + 88 creation)
pass on .NET and Rust under all four caller-policy configurations**, zero skipped.
These are 138 cases repeated across configurations, not 552 distinct cases.
GET and POST `/openidc/api/clients` bring bounded parity to **21/100 operations**.
The full backend remains incomplete; update reference tests are being established.

| Policy | Evidence (`BackendContractTests/TestResults/`) | .NET lines | .NET branches |
| --- | --- | --- | --- |
| Default | `oidc-http-parity-984ec883ba3946b88b7118db8801c0ed` | 348/15,814 | 65/1,278 |
| Configured | `oidc-http-parity-194aee041ee348c7b3f80fea8ce517bd` | 348/15,814 | 65/1,278 |
| Whitespace fallback | `oidc-http-parity-54e8213192a646dc98ad5e1977373fe4` | 348/15,814 | 65/1,278 |
| Comma-only denies all | `oidc-http-parity-5aa3c2f68ef049359e62653516450abf` | 232/15,814 | 16/1,278 |

Measured source-line union is **1,564/15,814** across these and preceding paired
OIDC/store/API/SignupCode reports. The manifest is retained with the Default run.
Scope remains five assemblies and includes fixture migration/seeding execution;
WebApp and mail are excluded. Branch measurements are separate, not summed.

| Creation path method | Lines | Branches (Default) |
| --- | --- | --- |
| ClientsController.Create action | 1/1 | none instrumented |
| ClientsController.Run | 12/12 | 2/2 |
| RegisteredClientService.CreateAsync | 27/28 | 13/14 |
| RegisteredClientService.ValidateDisplayName | 8/8 | 6/6 |
| RegisteredClientService.ValidateRedirectUris | 25/25 | 22/22 |
| RegisteredClientRepository.CountByOwnerAsync | 5/5 | none instrumented |
| RegisteredClientRepository.AddAsync | 6/6 | none instrumented |

Creation tests assert full persistent effects and unrelated-row preservation:
owner/type/name/URI normalization, identifier entropy shape, web-only one-time
secret and stored SHA256 hash, app null secret, UTC response/storage precision,
redacted subsequent GET, replay creating distinct clients, independent-owner
concurrency, quota 19-to-20 and rejection at 20. They freeze authentication versus
body-binding versus caller/owner/business-validation ordering, malformed input,
media/UTF16, duplicate fields, UTF16 lengths, URI count/deduplication and URI policy.
URI boundaries include fullwidth hosts, IPv4 shorthand, exact IPv6 compatible and
mapped loopback, fragments, percent hosts, controls, backslashes and empty authority.

CreateAsync's null-request throw (line72) is unreachable through the exercised MVC
pipeline because binding rejects null first. Exact framework binding diagnostic
text is not asserted except the empty-body message; error field keys/envelope are.
All possible System.Uri inputs, near-quota same-owner races, database outages,
reconnection/TLS and full Startup/CORS remain unverified. Reference count+insert is
non-atomic; no strict concurrent quota guarantee is claimed. Update/rotation/delete
remain outside verified endpoint parity. Isolated containers and failed reference
expectation evidence are retained; no production requests or cleanup deletion.

Previous registered-client list checkpoint:
Latest registered-client list increment: **50 identical shared cases pass on .NET
and Rust under each of four caller-policy configurations**, zero skipped. These are
50 cases repeated across configurations, not 200 distinct cases. GET
`/openidc/api/clients` brings bounded functional parity to **20/100 operations**.
The full backend remains incomplete.

Paired evidence (`BackendContractTests/TestResults/`):

| Policy | Evidence | .NET lines | .NET branches |
| --- | --- | --- | --- |
| Default | `oidc-http-parity-783fe0d7562b40d29e30a7cfe6898617` | 265/15,814 | 24/1,278 |
| Configured | `oidc-http-parity-df0f4e93004942e1a015714a56469706` | 265/15,814 | 24/1,278 |
| Whitespace fallback | `oidc-http-parity-ba62d1fbc130458d9e30cac2136827fc` | 265/15,814 | 24/1,278 |
| Comma-only denies all | `oidc-http-parity-3e9fa50f05cc4369b66c40997472836b` | 228/15,814 | 16/1,278 |

The five-assembly scope includes fixture execution, including the actual Identity
migration and seeding; those executed lines do not establish endpoint parity.
Source-line union with the prior OIDC, store/API and enabled SignupCode reports is
**1,481/15,814**, keyed by assembly + filename + line with nonzero hits. The union
manifest is retained in the Default evidence directory. Branch totals are separate.

| List path method | Lines | Branches (Default configuration) |
| --- | --- | --- |
| ClientsController.List | 1/1 | none instrumented |
| ClientsController.IsTrustedCaller | 9/9 | 5/6 |
| ClientsController.Owner | 1/1 | 5/6 |
| ClientsController.Run | 9/12 | 2/2 |
| RegisteredClientService.ListAsync | 3/3 | none instrumented |
| RegisteredClientService.RequireOwner | 5/5 | 2/2 |
| RegisteredClientService.ToDto | 9/9 | none instrumented |
| RegisteredClientRepository.ListByOwnerAsync | 8/8 | none instrumented |

Tests use actual Bearer middleware, controller, service, repository and a separately
migrated synthetic Identity database. They cover exact caller/owner matching,
mapped-claim precedence, blank owners, 401 challenge versus 403 versus action 401
ProblemDetails, owner isolation, 21-row lists, ordering, DTO secret exclusion,
nullable/historical URI arrays, trimmed fractional timestamps, negotiation,
unbound query/body, method metadata and nine concurrent reads across distinct
owners. Full-table snapshots confirm no mutation by requests.

Configured and fallback policy cases exercise opposite configuration branches;
no cross-report branch union is claimed. The raw-sub fallback remains unreachable
through normal inbound mapping. Run's registration-exception catch is unused by
List. Equal timestamp ordering, PostgreSQL infinity/out-of-range dates, database
outages/retries/reconnection/TLS, full Startup/CORS and arbitrary malformed claims
remain unverified. At this earlier checkpoint, Create/update/rotate/delete were not migrated.
At that checkpoint Rust POST creation was unpublished (404); legacy `Allow: GET, POST` metadata
on unsupported methods is not a claim of working POST behavior.

Previous UserInfo increment: **176 identical OIDC cases pass per runtime**, zero
skipped, including72 new UserInfo cases. Frozen .NET gates:65 in
`oidc-http-parity-332f78390378488c8aca075a6fbc26df` and7 challenge boundaries in
`oidc-http-parity-c90ad3665a3f4a1e9de6fb8f6b69b00c`. Paired evidence:
`oidc-http-parity-ed0e9b1cc37a4d1db383d9496e61df11`.
GET `/openidc/connect/userinfo` has bounded functional parity. POST has only
authentication and missing/malformed-antiforgery rejection coverage; Rust rejects
all authenticated POST requests pending real issuance/DataProtection compatibility.
**19/100 operations have bounded functional parity coverage**; the POST rejection
checks do not add another completed operation. Whole-backend migration is incomplete.

OIDC measurement: **170/15,814 lines and51/1,278 branches** in the five-assembly
scope below, including fixtures. UserInfo itself: **31/31 lines,25/26 branches**.
The remaining subject-fallback branch requires an unmapped raw sub claim; normal
JwtBearer inbound mapping removes that form, and no fabricated principal is used.
Deduplicated source-line union with the prior store/API844 and enabledSignupCode
runs is **1,242/15,814**. Branch measurements are separate and must not be added.

Cases cover subject/name/email precedence and aliases, case sensitivity, nulls,
empty/whitespace subjects, duplicate ordering, outer/nested arrays, role repetition,
custom fields, real authorization, exact challenge diagnostics, signature/issuer/
lifetime failure precedence, joined headers, query-token rejection, route/method
binding, negotiated UTF16/JSON and correlation. Empty signature and unknown-kid
failure precedence were first established against .NET before Rust corrections.
POST invalid-cookie cases have no recognized valid cookie: cryptographic rejection
of a genuine antiforgery cookie/token and successful POST are still unverified.
The separate .NET-only prerequisite test reproduces GET logout500 from a missing
UserManager<IdentityUser> registration with all10 actual compiled Razor views loaded.
It asserts the exact logged exception, empty body, no cookie and no form token:
`oidc-http-parity-0febb8a16f784459b909e12e000f0985`. Its isolated DataProtection
directory and response/log evidence are retained. The prerequisite measures20/15814
lines and12/1278 branches separately; it is not included in paired counts or union.
This selected-host reproduction does not validate full Startup, authenticated token
issuance or Rust logout behavior. No logout POST, persistent business state or real transport
was used. Production Startup/CORS, metadata refresh, actor claims, arbitrary key and
malformed-header/JSON combinations remain outside this bounded slice.

Integrated regression initially stopped on one existing .NET cancellation TTL
assertion:120535ms exceeded its120000ms upper bound (843/844 passed), evidence
`http-parity-792b139ba8994170823d198c82653af8`. The unchanged focused3-case pair then
passed (`http-parity-ca46da7e537f4f1eb8d049f9038764d9`). A Redis server clock step is
a plausible explanation, not a proven root cause. Assertions were not relaxed;
retain this timing failure as a limitation even if the full retry passes.

Full retry passed:176/176 OIDC (`oidc-http-parity-749a115c17f640d9a9cc84402825e4e7`)
and844/844 store/API (`http-parity-38089894411f46d78872cdf6863fa9f9`), plus the
119 OpenIDC internal tests,10 compatibility tests,16 ordinary Rust tests and all
six explicitly enabled Rust live integration tests with .NET cross-store phases.
Clippy and formatting passed. Distinct shared cases total1020 across two configs;
the separately repeated public109 cases are already included in844. All isolated
containers were stopped and retained. Measured line union remains1242/15814.

Previous OpenIDC identity-response increment: **104 identical cases pass per runtime**,
zero skipped, for GET `/openidc/api/userloggedin`. Evidence:
`oidc-http-parity-13227c83562b4bc99557ce9dc10d16eb`. Frozen reference gates were73,
then29 parser cases, then2 metadata-key cases before final paired verification.
The existing store/API suite separately passes844 identical cases per runtime
(`http-parity-73609d68ffbf4b639b92748e211764f1`). These are two configurations of
the shared HTTP test project; only the target base URL changes within each pair.
At that checkpoint18 of100 attributed operations had bounded shared HTTP coverage.

OIDC run measured **126/15,814 lines and26/1,278 branches** in the same five-assembly
scope. Store/API measurement remains1,094/15,814 and156/1,278. Deduplicated source-line
union with store/API and enabled SignupCode is **1,198/15,814** (assembly+filename+line,
nonzero hits); do not add branch totals. WebApp/mail remain outside measured scope.

| OIDC method | Lines | Branches |
| --- | ---: | ---: |
| ApiController.UserLoggedIn | 7/7 | none instrumented |
| TokenService.GenerateAccessToken | 24/24 | 2/2 |
| TokenService.GenerateIdToken | 41/42 | 12/18 |

Token generation runs in the fixture; it does not establish token-issuance endpoint
parity. The reference hosts the actual controller and JwtBearer middleware, fetches
real metadata/JWKS from an isolated loopback helper, and uses fresh synthetic keys.
Rust reads only the same configured public-key snapshot; it never reads private
fixture keys. Full production Startup, combined OIDC/store hosting, CORS, authority refresh/rotation/outages,
X509 trust/certificate dates, other key families, alternate cultures/Unicode numeric
whitespace, general numeric-name formatting, actor claims, every JSON/base64 edge,
exact subsecond lifetime boundaries and arbitrary-key-size policies remain gaps.
No persisted state or outbound transport is involved in this endpoint.

Cases cover anonymous/malformed/expired/future/issuer/signature failures, required
expiration,300s skew, ignored audience with validated JSON types, real TokenService
access/ID tokens, RSA/PSS256/384/512 plus six URI aliases, configured metadata keys,
missing/unknown kid fallback, name/URI mapping and order, duplicate registered claims,
null/array/object/bool names,64-level wire depth, numeric date strings, methods,
negotiation, UTF16, query-token rejection, repeated Authorization and correlation.
Absent explicit complete OIDC trust configuration leaves the Rust route unpublished.

Review-derived parser cases exposed8 Rust discrepancies in
`oidc-http-parity-4a2bc89da58b4db990f8f58e4a621db5`: overdeep nested duplicates,
grouped numeric dates and six algorithm aliases. The frozen assertions now pass.
The actual .NET8.23 reference accepts a metadata-provided512-bit RSA RS256 key;
fixture key size, modulus bytes/top bit and equality were asserted. An initial
expected-rejection assumption failed; no stricter policy was introduced. Both512
and2048 metadata keys authenticate on both implementations. This records legacy
behavior, not a recommended key-generation policy.

Previous SignUp/signup increment: **844 identical cases pass per runtime**, zero skipped,
including47 .NET-first signup cases. Evidence:
`http-parity-b5798c050701444aaefa3d1d7f45123d`; frozen reference47:
`http-parity-c7ce271f4bd248a8876f6ce95d046bfc`. Full OpenIDC/storage regression,
Rust16 ordinary tests, all six explicit live integration tests, Clippy and formatting passed.

Measured scope: **1,094/15,814 lines and156/1,278 branches**, same five assemblies
(passiwebapi, Services, Repos, RedisClient, OpenIDC), including fixture seeding;
WebApp/mail excluded. Source-line union with the earlier enabled SignupCode run is
**1,103/15,814**, keyed by assembly + filename + line with nonzero hits. Do not add
branch totals across configurations. Seventeen of 100 attributed operations now have
bounded shared HTTP coverage; signup is gated on the isolated local recorder.

| Signup method | Lines | Branches |
| --- | ---: | ---: |
| SignUpController.SignUp | 37/37 | 2/2 |
| UserService.PrepareNewUserSignupCode | 19/19 | none instrumented |
| UserService.PrepareSignupCode | 10/10 | none instrumented |
| UserService.SendSignupEmailAsync | 3/3 | none instrumented |
| RandomGenerator.GetNumbersString | 6/6 | none instrumented |
| UserRepository.AddUser | 9/9 | none instrumented |
| UserRepository.AddInvitation | 6/6 | none instrumented |
| UserRepository.IsUsernameTaken | 3/3 | none instrumented |

Tests cover new owners, existing owners with zero invitations, preserved canonical
GUID/device/link/audit state, duplicate-GUID rollback, six-digit code constraints,
SQL-to-recorded-email equality, asynchronous delivery failure after commit, distinct
owners sharing one device, exact/trimmed/permissive Unicode email, 256/257-character
boundaries, null email500, nil GUID, validation, duplicate-property order, methods,
media and negotiation. No real email, push, devices or deletion of rows was involved.

AddInvitation's6/6 lines do **not** prove invitation replacement: its removal query
had zero rows in every authorized case. Old-invitation replacement and same-email
concurrency remain untested under the explicit no-deletion constraint. SMTP delivery,
shutdown guarantees, random-source failure/distribution, transient retries, ambiguous
commits, duplicate device ordering and production hosting remain unverified.

The first full paired attempt found two existing authorization audit-clock failures:
`http-parity-d1541345f63246d2a1bf6449e6948333` (.NET844 pass, Rust842 pass). .NET uses
the application clock; Rust incorrectly used the database clock. All30 migrated
SQL audit writes now bind application UTC while preserving guards and ordering.
Unchanged authorization6 cases passed both targets in
`http-parity-86e4c2a5a7cc414796c1ec8f18d6d168`, followed by the full844 pass above.
A supplementary historical-device fixture now uses an explicitly historical
application timestamp and a stricter advancement assertion. Its initially missed
third INSERT binding was corrected; failure logs remain under TestResults.
Wall-clock jumps and exact sub-microsecond audit timing remain outside the guarantee.

Previous SignUp/confirm increment: **797 identical cases pass per runtime**, zero skipped,
including 59 confirmation cases frozen against .NET before Rust verification.
Evidence: `http-parity-942badb54e024366a19abc6274e83160`; corrected fixture reference:
`http-parity-9f379c58421b4c4399dd4b8a278dfe0b`. Full storage/OpenIDC regression,
Rust ordinary tests, Clippy and formatting passed.

Measured scope: **1,004/15,814 lines and 154/1,278 branches**, across passiwebapi,
Services, Repos, RedisClient and OpenIDC, including fixture seeding; WebApp/mail
excluded. Union with the earlier enabled SignupCode run is **1,013/15,814 lines**
(assembly + filename + line with nonzero hits). Branch counts are not additive.
Sixteen of 99 attributed operations have bounded shared HTTP coverage.

| Confirmation method | Lines | Branches |
| --- | ---: | ---: |
| SignUpController.Confirm | 27/27 | 6/6 |
| UserService.ConfirmUser | 4/4 | none instrumented |
| UserRepository.ConfirmInvitation | 25/27 | 3/4 |
| UserRepository.IncreaseFailedRetryCount | 8/8 | 4/4 |
| CertValidator.ValidateCertificate(string,email) | 10/11 | 7/8 |

Cases cover rollback of failed attempts and enrollment, required/binding/media errors,
exact email/code matching, nullable/boundary attempts, issuer/date validation, RSA/EC,
canonical GUID adoption and formats, replay, duplicate certificate rollback, existing
primary/device/link audit preservation, confirmed-first duplicate selection, and three
concurrent distinct owners sharing one device. Same cases and assertions ran on both
servers by changing only base URL. No mail, push or real device actions occurred.

Gaps: invitation disappearing between lookups, native certificate loader returning
null, same-owner/same-invitation races and stale tracked snapshots, arbitrary physical
duplicate ordering, unusual GUID X syntax, broader ASN.1/native parser equivalence,
other OS/timezone/DST configurations, exact clock instants, provider retries/outages,
ambiguous commits and production Startup. No full enrollment or backend parity claim.

Previous SignUp/Code increment: default full suite **738 identical cases per runtime**,
enabled focused suite **66 identical cases per runtime**, all pass with zero skipped.
The66 new cases were first frozen against .NET in both configurations. Measurements:

| Configuration and suite | Lines | Branches |
| --- | ---: | ---: |
| DoNotSendMail=false, full API suite | 898/15,814 | 128/1,278 |
| DoNotSendMail=true, SignupCodeHttp | 354/15,814 | 19/1,278 |

Deduplicated source-line union is **908/15,814**, keyed by assembly, source filename
and line number with any nonzero hit. Branch totals above are separate measurements,
not added: Cobertura does not identify which partial branch paths overlap.
Code method lines: false4/9, true8/9, union9/9; its two configuration arms are both
tested (each report1/2 branches). GetCode true4/4 lines, no instrumented branches.
Fifteen of99 attributed operations now have bounded shared HTTP coverage.
Same five-assembly scope includes fixture seeding and excludes WebApp/mail.
Rust16 ordinary tests, Clippy and formatting pass. Read-only eligibility, latestID,
null/empty results, optional/permissive email, nullable GUID, duplicate JSON and
negotiated strings are covered. Invalid/empty configuration differs at startup versus
request handling; concurrent mutation, dependency failures and production hosting
remain gaps. No signup/confirmation/email/delete endpoint was invoked in that increment.
Evidence: `http-parity-e4599c78b1754e3c9158d12e899c1d4b` (false),
`http-parity-2c8eb62076714056864199efef42a3a9` (true).

Previous SignUp/check increment: **894/15,814 lines and 127/1,278 branches** in the
same five-assembly scope (fixture seeding included, WebApp/mail excluded).
Check: 6/6 lines, 2/2 branches; ValidateConfirmationCode: 4/4 lines, 2/2 instrumented
branches. All 672 identical cases pass on both runtimes, zero skipped; ordinary
Rust tests, formatting and Clippy pass. Full storage/OpenIDC regression passed
immediately before this read-only increment (renewal evidence in the task log).
Exact matching, username-only trim, nullable/min/max attempt counts, ignored age/
Delete flags, first matching duplicate and persistent nonmutation are covered.
Arbitrary duplicate physical ordering, concurrent mutations, dependency failures
and production startup remain gaps. Signup/confirmation/deletion were unported at that increment.
Previous certificate-renewal increment: **877/15,814 lines and 123/1,278 branches**
in the five instrumented assemblies; fixture seeding included, WebApp/mail excluded.
All 630 shared cases pass on both runtimes, zero skipped; full storage/OpenIDC
regression, Rust tests, formatting and Clippy pass.

| Renewal method | Lines | Branches |
| --- | ---: | ---: |
| UpdatePublicCert | 22/22 | 1/2 |
| AddCertificate | 26/27 | 3/4 |
| CertificatesService.UpdateCertificate | 5/5 | none instrumented |
| CertValidator.ValidateCertificate (renewal overload) | 14/15 | 7/8 |
| ValidateCertificateChain | 7/7 | 2/2 |

Missing branches concern the parent disappearing between lookups and a native
certificate loader returning null (it throws). The string/email validation overload
is not covered by renewal. RSA/EC child, proof text, issuer selection, Unicode,
local-time boundaries, replay/constraint rollback and concurrent device reuse pass.
Windows FLE +02:00 local certificate dates are compared with UtcNow in the reference;
this existing behavior is preserved. Native parser/name equivalence remains bounded:
T61/other ASN.1 names, duplicate issuer-alt extensions, pre-1970/noncanonical DER,
PEM/trailing child, EC parent, other OS/timezone/DST configurations and transient
failures remain gaps. First paired run caught BMPString emoji rejection; strict
UTF16BE decoding fixed it, and all unchanged cases passed on rerun. Failed evidence:
`http-parity-75fc1b0c1fdd4947a38fa61ab5233a60`.
Previous Token/update increment: **790/15,814 lines and 109/1,278 branches** in the
same five-assembly scope (fixture seeding included; WebApp/mail excluded).
UpdateToken: 13/13 lines, no instrumented branches. UpdateNotificationToken:
25/25 lines and 4/4 instrumented branches. All 576 shared cases pass on both
runtimes, zero skipped; full storage/OpenIDC regression, Rust tests, formatting
and Clippy pass. These method measurements do not measure all provider retry paths.
Token lookup/rename, immutable existing platform, replay audit, rollback on conflicts
and length errors, and four simultaneous identical inserts are covered. Transient
failures/ambiguous commits, unordered ambiguous matches, differing concurrent
updates, pooling/admission and production hosting remain gaps.
Previous Certificate/Public increment: **742/15,814 lines and 105/1,278 branches**
in the same five-assembly scope, including fixture seeding and excluding WebApp/mail.
All 537 shared cases pass on both runtimes, zero skipped. Public certificate
ownership, nullable values, query binding, default DTO fields, formatting and
nonmutation are covered. PublicCert: 7/7 lines, 2/2 branches; GetUserCertificate: 4/4 lines, no instrumented branches. Concurrent mutation and dependency errors remain gaps.
An existing relative Redis TTL assertion observed a 35 ms increase; it now checks
exact absolute expiry (PEXPIRETIME), detecting renewal without a monotonic-clock
assumption. Failed-run evidence is retained in `http-parity-9d2c1c9f57f74539bd19e1e8e68a63f6`.
Previous Devices increment: **722/15,814 lines and 103/1,278 branches** in the same
five-assembly scope. Devices action: 12/12 lines, no instrumented branches.
GetAccountDevices: 7/7 lines, no instrumented branches. GetUserByAccount: 11/11
lines, 2/2 branches. All 501 shared cases pass on both runtimes with no skips;
Rust tests, formatting and Clippy pass. Equal device creation-time ordering,
concurrent account/certificate/device mutation and production authentication remain
explicit gaps. NULL device identifiers cannot be seeded under the required schema.

Previous Start increment: **689/15,814 lines and 100/1,278 branches** in the five
instrumented assemblies, including fixture seeding and excluding WebApp/mail.
Start action: 48/48 lines, 16/16 branches. GetDeviceDisplayName: 9/9 lines, 4/4
branches. Unlink Issue: 15/15 lines, no instrumented branches. GetUser: 8/8 lines;
IsUsernameTaken: 3/3 lines; neither has instrumented branches. GetRegisteredDevices:
15/15 lines, 7/8 branches; the null linked-device navigation branch cannot be reached
through the current required FK and eager-loading path. These figures do not imply
full login, notification delivery or backend replacement coverage.

Start gaps include production Firebase, filesystem delivery failure, account/device
mutation races and cross-store recovery. Distinct devices sharing one nonnull token
are blocked by the current unique notification-token index; tests retain that
constraint. Full regression passed with 455 identical HTTP cases, zero skipped,
and the existing internal/store suites. A separate clean test-project rebuild
confirmed 13 existing host-deprecation/nullable warnings (ASPDEPR004, ASPDEPR008,
CS8604); no warning originates in the new Start fixture.

## Counting and evidence

Count an explicitly attributed HTTP method plus route template as one operation. GET and POST on the same path count separately; path casing/query variants and individual scenarios do not add operations. Under this definition the current source declares **101 controller operations**: Passi API 31, OpenIDC 17, WebApp 34, mail API 19. This is a bounded source inventory, not a complete runtime endpoint count: conventional MVC aliases, middleware endpoints, authentication callbacks, health/Swagger/static routes, MCP and SignalR are listed separately below. It does not imply all deployments expose all four services.

Inventory correction (2026-12-03): source recount includes HomeEnrollmentController POST `/passiapi/api/smarthome/agent/homes/{homeId:guid}/enroll`, previously omitted. Current denominator101; historical100 denominators below remain historical. That historical unverified status is superseded by the later enrollment checkpoint (35 to36); it is already included in the current69-operation credit.

Inventory correction (2026-12-02): earlier totals of 99 omitted POST `/openidc/connect/logout` (`AuthorizationController.LogoutPost`). Historical figures below retain their original inventory denominator; the current denominator is 100. Logout now has the bounded24-case anonymous confirmation evidence above; broader workflows remain incomplete.

Historical eighteen-operation checkpoint (superseded by29 bounded operations above): GET Status, Service/Time, Auth/check, Auth/Cancel, Auth/session and POST Auth/SyncAccounts, Auth/GetActiveSession, Auth/Authorize, Auth/Start, Auth/Devices, GET Certificate/Public and POST Token/update, Certificate/UpdatePublicCert, SignUp/check, SignUp/Code, SignUp/confirm and SignUp/signup under /passiapi/api, plus GET /openidc/api/userloggedin in its separate104-case OIDC pair. The latest store/API default-configuration identical suite has 844 cases (109 public, 71 Check/Cancel, 34 session retrieval, 47 synchronization, 73 active-session polling, 60 authorization, 61 Start, 46 device-list, 36 public-certificate, 39 token-update, 54 certificate-renewal, 42 signup-check, 66 signup-code, 59 signup-confirmation and 47 signup cases). The enabled signup-code configuration separately passes the same 66 signup-code cases on each server. Evidence: `BackendContractTests/TestResults/http-parity-b5798c050701444aaefa3d1d7f45123d` and `http-parity-2c8eb62076714056864199efef42a3a9`. The selected-controller Kestrel host uses real repositories and correlation/error middleware, with isolated PostgreSQL/Redis; full production Startup is not exercised. Auth routes require explicit Rust store configuration. Start and signup additionally require the guarded local recorder; production push/email delivery is unimplemented. Unported routes return 404.

Redis codecs/atomic consumption, five PostgreSQL persistence tables, and session repository workflows have separate shared fixtures and real isolated-store interoperability tests. These establish internal compatibility, **not HTTP coverage** of login, signup, token issuance, device enrollment, authorization policy, or production hosting. The public HTTP run measured 39 of 15,814 lines and 14 of 1,278 branches across five selected assemblies, including uncovered code. The two public controllers and correlation middleware each measured 100% within that run. This small-slice report is not repository-wide backend coverage; no coverage percentage should be inferred from passing test counts.

## Explicit controller operation inventory

Paths below include each service's startup prefix. A method applies to every comma-separated suffix in its row unless stated otherwise. The historical bounded31-operation checkpoint comprises17 Passi API operations and14 OpenIDC operations: userloggedin, GET/POST userinfo, four client operations, GET/POST login, GET/POST Check, GET discovery/JWKS and POST token. POST userinfo now includes a successful authenticated/CSRF workflow. Logout has extensive partial HTTP evidence above but remains outside this conservative operation credit. Remaining operations and production-hosting gaps remain open.

| Service / base | Operations | Count |
| --- | --- | ---: |
| `/passiapi/api/Status` | GET base | 1 |
| `/passiapi/api/Service` | GET `/Time` | 1 |
| `/passiapi/api/Admin` | GET `/Logout`, `/GetUsers` | 2 |
| `/passiapi/api/Auth` | GET `/Cancel`, `/check`, `/session`; DELETE `/Delete`; POST `/Start`, `/Authorize`, `/GetActiveSession`, `/SyncAccounts`, `/Devices`, `/DeleteDevice`, `/UnlinkDevice` | 11 |
| `/passiapi/api/Certificate` | GET `/Public`; POST `/UpdatePublicCert` | 2 |
| `/passiapi/api/SignUp` | POST `/signup`, `/Code`, `/confirm`, `/check`, `/Delete`, `/DeleteConfirmation` | 6 |
| `/passiapi/api/Token` | POST `/update` | 1 |
| `/passiapi/api/smarthome` | GET base, `/access`; POST `/homes`, `/homes/{homeId:guid}/enrollment`, `/homes/{homeId:guid}/revoke`, `/homes/{homeId:guid}/devices/{deviceId}/power` | 6 |
| `/passiapi/api/smarthome/agent` | POST `/homes/{homeId:guid}/enroll` | 1 |
| `/openidc/api` | GET `/userloggedin`; GET and POST `/login`; GET and POST `/check` | 5 |
| `/openidc/connect` | GET and POST `/logout`; GET and POST `/userinfo`; POST `/token` | 5 |
| `/openidc/.well-known` | GET `/openid-configuration`, `/jwks` | 2 |
| `/openidc/api/clients` | GET base; POST base; PUT `/{clientId}`; POST `/{clientId}/secret`; DELETE `/{clientId}` | 5 |
| WebApp `/api` | GET `/userinfo`, `/userloggedin`, `/Status` | 3 |
| WebApp authentication | GET `/login`, `/callback/login/{provider}`, `/callback/logout/{provider}`; POST `/logout` | 4 |
| WebApp `/api/news` | GET base, `/context`, `/{slug}`; PUT and DELETE `/{slug}/reactions/{reaction}` | 5 |
| WebApp `/api/news/admin` | GET `/posts`, `/posts/{slug}`; POST `/posts`, `/posts/{slug}/publish`, `/posts/{slug}/unpublish`, `/preview`; PUT and DELETE `/posts/{slug}` | 8 |
| WebApp feed | GET `/news/rss.xml` | 1 |
| WebApp `/api/oauthclients` | GET base, `/context`; POST base, `/{clientId}/secret`; PUT and DELETE `/{clientId}` | 6 |
| WebApp `/api/smarthome` | GET base, `/csrf`, `/access`; POST `/homes`, `/homes/{homeId:guid}/enrollment`, `/homes/{homeId:guid}/revoke`, `/homes/{homeId:guid}/devices/{deviceId}/power` | 7 |
| Mail `/auth` | GET `/login`, `/logout`, `/me` | 3 |
| Mail `/health` | GET base | 1 |
| Mail `/api/accounts` | GET base, `/{id:int}`; POST base; PUT and DELETE `/{id:int}` | 5 |
| Mail `/api/messages` | GET base, `/{id:int}`, `/import/progress/{sessionId}`; POST `/sync`, `/send`, `/import/folders`, `/import/multi`, `/import/stop/{sessionId}`; PATCH and DELETE `/{id:int}` | 10 |

Additional externally observable surfaces require separate inventories and scenarios:

- Passi SignalR/WebSocket agent hub `/passiapi/api/smarthome/agent/hub`, including connection/authentication and command acknowledgments; smart-home forwarding/boundary/rate-limit middleware.
- WebApp MCP `/mcp`, protected-resource discovery/authentication, news tools, and `/.well-known` rejection behavior. WebApp conventional `{controller}/{action}/{id?}` routes include legacy `Auth/Login`, `Auth/Logout` and Home redirects/pages; those are not counted as attributed operations above.
- Service health endpoints, Swagger documents/UI, cookies, OAuth middleware callbacks, static assets and SPA fallback behavior. OpenIDC Home actions have no attributed routes and startup only maps controllers, so their methods are not counted as exposed API operations.
- Mail background synchronization/import cancellation and SMTP/IMAP effects; notifications and email delivery are also backend behavior even when invoked through another endpoint.

## Existing .NET tests and remaining scenario denominator

`PassiWebApiTests/Controllers/AuthControllerTests.cs` calls controllers directly with real isolated repository infrastructure and substituted outbound integrations. This is valuable business-behavior evidence but bypasses route selection, model binding, automatic API validation, serialization and middleware. Existing OpenIDC, WebApp, smart-home, mail and service tests cover additional cases; their presence is not proof of complete operation coverage or a reusable external .NET-to-Rust suite.

Maintain a scenario ledger per operation: request/seed, expected HTTP status/headers/body, expected persistent effects, outbound effects, .NET observed result, Rust observed result. A denominator is the explicit ledger rows for a stated operation set, not an estimate of every possible input. At minimum each operation needs applicable happy path, missing/malformed input, denied ownership/authentication, missing state, expired/replayed state, dependency failure and allowed/wrong method cases. Record nonapplicable cases with reasons. Measure .NET line/branch coverage separately on current production projects with a coverage collector; publish included projects, exclusions, skipped tests and report artifact. Do not equate that measurement with API compatibility.

## Next test-first slice: AuthController

`BackendContractTests/AuthSessionHttpContractTests.cs` starts this work with 43 reference HTTP cases for `check` and `Cancel`: status/expiry/precedence and null-error formatter cases, confirmed DTO, missing-cache check/cancel, cancellation from three starting states with repeat/persistence/TTL checks, malformed/missing/zero/empty GUID binding, GUID formats and whitespace, duplicate query values, method/path variants, and JSON content negotiation. All 43 cases passed unchanged against the real .NET reference host and Rust with isolated stores: 131 paired HTTP cases including the 88 public cases. Final evidence is BackendContractTests/TestResults/http-parity-dc6455e34bb14e8abe2c0462777cce9b. Combined coverage: 416/15,814 lines and 35/1,278 branches across the five included assemblies. Check and Cancel action methods each have 100% measured line/branch coverage; this includes fixture seeding elsewhere and does not establish whole-backend or production-host coverage. Observed edge behavior includes an empty 400 with no Content-Type for a null error message, first-value GUID binding with all duplicate values included in validation error text, and a variable request trace identifier whose exact format is not part of the cross-runtime contract. It uses real Kestrel and real isolated PostgreSQL/Redis; `PASSI_CONTRACT_HTTP_BASE_URL` switches the same assertions to another explicitly selected loopback server. This selected-controller host omits production startup policies. Compilation alone does not establish parity: new cases must pass both targets before extending the proven scenario set.

Start with six operations backed by the already characterized session repository: `Cancel`, `check`, `session`, `GetActiveSession`, `SyncAccounts`, and `Authorize`. Build an HTTP fixture runner that sends the same method/path/query/headers/body to either service base URL and verifies responses plus isolated-store effects. First establish expectations using real .NET MVC, serializer and relevant error/correlation middleware; keep outbound services replaced with recording fakes. Then implement Rust routes against those exact scenarios. Provide a host smoke test separately to expose differences hidden by a selected-controller test host.

| Operation | Required first scenarios |
| --- | --- |
| GET `Cancel` | Existing pending/confirmed/canceled and missing-cache session; empty 200; certificate/signature preservation; cache TTL reset; repeated cancel leaves SQL audit unchanged; malformed/missing Guid binding; wrong method. |
| GET `check` | Missing cache => `Session not found`; canceled => `User canceled`; expired => `Request Expired`; Error => stored message; pending => `Waiting for response`; confirmed => exact thumbprint/username JSON. Capture precedence when canceled is also expired and Error is expired; measure null ErrorMessage response rather than inventing it. |
| GET `session` | Matching owner/email/certificate => signed hash, public certificate, expiration and cached random challenge; absent cache => null random; mismatch => `Session not found`; characterize current acceptance of expired/canceled SQL sessions without silently adding a new policy. |
| POST `GetActiveSession` | No result => empty 200; exact DTO fields/types including numeric color and optional number; valid URL host extraction and invalid URL fallback; linked-device filtering, status/expiry boundary, newest eligible missing-cache no fallback; malformed JSON/color values and missing body. |
| POST `SyncAccounts` | Empty/unknown/mixed GUID lists; only explicitly linked device memberships returned; primary device without link excluded; exact JSON property casing, empty array, GUID representation and observed ordering; null/malformed body handling. |
| POST `Authorize` | Missing session; empty signature/thumbprint; wrong-owner certificate; malformed base64 and certificate; valid certificate with wrong challenge; valid signed challenge => response and SQL/cache effects; canceled-session current no-op success behavior; repeat same signature preserves SQL audit; real synthetic signing keys, not a mocked signature verdict. |

After those six, add POST `Start`: unknown username; absent certificates/devices; primary-device fallback; device-ID and notification-token deduplication; missing tokens; display-name truncation; ReturnUrl host/fallback; recorded push/unlink-token payload; resulting real session and exact response. Notifications must remain local recording fakes. `Start` is not covered merely because Rust `SessionRepository.begin` works.

The remaining four Auth operations (`Delete`, `Devices`, `DeleteDevice`, `UnlinkDevice`) need account/certificate ownership, current-device protection, final-device/account behavior, unlink-token expiry/replay and audit/notification effects. Destructive contract scenarios must operate only on explicitly authorized disposable synthetic fixtures; do not run them against live users or devices. These four are outside the initial six-operation slice and must remain visible as gaps.

Current hosting gaps remain concrete: the selected-controller reference host now runs real production ErrorHandlerMiddleware. Two shared corrupted-cache cases verify its 500 application/json envelope (Data:null, Succeeded:false, nonempty errors), unchanged SQL/cache bytes and no TTL refresh. Only runtime-specific exception wording is normalized: .NET reports its JSON parser exception; Rust returns a fixed nonsecret diagnostic. Fixture cleanup restores original valid bytes and remaining TTL so later repository scans remain isolated. SQL failure after a successful cache write, connection loss/recovery, request-specific storage timeouts and all other exception mappings remain untested. PostgreSQL uses NoTls; encrypted remote operation and full production hosting remain rollout gaps.

Subsequent external-contract slices: signup/email confirmation and certificate rotation; OAuth authorization-code/PKCE/refresh/logout/discovery/client administration; news/MCP; smart-home BFF/hub; mail. Keep outbound delivery and physical-device effects simulated while testing their exact requested payloads. Complete production-host authentication, proxy/prefix, error translation, request limits and deployment smoke coverage before declaring any service a replacement.








## Negotiation and failure extension Р В Р’В Р вЂ™Р’В Р В РІР‚в„ўР вЂ™Р’В Р В Р’В Р Р†Р вЂљРІвЂћСћР В РІР‚в„ўР вЂ™Р’В Р В Р’В Р вЂ™Р’В Р В РІР‚в„ўР вЂ™Р’В Р В Р’В Р В РІР‚В Р В Р’В Р Р†Р вЂљРЎв„ўР В РІР‚в„ўР вЂ™Р’В Р В Р’В Р вЂ™Р’В Р В РІР‚в„ўР вЂ™Р’В Р В Р’В Р Р†Р вЂљРІвЂћСћР В РІР‚в„ўР вЂ™Р’В Р В Р’В Р вЂ™Р’В Р В Р’В Р Р†Р вЂљР’В Р В Р’В Р вЂ™Р’В Р В Р вЂ Р В РІР‚С™Р РЋРІвЂћСћР В Р’В Р В Р вЂ№Р В Р вЂ Р Р†Р вЂљРЎвЂєР РЋРЎвЂєР В Р’В Р вЂ™Р’В Р В РІР‚в„ўР вЂ™Р’В Р В Р’В Р вЂ™Р’В Р В Р вЂ Р В РІР‚С™Р вЂ™Р’В Р В Р’В Р вЂ™Р’В Р В РІР‚в„ўР вЂ™Р’В Р В Р’В Р В РІР‚В Р В Р’В Р Р†Р вЂљРЎв„ўР В Р Р‹Р Р†РІР‚С›РЎС›Р В Р’В Р вЂ™Р’В Р В Р’В Р В РІР‚в„–Р В Р’В Р В Р вЂ№Р В Р Р‹Р Р†РІР‚С›РЎС› 2026-12-02

Latest identical shared suite: 180/180 pass on .NET and Rust (109 public,
71 Check/Cancel), still four of 99 inventoried controller operations. Evidence:
`BackendContractTests/TestResults/http-parity-493bf573031a41aca981c8ecfdf3c0cf`.
Measured five-assembly coverage: 437/15,814 lines (2.76%) and 38/1,278 branches
(2.97%). Fixture seeding contributes to assembly coverage; these percentages are
not whole-backend measurements and do not imply broader endpoint parity.

The 49 added cases cover a shared numeric/DTO/string Accept matrix, supported
text/json, unsupported vendor/suffix fallback, quality and browser-wildcard
selection, multi-value headers, UTF-8/UTF-16LE exact body bytes without BOM,
charset quality-zero and equal-quality/wildcard ordering, and two corrupted-cache
error envelopes with persisted-state assertions. .NET's lone charset q=0 quirk is
preserved. Malformed/quoted header parsing beyond this matrix, complete hosting,
SQL-after-cache failure and dependency recovery remain explicit gaps.
Measured action details for that artifact: Check and Cancel remain 100% measured
lines/branches. The real ErrorHandlerMiddleware async Invoke state machine is
68% lines / 50% branches; the wrapper class's 100% does not cover unexecuted
BadRequest/Client/KeyNotFound exception mappings.


## Session retrieval extension Р В Р’В Р вЂ™Р’В Р В РІР‚в„ўР вЂ™Р’В Р В Р’В Р Р†Р вЂљРІвЂћСћР В РІР‚в„ўР вЂ™Р’В Р В Р’В Р вЂ™Р’В Р В РІР‚в„ўР вЂ™Р’В Р В Р’В Р В РІР‚В Р В Р’В Р Р†Р вЂљРЎв„ўР В РІР‚в„ўР вЂ™Р’В Р В Р’В Р вЂ™Р’В Р В РІР‚в„ўР вЂ™Р’В Р В Р’В Р Р†Р вЂљРІвЂћСћР В РІР‚в„ўР вЂ™Р’В Р В Р’В Р вЂ™Р’В Р В Р’В Р Р†Р вЂљР’В Р В Р’В Р вЂ™Р’В Р В Р вЂ Р В РІР‚С™Р РЋРІвЂћСћР В Р’В Р В Р вЂ№Р В Р вЂ Р Р†Р вЂљРЎвЂєР РЋРЎвЂєР В Р’В Р вЂ™Р’В Р В РІР‚в„ўР вЂ™Р’В Р В Р’В Р вЂ™Р’В Р В Р вЂ Р В РІР‚С™Р вЂ™Р’В Р В Р’В Р вЂ™Р’В Р В РІР‚в„ўР вЂ™Р’В Р В Р’В Р В РІР‚В Р В Р’В Р Р†Р вЂљРЎв„ўР В Р Р‹Р Р†РІР‚С›РЎС›Р В Р’В Р вЂ™Р’В Р В Р’В Р В РІР‚в„–Р В Р’В Р В Р вЂ№Р В Р Р‹Р Р†РІР‚С›РЎС› 2026-12-02

All 34 new GET Auth/session reference cases passed .NET first and then unchanged
against Rust. Combined suite: 214/214 on each target. Latest evidence:
`BackendContractTests/TestResults/http-parity-938780ff35894ec8a5c597aca56a770f`.
Measured five-assembly coverage: 450/15,814 lines (2.85%) and 45/1,278 branches
(3.52%). Check/Cancel remain 100% measured action lines/branches. Session is 100%
lines / 83.33% branches: the null-certificate conditional at controller line 217
is not reached after a successful ownership lookup; certificate disappearance
between queries/concurrent mutation remains an explicit untested scenario.

Cases verify certificate/session/user ownership, missing/mismatched owners,
null-email owners with missing/empty/whitespace username, first duplicate string
values, malformed/default GUIDs, SQL-only records, null fields, exact SQL UTC
microsecond timestamps, accepted canceled/expired states, JSON/text-json/UTF-16,
rejected methods, SQL/cache nonmutation, TTL preservation and ownership lookup
before cache parsing. Runtime exception wording remains the sole normalized field
in malformed-cache error envelopes. No signature approval is implied by retrieval.
Full SessionInterop regression, formatting and Clippy passed after the extension.


## SyncAccounts measured increment (2026-12-02)

The 47 shared synchronization cases and all previous cases passed on .NET and
Rust: 261 each, zero skipped. Latest evidence is the run linked above. Aggregate
coverage is 465/15,814 lines and 45/1,278 branches across passiwebapi, Services,
Repos, RedisClient and OpenIDC, including fixture seeding. WebApp and mail are not
included. SyncAccounts action covers 10/10 measured lines; its repository method
covers 5/5. Neither has an instrumented branch; their reported branch-rate 1 does
not imply additional branch coverage.

Cases characterize explicit membership versus primary-only device ownership,
unknown/mixed/exact GUID strings, deduplication, null/missing lists and device IDs,
case-insensitive ordered duplicate properties, typed JSON errors, no/empty/null
body, unsupported media and charset, UTF-16LE aliases, output negotiation, wrong
methods and unchanged persisted rows/audit fields. JSON depth cases include the
MVC 32-level limit, exact error property path, and escaped bracket strings.
Runtime parser prose alone is normalized; stable ProblemDetails fields and error
keys are asserted unchanged. Wrong-type earlier duplicates still fail even when
followed by a correctly typed duplicate.

Remaining gaps include physical null device-ID/null email rows (nullable request
fields are covered), malformed input encoding, exotic charset aliases, oversized
or disconnected request-body error envelopes, production Startup and dependency
failure/recovery. Root body read failures currently use the generic 500 envelope;
no transport parity is claimed. This route has no expiry/replay state transition;
read-only persistence assertions cover ordinary calls, not concurrent membership
changes. GetActiveSession and all other unported operation gates remain open.

## GetActiveSession measured increment (2026-12-02)

73 shared polling cases pass unchanged on both runtimes; total 334 per target.
Latest evidence is linked at the top. Aggregate coverage: 501/15,814 lines and
49/1,278 branches across the same five assemblies, including fixture seeding.
The action and repository method each report 100% lines and 2/2 branches. The
LINQ predicate is translated to SQL; this branch count does not measure every
predicate combination. Tests separately exercise links, primary-only exclusion,
null/error/unknown/confirmed/canceled SQL statuses, expiration and creation order.

Cases assert no fallback from newest eligible SQL record to an older cached one,
no revalidation of cached expiry/status, cache-sourced identity and all eight DTO
fields, nulls and exact DateTime text. Mismatched cached Guid is returned by this
read-only route; cancel/verify mutation guards remain in place. Enum cases cover
names, whitespace, signed Int32 bounds, comma-name OR and invalid/overflow errors.
URI cases cover ASCII/Unicode/punycode, IP/IPv6 zone, mailto, file/UNC, opaque,
relative/invalid values and invalid scheme/port/backslash fallbacks. Body cases
cover missing/null/unknown fields, duplicate/case-insensitive typed properties,
unknown JSON depth limit, media errors, negotiation and wrong methods. Success
cases assert unchanged SQL and exact Redis bytes with no TTL refresh.

Gaps: exact HTTP expiry equality (reference clock is not controlled), concurrent
selection/link/cache changes, SQL creation-time ties, physical null device-ID rows,
complete System.Uri grammar, malformed-cache failure and malformed/oversize input
transport, production Startup and dependency recovery. Earlier internal repository
cutoff tests are supplementary and do not close HTTP boundary gaps. No real
external dependencies, notifications or devices were used.

## Authorize measured increment (2026-12-02)

60 shared authorization cases pass unchanged on both runtimes; total 394 each.
Latest evidence is linked at the top. Aggregate coverage: 569/15,814 lines and
71/1,278 branches across the same five assemblies including fixture seeding.
Authorize action: 13/13 lines, 10/10 branches. TryVerifySignature: 10/10 lines,
no instrumented branches. VerifySession: 16/16 lines, 5/6 branches (cache can
vanish between the controller read and repository read; this race is untested).
CertHelper.VerifyData: 25/28 lines, 7/8 branches; its null signedData branch at
lines 23-25 is unreachable through this endpoint's earlier empty/null guard.
Existing direct helper tests supplement but do not change these API measurements.

Cases use real RSA2048/EC certificates: matching/wrong key, account and challenge;
ASCII UTF-16 fallback versus UTF-8; wrong SHA-256/PSS; null/malformed certificates,
proofs and inputs; DER/trailing DER/PEM/surrounding text; expired certificates and
sessions; canceled no-op approval; exact response fields; unchanged-audit replay;
four concurrent identical valid proofs; cache-only approval without SQL insert;
null-email ownership; Base64 whitespace/padding bits; canonical JSON GUID binding,
property casing/duplicate order, media/charset/negotiation and method errors.
Persisted assertions include unchanged creation/expiration/ownership, expected
signature/status/cache fields, refreshed success TTL and unchanged rejection TTL.

Intentional compatibility difference: the Rust mutation identity guard rejects
malformed cache Guid/key mismatches. Larger RSA keys (>4096 bits), BER/other
certificate grammars, malformed cache failures, conflicting concurrent proofs,
cancel/verify races, SQL-success/Redis-failure and recovery, request-body transport
limits and production Startup remain unverified. No certificate-chain/expiry policy
was added; legacy proof verification does not establish trusted certificate chains.

Final regression for the OIDC increment: the integrated runner passed OpenIDC119,
public109, OIDC104, compatibility10, ordinary Rust16, all six explicit live Rust
integration cases and the844-case store/API pair, with Clippy and formatting clean.
Eight invalid OIDC configuration process checks failed before listening (supplemental,
not endpoint parity): `oidc-startup-878cca268ab644a191967cdb05192ab1`.
Raw measurements and deduplicated line union are retained in
`oidc-http-parity-13227c83562b4bc99557ce9dc10d16eb/measured-coverage.json`.




Historical concurrency limitation (fixed and verified on 2026-12-03; see current checkpoint): .NET-only diagnostic
`oidc-http-parity-15b9817453494723b6c76327899ed4ab` reproduced stale-secret restoration
on its first attempt. Both real HTTP calls returned200; final name/URIs reflected
Update, final hash matched the previous secret, and the newly returned Rotate secret
did not match storage. Evidence file `registered-client-reference-race.json` includes
blocked detached UPDATE SQL and hash comparisons, not plaintext secrets. This
architecture-specific diagnostic is excluded from paired counts/coverage union.
Rust preserves unrelated columns; strict cross-operation parity is therefore not
established. User decision requested before changing .NET reference behavior or
replicating this bug. Full migration remains incomplete.

Historical Login reference:42/42 passed in
`oidc-http-parity-c0573bdd0070482193dc94f4ca04235f`, measured157/15,814 lines and
43/1,278 branches. Permanent503 produces ten identical captured POSTs before400
with the backend error. Standalone reference only: excluded from paired union and
operation counts. The behavior decision was resolved by the verified .NET fix; login migration resumed afterward.





Authorized token-exchange reference19 (2026-12-03):
34b9561b2b054796947b00a19c388b79 passes19 actual.NET cases; selected assembly
scope375/15,825 lines and104/1,278 branches. HandleAuthorizationCode reaches100%
lines/94.44%branches; Token action78.57%/76.66%; refresh handling0%. Initial
failure eb67be98555a41cd9fe4abe8e1997678 was the shared assertion assuming scalar
IDaud; observed exact duplicate audience array is now asserted. No token endpoint
parity or paired union increase is claimed yet. Expanded refresh/protocol tests and
Rust implementation are in progress. Permission is limited to newly fixture-owned
synthetic code/token consumption in isolated Redis; all other data is preserved.

Registered-client token fallback16 now also passes both runtimes in
`oidc-http-parity-ae1432c3d99f4d4482afdc51342d59cb`. Measured581/15,825lines and
105/1,278branches includes real EF migrations/seeding. Current reconciled paired
source-line union2,218/15,825; manifest in that directory. Redis-first precedence,
exactcasePGlookup, no cachewrite and every persisted SQLcolumn/audit verified.
Token57 postfallback regression5ad4d9fe83ef44589867726e2645ff16 passesboth unchanged.
Operationcount remains30/100: these16 expand the existing token operation.

Fresh regression evidence confirms shared public109/109 and OIDC176/176 pass on
both implementations in `http-parity-2baf8bc3a296439a8cc4ce44fdddcb9e` and
`oidc-http-parity-b712bfb19f0d4ee3b03dd70d6ea6abbc`. This is regression evidence;
Check PostgreSQL fallback expands an existing endpoint; latest evidence is above.







Validation details for the Admin checkpoint: public-route regression `http-parity-0b990f4fad0f41708f11bbccbf5cf1ad` passes109 identical cases per runtime (scope39/15,840 lines;14/1,298 branches). Admin coverage reports GetUsers9/9 lines, Admin constructor/static setup6/6, authorization filter12/12 lines with75% branch coverage, and ObjectMapper66/85 lines with65.78% branch coverage. Admin/Logout remains0/7 and was not invoked. Final `cargo clippy --all-targets -- -D warnings` and formatting check pass. These figures supplement, not replace, the recorded full-scope gaps.

Final Admin graph refresh completed after the fractional-date/correlation fixes; evidence `.codex-remote-attachments/admin-users-final-graph.log`. Focused independent recheck confirmed both fixes resolved. Graph extraction retains the existing SQL-parser and archived-source warnings; no semantic/API labeling was requested. No active suite or graph run remains for this checkpoint.

Renewal checkpoint closure (2026-12-03): reconciled application source-line union remains **2,366/15,840**; branches are not summed. Graph refresh completed successfully: **147,790 nodes, 394,281 edges, 2,714 communities**, log `.codex-remote-attachments/admin-renew-graph.log`. Graph extraction retains known gaps: missing SQL parser (88 files), four partially parsed files, and 412 symbol-less files. Full backend parity remains incomplete; continuation remains active.

Independent database-key review found no material defect in the single-active-key fixture scope. Key-state rejection occurs only during startup; cached keys do not observe later revocation or rotation. Runtime refresh remains an explicit gap.

Database-key checkpoint closure: graph refresh completed successfully (147,800 nodes, 394,300 edges, 2,673 communities), evidence `.codex-remote-attachments/admin-dbkeys-graph.log`. Known extraction gaps remain:88 SQL files without parser,4 partially parsed files,412 symbol-less files. Final diff whitespace check passes. No active suite or graph run remains for this checkpoint.

Persisted-key lifecycle closure: final64-case pair source-line union is confirmed unchanged at **2,366/15,840**. Graph refresh completed successfully: **147,820 nodes,394,363 edges,2,672 communities**, log `.codex-remote-attachments/admin-keylife-graph.log`. Known extraction gaps persist (88 SQL files without parser,4 partially parsed files,412 symbol-less files). Final whitespace check passes. No active suite or graph run remains. Full backend completion is not claimed; continuation remains active.

Runtime checkpoint verification follow-up: static64 regression passes both targets in `admin-users-http-parity-f4c2a8b02d8b45b8bf812960b7b28741`. Runtime pair `admin-users-runtime-key-refresh-4166affef1384b6583a4ab1731b3fd8f` reconciles to unchanged2,366/15,840 source lines (branches not summed). Independent review found a concrete delayed-reload expiry bug: Rust captured the authentication clock before awaiting repository I/O. Time is now sampled after discovery, matching CookieAuthenticationHandler.ReadCookieTicket. A controlled table-lock expiry regression is being added .NET-first; the above pairs precede that final guard/fix verification. Concurrent rotation/revocation during an in-flight renewal remains an explicit semantic gap: Rust protects using its request snapshot before users-query completion, while .NET FinishResponse protects using the then-current ring. No full cache-lifecycle parity is claimed.

Runtime-refresh checkpoint closure: final pair `admin-users-runtime-key-refresh-5f52bc4b3fff41d98aaf3b220636e660` reconciles to unchanged **2,366/15,840** application source lines; branches are not summed. Final AST graph refresh completed: **147,846 nodes,394,430 edges,2,709 communities**, log `.codex-remote-attachments/admin-runtime-graph.log`. Known extraction gaps persist (88 SQL files without parser,4 partially parsed files,412 symbol-less files); no semantic/API labeling was requested. All owned test containers are stopped/retained. No active test or graph process remains for this checkpoint. Full backend is not complete; continuation stays active, with failed-refresh recovery as the next coherent reference-test slice.


Post-integration Admin regression: all64 shared cases pass both targets in admin-users-http-parity-bf1d74e182ad4bc2a3c8867296c5885c (.NET15.6s/Rust3.0s). Retained container stopped; no regression found in the covered existing Admin behavior.

SmartHome checkpoint graph refresh completed:147,965nodes,394,705edges,2,772communities; log .codex-remote-attachments/smarthome-access-graph.log. Existing extraction gaps:88SQLfiles missing parser,4partialparse files,412symbol-less files; community names use hub fallback, no paid semantic labeling. Final whitespace check passes. No active suite or graph run remains. Full migration is incomplete; continuation remains active.

Dashboard-state checkpoint (2026-12-03): expanded30-case suite passes.NETreference smarthome-http-reference-d335287d356f411ea26af83656c6d2f1, then both targets in smarthome-http-parity-35a8e61253e44b0c8f86adfcafbec716 (.NET14.3s/Rust3.1s).13synthetic homevariants exercise online/fresh/stale, nullableheartbeat/tokenexpiry/snapshot/connectiontime, expiredtoken and missingconnection/token. Overdueonline queued/sent become expired/unknown with command_timeout; futurepending and terminal rows remain unchanged. Offlinefuturepending becomes connection_lost; foreignqueued/sent remain unchanged. Newest100 projection excludes oldestof101 but PostgreSQL proves the omittedoldest still expires. Exactallcolumn comparisons permit only fiveexpectedcommandupdates; noncommandtables unchanged; repeatedreads preservecompletiontimestamps andstate. Bothrequests finishwithinT+10s, safely awayfrom20s/30s thresholds; exactequality untested. Initialreference failed syntheticuniqueTokenHashconstraint; variant-specific hashes fixedseed. NoRustimplementationchange needed.

Measured488/15,840lines;104/1,298branches. Reconciledcumulativeunion2,567/15,840 (+8lines), branchesnotsummed, initialpreparationexcluded; measuredfixtureexecutionincluded. Operationcreditremains34/101. Containersstopped/retained; no realdeviceornotification activity. Nextactive slice is a separate freshbaseline shared homecreation workflow so the dashboard's13homefixture cannotmaskthetenhomelimit. No homecreation parity claimed yet.


Post-creation regression passes all30 shared SmartHomeHttp cases on both targets in smarthome-http-parity-f6d677fdf66740dba3d49d4c344732ab (.NET15.9s/Rust4.0s). Category separation preserved all prior cases. Final Rust33passed/6ignored, Clippy warnings-denied, formatting and git diff --check pass. Containers stopped/retained.

Creation/dashboard checkpoint closure: AST knowledge graph refresh completed successfully with147,977nodes,394,748edges,2,726communities; log .codex-remote-attachments/smarthome-create-graph.log. Existing limitations remain88SQLfiles missing parser,4partialparse files and412symbol-less files; community names use hub fallback, no paid semantic labeling. Final whitespace check passes. No active HTTP runner or graph process remains. All owned test containers are stopped/retained. Full migration remains incomplete; continuation stays active.
Final post-lifecycle regression: all30 SmartHomeHttp cases pass both implementations in smarthome-http-parity-317d8ebcb8cd4dedaae3980a4196f6bd (.NET15.2s/Rust3.2s). Final Rust33passed/6ignored and Clippy warnings-denied pass; formatting and whitespace checks pass. Both owned PostgreSQL containers stopped/retained.
Enrollment/lifecycle checkpoint graph refresh completed successfully:147,992nodes,394,809edges,2,670communities; log .codex-remote-attachments/smarthome-enroll-lifecycle-graph.log. Existing limitations remain88SQLfiles missing parser,4partialparse files and412symbol-less files; local hub fallback names, no paid semantic labeling. No active HTTP runner or graph process remains for this checkpoint. All owned test containers are stopped/retained. Full migration remains incomplete; continuation remains active.
Final power regression: all30 SmartHomeHttp cases pass both implementations in smarthome-http-parity-8a5cc0ee477c480eb9a7ea2fc6b4b7a7 (.NET14.9s/Rust3.1s). Final Rust33passed/6ignored and Clippy all-targets warnings-denied pass. All owned suite containers stopped and retained. No real device, external notifications, deletion or deployment.
Power checkpoint graph refresh completed successfully:148,001nodes,394,842edges,2,703communities; log .codex-remote-attachments/smarthome-power-graph.log. Existing extraction limitations remain88SQLfiles missing parser,4partialparse files and412symbol-less files; local hub fallback names, no paid semantic labeling. Formatting and whitespace checks pass. No active HTTP runner or graph process remains for this checkpoint. Full migration remains incomplete; continuation remains active.
Final agent-gate regression: all30 SmartHomeHttp cases pass both implementations in smarthome-http-parity-ab360b3803c74c42994771588cee7dfe (.NET19.0s/Rust3.2s). Formatting and git diff --check pass. All owned suite containers stopped and retained. Final graph refresh is running; no HTTP runner remains active.
Agent HTTP checkpoint graph refresh completed successfully:148,008nodes,394,866edges,2,767communities; log .codex-remote-attachments/smarthome-agent-http-graph.log. Existing extraction limitations remain88SQLfiles missing parser,4partialparse files and412symbol-less files; local hub fallback names, no paid semantic labeling. No active HTTP runner or graph process remains for this checkpoint. Full migration remains incomplete; continuation remains active.
WSS checkpoint graph refresh completed successfully; log .codex-remote-attachments/smarthome-ws-lifecycle-graph.log. Existing extraction gaps:88 SQL files missing parser,4 partial parses,412 symbol-less files; local hub fallback names, no paid labeling. No active runner remains for the verified lifecycle checkpoint.
Exchange checkpoint graph refresh completed successfully; log .codex-remote-attachments/smarthome-exchange-graph.log. Existing limitations remain88 SQL files missing parser,4 partial parses and412 symbol-less files; local hub fallback names, no paid labeling. All verification runners completed and owned containers stopped/retained. Full migration remains incomplete; continuation remains active.
Command checkpoint graph refresh completed successfully; log .codex-remote-attachments/smarthome-command-graph.log. Existing88SQL missing-parser,4partialparse and412symbol-less limitations remain; local fallback labels, no paid labeling. All owned HTTP runners completed and containers retained/stopped.

Token checkpoint validation: Rust35passed/6ignored, cargo fmt and Clippy all-targets warnings-denied pass. Test module moved to EOF after lint flagged items-after-test-module; no behavior change. Final graph refresh pending.




Admin-read26 regression also passes both targets in news-admin-read-parity-67a25b89679c4a71a16e4bd68c47013e after the captured-identity refactor. Final source and checkpoint documents are frozen for graph refresh.


Update regression verification: create workflow69306676c3004781bbee8c1f6a26f54e passes both (.NET21.5s/Rust4.8s), preview73 b1b4e600bbbd4beb91cbda32b244ba90 passes both (.NET19.9s/Rust2.9s), and admin-read26 33ae4ee014544537a6a220e53aa269ea passes both. All owned HTTP runners are complete; containers and data are stopped/retained. Source and checkpoint documentation are frozen for graph refresh.

Publication regression verification: admin-read26 passes both targets in news-admin-read-parity-1579a3fc0b244c128e1114789f3ac104. All owned HTTP runners are complete; source and checkpoint documentation are frozen for graph refresh.







