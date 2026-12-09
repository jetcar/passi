Verified checkpoint (2026-12-06): **101/101 bounded controller operations**; bounded controller migration complete. Final Mail pairs pass: Send `mailler-send-parity-a66b674e89f34298b391ea5813ce3a02`, import control `mailler-importcontrol-parity-0b9c2c83c277454ab2fc2e855aacd435`, and import success `mailler-importsuccess-parity-3b34a4aab7b44f2c8b07828147a19640` (.NET/Rust 1/1 each). The four import routes use real owned loopback IMAP, SSE progress/cancellation, folder enumeration, MIME mapping and account-scoped dedup. WebLogin32 and Mail health/accounts/messages/auth gates still pass identical .NET/Rust assertions. Core runtime union **3883/5471** remains separate from Mail **488/1761**; migrations/schema initializer excluded and branches not summed. Mail read15 pair1a9595bdcf35485f94160e4962115a03 and mutation workflow pair88a8fb3de1764ad28a4ff12b191df613 retain cloned stores and exact row assertions. [Canonical evidence and residual gaps](../../tasks/rust-backend.md). Canonical PS7 coverage-baseline verification for the final three pairs remains deferred; retained HTTP TRX pairs are the credit basis. Production cutover, configured OIDC, full hosting and key-split remain separate. Historical checkpoints follow.

Current bounded checkpoint (2026-12-04): **76/101 operations**, available runtime union **3657/5471 (+41)**; denominator unchanged, migrations excluded. AdminLogout14/WebStatus15 and Admin64/WebIdentity23 regressions pass identical shared cases. Canonical evidence, environment-startup correction and remaining cookie/hosting gaps: [tasks/rust-backend.md](../../tasks/rust-backend.md). Mail/SampleApi remain outside this core denominator; no full migration completion claim.

Auth lifecycle milestone (2026-12-04): five bounded operations now verified, **74/101**, incomplete. Device32, Account43 and cached-grant2 pass identical .NET/Rust assertions; final ordinary844 pair791d51e5da304ec0becba43529b2d02c passes. Runtime union **3616/5471 (+338)** reproduced with unchanged baselinev2; ordinary suite1277/5471 lines161/1774 branches. Gain includes newly measured existing library paths, not only new implementation. Only manifest-owned synthetic records may be removed; resources remain retained. [Canonical evidence, retained transient TTL failure and explicit concurrency/transport gaps](../../tasks/rust-backend.md). Continuous execution; scheduler paused. AST refresh uses --no-cluster; clustered reports remain the preceding full snapshot.

Fixture-owned deletion milestone (2026-12-04): four additional bounded operations,69/101 total; incomplete. News17, direct registered-client15 under four caller policies, and OAuth BFF25 pass both targets; full332 BFF regression passes9159ec7fb9cc482886a60ba83e1d66fa (.NET288.6s/Rust272.4s), existing231 direct-client and reaction PUT regressions pass. Reproduced runtime union3278/5471 (+31), baselinev2 unchanged; branches are not summed. Removal is limited to verified fresh test-owned records under explicit user approval; all existing data/resources remain preserved. [Canonical evidence, measured scopes and concurrency/failure gaps](../../tasks/rust-backend.md). AST refresh uses --no-cluster; clustered reports remain the preceding full snapshot. Next coherent batch is fixture-owned unlink/device removal, reference first.

SmartHome BFF milestone (2026-12-04): seven operations/52 shared cases pass both targets, `smarthome-bff-parity-bd2138071592477ea9054c758400e0ee` (.NET32.0s/Rust12.9s);22 Context regression cases also pass. Credit65/101, incomplete. Suite132/5471 lines41/1774 branches; reproduced runtime union3247/5471 (+42), fixed baselinev2 unchanged. Rust39 pass/6 ignored; strict Clippy/fmt pass. [Canonical evidence, TLS/decoding/atomicity gaps and next fixture-owned deletion scope](../../tasks/rust-backend.md). Continuous-run graph updates now use --no-cluster; graph.json/manifest are refreshed, existing clustered reports remain the preceding full snapshot and may be stale.

Request-validation milestone (2026-12-04): full307 OAuthClients BFF cases pass both targets, evidence `oauthclients-bff-read-parity-125e9528189547e3b7073f0320101c0c` (.NET252.8s/Rust235.5s). Suite174/5471 lines42/1774 branches; reproduced runtime union3205/5471 unchanged, baselinev2 unchanged. Rust39 pass/6 ignored; strict Clippy/fmt pass. Operation credit58/101, incomplete. Canonical details, retained failed evidence, residual gaps and continuous larger-batch execution policy: [task checkpoint](../../tasks/rust-backend.md). Next: seven SmartHome BFF operations against owned HTTPS. Narrow user approval now permits only verified freshly fixture-owned PG/Redis record deletion in future suites; existing records/files/containers/resources remain preserved.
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

# ADR-0004: Contract-first Rust backend migration

## Status

Accepted for incremental implementation; production cutover pending validation.

## Date

2026-12-02

## Context

The user requested a backend-only Rust rewrite, starting with tests. Android,
iPhone and Vue clients must continue working. Redis values use Newtonsoft JSON
inside a ServiceStack JSON string, and keys include .NET type names. Existing
working-tree changes include additional backend features and must be preserved.

## Decision

Capture synthetic, language-neutral fixtures with the current .NET implementation
before porting. Start an additive Rust crate in `backend-rust`, using Axum/Tokio,
Serde and RustCrypto; lock resolved dependencies. Port small complete capabilities
and compare observable behavior. Keep the existing deployment active.

## Consequences

- Both implementations consume the same fixtures, avoiding mutually consistent
  but incorrect tests written solely against the new implementation.
- TestServer characterization isolates selected controllers; it does not certify
  production middleware, persistence or full authentication flows.
- Two JSON layers and legacy Redis key prefixes remain compatibility requirements.
- Foundation completion does not imply the remaining modules or deployment are ready.
- Test plans and evidence are recorded in `tasks/rust-backend.md` without replacing
  the existing iPhone task documents.

## PostgreSQL persistence increment

Use tokio-postgres with typed chrono/UUID bindings and parameterized SQL against
the existing quoted EF schema. Keep migrations owned by .NET until a separate
migration/cutover decision. The library accepts a configured client; production
TLS, pooling, connection supervision and request-level policy are future service
integration work. Test-only connections use an isolated loopback database.

New account/device/link/certificate/session storage is transactional and shares
the .NET advisory lock namespace for device reuse. This combined primitive is
not a completed enrollment flow. Certificate proofs, email confirmation and
session state-transition policy remain unported.

The legacy device uniqueness constraint includes nullable Platform, so historical
rows can share DeviceId. Choose the lowest row identity consistently when a
single existing device is required. This makes the legacy unordered FirstOrDefault
selection deterministic while retaining existing records. Owner-scoped operations
select among that owner's linked devices.

Audit timestamps use database statement time at microsecond precision, preserving
creation values during updates. .NET originally samples the host clock twice for
new rows, so initial ModifiedTime may precede CreationTime slightly; compatibility
tests account for that sequencing rather than assuming monotonic inserts.

## Session repository increment

Port sequential repository behavior behind an internal Rust module before exposing
auth routes. Capture real Redis serialization and real SQL/cache interactions with
the current .NET SessionsRepository. Preserve numeric status, optional fields,
the Models.SessionTempRecord key prefix and trimmed seven-digit .NET time precision.
Chrono's default fractional formatting differs, so use an explicitly tested wire
formatter rather than changing the persisted representation.

The legacy repository coordinates two independent stores. Preserve its operation
order and propagate errors; no automatic retry or claim of atomicity is added.
Cache TTL refresh does not extend the logical session expiration. Approval proof,
expiry policy, notification dispatch, concurrent transitions and recovery remain
separate gates before exposing an authentication endpoint. A caller-supplied audit
actor does not authenticate that caller.

Reject session cache records whose embedded Guid disagrees with their key before
performing any write. Normal .NET writers always keep them equal; carrying over
the legacy behavior for corrupt records could redirect a write to another key.
Reject unsupported date ranges and sub-100ns precision rather than emitting data
the .NET reader cannot represent. Active-session ties use a deterministic UUID
order; the legacy query only specifies descending creation time.
Conditional SQL updates preserve EF's no-change behavior: repeating cancellation
or confirmation with the same stored values must not advance audit fields, even
when the caller's actor changes. Cache TTL/record updates still follow the legacy
flow independently.

## Shared HTTP acceptance gate

After the user's migration clarification, compatibility is accepted through one
black-box HTTP test implementation executed against .NET Kestrel first and Rust
second. Changing the base URL must not change expected responses or assertions.
Language-specific unit tests and wire fixtures remain supplementary. The runner
rejects empty or skipped suites, checks identical case names and retains .NET
Cobertura plus both TRX results. The reference host currently selects production
controllers and middleware; production Startup, proxy and authentication wiring
remain explicitly uncovered. An API route is not considered migrated merely
because its repository has been ported.

Coverage reports include whole named application assemblies, not just migrated
classes. Per-class coverage explains a completed slice; the much lower aggregate
and route/scenario ledger expose remaining work. Add the next route's .NET HTTP
characterization before implementing it in Rust, then use the unchanged suite.

## Implementation sources

- https://github.com/coverlet-coverage/coverlet/blob/master/Documentation/VSTestIntegration.md — collector runsettings and Cobertura; this project uses VSTest, not Microsoft Testing Platform.
- https://learn.microsoft.com/en-us/aspnet/core/test/integration-tests?view=aspnetcore-10.0 — production-component integration test hosts and their scope.

- https://docs.rs/axum/0.8.9/axum/ — routing and Tokio serve API.
- https://docs.rs/serde_json/1.0.154/serde_json/fn.from_str.html — typed JSON decoding.
- https://docs.rs/sha2/0.11.3/sha2/ — SHA-256 digest API.
- https://docs.rs/subtle/2.6.1/subtle/trait.ConstantTimeEq.html — constant-time comparisons.
- https://learn.microsoft.com/en-us/aspnet/core/test/middleware?view=aspnetcore-10.0 — isolated TestServer.
- https://docs.rs/redis/1.8.3/redis/struct.Pipeline.html#method.atomic — atomic MULTI/EXEC consumption.
- https://docs.rs/redis/1.8.3/redis/ — reusable async multiplexed connection; no automatic consume retries.
- https://docs.rs/unicode-general-category/1.1.0/unicode_general_category/ — .NET-compatible letter/decimal categories.
- https://docs.rs/percent-encoding/2.3.2/percent_encoding/fn.percent_decode_str.html — decoding static route segments.
- https://docs.rs/tokio-postgres/0.7.18/tokio_postgres/ — typed parameter binding and client ownership.
- https://docs.rs/tokio-postgres/0.7.18/tokio_postgres/struct.Transaction.html — transaction commit and rollback-on-drop.
- https://www.postgresql.org/docs/15/functions-admin.html#FUNCTIONS-ADVISORY-LOCKS — transaction-scoped advisory locks.
- https://docs.rs/chrono/0.4.45/chrono/format/strftime/index.html — fractional time formatting and supported date ranges.
- https://docs.rs/uuid/1.29.3/uuid/serde/index.html — UUID serialization adapters.

HTTP formatter compatibility follows observed .NET reference tests, including
text/json, unsupported vendor suffix fallback, browser wildcard fallback, media
q=0 retention, UTF-16LE without BOM and legacy charset quality/tie behavior.
Errors retain the production envelope; runtime-specific exception text is explicitly
normalized rather than exposing cache payloads in Rust diagnostics.
Implementation references:
- https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.13/src/Mvc/Mvc.Core/src/Formatters/TextOutputFormatter.cs
- https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.13/src/Http/Headers/src/StringWithQualityHeaderValueComparer.cs
- https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.0/src/Mvc/Mvc.Core/src/Infrastructure/DefaultOutputFormatterSelector.cs
- https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.0/src/Mvc/Mvc.Core/src/Formatters/OutputFormatter.cs

SyncAccounts POST binding uses an ordered Serde map visitor to preserve .NET's
case-insensitive, last-property-wins semantics even when duplicate spellings are
interleaved. Typed deserialization preserves error paths via serde_path_to_error
0.1.20 (already present transitively; now declared directly). Parser wording is
normalized, while status, envelope, field paths and required-body text are exact.
Input JSON supports application/json, text/json and application/*+json; output
negotiation remains independently characterized. The handler reads bodies directly
instead of adopting Axum's default JSON rejection status or 2 MiB extractor limit.
Sources:
- https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.13/src/Mvc/Mvc.Core/src/Formatters/SystemTextJsonInputFormatter.cs
- https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.13/src/Mvc/Mvc.Core/src/Formatters/TextInputFormatter.cs
- https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.13/src/Mvc/Mvc.Core/src/ModelBinding/Binders/BodyModelBinder.cs
- https://github.com/dtolnay/path-to-error
- Local installed axum 0.8.9 body::to_bytes documentation and source.

The ignored-property parser reads borrowed RawValue fragments and checks their
container depth without interpreting numbers or collapsing duplicate properties.
The outer DTO consumes one level of MVC's 32-level limit. Quoted and escaped
brackets are ignored by this check. Boundary behavior was established against
.NET, including the error path for an ignored nested property.
- https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.13/src/Mvc/Mvc.Core/src/JsonOptions.cs
- https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.13/src/Mvc/Mvc.Core/src/MvcOptions.cs
- Local installed serde_json 1.0.154 raw.rs documentation (borrowed RawValue).

GetActiveSession uses the same characterized JSON body reader with a separate
ordered DeviceId-only DTO visitor: unknown guids must not acquire SyncAccounts
validation rules. The read-only active lookup returns the selected raw cached
record, including a mismatched cached Guid, as established by the reference case.
Mutation paths retain the existing check() identity protection. SQL eligibility
is evaluated before the single cache read; cached status/expiry are not rechecked.
The notification serializes cache DateTime with the existing .NET precision adapter.

Enum.Parse parity includes signed Int32 values and comma-separated named values
(bitwise OR even without Flags). URI host extraction uses locked url 2.5.9 for
validation/IP canonicalization, with observed .NET differences for raw Unicode,
mailto, file/UNC paths and IPv6 zone removal. Arbitrary URI grammar equivalence
is not established by this bounded adapter; new cases must be characterized first.
Primary references checked for this increment:
- https://learn.microsoft.com/en-us/dotnet/api/system.enum.parse?view=net-10.0
- https://learn.microsoft.com/en-us/dotnet/api/system.uri.host?view=net-10.0
- Local installed url 2.5.9 src/lib.rs host()/host_str() and src/host.rs Host docs.

Authorize verification uses rsa 0.9.10 with its sha2 feature (compatible SHA-512
and OID support) and x509-cert 0.2.5/der 0.7.10. The existing sha2 0.11 dependency
remains for earlier primitives. No custom RSA/padding/ASN.1 implementation is used.
The prefixed PKCS#1 v1.5 verifier receives exactly one SHA-512 digest over ASCII
fallback bytes, generated per UTF-16 code unit. Base64 accepts .NET's four ignored
whitespace characters and nonzero trailing padding bits. Standard certificate
parsing is used, allowing the observed first DER object with trailing bytes and
PEM encapsulation surrounded by text; it does not validate trust or expiration.
Missing cache precedes input proof checks, then certificate ownership lookup,
verification, SQL update and cache update. Null challenge/public certificate keeps
the legacy server-error classification; malformed cryptography is invalid proof.
The existing mutation identity guard remains an intentional documented deviation.
RSA keys above the library's 4096-bit bound and BER/other certificate grammar are
not characterized; no unrestricted compatibility claim is made for those inputs.
Sources consulted:
- https://docs.rs/x509-cert/0.2.5/x509_cert/certificate/struct.CertificateInner.html
- https://learn.microsoft.com/en-us/dotnet/api/system.security.cryptography.x509certificates.x509certificateloader.loadcertificate?view=net-10.0
- https://learn.microsoft.com/en-us/dotnet/api/system.text.json.utf8jsonreader.getguid?view=net-10.0
- Local rsa 0.9.10 pkcs1v15.rs/key.rs/encoding.rs and sha2 feature documentation.
- Local der 0.7.10 Decode/SliceReader and base64 0.23.1 GeneralPurposeConfig docs.

Start orchestration preserves the reference's Redis-before-SQL session creation,
then sequential unlink-grant issuance and notification calls. Notification delivery
is currently a local contract adapter, gated by loopback binding, explicit test
phase/run ID, matching isolated store URLs and an evidence directory. Start remains
unavailable without it; production Firebase is an open migration gate. Recording is
shared across runtimes so assertions do not depend on a .NET-only in-memory fake.
Rust publishes a completed file after writing to a unique temporary path, preventing
concurrent readers from observing incomplete JSON. Files and failed partial state
are retained. The synthetic failure token returns the same fixed reference error;
other errors do not expose connection details or stored secrets.

Grant tokens use 32 OS-random bytes via the installed rsa 0.9.10 rand_core re-export,
with fallible try_fill_bytes rather than a panic on OS failure. Both token and SHA256
key suffix use uppercase hex. The grant retains its legacy type prefix, both JSON
layers, PascalCase fields, nullable link ID, UTC DateTimeOffset (+00:00) and 900-second
TTL. These details come from current DeviceUnlinkService.Issue/RedisService source
and real .NET HTTP observations. Local rand_core 0.6.4 src/os.rs documents OS entropy
and try_fill_bytes error behavior; no new random or crypto dependency was added.

Devices uses one SQL statement for account-plus-certificate ownership and linked
device retrieval, preserving the reference eager-load snapshot boundary. A left
join sentinel distinguishes an owned account with no devices from failed ownership.
It does not reuse Start filtering/deduplication or include primary-only devices.
Success uses the existing JSON/DateTime formatter; failed ownership reproduces the
ClientException envelope with fixed application/json and no charset negotiation.
Ordering is by device creation time descending. Link-ID tie ordering is deterministic
in Rust but is explicitly not claimed equivalent to uncharacterized .NET EF ties.

Certificate/Public projects only the public value, preserving exact owner queries,
nullable missing results and all six legacy DTO defaults. No stored private,
parent or audit fields are selected. Its MinValue timestamp remains unspecified.

Token/update uses a dedicated PostgreSQL connection per request so transactions
cannot absorb other endpoints' shared-client queries. A native nested transaction
restores a savepoint after the first failed insert, matching EF SaveChanges inside
an explicit controller transaction. Updates touch only changed ID/token properties
and audit fields; existing platform and idempotent audit remain untouched.
Broader provider transient retries/ambiguous commit recovery remain uncharacterized.

Renewal source notes (implementation pending reference gate):
- Legacy SHA1 is used only for X509 thumbprint identity; SHA512 remains the proof
  digest. RustCrypto sha1 0.11.0 documents the Digest API and legacy purpose:
  https://docs.rs/sha1/0.11.0/sha1/ .
- Windows SimpleName uses issuer CN, OU, O, email, alternate rfc822Name then first
  attribute; typed ASN.1 traversal is required, not splitting rendered DN text:
  https://learn.microsoft.com/en-us/windows/win32/api/wincrypt/nf-wincrypt-certgetnamestringa .
- Installed x509-cert 0.2.5 src/time.rs exposes UTC SystemTime; .NET local NotBefore/
  NotAfter versus UtcNow comparison must be preserved deliberately for this host.

Renewal implementation preserves the observed Windows issuer-name fallback:
CN > OU > O > email DN > first DN attribute > issuer-alt RFC822 for an empty DN.
Repeated attributes traverse reversed encoded RDN order, matching first textual CN.
The reference's local-time/UTC comparison is reproduced with chrono Local naive
fields compared to Utc naive fields; it is not silently corrected to UTC validity.
Malformed parent/proof/child data yields 500; a well-formed false RSA proof yields
400. Authorize retains its prior crypto-error-to-false behavior through a wrapper.
New dependency sha1 0.11.0 supplies the legacy uppercase DER thumbprint only.

This is bounded X509 compatibility, not a complete native certificate parser port.
Arbitrary Teletex/other ASN.1 string encodings, duplicate issuer-alt extensions,
pre-1970 times, noncanonical DER reencoding, PEM/trailing child and EC parent cases
remain explicit gaps until shared HTTP reference cases cover them. Different OS
name extraction and timezone/DST configurations also need separate characterization.

The first paired renewal run caught a native encoding mismatch: .NET accepts
CN=É😀 encoded as BMPString tag 1E with UTF16BE bytes 00C9 D83D DE00. The der crate's
BmpString correctly enforces UCS2 and rejects this Windows representation. The
adapter now decodes that tag as strict UTF16BE (even byte count and valid surrogate
pairs), retaining invalid-surrogate rejection. The shared HTTP Unicode case is the
regression guard; no assertion was weakened. Failed evidence is retained under
`http-parity-75fc1b0c1fdd4947a38fa61ab5233a60` (630 .NET, 629 Rust passed).

SignUp/check performs one read-only invitation/owner join. It deliberately tests
TryCount only after selecting the first exact unconfirmed match; moving the limit
into SQL would wrongly accept a later eligible duplicate. It trims only Username,
ignores invitation Delete/age, and never increments attempts. No new ordering is
introduced; physical/index-plan changes can affect the legacy unspecified first row.

SignUp/Code is a separate configuration-sensitive read-only action. The disabled
mode returns test after DTO validation, without touching Email. Enabled mode trims
Email and selects the newest eligible invitation by ID; null code does not fall
back to an older row. Null results use204, nonnull strings use MVC string negotiation.
Unlike SignUp/check, TryCount<10 is filtered in SQL before selecting a row.
Email is optional and its validation is intentionally minimal: exactly one @,
neither first nor last, no CR/LF. Required nullable GUID rejects null but accepts zero.
Sources: .NET10 EmailAddressAttribute and HttpNoContentOutputFormatter:
https://raw.githubusercontent.com/dotnet/runtime/v10.0.0/src/libraries/System.ComponentModel.Annotations/src/System/ComponentModel/DataAnnotations/EmailAddressAttribute.cs
https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.0/src/Mvc/Mvc.Core/src/Formatters/HttpNoContentOutputFormatter.cs
Rust's PASSI_DO_NOT_SEND_MAIL defaults false; paired tests map the same explicit
boolean into the reference AppSetting. Invalid startup configuration is rejected;
broader production configuration/error behavior remains outside this bounded slice.

Confirmation uses a dedicated request transaction. Eligibility and the second
invitation lookup intentionally have different filters, matching UserRepository.
Invalid-code attempt increments occur inside the transaction and are rolled back
when the controller throws. Null counts remain null; unchecked Int32 overflow is
preserved before rollback. No certificate/device/link changes survive failures.
The certificate email overload shares native-name decoding with renewal but has
its own date condition (NotBefore >= now) and common expired error for both limits.
No parent proof is required by the reference confirmation action.

User and link snapshots precede the device advisory lock. No additional user lock,
conflict suppression or atomic replay guarantee is introduced. Existing GUIDs take
precedence over client text; only an empty canonical GUID is parsed. SQL updates
only fields changed from the loaded snapshot, preserving EF's unchanged-field and
audit behavior. Same-owner races, concurrent external mutation, ambiguous commit
and provider retry semantics remain separate characterization work.

Signup bounded reference design (47 cases verified on both runtimes): reuse the SignupDto binding already
characterized for Code; EmailAddress permits null, then controller Trim fails500.
Use dedicated transactional SQL work, preserving separate existence and owner reads.
New owners reuse/create a locked device and gain an explicit device link; existing
owners do not adopt the supplied GUID/device. Generate an unbiased cryptographic
six-digit integer in [100000,1000000). Commit before queuing the email boundary.
The contract adapter records an invitation attempt locally and can fail after
recording. This establishes controller/SQL behavior, not SMTP delivery semantics.
The Rust route must remain gated on the validated isolated recorder capability
until a production email adapter is separately implemented and verified.
Prior-invitation removal and same-email concurrent signup remain unexecuted under
the user's no-deletion constraint. A passing zero-invitation path cannot establish
replacement parity. No deployment or frontend work is part of this increment.

Audit clock correction: .NET SaveChanges uses SystemClock in the application, not
PostgreSQL time. Rust now binds application Utc timestamps at every migrated audit
write. Two paired authorization regressions exposed 46–53ms reversals between
host-seeded timestamps and DB-clock updates. A database statement clock or
clock_timestamp is not equivalent to the application clock. Preserve no-op guards,
actors and cross-store ordering; do not clamp timestamps to prior values because
legacy wall clocks do not promise monotonicity. Exact cross-process clock jumps
and sub-microsecond audit timing are not part of the bounded parity claim.

OpenIDC identity-response validation boundary (2026-12-03, reference in progress):
keep the actual JwtBearer pipeline in HTTP characterization. A generic typed JWT
validator does not reproduce IdentityModel8.23 parsing: it can reject duplicate
registered claims differently or skip parsing an ignored audience. Validate each
ordered occurrence before applying last-value-wins; require issuer, signature and
expiration even though the action allows anonymous callers. Reuse the pinned rsa
crate's PKCS1/PSS verification, with an explicit RSA-only algorithm dispatch and
configured public keys. Never accept HMAC/none or token-supplied trust material.
No handwritten cryptographic primitives and no private signing key in Rust.

Primary sources inspected: installed rsa0.9.10 source (Pkcs1v15Sign/Pss) and tagged
IdentityModel8.23 implementation:
- https://raw.githubusercontent.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/8.23.0/src/Microsoft.IdentityModel.JsonWebTokens/Json/JsonWebToken.PayloadClaimSet.cs
- https://raw.githubusercontent.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/8.23.0/src/Microsoft.IdentityModel.Tokens/Json/JsonSerializerPrimitives.cs
- https://raw.githubusercontent.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/8.23.0/src/Microsoft.IdentityModel.JsonWebTokens/Json/JsonClaimSet.cs
- https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.12/src/Security/Authentication/JwtBearer/src/JwtBearerHandler.cs
The installed jsonwebtoken12 validator was inspected as an alternative; its typed
claim parsing differs, so adding it only as a crypto wrapper would add dependencies
without replacing the required compatibility parser. HTTP tests decide observed
behavior; these source references do not establish endpoint parity by themselves.

OIDC characterization refinements: validate nesting on wire bytes before duplicate
JSON keys can hide earlier deep values; default maximum is64 containers. Invariant
numeric-date strings permit grouping only in the integer portion. Accept the six
observed RSA/PSS URI aliases as exact mappings to the same cryptographic algorithms.
The real reference accepts a metadata-provided512-bit RSA RS256 key (confirmed actual
key/modulus size and IdentityModel8.23.0.0), despite the minimum-size map suggesting
otherwise when read in isolation. Preserve measured behavior; do not introduce a
stricter policy during parity migration. Synthetic normal signing keys remain2048.
The failed reference expectation and corrected evidence are retained in the task log.

UserInfo HTTP boundary (2026-12-03): preserve actual Bearer authorization and
CaseSensitiveClaimsIdentity8.23 inbound mapping. Expand only outer arrays, retain
ordered aliases/repeated roles, and distinguish missing credential challenges,
invalid-token diagnostics and authenticated missing-subject bare401. The global
AutoValidateAntiforgeryToken filter applies to POST. Rust currently rejects every
POST after authentication; negative cases do not establish valid-token CSRF parity.
No alternate token issuer, bypass or fabricated principal is introduced to claim
success. Claim projection reuses the verified JSON parser and configured RSA trust.
Primary sources used with .NET HTTP characterization:
- https://raw.githubusercontent.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/8.23.0/src/Microsoft.IdentityModel.Tokens/ClaimsIdentityFactory.cs
- https://raw.githubusercontent.com/AzureAD/azure-activedirectory-identitymodel-extensions-for-dotnet/8.23.0/src/Microsoft.IdentityModel.Tokens/CaseSensitiveClaimsIdentity.cs
- https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.12/src/Antiforgery/src/Internal/DefaultAntiforgeryTokenStore.cs
- https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.12/src/Security/Authentication/JwtBearer/src/JwtBearerHandler.cs
Coverage extraction now deduplicates collector attachment copies by SHA256 before
requiring one distinct report. Identical copies are not independent measurements.

UserInfo POST issuance prerequisite: standalone .NET-only fixture now renders actual
compiled OpenIDC Logout/_Layout/_LoginPartial/_ViewStart with Startup-relevant MVC,
JWT and antiforgery registrations. DataProtection key storage is an isolated retained
fixture directory. The observed GET returns500, emptybody, noSetCookie/formtoken;
serverexception identifies missing UserManager<IdentityUser> registration. This is
not a missing-view test and not fullproductionStartup. No fakeIdentity/view, synthetic
requesttoken or logoutPOST. Rustlogout route remains unpublished; this prerequisite
research does not increase pairedcase/operation counts. Keep successfulUserInfoPOST
as an explicit unresolved gap; source-only suspicion is now reproduced overHTTP.

Registered-client list boundary (2026-12-03, reference gate pending): use a separate
opt-in Identity connection, never PassiDbContext's schema/migration history. The
runtime list query must select only DTO columns (not ClientSecretHash), bind the
owner as a PostgreSQL parameter, and order by CreatedAt without inventing a tie
breaker or create-limit pagination. Reuse verified JWT parsing and its challenge
construction. ApiController action Unauthorized may produce ProblemDetails while
middleware challenge and Forbid have distinct response bodies; HTTP reference
assertions decide the observed result.

Primary implementation references inspected:
- ASP.NET Core 10.0.12 ProblemDetailsClientErrorFactory and DefaultProblemDetailsFactory:
  https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.12/src/Mvc/Mvc.Core/src/Infrastructure/ProblemDetailsClientErrorFactory.cs
  https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.12/src/Mvc/Mvc.Core/src/Infrastructure/DefaultProblemDetailsFactory.cs
- Installed tokio-postgres 0.7.18 source: Client query with typed bound parameters,
  Row::try_get for fallible column decoding, and separately driven Connection.
  Existing Cargo.lock dependencies suffice; no dependency upgrade is planned.

The Passi-only HTTP harness now clears and restores all OIDC runtime environment
settings, so inherited Identity configuration cannot open an unrelated connection
when verifying the Passi API. New Identity tests use explicit guarded synthetic
loopback settings and preserve their database/container after stopping it.

Registered-client creation implementation decision (2026-12-03): preserve the
reference's separate quota count and insert; no atomic twenty-row quota promise
is introduced. Generate identifiers and secrets using the OS random source, store
only SHA256 hashes, and return a web secret only in the creation response.
PostgreSQL timestamps lose sub-microsecond ticks; the HTTP response retains the
application's 100ns timestamp, matching the reference.

System.Uri and WHATWG URL parsing are not interchangeable. Frozen HTTP cases
require rejecting empty/escaped/backslash/control-character authorities before
WHATWG repair, and checking the raw host before IDNA mapping for HTTP loopback.
Fullwidth hostnames remain valid HTTPS strings but must not gain the HTTP exception.
IPv6 loopback includes ::1, ::127.0.0.1 and ::ffff:127.0.0.1; the mapped IPv4 rule
is exact 127.0.0.1, unlike ordinary IPv4's 127/8 loopback range. Preserve the trimmed
input strings in storage, not URL parser serialization. These bounded compatibility
guards do not establish equivalence for every possible System.Uri input.

Primary URI implementation references inspected alongside the .NET HTTP gates:
- https://raw.githubusercontent.com/dotnet/runtime/v10.0.12/src/libraries/System.Private.Uri/src/System/DomainNameHelper.cs
- https://raw.githubusercontent.com/dotnet/runtime/v10.0.12/src/libraries/System.Private.Uri/src/System/IPv4AddressHelper.cs
- https://raw.githubusercontent.com/dotnet/runtime/v10.0.12/src/libraries/System.Private.Uri/src/System/IPv6AddressHelper.cs

Update implementation boundary (2026-12-03): lookup exact owner and identifier
before business validation. Bind ClientUpdateRequest independently so unknown
clientType/owner/hash fields are ignored even with incompatible JSON types. Keep
identifier case while matching route literals without case sensitivity. Reuse the
frozen name/URI validators; update only name, URIs and UpdatedAt, preserving stored
CreatedAt/type/owner/hash. Check affected row count; a vanished row cannot yield a
false successful DTO.

The reference attaches a detached entity and writes all fields. Partial-column
writes are equivalent for the currently migrated list/create/update operations;
concurrent rotation or external changes could differ because the reference can
restore stale immutable fields, including a previous secret hash. That cross-action
race requires characterization before rotation parity is claimed. No speculative
stale-secret overwrite has been introduced. Encoded-slash historical client IDs
remain an explicit routing gap; generated identifiers never contain slashes.

Confirmed reference race (2026-12-03): standalone .NET-only HTTP diagnostic passed
1/1 in `oidc-http-parity-15b9817453494723b6c76327899ed4ab`. The retained
`registered-client-reference-race.json` records two real detached UPDATE statements
blocked behind a fixture-owned synthetic row lock. After release both API calls
returned200; Update persisted its name/URIs and restored the previous secret hash.
The secret returned by Rotate no longer matched storage. Reproduced on first attempt.
This is not shared parity evidence and is not included in the paired coverage union.

Rust currently updates disjoint columns and avoids this lost-secret write. User
behavior decision is pending: fix .NET and retain safe Rust behavior (recommended),
or reproduce the existing .NET behavior for strict parity. No .NET production code
was changed; no further Rust functionality should advance until this discrepancy
is resolved. Independent .NET reference-test preparation and regressions may proceed.

## Authorized fix for concurrent client updates and secret rotation

The user selected fixing .NET on2026-12-03. This supersedes the pending behavior
choice above. RegisteredClientRepository now separates UpdateDetailsAsync from
UpdateSecretAsync. Each attaches the detached entity as unchanged and marks only
its owned fields plus UpdatedAt modified. EF SaveChanges still checks affected rows;
no schema change or deployment is involved. RegisteredClientService selects the
correct operation. Rust already writes the corresponding disjoint columns.

This intentionally corrects the demonstrated legacy bug rather than preserving it.
Independent review found no required defect. The in-memory fake remains supplemental;
verification must use real PostgreSQL and actual HTTP in both blocked-write orders,
then portable concurrent requests with the identical shared suite on both runtimes.
Application-clock UpdatedAt and same-operation last-writer-wins behavior are unchanged.
Implementation reference: installed EFCore10.0.12 PropertyEntry.IsModified XML docs
state that only properties marked modified are updated by SaveChanges.

## Guarded login transport increment

The login reference exercises the real ApiController and MyRestClient against an
owned loopback HTTP dependency. The Rust bridge is opt-in and accepts only literal
127.0.0.1 HTTP with an explicit high port, a root URL, and a loopback Rust listener.
It sends to the fixture's fixed /controlled-start endpoint; production outbound
login remains disabled. General harnesses clear and restore both login environment
variables; only the login wrapper opts in. No proxy, redirects, TLS or real sender
is enabled by this increment.

Use the already locked Hyper HTTP/1 connection API and Tokio sockets, with an
abort-on-drop connection guard so cancellation cannot detach a hung socket task.
Retry the identical challenge and trace at one-second intervals, up to ten attempts,
stopping on2xx or400. Preserve the observed Newtonsoft property order validation,
scalar-to-string conversion, and HTTP output/error behavior in shared tests.

Limits remain explicit: response bodies are bounded to1MiB and decoded as UTF8;
legacy charset/compression/redirect behavior, transport failures/timeouts, wider
permissive JSON syntax/depth and floating-point formatting need further reference
coverage. Passing this slice is not production transport or whole-backend parity.

## Check validation and waiting boundary

The next gated Check increment uses a separate isolated Redis connection for built-in
clients and a controlled HTTP dependency. Reuse the legacy double-JSON Redis decoding
and perform GET only: no consumption, deletion, TTL refresh, or authorization code
creation is permitted in this read-only slice. Missing PostgreSQL client fallback is
an explicit gap. The real reference constructor supports Redis-only lookup.

Do not disguise the missing certificate/proof/authorization-code workflow as waiting
or success. In this explicitly synthetic mode a nonnull certificate thumbprint stops
with501 until that workflow has its own reference gate. This is intentionally outside
claimed parity; production Check is not published by the bounded validation slice.
The dependency URL configuration and Redis credentials must match the isolated
fixture guard, and general runners clear/restore all opt-in settings.

The subsequent69-case gate supersedes the temporary501 branch. Actual certificate
and server-challenge verification now writes fresh five-minute authorization codes
through the existing double-JSON codec. Shared69 passes both runtimes in
c7714499ae7246d9abd5ff9ed7995def. Retain the synthetic-only configuration boundary.
Base64 DER certificate bodies are decoded directly: the Rust PEM decoder required
64-column wrapping which .NET CreateFromPem did not require. This fixed21 observed
pair failures without weakening reference assertions. Wider PEM grammar remains a
gap. Preserve legacy replay and ignored session-expiry behavior for this migration;
any security-policy change needs a separate explicit decision and reference update.

## Explicit metadata publication

Discovery/JWKS27 shared cases pass d45d55c7ca994f529a8177322b7b7a63 against actual
AuthorizationController/TokenService and Rust. Validation trust and published signing
keys are distinct: PASSI_OIDC_METADATA_KEY_ID must select exactly one existing public
trust key. PASSI_CONTRACT_METADATA_RUN_ID plus literal loopback issuer/high port and
loopback listener gate publication. Missing or duplicate key selection is rejected.
Only public RSA n/e and fixed JWK metadata are returned; Rust needs no private key.
General runners clear/restore both opt-ins and the metadata wrapper generates them.

Keep production publication disabled while advertised login, token and logout flows
are incomplete. This RSA gate does not characterize X509, null-kid fallback, unsupported
key errors or production Startup. Token generation performed by the test fixture to
verify the public key contributes to coverage but does not establish token-endpoint
parity. On2026-12-03 the user authorized consumption of newly fixture-owned synthetic
authorization codes and refresh tokens in isolated Redis. This narrow exception
does not authorize deleting other data. The19-case reference passes with exact
ID-token duplicate audience serialization; refresh/protocol expansion and Rust
parity remain separate gates. Dedicated harnesses retain containers and enforce
explicit opt-in, fresh resource records and per-test Redis ownership checks.

## Explicit token signing and consumption

Shared token57 passes both implementations in ec98422ff81145a5be5d26a9921e0b83.
Validation trust alone cannot enable private signing. Require all three
PASSI_OIDC_TOKEN_REDIS_URL, PASSI_OIDC_TOKEN_SIGNING_KEY_PATH and
PASSI_OIDC_TOKEN_KEY_ID, plus explicit fixture-owned consumption marker/run.
Validate bounded PKCS8 RSA material against exactly one trusted public key before
connecting to isolated Redis. Listener and issuer are loopback-only. Preserve
observed duplicate IDaud, omitted refreshnonce, atomic code/token consumption,
auth failure ordering and30day refresh writes. Do not retry uncertain consumption.
The paired harness changes only baseURL; fresh client IDs and raw MGET snapshots
preserve reference records and every unrelated key. PostgreSQL client fallback is
the next reference gate. This is a bounded compatibility increment, not a production
signing/deployment configuration or whole-backend completion.

Registered-client token fallback16 additionally passes both runtimes in
ae1432c3d99f4d4482afdc51342d59cb. Use a separate read connection to the isolated
Identity PostgreSQL database; do not couple tokenauthentication to management
allowlists or ownerfiltering. Redis lookup remains first. Query by exactClientId,
map exact webtype to confidential and re-read for secretvalidation, matching
ClientStore. Verify no SQLcolumn/audit changes and no Rediscachepopulation.
Check fallback remains a separate API gate.

## News Markdown compatibility

Use pinned Comrak1.3.0 AST parsing with an explicit escaped renderer, checked against33 literal bodies through the same HTTP suite on .NET and Rust. Vendor the library locally with its license/provenance and a three-source-file patch: default-off Parse.disable_html rejects HTML block/inline recognition after angle-autolink handling. Enable it only for news. Upstream Markdig DisableHtml removes those parsers; repeatedly reparsing HTML nodes caused a measured96KB CPU regression and was rejected. No global cargo registry is modified. See backend-rust/vendor/comrak/PASSI_PATCH.md for upstream links and delta.

The accepted evidence is bounded: focused45 and full84 shared cases pass, but arbitrary Markdown grammar equivalence is not established. Keep explicit gaps in coverage records and add reference cases before extending behavior. Library unit stress checks supplement, rather than replace, HTTP parity.

## News context protection and coverage scope

News context uses the existing bounded database Data Protection key parser and
AES-CBC/HMAC implementation with explicit purpose lists. Historical admin cookie
entry points retain PassiApp/Cookies/v2; news uses WebApp/Cookies/v2 and the
WebApp antiforgery purpose. Preserve claim issuer values for antiforgery claim
UID derivation. Never authenticate through the synthetic fixture cookie list.
Shared HTTP checks independently validate generated token/cookie pairs through
real .NET IAntiforgery, including identity changes and wrong-purpose input.
Reference: https://raw.githubusercontent.com/dotnet/aspnetcore/v10.0.0/src/Antiforgery/src/Internal/DefaultClaimUidExtractor.cs
Preferred claim matching there is ordinal/case-sensitive; fallback ordering is
ordinal by claim type. This bounded gate does not certify key refresh, cookie
renewal/chunking, multiple identities or arbitrary duplicate-claim ordering.

Coverage is versioned by explicit assembly inventory and source hashes. The
core baseline includes eleven assemblies (18,361 lines/1,774 branches); historical
five/six-assembly results retain their own denominators. Mail and SampleApi remain
explicit unmeasured boundaries. See backend-contracts/coverage-scope.md and
core-coverage-baseline.v1.json. Do not equate aggregate line coverage with endpoint
parity, especially because12,890 baseline lines are database migration sources.

User scope amendment (2026-12-03): database migration implementations/history replay are excluded. Core runtime baseline v2 removes **/Migrations/** and measures5,471 lines/1,774 branches; v1 is historical. Keep compatibility with the existing schema, preserving migration files and data. New suites use runtime settings and verify the v2 manifest.

Additive reaction decision (2026-12-03): establish the actual .NET PUT contract before Rust and compare mutation workflows against separately restored copies of one binary PostgreSQL baseline. Initial complete row hashes and normalized configuration equality prevent target-specific seed answers; preserve every original row, dump and container. The logical run identity remains unchanged, with the physical Rust clone named using -rust. No DELETE/unreact is authorized by this slice.

Final paired evidence news-reaction-parity-1ba7ed0dc11b460a9431b8c5896978b9 validates real antiforgery binding, visitor creation, idempotent reaction persistence and production rate boundary. Runtime report221/5471 lines49/1774branches; reproduced available runtime union3006/5471 is a core subtotal, not full migration coverage. Multipart, concurrent inserts, clock-adjustment behavior and non-conflict insert failures remain explicit gaps. In particular Rust INSERT ON CONFLICT matches the tested uniqueness case but does not reproduce .NET's suppression of every DbUpdateException. Follow with reference-first lock-barrier concurrency and multipart tests before expanding parity claims.

Reaction extension evidence (2026-12-03): reference0a60e7f8dae1474fb56ee47641e9e4f7 and pair0e39f7efb82c48068c9b5d5cffcfd891 establish multipart fallback plus concurrent additive PUT behind a real SHARE table lock. Observe overlapping pending HTTP requests and at least one host INSERT lock waiter; do not infer two simultaneously executing statements on a single shared connection. Finally release the read-only lock transaction and assert one full row, both exact DTOs and replay immutability.

A valid antiforgery header still permits MVC form value-provider parsing for route parameters. Missing multipart boundary therefore produces the observed validation-error problem, distinct from antiforgery's problem. Rust preserves this stage order. Generic malformed-form messages, charset/disposition/resource limits and URLencoded boundary behavior remain unverified differences; no broader binding equivalence claim. Expanded runtime report225/5471 lines49/1774branches; reproduced available union3010/5471. Previous unrelated read/context regressions remain valid evidence for those unchanged paths.

Admin news read checkpoint (2026-12-03): GET /api/news/admin/posts and GET /api/news/admin/posts/{slug} pass 26 identical shared cases on both targets in news-admin-read-parity-93c4e4a7a3f64b73830fdcd0839715cb (.NET 19.2s, Rust 2.2s), following frozen .NET reference e4d24596845148c39bfbd9a1b99a6c5a. Bounded operation credit is now 46/101; full migration remains incomplete. No admin mutation or DELETE was implemented or called.

The fixture uses actual Cookies tickets and database-backed WebApp Data Protection, with full immutable NewsPosts, NewsReactions and DataProtectionKeys snapshots. Anonymous, malformed, expired and unauthenticated-identity cookies receive exact 401 ProblemDetails. Authenticated non-admins receive the observed legacy MVC cookie-handler empty 302 with absolute AccessDenied/ReturnUrl, not an assumed API 403. Allowed email casing/aliases and URI-email precedence are tested. Administrators receive all nine stored fields, including drafts and future-published rows; the list checks all 63 exact rows and production ordering keys without promising order among ties. Detail covers published/draft rows, missing and case-changed slugs, route casing/trailing slash and XML Accept fallback.

Rust reuses real cookie decryption and adds only read dispatch plus parameterized PostgreSQL queries; all state remains unchanged. News84 paired regression e679d0539a874497b1c74fd478a1a85f passes both targets. Rust 39 tests pass, 6 remain intentionally ignored; strict Clippy and formatting pass. Runtime measurement is 127/5471 lines and 31/1774 branches. The source-line reconciliation reproduces 3034/5471 available core runtime lines (+24 from 3010), preserving earlier Context/reaction hits: historical six-assembly union 3158, minus 139 covered migration lines, plus 15 added-library hits. Baseline v2 verifies unchanged; branches are not summed and this is not whole-backend coverage.

Remaining boundaries: admin mutations, nullable/legacy corrupt rows, exotic encoded slugs/redirect queries, forwarded HTTPS/path-base hosting and unsupported methods are not characterized here. Existing cookie multi-identity, non-ASCII case folding, renewal, chunking and runtime key refresh gaps remain. Exact tied-row order is deliberately unspecified. All synthetic containers and evidence are retained.


Admin Markdown preview checkpoint (2026-12-04): POST /api/news/admin/preview passes 73 identical shared cases on both targets in news-admin-preview-parity-f1b1c9cc285747a7929e278aa0bde995 (.NET 19.7s, Rust 3.0s), after frozen .NET reference 602715d1c9314166a94d13cb19791450. Bounded operation credit is 47/101; full migration remains incomplete. The endpoint renders supplied synthetic text only; no database mutations, notifications or DELETE actions occur.

The shared fixture uses actual protected Cookies identities and antiforgery cookie/request pairs from the public context endpoint. Anonymous, malformed, expired and unauthenticated-identity cookies receive 401 after valid binding; authenticated non-admins receive the observed empty legacy-MVC 302 AccessDenied redirect. Missing/tampered/cross-identity CSRF is rejected before malformed JSON; malformed JSON with valid CSRF is rejected before member/anonymous authorization. Every request checks complete NewsPosts, NewsReactions and DataProtectionKeys state. Success compares the exact one-field HTML response against the existing 33 literal Markdown corpus entries, not a production-renderer-generated oracle.

Binding cases cover missing/null/empty Markdown, ignored properties, case-insensitive last-property precedence, empty/null request bodies, JSON object/type failures, supported text/json and application/*+json, unsupported or absent Content-Type, and XML Accept fallback. No-body/no-Content-Type is the observed 415; an empty or null application/json body produces the exact non-empty-body validation problem. Errors compare full ProblemDetails fields except the unpredictable nonempty traceId. The initial Rust pair 61e1446d392d46129378251fae92636c retained two array error-position mismatches; general structural-token position handling fixed them without changing reference literals.

Rust reuses existing real CSRF and cookie validation and the verified Markdown renderer. An ordered typed serde visitor retains duplicate property semantics. Other malformed JSON syntax diagnostics remain generic and are not claimed equivalent to .NET; unusual invalid whitespace prefixes, encoding/BOM/charset and body/depth limits, preview form fallback/malformed forms, and unsupported methods remain uncharacterized. Inherited Markdown parser and cookie lifecycle/multi-identity/non-ASCII case-folding gaps remain. Independent review found no material defect in the covered cases.

Admin-read26 regression passes both targets in news-admin-read-parity-9294337d9f4643a8919472593f3b02f2 after factoring the shared denial response. Rust39 tests pass,6 ignored; strict Clippy and fmt pass. The preview report measures194/5471 lines and66/1774 branches. Reconciliation reproduces3036/5471 available core runtime lines (+2 from3034), with historical six-assembly union3160 minus139 covered migration lines plus15 added-library hits. Baseline v2 remains unchanged; migrations are excluded, branches are not summed and this is not whole-backend coverage. Evidence and synthetic containers are retained.


Admin-read26 regression also passes both targets in news-admin-read-parity-67a25b89679c4a71a16e4bd68c47013e after the captured-identity refactor. Final source and checkpoint documents are frozen for graph refresh.


Update regression verification: create workflow69306676c3004781bbee8c1f6a26f54e passes both (.NET21.5s/Rust4.8s), preview73 b1b4e600bbbd4beb91cbda32b244ba90 passes both (.NET19.9s/Rust2.9s), and admin-read26 33ae4ee014544537a6a220e53aa269ea passes both. All owned HTTP runners are complete; containers and data are stopped/retained. Source and checkpoint documentation are frozen for graph refresh.

Publication regression verification: admin-read26 passes both targets in news-admin-read-parity-1579a3fc0b244c128e1114789f3ac104. All owned HTTP runners are complete; source and checkpoint documentation are frozen for graph refresh.






