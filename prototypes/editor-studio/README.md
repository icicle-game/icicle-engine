# PROTOTYPE — editor shell visual target (#652), throwaway

Static HTML/CSS rendering of the redesigned self-hosted GPU Editor shell, shot with headless
Chromium. It is the reference image implementation slices compare against; it is not code to
merge. It only uses effects the GPU UI renderer has: per-corner radii, inner borders, outline
focus ring, soft shadows on floating layers only, backdrop blur on viewport overlays only,
Oklab gradients only on colour tracks.

```sh
node prototypes/editor-studio/tokens.mjs        # theme seeds -> tokens.css / tokens.js / tokens.json
node prototypes/editor-studio/compare-tokens.ts # cross-check against packages/ui deriveColorTokens (0 differences)
node prototypes/editor-studio/build-icons.mjs   # Lucide 1.73.0 SVGs (cached in .icicle/scratch/lucide) -> icons.js
node prototypes/editor-studio/shoot.mjs .icicle/scratch/shots/final   # 11 PNGs
```

Open one screen by hand: serve the repo root and visit
`/prototypes/editor-studio/index.html?screen=default|menu|palette|play|start|theme-editor&theme=glacier|glacier-light|basalt|glacier-contrast&locale=en-US|zh-CN&w=1600&h=900`.

- Fonts: `packages/text/fonts` (Inter with `tnum` on digit runs, JetBrains Mono, Noto Sans SC GB2312 subset).
- Viewport and Game images: real frames of `examples/realtime-gi` from `icicle run` with
  `scene/edit.irun` / `scene/play.irun` (hardware GPU), the selection outline from
  `render.set_highlight`; material thumbnails from `render.thumbnail`. The Move gizmo is drawn as
  an SVG on top of the frame, standing in for the Debug Draw the Edit App will render into it.

## Critique log

Round 1 (first full set)
- Viewport groups A/B/C overlapped (absolute x guessed) -> one flex row, 4 apart.
- Inspector labels truncated at 84 -> label column 100 (fits three 56 px components at 320 wide).
- Checked checkboxes filled with ink were the brightest chrome on screen -> neutral box, check in text.primary (ADR-0065 amended).
- Main menu 200 wide clipped "Search Commands… Ctrl+K" -> menus size to content; that item dropped (Help has it).
- Light: Play segmented control invisible on the header (surface.control vs surface.app 1.03:1) -> header.controlBg = surface.panel in light (ADR-0060/0061 amended).
- `back-wall` rendered as `back - wall`: Inter's tnum makes hyphens tabular -> tnum only on digit runs (ADR-0064 amended).

Round 2
- Splitting digit runs into spans added flex gaps in the status bar -> wrap each text node in one span.
- Asset names middle-ellipsised into `chrome.…aterial` -> show the file stem, type is the colour bar.
- Tooltip wrapped at 250 -> max-content up to 280.

Round 3 (interaction ADR-0066 landed)
- Palette and menu highlight: selection.focused / state.hover -> state.press; palette match in bodyStrong + text.primary, rest text.secondary; no accent in the palette.
- Pause/Step keys F7/F8; File menu ends with Quit Ctrl+Q; tooltip padding 4x8, offset 8, max 280.
- Numeric fields: default values text.secondary, changed values text.primary; units at the field's right end; floats keep one decimal (`0.0`, `0.7`).
- Scale ratio lock left of the reset slot misaligned the X/Y/Z columns and pushed components under 56 px -> lock at the end of the label column (ADR-0066 amended).
- Theme editor: separate sliders -> numeric fields with neutral soft-range fill; accent colour field opens a Popover with L/C/H Oklab tracks.
- Play: Stop icon was secondary (CSS order) -> accent.base on accent.muted.

Round 4: all 11 shots re-read against the five principles; no further changes.
