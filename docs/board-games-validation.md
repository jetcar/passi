# Board game landing publication — 2026-11-29

Published at https://passi.cloud/board-games/.

## Completed checks

- Vue type check and production build completed.
- Linux x64 .NET publication completed; existing migration naming warnings remain.
- Remotion English video rendered at 1920×1080, 30 fps, 30 seconds; all six scenes
  visually inspected. The video intentionally has no audio.
- Tile fixture matches the current game edge parameters, atlas slots and rotations.
- Independent review covered the signup API, migration, proxy routing and page.
- Live browser: HTTP 200, English default, Russian toggle changes the visible text,
  no page exceptions, no horizontal overflow at desktop and 390px phone width.
  Local inspection also covered 320px width.
- Live video playback confirmed 1920×1080 and 30 seconds; range request returned
  HTTP 206 with `video/mp4` and the expected 2,014,475-byte resource length.
- The published signup form accepted a synthetic `.invalid` address. PostgreSQL
  confirms one retained record, locale `en`, consent version `board-games-v1`.
  A repeated submission returned success while retaining exactly one record.
- Migration `20261129120000_AddBoardGameInterest` is applied.
- Main site health and OIDC discovery both return HTTP 200. Only WebApp was
  restarted; the proxy received a validated soft reload. Other containers stayed up.

## Corrected publication issue

Initially `/board-games/index.html` worked but `/board-games/` returned the SPA.
Endpoint routing selected the fallback before default-file resolution. A narrowly
scoped rewrite now resolves the landing before routing; the public short URL was
checked again after deploying the fix.

## Records and scope

Local screenshots and browser results are retained in the board-game workspace
under `marketing/preview/published-*`. Backups and recovery instructions are in
`board-games-landing.md`. No submitted records were removed and no email was sent.

PostgreSQL reports a pre-existing collation-version mismatch (2.36 versus 2.41).
The migration and signup queries succeeded; database-wide maintenance is outside
this publication and was not performed.
