# 0006: Host the board game showcase and interest form in WebApp

Status: Accepted

Date: 2026-11-29

## Context

Passi Table needs a public English landing page, an optional Russian translation,
an English animated demonstration of the existing tile game prototype, and an
early-access interest list. No payments or automated email delivery are required.

## Decision

Serve `/board-games/` as static files from the existing WebApp public directory.
Use the existing WebApp PostgreSQL context for a small additive interest table.
Use the application's antiforgery protection for anonymous submissions, with a
bounded process-local rate limiter keyed by the validated antiforgery cookie.
Visitors share the reverse proxy address, so that address is not a useful visitor
identifier. A separate aggregate cap bounds accepted submission traffic.

The video uses Remotion, as the existing Passi promotional video does. It animates
the current tile artwork and a board fixture whose neighboring edge parameters
match after rotation. It is identified as an animated prototype demonstration,
not a recording of gameplay or an announcement of a licensed commercial title.

## Consequences

- No new external form, analytics, email or video service is needed.
- Signup details are private and have no public listing endpoint.
- Data deletion and consent withdrawal are handled through the existing contact.
- Rate limits are per process, suitable for the current single WebApp instance.
- HAProxy must route `/api/board-games` to WebApp rather than the mail API.
- The first publication uses a scoped WebApp deployment with backups. The existing
  broad deployment script recreates unrelated containers and is not used here.
