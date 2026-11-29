# Passi Table landing page

Public URL: `https://passi.cloud/board-games/`

Source: `WebApp/vue-project/public/board-games/`. Vite copies this directory to
`WebApp/wwwroot/board-games/`. A narrow rewrite before endpoint routing serves its
index, avoiding the SPA fallback that otherwise captures extensionless paths.
The address without a trailing slash redirects to `/board-games/`.
During Vite development, open `/board-games/index.html` explicitly.

English is the default. The page also has a Russian language selector and supports
`?lang=en` and `?lang=ru`. The 40-second English platform video is an animation using prototype game
assets, not a gameplay recording. Its source is in `videos/board-games/`.

## Interest form contract

1. GET `/api/board-games/interest/token` with same-origin cookies. The response
   contains `csrfToken` and `csrfHeaderName` and establishes an antiforgery cookie.
2. POST JSON to `/api/board-games/interest`, preserving the cookie and sending the
   returned token under the returned header name:

```json
{"email":"player@example.com","role":"player","locale":"en","consent":true,"website":""}
```

Roles: `player`, `creator`, `publisher`. Locales: `en`, `ru`. Consent is required.
`website` is an invisible honeypot. A successful response is `{"accepted":true}`.
Duplicates return the same response and do not overwrite the original record.
No email is sent. The submit button is enabled only after JavaScript installs
the handler; the HTML form also has POST semantics to avoid URL disclosure.

Migration `20261129120000_AddBoardGameInterest` creates `BoardGameInterests` and
a unique normalized-email index. Stored fields: email, normalized email, role,
locale, UTC consent timestamp, and consent text version `board-games-v1`.
There is no public export or listing endpoint. Contact: `admin@passi.cloud`.

## Scoped publication and recovery

The first release is deployed to the existing `passi-webapp-1` container. Preserve
its configuration, certificates, ACME mount, environment and version.txt. Copy
only published assemblies/runtime metadata and generated public site files.
Stop the WebApp container during assembly replacement, then start it so EF applies
the additive migration. Keep all existing static files; no cleanup is required.

The HAProxy config adds `/api/board-games` to `is_webapp_api`. Validate with
`haproxy -c` before a master-worker USR2 reload. Do not recreate other containers.

Production backups for this release are stored in the protected directory
`/home/jetcarq/releases/board-games-20261129/`: `webapp-before.tar` and
`haproxy-before.cfg`. To recover, stop only WebApp, restore its archived files,
then start it. Restore the proxy config and validate it before reloading. Leave
the additive interest table and all submitted records intact.

The normal main-branch workflow invokes a broader destructive deployment script;
this scoped release uses a `[skip ci]` commit. Future regular image builds include
these committed sources. A patched running container is not a newly pushed
registry image.

## Platform video revision

The landing uses media/platform-en.mp4 and media/platform-poster.png. Previous
video assets remain available. The animation presents a multi-game library,
automatic setup, rules, hints and a planned photo/rules-to-game workflow. AI scenes
are labelled PLANNED FEATURE / CONCEPT. This is a product vision animation, not
a screen recording; it has English on-screen text and no audio.

This static update requires no container restart. Its backup is
board-games-before-platform-video.tar in the protected release directory.
