# Rust migration review snapshot

This PR publishes the in-progress Rust backend and shared .NET/Rust contract
harness from the local migration workspace. It is not a production cutover.
Docker and deployment workflows still select the existing .NET services.

## Provenance and status

- Source workspace: `codex/ios-sideloadly` at `2c3471c5`, plus uncommitted
  migration sources.
- PR base: `main` at `813272fbb690c31c919a6b850538cd82edebffdc`.
- Historical checkpoint on 2026-12-04: 96/101 controller operations exercised
  within bounded shared-contract scenarios. This is not 95% production readiness.
- Historical source-line coverage: core 3883/5471, Mail separately 488/1761.
- The detailed records in `tasks/rust-backend.md`, `backend-rust/README.md`,
  the specifications and ADR describe the original workspace runs. They do not
  establish parity with this newer `main` revision.

Generated test directories, database dumps, cookies, synthetic key material and
machine-local resource manifests are retained in the original workspace, not
published in Git. Evidence links into those directories therefore require that
workspace. Shared fixtures, test sources and runners are included here.

## Remaining integration work

1. Adapt the three reference-host factories in `OidcLoginHttpContractTests`,
   `OidcCheckHttpContractTests` and `OidcUserLoggedInHttpContractTests` to the
   current `ApiController` constructor. A fresh build on this PR base fails with
   three CS7036 errors: the old factories lack `ILoginRateLimiter`,
   `ILoginStartTokenService` and `ResourcePolicy`. Their actual behavior must be
   included in the new reference captures, not replaced with bypassing stubs.
2. Reconcile and rerun contracts against current `main`. The original workspace
   differs in OIDC discovery/PKCE, scope-filtered UserInfo, logout handling,
   client-update concurrency and authentication dependencies. Local .NET logout
   and repository changes need a focused integration review; this snapshot does
   not replace current production files with older versions.
3. Complete Rust comparisons for SMTP send and IMAP import, then the remaining
   operations and transport/concurrency/authentication lifecycle gaps in the log.
4. Reproduce historical coverage baselines against the selected reference revision
   before treating those numbers as current coverage.
5. Complete full-host integration, container/CI wiring and staged deployment gates.

## Local verification commands

Fresh checks in the PR worktree on 2026-12-04:

- Rust formatting check: passed.
- Strict all-target Rust Clippy (`-D warnings`): passed.
- Rust test compilation: passed; 42 tests passed across the executable suites.
  Six store-backed tests are explicitly ignored. Windows denied execution of
  the five-test `http_compatibility` executable (OS error 5); those tests did not
  run, so the overall `cargo test --all-targets` command did not pass.
- Core .NET contract build: blocked by the three CS7036 errors described above.
- Mail .NET contract build: passed with the dependency warnings described below.
- `git diff --check`: reports pre-existing trailing whitespace/blank EOF lines
  in the imported snapshot and vendored documentation; not a clean check.

Full HTTP parity and production integration were not rerun for this snapshot.

```powershell
cargo fmt --manifest-path backend-rust/Cargo.toml -- --check
cargo test --manifest-path backend-rust/Cargo.toml --locked --all-targets
cargo clippy --manifest-path backend-rust/Cargo.toml --locked --all-targets -- -D warnings
dotnet build BackendContractTests/BackendContractTests.csproj
dotnet build MaillerContractTests/MaillerContractTests.csproj
```

Mail tests require the `jetcar/mailler` checkout in the existing `mailler/`
gitlink directory at the commit pinned by this repository (`git ls-tree HEAD
mailler`). The legacy checkout has no `.gitmodules`; clone that repository into
`mailler/` and check out the pinned commit before building the Mail test project.
Its fresh build succeeds, with existing NU1902/NU1903 warnings for the pinned
Mailler dependency `System.Security.Cryptography.Pkcs` 10.0.0. Historical Mail
runs also used local changes and require fresh confirmation.

Store-backed Rust tests are ignored by default and require isolated-store
runners. HTTP parity scripts create their own loopback fixtures or require
manifests from earlier preparation phases. Consult each script's parameters and
`backend-contracts/README.md`; a default unit-test pass is not a full parity pass.
