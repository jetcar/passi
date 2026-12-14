# User management and service SSO

## Runtime boundary

All new API, authentication, and authorization behavior belongs in `backend-rust/`. Do not implement this feature in .NET. The existing .NET services may remain for unrelated legacy routes or rollback; they are not an implementation target. The WebApp is Vue and calls Rust through the existing `/passiapi` route.

## Identity and policy

- Passi `Users` remains the canonical account directory; keep the existing OIDC subject stable.
- Admins are authorized through the existing `Admins` allowlist.
- Account state is derived as `pending_confirmation`, `active`, or `suspended`.
- Independent service grants are `passi`, `mailer`, `smarthome`, and `finance`; suspension blocks every service.
- Legacy accounts without policy rows retain access. New accounts get Passi enabled and the other grants disabled.
- A latest unconfirmed invitation blocks sign-in. Selection is deterministic by creation time then record id.
- Finance and Mailer OIDC resources are exact matches. Caller-provided or unknown resource values cannot grant access.
- Rust OIDC checks current grants before issuing an authorization code, code exchange, and refresh. SmartHome checks its account/service policy at request boundaries. Mailer consumes the Rust OIDC grant before creating a local webmail session.
- Do not expose certificates, private keys, session signatures, invitation codes, or push tokens to the manager UI.

## User manager

- `/admin/users` lists accounts, state, a bounded device/session summary, and four grant switches.
- Rust endpoints are under `/passiapi/api/Admin/Users`: GET supports bounded search/paging; PUT changes account suspension or one known grant.
- Writes require the existing authenticated admin cookie, same-origin validation, and a double-submit CSRF token.
- Every actual change updates the policy row and audit record in one database transaction. A no-op does not add an audit event.
- No account, device, session, database, or container deletion is part of this feature.

## Schema and verification

`backend-rust/migrations/20261211_user_service_access.sql` is an additive schema artifact and is not auto-applied. Test it only on synthetic PostgreSQL before a separately authorized deployment. Rust is the sole runtime implementation; verify Rust API behavior against isolated PostgreSQL/Redis and controlled dependencies. Record coverage and explicit gaps in `tasks/user-management-sso-plan.md`.
