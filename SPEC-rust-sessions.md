# Spec: Rust session repository increment

## Scope

Port the persistence workflow of `Repos/SessionsRepository.cs` after capturing its
behavior with the actual .NET implementation. Preserve session Redis records,
PostgreSQL state, linked-device selection and account/certificate ownership queries.
The repository increment leaves HTTP unchanged. The subsequent bounded check/
cancel HTTP increment is specified in `SPEC-rust-session-http.md`; approval,
notification and production rollout gates remain open.

## Acceptance criteria

1. A shared fixture captures all SessionTempRecord fields, PascalCase property
   order, numeric nullable status, optional confirmation number, UUIDs, UTC time
   precision and the double JSON encoding under `Models.SessionTempRecord.<guid>`.
2. Tests against real .NET repositories and isolated PostgreSQL/Redis establish
   begin/check/cancel/verify behavior, missing-cache handling, canceled approval
   no-op, signature retention on cancel and audit fields. Repeated transitions
   that change no SQL values must preserve SQL audit fields, as EF does.
3. Rust reproduces normal writer-produced records and sequential repository
   behavior. Invalid configuration and malformed cache data return errors.
   A cached record whose Guid differs from the requested key is rejected before
   any write; this intentionally tightens corrupt-record handling.
4. Active-session selection requires a UserDevices link, excludes statuses 1/2,
   accepts null/error status, includes the exact expiration boundary, and chooses
   the newest creation time. A missing cache record for that selected row returns
   no session rather than falling back to an older row.
   Equal creation timestamps use Guid as a deterministic tie breaker.
5. Account sync requires both supplied account identifiers and a linked device;
   certificate/session lookup requires matching owner and email. These are storage
   filters, not authentication or certificate proof validation.
6. Cross-language tests pass .NET-produced sessions to Rust and Rust-produced
   sessions back through .NET. Both stores use dedicated random loopback ports.
7. Baseline tests, formatting and Clippy remain green, followed by independent
   review. No production calls, deployments, data removal or device actions.

## Legacy behavior and limits

Redis and PostgreSQL are not one transaction. Preserve operation ordering:
begin writes cache then SQL; cancel writes cache then SQL; verify writes SQL then
cache. Surface failures rather than silently retrying an uncertain operation.
Cancellation preserves stored signature/certificate fields. Updates reset Redis
TTL but preserve the session's original ExpirationTime. The repository itself
does not validate expiry, signatures or valid state transitions beyond refusing
approval of a canceled cached record.

Concurrent approval/cancellation and cross-store partial failures are not solved
by this compatibility increment. The later check/cancel increment remains an
undeployed, explicitly configured slice; approval endpoints and production
cutover require their concurrency and recovery policy to be implemented and
tested. Legacy repository behavior is evidence, not a security guarantee.

## Verification

`./scripts/test-rust-backend.ps1 -SessionInterop` runs foundation, Redis,
PostgreSQL and session checks. The option enables both isolated stores, then runs
.NET characterization, .NET session seed, Rust workflows and .NET reverse reads.
Containers are stopped and retained. The default script performs offline tests.
