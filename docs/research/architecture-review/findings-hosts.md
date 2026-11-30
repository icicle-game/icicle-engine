I walked the listed packages and read the ADRs you named. ADR-0056 and ADR-0064 were cut off in my view, so I searched rather than read them in full. I did not read `theme-file`, `derive`, `cluster-dag`, `bake-sdf`, `gltf-importer` or the C++ in depth. Nothing was modified.

**[ran]** marks behaviour I reproduced with inline `node -e` scripts or CLI error paths. Everything else is from reading plus grep. All paths are under `packages/` unless they start with `test/`. Net line figures are rough.

## Ranked candidates

### 1. Complete the Host Input seam, and let the Input Router own host-output state. Strong
**Files:**
- `core/src/input.ts:99-101`
- `host-desktop/src/desktop-host.ts:360-378, 433-473`
- `host-desktop/src/input-focus.ts:95-137`
- `host-browser/src/app-worker.ts:42-57`
- `host-browser/src/input-bridge.ts:203-245, 316`

**Problem:**
- `readClipboard`/`writeClipboard` have zero production adapters. The UI calls them at `ui/src/interaction.ts:613, 618, 1748, 1754`, and ADR-0062:221 specifies them. The C++ clipboard works, but it hangs off `DesktopWindowHandle`, which nobody calls.
- [ran] A routed App input has neither clipboard method. So Ctrl+C and Ctrl+V in the Editor never reach the OS clipboard.
- The router drops output from unfocused Apps (`if (focused()) native.setCursor?.(…)`) and replays only the pointer unlock on a focus change. The controller also caches `#lastCursor` (`interaction.ts:651-655`).
- [ran] After play→editor, the native calls were `["default","crosshair","ime-on"]`. Play's cursor and IME state stay on.

**Differences between copies:**

| | Desktop | Browser |
|---|---|---|
| `focus:false` means | OS window blur | canvas element blur (`:238`) |
| Order on window blur | releases, then focus | canvas focus event and window-blur releases are separate listeners; releases only on window blur |
| Drag off the window | not checked in the C++ | no `setPointerCapture`; the canvas alone hears `pointerup` |
| Scale | follows `resized` | `devicePixelRatio` read once |

The browser meaning is likely a bug. Focusing a text field makes the bridge focus its hidden textarea (`:316`), so the canvas blurs. `#blurWindow` then calls `onDismiss("blur")` on every overlay, so a focused input inside a Portal would close it. If the textarea is the active element when the page loses focus, no `focus:false` is sent.

**Change:** The router stores each App's last cursor, IME state and lock, and applies them on focus change. Add clipboard to both adapters. Define `focus` as the OS window focus in the contract, and have the browser ignore blurs to its own textarea.

**Tests:** One HostInput contract suite run against desktop (fake addon), the router and the browser bridge (fake DOM). `input-bridge.test.ts` never fires a canvas blur today.

**Net:** +60 to +90 source lines, and ~10 removed. **Risk:** low on desktop, medium on browser clipboard (needs page relay and user activation). **ADR:** none; this implements 0062 and 0059.

### 2. One launch description carried whole from the CLI to `startApp`. Strong
**Files:**
- `cli/src/cli.ts:109-165, 285-290, 348-395, 501-619`
- `host-node/src/app-flags.ts:9-22`
- `host-desktop/src/desktop-driver.ts:156-166`
- `cli/src/editor-shot.ts:700-780`
- `mcp/src/bin.ts:26`

**Problem:** Options are hand-copied through four layers, and fields fall out.
- `desktop` and `editor` accept `serveAppFlags`, which includes `--executor` and `--threads`. The hand-written list at `cli.ts:572-581` and `desktop-driver.ts:157-165` drops both. `grep "executor|workers|threads" desktop-driver.ts` gives 0 hits, so they are silently ignored.
- `wholeNumber`/`integer` and `oneOf` are identical copies in `app-flags.ts` and `cli.ts`, with the same messages. The `--http` port parsing exists twice (`:362`, `:557`), and the `usage` helper three times.

**Differences:**
- `--scene` is relative to the Project root in serve, desktop, editor and `create_app` (`app-host.ts:379`). It is relative to the working directory in `run` (`headless.ts:338`).
- `icicle-mcp proj --scene scenes/a.iscene` therefore resolves one flag two ways: the live App uses root, `icicle_run` uses cwd. `mcp.test.ts:359` hides this with an absolute path.
- `--ui-scale`: [ran] `desktop` rejects `2` with a 1.75 limit. `editor-shot` and `UI_SCALES` (`editor/src/preferences.ts:54`) allow 2.
- [ran] `editor --serve` rejects `--theme` and `--adapter`. It and `serve` cannot pick a GPU, so they use `software`.
- The GPU flag is `--gpu lavapipe|hardware` in `run`, `--adapter software|hardware` elsewhere.
- [ran] `run --help` is an error; only `editor-shot` defines `--help`.
- `--http host:port` accepts and ignores the host. Binding to 127.0.0.1 is correct, so reject a non-local host.

**Change:** `DesktopAppHostOptions` takes an `app: AppInputs` passed straight through. Parse flags in one module, and resolve paths against a base once, at parse time.

**Tests:** Table tests on parsed values, instead of spawning CLIs. Most of the 1,749-line `cli.test.ts` goes through `main`.

**Net:** about −80. **Risk:** low; choose the `--scene` base deliberately because users will notice. **ADR:** none.

### 3. The App Host starts its Editor App and owns cleanup. Strong
**Files:** `host-node/src/serve.ts:85-110`, `host-desktop/src/desktop-driver.ts:219-229`, `cli/src/editor-shot.ts:606-690`, signals at `cli.ts:393, 568` and `mcp.ts:127-138`.

**Problem:** "Create App Host, build the Editor plugin with `connect`, create appId `editor`, clean up on failure" exists three times with different cleanup. The `.catch(close)` in `serve` covers only `create`.
- [ran] With an Editor and a port that cannot be opened (`port: 1`), `serve` rejected with EACCES. The process was still alive after 4 s, held by a Timeout (the Editor App's 60 Hz driver).
- A synchronous throw from `editor(...)` leaks the same way. `runDesktopApp` is correct, because it uses `finally`.

**Change:** `createAppHost({ editor })` starts the Editor App and disposes on any failure. `serveHttp` takes ownership of the host, or the caller uses try/finally. Share one `untilSignal(close)` helper.

**Tests:** One failure-matrix test at `createAppHost`/`serve`.

**Net:** about −30. **Risk:** low. **ADR:** none.

### 4. Split a native-window module out of `createDesktopHost`. Strong
**Files:** `host-desktop/src/desktop-host.ts:118-150, 388-431`, `desktop-driver.ts:98-150, 175-181`.

**Problem:** `createDesktopHost` builds a full second Host: `nodeHost(...)` plus a 12-field copy. `createDesktopAppHost` uses only `input`, `windowControls`, `fontFallback`, `upscaler` and `presentationTargets`; each App gets its own `nodeHost` in `startApp`.
- The only App ever created on that Host is in `test/host-desktop-upscale.gpu.test.ts:73`.
- `sharedMemory`, `threads`, `canBlock`, `coreBudget`, `unsafeApis` and `onUncaught` are accepted by `runDesktopApp` and never reach an App.
- `Host.windowControls` (`core/src/plugin.ts:117`) is read in production only by the driver that made it.
- One switch (`desktop-driver.ts:114-150`) reaches the addon three ways: `controls?.minimize("main")`, `addon.restoreWindow?.(id)` and `desktop.window.setSize`. The addon has about 12 optional methods for one C++ adapter.

**Change:** `createNativeWindow(options)` returns target, input, window control and lifecycle. Remove `Host.windowControls`, and make addon methods required.

**Tests:** Window tests need no Host. The upscale test uses `createDesktopAppHost`.

**Net:** about −120. **Risk:** low to medium (touches core `Host` and an external-looking export). **ADR:** 0057 describes the package, not this split, so no conflict.

### 5. One way out of a focused text field in the controller. Strong for the bug, worth exploring for the extraction
**Files:** `ui/src/interaction.ts:1131-1180, 1221-1224, 1485, 1790-1815`.

**Problem:** `#setFocus` clears IME, preedit, scroll, calls `onBlur` and `syncIme`. `#afterLayout`, when the focused node is gone, only sets `#focusedId = null; #editingId = null`. IME reset also appears in `#blurWindow` and `#handleIme`.
- [ran] Focus field A, compose "ni", unmount A, focus field B: `imeComposing` stayed true, text `"x"` was refused, and B displayed `"ni"`. The Host IME also never got `null`.
- `#handleIme` returns early when nothing is focused, so a late cancel cannot clear it.
- IME rect is sent only on focus and edit, so it goes stale after scroll or resize.

**Change:** A `#leave()` used by both paths first. Optionally then extract a text session (about 400 lines, `#edit` to `#handleIme`) behind key, text, ime, leave and caret.

**Tests:** The text session tests without pointer, hover or drag setup.

**Net:** +5 for the fix, about 0 for the extraction. **Risk:** low. **ADR:** none.

### 6. A UI Surface that binds tree and controller, with one `pick`. Worth exploring
**Files:** `ui/src/interaction.ts` (51 `tree: UiTree` parameters), `ui-tree.ts` `hitTest`/`pick`/`hitTestTooltip` (about 1620-1715), `ui-plugin.ts:173, 275-297, 318, 357, 429`.

**Problem:**
- A controller's focus, caret and roving state is meaningful for one tree only, yet every call passes it: 19 `controller.x(s.tree…)` sites in `editor/src`. The shape `{readonly tree: UiTree …}` is redeclared in about 13 editor modules.
- There are three hit tests with different rules. `hitTestTooltip` ignores `pointerEvents: "none"`, Portals fading out (`motion.leaving`), `hitSlop` and rounded corners. It uses `interactive === false` ancestors instead, which only tests set (legacy hand-drawn tooltip overlay).
- [ran] With `pointerEvents: "none"`, `pick` returned nothing and `hitTestTooltip` returned the node.
- World panels: a ray that misses returns (`ui-plugin.ts:429`) without a leave or up, so hover sticks and a drag released off the panel is recovered only by a later move that hits.
- `update()` skips camera surfaces and directly supplied world surfaces, so their timers never run.

**Change:** `UiSurface` becomes a class with `dispatch`, `update`, `focus` and `pick`; tooltips derive from `pick`.

**Net:** about −60. **Risk:** medium (wide mechanical edit; the tooltip "blocks" rule needs a test). **ADR:** 0062 keeps the same behaviour, so no conflict.

### 7. The Editor bypasses the tree's build, so Build Boundaries have no production users. Worth exploring; check against the ADR first
**Files:** `ui/src/ui-tree.ts` (`build`, `memo`, `invalidate`), `editor/src/editor-plugin.ts:473-560, 556, 1951`.

**Problem:** The Editor constructs a fixed-node `UiTree` and assigns `tree.root = …` inside `rebuild()`. Grep finds `rebuild()` 216 times in `editor/src` (includes definitions and forwarding). `ctx.memo` and `ctx.presence` have 0 production callers; `invalidate()` from `interaction.ts:1032, 1054` is a no-op for the Editor. The only non-test build functions I found are in `examples/ui-upscale`. ADR-0062:149 says each Panel and overlay is a Boundary.

**Change:** Move the Editor to a build function with `memo` per Panel, as the ADR says. Deleting the mechanism would need an ADR amendment.

**Net:** adoption is roughly neutral; deletion is about −60. **Risk:** high for adoption (dependency lists are easy to get wrong). **ADR conflict:** deletion contradicts 0062; adoption does not. I did not measure rebuild cost.

### 8. One opened-Project module, with fs and fetch adapters. Worth exploring
**Files:** `host-node/src/headless.ts:220-300`, `host-browser/src/page-bridge.ts:314-345, 852-880`, `vite/src/index.ts:42-70`, App table in `app-host.ts:318-425` and `page-bridge.ts`.

**Problem:** Manifest plus baked-manifest loading and error text are duplicated (`"Run icicle bake again…"` at `headless.ts:261` and `page-bridge.ts:338`).

**Differences:**
- Browser maps any scene path on a baked Project via `bakedFile`. Node maps only the start Scene, so `host.create_app {scene}` on a baked Node Project looks for the unbaked file.
- Unreadable scene: browser gives `icicle.invalid_params` with `path: "scene"`; Node gives `icicle.invalid_input` without a path.
- `host.apps_changed` is sent only by the browser, though `core/src/protocol-client.ts:1104` types it. Node pause and status changes notify nobody.
- `host.rebuild_app` exists only in the browser. ADR-0059's table says the Editor calls it on code changes; nothing in `editor/src` does.
- Generation is always 0 on Node.

**Change:** `openProject(read)` in core returns manifest, asset root, baked map and `sceneFile(path)`. Share create/dispose/duplicate rules only if it stays small.

**Net:** about −50. **Risk:** medium. **ADR:** none (core already owns the manifest parser).

## Confirmed bugs not covered above
- `host-node/src/headless.ts:431`: `mkdir(out)` is relative to cwd while shots go under the Project root. It leaves a stray directory, and `writeWhole` already makes parents, so delete it.
- `host-desktop/src/desktop-driver.ts:244, 389`: `--dt` above 0.1 is silently clamped. The first frame steps 0, so `--frames N --dt d` advances (N−1)·d, unlike `run`.
- The 100 ms stall clamp is desktop-only (`desktop-driver.ts:72, 244`). `core/src/driver.ts` has none, so a backgrounded tab or stalled `serve` gets one huge dt.
- `host-desktop/src/package-desktop.ts:118-140`: `entry.mjs` imports `@icicle-engine/host-desktop`, but no engine files or resolve hooks are copied, and `sea-config.json` is never built. It can run only where the import already resolves. The test appears to check layout only.
- `ui/src/ui-renderer.ts`: `perView` buffers are never released when a View goes away. `destroy()` also destroys the atlas, which the runtime owns, and is called again from runtime `destroy` (harmless today because the atlas resets).

## Confirmed dead code and exports
Zero callers, tests included:
- `registerShortcut`, `#shortcuts`, `legacyCombo`, `UiShortcutHandler` (`interaction.ts:135-144, 376-381, 1515`)
- `setCameraSurface`, `removeCameraSurface`, `#cameraSurfaces` (`ui-plugin.ts:173, 275, 297`)
- `desktopHost` alias (`desktop-host.ts:497`), `tryLoadDesktopNativeAddon`, `DesktopWindowHandle.setTitle`
- the `indent` parameter of `paintTextLayout` (`text-run.ts`)

Used only by tests:
- `processEvents`
- `textMeasurer`, `stringUiText`, `TextMeasurer`
- `UiStateStore.retain` and `release`: only test callers found via `.retain(`/`.release(`; confirm in `animation.ts`, which I only read partly
- `fetchAssetSource` (exported, so check it is not meant as public API)
- `presentEachFrame`, `createDesktopHost` as a Host
- `sampleBakedSdfCpu` (also the only non-test use of `unpackMeshSdfVoxel`)

Needless index exports: about 75 of `ui`'s, and most of `importers`' (`CLUSTER_LOD_*`, `bakeMesh*`, `buildClusterDag`), have no reference outside their package. Removing them shrinks the interface, though types used in public signatures may need to stay. `separateOutput` and `publishOverlay` are test-only, but ADR-0056 decided them, so keep them.

## Legacy and already well designed
- No Electron, Solid or dockview code remains in these packages (the only mentions are in `package-desktop`). One stale "SDL3" comment is in `core/src/input.ts`.
- Stringly coupling: five `icicle:*` HMR events and the `FileRequest`/reply types are duplicated between `vite/src/index.ts:462` and `host-browser/src/worker-protocol.ts`. The package graph forbids a direct import, so a shared type would go in core. Low value.
- Good, leave alone: `localInspectionMiddleware` and `createEndpointFile` (shared by vite and serve), `rootFs`, the core Driver, `createHeldInputTracker`, `userConfig`, `connectHttp` pinning, `UiInstanceList`/`paint`, `ui-scroll`, `ui-text`, glyph atlas, `packages/text`. The task-worker entries differ for real platform reasons.