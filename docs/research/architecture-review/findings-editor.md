# packages/editor architecture walk

Read-only. I ran no tests; every bug below comes from reading the code path. Non-test source is about 30.7k lines. ADR-0061, 0062, 0063 and 0066 I read in large part; 0059 and 0020 in full or nearly so; 0060, 0064 and 0065 by outline only. `settings.ts`, `dock.ts`, `theme-editor.ts`, `palette.ts` and `header.ts` I only sampled.

All paths are relative to `packages/editor/src/`.

## Already well designed (leave alone)
- **Deep modules with small interfaces:** `cache.ts`, `selection/entities.ts` (incremental index), `selection/list.ts`, `selection/selection.ts`, `commands/registry.ts`, `commands/when.ts`, `dock/model.ts`, `vfx/graph.ts`, `timeline/keys.ts` and `time.ts`, `viewport/camera.ts` and `gizmo.ts` (pure geometry), `fields/number.ts`, `status-feed.ts`.
- **Tests:** `undo.test.ts` crosses the interface properly. `projectEditor` drives the real protocol.
- **Protocol seam (ADR-0020/0059):** it holds. Nothing bypasses it.

## Ranked candidates

### 1. One "authored document" module for `.imaterial`, `.ivfx` and `.ianim` (Strong)
**Files:** `inspector/material.ts:98-328`, `vfx/vfx-graph.ts:488-673`, `timeline/timeline.ts:265-345, 414-449`.

**Problem.** Three implementations of load, live preview (latest wins), write, undoable action with conflict check, revert, and noticing outside changes. The undo core is the same text three times:
```ts
material: if (canonical(json) !== canonical(from)) throw new IcicleError("icicle.conflict", `"${p}" changed since this edit.`)
vfx:      if (expected !== undefined && JSON.stringify(await read()) !== JSON.stringify(expected)) throw …same
timeline: if (!sameJson(json, fileJson(expected))) throw …same
```

**Differences among the copies**

| | Material | VFX | Timeline |
|---|---|---|---|
| Conflict compare | sorted keys, drops nulls | compares with re-read `held` | sorted keys, keeps nulls |
| Writes serialised | No | Yes (`chain`) | No |
| `before` for undo | `saved`, set only after the write | set at once | passed in |
| Outside change | polls `asset.info` each 1 s | polls each 500 ms | **never** |
| Failed drag write | Toast, re-read | Toast, rollback | **silently swallowed** (`:573-577`) |
| App still shows the preview after a failed write | yes | yes | yes |
| Cancel | `asset.reload` | `asset.preview(file)`, so the Asset stays `previewed` | `asset.reload`, no `.catch` (`:593`) |

**Bugs that follow**
- **Material undo conflict.** In `material.ts:286-307`, overlapping writes (held arrow key) both capture the same `before`. Undo reverts the second write to the oldest value, then conflicts on the first.
- **Material mid-drag reset.** In `frame()`, `stale && !reading && !pumping` re-reads while a drag is held still. Any world change sets `stale`, so the field can jump back.
- **Timeline overwrites outside edits.** An agent's `.ianim` edit is never noticed, and the next drag overwrites it without a conflict.

**Change.** `createAssetDocument({call, undo, now, kind})` giving `doc / state / error / open / preview / commit / revert / changed(paths)`. Drive outside changes from the `asset.file_changes` feed, which `assets.ts` already pulls at 4 Hz and gives only to thumbnails (`editor-plugin.ts:1057`). Panels keep drawing, plus `encode`/`decode` (Timeline's `fileJson`).

**Deletion test.** The complexity reappears in three panels, as it does today.
**Tests.** One suite for overlapping writes, conflict, failed write and outside change, replacing three full-editor paths.
**Lines:** about -150 to -200. **Risk:** medium (generation handling). **ADR:** none.

### 2. Undo gestures hold a handle instead of ambient nesting; one field-edit adapter (Strong)
**Files:** `undo.ts:182-240`, `viewport/viewport.ts:517-585, 791, 921-928`, `inspector/inspector.ts:362-450`, `vfx/vfx-graph.ts:676-712`, `timeline/timeline.ts:557-597`, `theme-editor/theme-editor.ts` (`edit`).

**Problem.** `begin/end/cancel` act on "whichever stack is current". Callers re-resolve it per event (`edits()` at `viewport.ts:507`, `context()?.undo` at `inspector.ts:371, 401`), and the current stack changes on Play and Stop.

**Bugs**
- **Serious: main's Undo stays open.** F5 during a Gizmo drag makes `follow()` set `grab = undefined` (`viewport.ts:573`) with no `end` or `cancel`.
  - `nesting` stays 1. From then on nothing enters the stack, `undo.position` stops moving, the Scene never shows dirty and no recovery save is written.
  - A later Esc-cancel sets `nesting = 0` and **reverts everything since**.
  - The same happens on Stop or a Play App crash mid-drag, because `playUndo.begin` also opens `files` (main).
- **`clear()` (`undo.ts:181`) does not reset `open`/`nesting`.** A group open across a Scene load lands on the new stack.
- **`step()` is not re-entrant.** It reads `from.at(-1)`, awaits, then pops. Ctrl+Z has `repeat: true`, so a second press during a file write undoes the same group again.

**Duplicates.** The set/step/drag/end/cancel switch is written four times; `burstOf` is written twice (`inspector.ts:350`, `vfx-graph.ts:687-690`).
- Inspector catches a failing cancel and waits for in-flight sends; Material and VFX do neither.
- Gizmo swallows write failures (`viewport.ts:918`); Inspector shows a Toast.
- VFX `loadPlaces` does not reset `dragging`.

**Change.** `begin()` returns `{record, end, cancel}`, bound to its stack. Serialise undo and redo. Add `fieldGesture({undo, label, key, now, write, preview, revert})`, used by Inspector, Material and VFX.

**Tests.** Gesture tests without a UI. Add "Play toggled mid-drag".
**Lines:** about -80. **Risk:** medium. **ADR:** none (0066's grouping is kept).

### 3. An App session per appId, with one "App replaced" event (Strong)
**Files:** `editor-plugin.ts:379-410, 438-447, 883-944, 1003-1020`, `inspector.ts:277`, `material.ts:133`, `hierarchy.ts:106, 720-737`, `viewport.ts:1920-1932`, `game-view.ts:84`.

**Problem.** Client, shared view_info, cache, index reader and undo stack for `main` and `play` are parallel variables picked by 8 or more `world() === edited ? … : …` conditionals. Instance Id is watched only by `cache.ts:90`, `status-feed.ts:92` and `console.ts:140`. Everything else caches per App forever or never resends.

**Bugs**
- **Inspector keeps the old Game's schemas after opening another Project.** `schemas ??=` (`inspector.ts:277`) has no reset, so the new Game's own Components neither show nor can be added. `models ??=` (`material.ts:133`) has the same fault.
- **`host.rebuild_app` on `main` loses render state.** `synced`/`added` reset only in `viewport.reset()`, which only `switchTo` calls. Cameras, extra Windows, highlights, grid and Gizmo are not resent. This contradicts ADR-0059 ("Instance Id 变了就重发").
- **Render Hiding is not resent either:** `lastHidden` (`hierarchy.ts:735`) has no instance in its key.
- **`timeline.add-player`, `assign-clip`, `make-editable` write main while playing.** `ctx.call` records only when `appId === target`, so there is no undo entry and the Scene does not become dirty. `dnd/commands.ts:81` gates this correctly.

**Change.** `AppSession {id, call, cache, index(), lastIndex, undo, onReplaced(fn)}`. `world()` returns a session.

**Tests.** Replace the App behind `connect` and assert a resend.
**Lines:** about -60. **Risk:** medium. **ADR:** implements 0059.

### 4. A small Editor control kit (Strong)
**Evidence**
- Text style literals: 48 `family: "ui"` in 22 files; 9 local `font`/`caption`/`body`/`textStyle` helpers (`tooltip.ts:41`, `header.ts:147`, `start-screen.ts:97`, `fields.ts:174`, `assets.ts:251,256`, `timeline.ts:625`, `game-view.ts:121`, …).
- Icon button: `{hover: state.hover, color: text.primary}` 14 times in 10 files; 3 named helpers (`header.ts:194`, `dock.ts:390`, `timeline.ts:632`).
- Filter box: `hierarchy.ts:575`, `assets.ts:580`, `console.ts:335`.
- Empty state: 6. Inline rename: 2. Context-menu open block: 4 panels.
- `surface: () => Optional<{tree, controller}>` is spelled inline about 10 times.
- 8 "focus once laid out" flags, though `UiNode.autoFocus` exists and `fields.ts:344` uses it.
- `chromeButton` and `chromeGroup` live in `viewport.ts` and are imported by `vfx` and `game-view`.
- Console hand-writes list selection instead of `createListSelection`.

**Differences (mostly bugs)**
- **Esc clears the filter:** Hierarchy only (ADR-0066 wants every filter box).
- **Filter look:** icon `iconSm`/gap 4 in two, `icon`/gap 6 in Console.
- **After rename:** Hierarchy returns focus to the row and scrolls it into view; Assets does neither, so New Folder off-screen shows no field.
- **`focusRename` never clears** when the field cannot appear (filtered out, off-screen, or a `#n` Entity), and calls `requestFrame()` every frame (`hierarchy.ts:871`, `assets.ts:835`).
- **Blur:** rename boxes drop the text; Inspector name and fields commit it.
- **Menu:** offsets 2 and 4, `bottom-start` and `bottom-end`.
- **Timeline button** greys out when disabled; the others do not.
- **Console** lacks Ctrl+Shift range add, Ctrl+arrow focus-only, Space, clear on blank, and keep-selection press (ADR-0066 names Console).
- **Shortcut shown wrong after rebinding:** `viewport.ts:1263` reads `registry.get(id)?.keys?.[0]`; tool buttons use `info.key`; `console.ts:547` hardcodes `"Ctrl+L"`.
- **`assets.ts:484`** uses row height 24; Compact is 20 (`ui/src/tokens/scale.ts:62`).

**Lines:** about -500 to -700. **Risk:** low, but screenshots change. **ADR:** none.

### 5. One Asset catalogue (Strong)
**Files:** `assets/refs.ts`, `assets/entries.ts:49`, `dnd/drop-recipes.ts:43`, `dnd/commands.ts:42`, `assets.ts:163`, `timeline.ts:1288`, `vfx-graph.ts:1596`, `scene.ts:253`, `inspector.ts:650`, `vfx-graph.ts:1479`.

**Problem.** Five places list "Assets of kind X", three fetch kinds and importers, and two pickers are the same Quick Pick.

**Differences**
- `projectClips` hardcodes `.ianim|.glb|.gltf` and reads files one after another; `assetRefs` already does it generically and in parallel.
- `refs.ts` and `vfxAssets` match extensions case-sensitively and include `@` package Assets; `entries.ts` lowercases and excludes them.
- VFX's picker ignores the `anchor` (`onPick: () => …`), so it opens centred.
- Three icon tables disagree. Hierarchy (`rows.ts:28`) puts Camera first; Inspector (`inspector.ts:61`) puts MeshRenderer first and shows VFX and Scene Instances as plain `entity`.
- Four basename helpers: `project.ts:77`, `scene.ts:58`, `payloads.ts:26`, `vfx-graph.ts:404`.

**Change.** `AssetCatalogue {paths, kindOf, refsOf(kind), pick(ctx, kind, opts), onChanged}`, fed by the existing `asset.file_changes` pull. Entity icons move to one table.

**Tests.** Pure table tests.
**Lines:** about -120. **Risk:** low. **ADR:** none.

### 6. Typed protocol calls at the panel seam (Strong)
**Evidence.** `InspectionMethods` in core plus render's augmentation declares the methods used, and it is visible here (`status-feed.ts:7` uses `InspectionMethods["render.device_info"]`). Panels instead take `call: (method: string, params: Record<string, unknown>) => Promise<unknown>`, declared about 15 times, with about 54 result casts (viewport 11, timeline 9, material 6, assets 5) and 8 `as never` adapters in `editor-plugin.ts`.

**Consequence.** Misspelled methods, wrong params and stale result shapes compile. `ctx.undo.record(result)` at `inspector.ts:1528` also repeats what `ctx.call` already records.

**Change.** `type Call = <M extends keyof InspectionMethods>(m: M, p: …) => Promise<…>`, and `on(appId): Call`.
**Tests.** The compiler becomes the test.
**Lines:** about -120. **Risk:** low; check which casts narrow on purpose. **ADR:** strengthens 0020.

### 7. One module for Selection ids (`#<entity>`) (Strong, small)
**Evidence.** The codec is written in `cache.ts:95`, `rows.ts:21`, `selection.ts:18`, `entities.ts:127`, `hierarchy.ts:210,727`, `viewport.ts:732,962`. Each caller must remember `entityRef` or `withRefs`.

**Forgotten at (core answers `icicle.no_entity`):**
- `dnd/commands.ts:189` (`entity.move-to`)
- `hierarchy.ts:1012` (`ChildOf.parent`)
- `hierarchy.ts:1038` (`entity.rename`)
- `timeline.ts:206` (`readTarget`)

`rows.ts:10` still says such an Entity "cannot be selected", which is out of date.

**Change.** Convert inside the session's `call`, or brand the type so a raw id does not compile as `EntityRef`.
**Lines:** about -15. **Risk:** low. **ADR:** none.

### 8. A Panel lifecycle interface, and Appearance out of `editor-plugin.ts` (Worth exploring)
**Evidence.** Each panel is wired by hand in five lists in `editor-plugin.ts`: `builds` (1149), `register` (1178), `frame` (1787), `start` (1949), `switchTo` (1189). They disagree:
- `vfxGraph.load` is in `switchTo` only; the constructor also calls it.
- Hierarchy's `hidden` and filter, Inspector's `locked`, and the Timeline clip survive a Project switch.
- `reload` re-reads `viewport` and appearance, but not `inspector.load` or `focusGameView`.

Themes, preferences, keymap and undo commands (about 500 lines, 412-697 and 1346-1667) are the only features not behind `createX` plus `register`.

**Change.** `Panel {build, actions?, frame?, register?, opened(project)?}`, looped over. Extract `createAppearance`.
**Tests.** Theme reload without an Editor App.
**Lines:** about -40. **Risk:** low to medium. **Caution:** skip the interface if `opened` ends up with one adapter.

## Dead code and exports
- `dnd/hierarchy-drop.ts:109` `reparentOps`: test-only.
- `selection/entities.ts:82` `readEntityIndex`: no callers anywhere.
- `dock/model.ts` `defaultLayout`: tests only.
- `i18n/terms.ts` and `title-case.ts`: tests only (lint helpers by design).
- Message `commands.requiresOpenScene`: no reference.
- `DEFAULT_KEYMAP` rows with no registration found: `view.zoom-in/out/reset`, `window.toggle-fullscreen`, `entity.copy/paste/group/move-up/move-down/add-menu`, `panel.focus-next/previous`. The file comment allows this, but ADR-0066 lists them as features. F6 is taken in `ui/interaction.ts:1525`, so it cannot be rebound.
- Keys duplicated in `viewport.ts` (`tool.*`, `view-*`, `frame-*`) and `DEFAULT_KEYMAP`. Redundant `console.*` keys too.
- Type aliases `Inspector`, `Viewport`, `VfxGraph`, `GameView`, `MaterialFiles`: exported. The unused-export scan listed only `VfxGraph`, `GameView` and `MaterialFiles` as having no other user.
- Stray doc comments: `dock.ts` (above `hovered`), `viewport.ts:1872`.

## Other bugs and gaps
- `viewport.ts:1098`: the upscaler warning is computed only when the camera is first adopted, so it never updates after `viewport.upscaling`.
- `assets.rename` (`assets.ts:958`): not undoable while `assets.move` is, and does not carry nested made folders. `assets.rename` also has no `enabled`.
- `editor-plugin.ts:385`: the shared `render.view_info` result ignores `params`. Harmless while all callers pass none.
- `fields.ts` has no `drop:`, so Assets cannot be dropped on fields (ADR-0066 gap).
- `GLOSSARY.md` says the Timeline is read-only in Play Mode, but `timeline.test.ts:218` deliberately deletes a key while playing. One of them is wrong.

## Suggested order
Start with 2, since its stuck-group bug can silently lose the unsaved-changes prompt. Then 3, 1, 7, 6, 5, 4, 8.