# Passi Table — Roads & Cities promo

The English 30-second Remotion composition is `PassiTableTilesEn` (1920×1080, 30 fps).
It is an **animated prototype**, not a gameplay recording. The board uses a fixture shared
with the landing page. `src/tile-fixture.ts` validates its tile connections and the suggested
placement against the current game's north/east/south/west edge definitions.

## Files to copy into another Remotion project

- `src/tiles-index.ts` — standalone entry point
- `src/tiles-en.tsx` — composition and scenes
- `src/tile-fixture.ts` — legal board, rotations, atlas mapping and validation
- `public/reviewed-tile-atlas.png` — copied unchanged from `src/games/carcassonne/assets/reviewed-tile-atlas.png`
- `subtitles.tiles.en.vtt` — optional English text track

Use the versions of Remotion, React and TypeScript in `package.json`. No other project
source files are required. The MP4 intentionally has no audio; the story is readable
from its on-screen English text. The illustrated QR is a decorative prototype element.

## Rebuild

From this folder:

```powershell
rtk npm install
rtk npm run typecheck
rtk npm run poster
rtk npm run render
rtk ffmpeg -hide_banner -loglevel error -y -i out/passi-table-tiles-en.mp4 -c:v libx264 -preset medium -crf 25 -pix_fmt yuv420p -movflags +faststart -an out/passi-table-tiles-en-web.mp4
```

Deliverables are in `out/` and use the `passi-table-tiles-en` prefix.

## Platform promo

The latest landing uses the 40-second platform promo. See
[README.platform.en.md](README.platform.en.md) for its source and rebuild commands.
The original tile-game composition and scripts are retained.
