# Passi Table platform promo

`PassiTablePlatformEn` is a 40-second, 1920×1080, 30 fps Remotion composition.
It presents the **platform vision** through an illustrative library and one
Roads & Cities prototype example. The photo/rules and AI drafting workflow is
visibly marked **PLANNED FEATURE · CONCEPT** in every relevant scene. A human
reviews the draft before saving it. The video has no audio; English on-screen
text carries the story, with an optional `.vtt` track.

## Standalone source files

- `src/platform-index.ts` — Remotion entry point
- `src/platform-en.tsx` — composition and scenes
- `src/tile-fixture.ts` — legal prototype board and tile art mapping
- `public/reviewed-tile-atlas.png` — copied unchanged from the current game
- `subtitles.platform.en.vtt` — optional English subtitles

Use the dependency versions in `package.json`. The QR imagery is not used in
this platform video. Other library cards are illustrative game concepts and
make no licensed title or release claim.

## Rebuild

From this folder:

```powershell
rtk npm install
rtk npm run typecheck
rtk npm run poster:platform
rtk npm run render:platform
rtk ffmpeg -hide_banner -loglevel error -y -i out/passi-table-platform-en.mp4 -c:v libx264 -preset medium -crf 25 -pix_fmt yuv420p -movflags +faststart -an out/passi-table-platform-en-web.mp4
```

Deliverables are in `out/` and use the `passi-table-platform-en` prefix.
