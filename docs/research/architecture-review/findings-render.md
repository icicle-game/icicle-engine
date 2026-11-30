# Architecture walk: packages/render and packages/gpu

Paths are relative to `packages/`: **R** = `render/src`, **G** = `gpu/src`. Nothing was modified; the one reproduction ran as an inline script.

Evidence labels:
- **[executed]**: reproduced on lavapipe.
- **[read]**: follows directly from the code.
- **[reasoned]**: a sequence I derived from the code and did not run.

Net line counts are estimates. The line refs I re-checked just before reporting include every ref in the bug table that has no `~`. Refs marked `~` are from earlier in the walk and may be off by a few lines.

## Ranked candidates

### 1. One opaque-geometry module under Forward+ and Visibility Buffer (Strong)
- **Files:** `R/forward-plus/forward-plus.ts` (1149 lines), `R/visibility-buffer/visibility-buffer.ts` (1497), part of `R/particles/render.ts` ~560-660.
- **Problem:** a block diff (whitespace trimmed, blocks of 5+ lines) finds **457 identical lines**.
  - Largest pairs, fp:vb: 826:1168 (24), 703/723:956/975 (12 and 22), 769:1016 (14), 428/438/455:302/311/327, 1095-1126:1450-1480.
  - Copied TS: `viewMatrices`, `writeView`, `capacities`, `writeBases`, `sampledImages`, `drawing`, `sunShadowGroup`, `ddgiBinding`, seven cached variables, and the cull, shadow and outline features. The pass-1/HZB/pass-2 sequence is copied too.
  - Copied WGSL: `struct View` is declared **3 times** and packed by hand twice (literal offsets 48/52/68/72/120/124-126). `world_normal` and `sun_shadow` appear 3 times; `surface_input`, `alpha_test`, `outline` and `shade` 2-3 times.
  - Even this is doubled: `graph.publish("icicle.shadowCascades", graph.published("icicle.view"))` (fp:967, vb:1205), and nothing reads it.
- **Change:** one deep module owns the View uniform, bucket capacities and bases, cull, shadow, outline and the shared `icicle_draw` WESL. Forward+ and Visibility Buffer become two adapters, each supplying its raster pipeline per Draw Bucket and its shading. Deletion test: removing this module puts about 450 lines back in two places.
- **Differences among the copies:**
  - Bug: VB resolve compute has no failure fallback. Forward+ links `positionOnlyShadingModel`; `ComputePipelineRequest` in `G/pipeline-cache.ts` has no `fallback`.
  - Bug: VB `classify` clears only `vis == 0` pixels (vb:388). A pending or failed resolve, or a bin >= 64 (vb:94, 369, 1264), keeps whatever the pooled transient held, including old Pick IDs.
  - Drift: particles re-derives the cascade with its own `shadowDistance ?? 50` / `shadowMapSize ?? 2048` and a different bias (2.0x vs 1.5x/1.0x).
  - Intentional, keep: `secondaryPassMask`, raster vs barycentric wireframe, `neutral_lit` signature, `vis/` key prefix, compute visibility on the shadow layout, raster targets. VB also has no `drawBuckets()`.
- **Tests:** View packing becomes a pure test against one layout. Cull and shadow behaviour is tested once, and each adapter needs only a shading image test.
- **Lines / risk:** -400 to -550. Medium-high risk (pixel goldens); do it in slices: View struct and packing, shadow, cull, then outline.
- **ADRs:** none; 0006 and 0052 already say the paths share data.

### 2. Optional published lookup, uniform upload and full-screen pass helpers (Strong; best value for effort)
- **Files:** `G/render-graph.ts`; in R: `particles/render.ts`, `particles/sort.ts`, the upscale files, `extract/view-mode-feature.ts`, and the debug-draw, grid, highlight, motion-vectors, composite and path-2d features.
- **Problem:**
  - **20** `try { graph.published(..) } catch` sites (particles/render 6, upscale-feature 4, view-mode 3, the rest 1 each). The catch also swallows the graph's useful error ("reads X before Y publishes it; anchor it after Y"), so a misordered feature silently draws nothing.
  - **12+** copies of createBuffer + copyPass + `writeBuffer`: particles/render ~1067, sort ~646, fsr ~373, fsr1 ~292/431, motion-vectors ~264, view-mode ~467/548/627, debug-draw ~363, grid ~220, highlight ~270, path-2d ~572.
  - **7** copies of the `locate:` offset-to-line closure. **12** `views.find((v) => v.id === context.id)`. 1x1 depth dummy in grid ~172 and debug-draw ~315. 20 local stage constants.
- **Change:** add `graph.tryPublished(name)` (undefined only if no enabled feature publishes it; still throws on misorder), `graph.uniform(name, data)` and `rawShader(module, code)` in gpu. Add `fullscreenPass` in render and pass the View in the feature context.
- **Differences:** View-not-found throws in fp, vb, path-2d and composite, and returns silently elsewhere. Grid and debug-draw use a dummy depth, while giProbes requires depth and sizes it wrongly (bug 2). fsr1 bypasses the graph for its fallback uniform (bug 11).
- **Tests:** misorder vs absence becomes a render-graph unit test with fake features.
- **Lines / risk:** -250 to -350. Low risk, except that `tryPublished` may expose hidden misorders.
- **ADRs:** none; 0005's names stay.

### 3. Make "advancing frame vs redraw" part of the graph interface (Strong)
- **Files:** `G/render-graph.ts` (`preserveHistory`), `R/extract/render-plugin.ts` ~650-690, `R/extract/views.ts` ~577-600, `R/cull/cluster-cull.ts` (history map ~922), `R/gi/ddgi.ts` 812/1105/1142-1180, `R/particles/sim.ts` 1419/1429/1900-1944/2204, `R/upscale/wgsl-fsr.ts` (`seededViews`).
- **Problem:** the graph knows a redraw must not advance history, but features cannot ask. About eight places keep their own version (`pendingSim`, `seededViews`, `resetPending`, `prevOrigins`, the `history` map, the `depthHistoryKeep` copy that exists only to keep usage masks equal). DDGI bypasses `graph.history` and flips `ping = currIdx` (1180) on every record.
- **Change:** give features `advances: boolean`, a "history valid" answer, and a commit callback run only after an advancing submit. DDGI moves to `graph.history` or the commit callback. Per-feature flags go.
- **Differences among the copies (mostly bugs):**
  - DDGI advances on captures and picks, up to 3 times each [read].
  - DDGI clears `resetPending` (1169) even when its passes return early because pipelines are compiling. FSR has a workaround for this same problem; DDGI does not [read].
  - Particle bursts are overwritten while sim pipelines compile; `pendingSim = false` happens only once all are ready (2204) [read].
  - A capture with temporal upscaling and a moving camera mixes frame-N history with N-1 matrices [reasoned].
  - A View absent for one frame loses its graph history, but `temporalByView` and `seededViews` persist, so reset is false [reasoned].
  - A capture of a Window without the primary View clears `wroteDepthDims` (1900/1907), so the next frame loses depth collision [reasoned].
- **Tests:** "a redraw commits nothing" becomes a graph unit test, replacing screenshot comparisons per feature.
- **Lines / risk:** -50 to +50. Medium risk.
- **ADRs:** extends 0055; no reversal.

### 4. One lifetime for per-View GPU state (Strong, small)
- **Files:** fp 617, 664; vb 845, 912-914; `R/cull/cluster-cull.ts` ~910/911/922; `R/extract/views.ts` ~338; wgsl-fsr `seededViews`.
- **Problem:** ten maps keyed by View id, of which only `temporalByView` is ever pruned, and only in `removeWindow`. Ids are `camera-${e}` (`R/extract/camera.ts`), so respawning a Camera leaks a uniform, a classify buffer and the large cull work buffer until the session ends. Only upscale-feature's `pruneInactiveContexts` (~59) prunes. `ClusterCuller.resetHistory(viewId)` was written but nothing calls it.
- **Change:** uniforms become graph transients, as grid, highlight, FSR and path-2d already do. Work buffers use `perView(create, destroy)`, pruned by the frame's View set.
- **Edge case:** a capture filters Views to one Window, so pruning must run only on advancing frames. Do it after 3.
- **Tests:** create and destroy N cameras, then assert the session's tracked buffer count.
- **Lines / risk:** about -60. Low risk. **ADRs:** none.

### 5. One SceneLighting resource outside the GPU session (Strong, small)
- **Files:** `R/extract/forward-plus-plugin.ts`, the visibility-buffer plugin, `R/extract/gi-plugin.ts` ~120, `R/extract/particles.ts`; defaults at fp ~1128, vb ~1482, particles/render ~558, ddgi ~817, gi-plugin ~120.
- **Problem:** lighting lives on the ForwardPlus instance, and four examples assign `forwardPlus.lighting = {...}` in `start` (particles:56, realtime-gi:79, showcase:60, virtual-geometry:243). The default is copied **5 times** and sync systems copy the value between features. Device loss recreates ForwardPlus, so lighting silently reverts to defaults.
- **Change:** one `state:false` Object Resource, created outside the session and read by reference. The `time` and sync copies go.
- **Tests:** device-loss test asserts lighting survives; no GPU needed for the resource itself.
- **Lines / risk:** about -60. Low risk; changes the game-facing API of four examples.
- **ADRs:** fixes a 0029 violation. Making lighting World state would be a new decision; not proposed.

### 6. Capture, pick and readback module (Worth exploring)
- **Files:** `R/extract/render-plugin.ts` (about 600 of 1707 lines; `mapped()` ~757, pick ~960, pick_rect ~403/1041), `R/cull/cluster-cull.ts` 1348/1375, `R/particles/sim.ts` 2230.
- **Problem:** five separate production implementations of "copy, map, read, destroy", all on untracked `device.createBuffer`. I exclude the streamer's per-frame feedback ring, which is a different shape.
- **Change:** `session.readBuffer` / `session.readTexture` in gpu. Move screenshot, pick and the depth-texel shader behind one capture module.
- **Differences:** only render-plugin maps device loss to `icicle.bad_state`; the other two let the raw `mapAsync` rejection out (reachable through `particles.stats {readback:true}`) and leak the staging buffer. The pick buffer leaks if `capture` throws, and the screenshot texture leaks if `readPixels` throws.
- **Tests:** row padding, loss and cleanup tested once in gpu.
- **Lines / risk:** about -80. Low risk. **ADRs:** keep 0055 behaviour.

### 7. Range allocator and growable buffer (Worth exploring)
- **Files:** `R/pools/geometry-pool.ts` ~862, the mesh-sdf pool ~304, `R/particles/sim.ts` ~1752, the instance pool ~169/261/284; about 8 buffer-growth copies.
- **Problem:** four range free-lists and several growth policies. They can mostly be tested only through a GPU session.
- **Change:** a pure `RangeAllocator` (first-fit, merge) plus `GrowableBuffer` (doubling, limit check, copy).
- **Differences:** the instance pool never merges (acknowledged in the code). Geometry and SDF enforce budget and device limit; **sim enforces neither**. Sim also repeats its buffer descriptors in both create and grow. Deformer growth does not double.
- **Tests:** property tests on fragmentation without a GPU.
- **Lines / risk:** about -150. Medium risk: changing allocation order could move Handles or slots visible in tests. **ADRs:** none.

### 8. Residency kinds as adapters (Worth exploring, lowest value)
- **Files:** `R/extract/asset-residency.ts` ~225-345 and ~429.
- **Problem:** a 3-case string switch, with the kinds listed again in `residentKinds` and placement bookkeeping repeated per case. The optional `tick? / afterRender? / streamer? / meshSdf?` members leak the streamer.
- **Change:** `ResidentKind` adapters `{id, place, remove}` with shared placement and logging; the streamer sits behind `beginFrame` / `endFrame`.
- **Differences:** mesh and texture failures are logged and recorded (257, 301). SDF failure is a bare `catch` (313). `new MeshSdfPool(options.session)` (155) never passes a budget.
- **Tests:** a fake kind tests placement and retry without a GPU.
- **Lines / risk:** about neutral. Medium risk. **ADRs:** must keep 0031's release/undo semantics.

**Considered, not ranked:** schema-driven packing for all hand-mirrored WGSL. Literal index writes number about 87 in sim, 26 in sort and 24 each in instance-pool and ddgi. Core's `layoutOf` would first need arrays and mat4. Take the View struct in candidate 1 and stop there.

## Confirmed bugs

| # | Where | Bug | Evidence |
|---|---|---|---|
| 1 | `R/gi/ddgi-binding.ts:202,209,254` | Dummies cached per **GPUDevice** but allocated and tracked per **GpuSession**. On the Host's Shared Device (`host-node/src/app-host.ts` ~292/417), disposing the App that created them breaks later sessions: `[Buffer "icicle.gi.dummyProbes"] used in submit while destroyed`. Reproduced at session level, not with two whole Apps. Fix: key the WeakMap by session | executed |
| 2 | `R/extract/view-mode-feature.ts:545` | giProbes depth is viewport-sized while color is the full target: validation error for any sub-rect View | read |
| 3 | `R/extract/forward-plus-plugin.ts` | Lighting reverts to defaults on device loss | read |
| 4 | `R/extract/particles.ts:201,230` | `assets.load` per emitter every Extract undoes pending releases (`core/src/asset.ts` ~968), so those Assets can never be released, and Asset state depends on having a GPU (0003/0031). Use `lookup` | read |
| 5 | `R/gi/ddgi.ts:1144,1180` | Screenshots and picks advance GI | read |
| 6 | `R/gi/ddgi.ts:1169` | Reset lost while pipelines compile | read |
| 7 | `R/visibility-buffer/visibility-buffer.ts:388,369,1264` | Stale color and Pick IDs on pending/failed resolve, or past 64 bins | read |
| 8 | Candidate 4's maps | Per-View GPU buffers leak on Camera churn | read |
| 9 | `R/particles/sim.ts:1829,2204` | Bursts lost while sim pipelines compile | read |
| 10 | `R/extract/asset-residency.ts:313` | SDF placement failure swallowed | read |
| 11 | `R/upscale/wgsl-fsr1.ts:385` | `fallbackUniform` untracked and never destroyed | read |
| 12 | `cluster-cull.ts:1348,1375`, `sim.ts:2230`, render-plugin pick ~960 | Raw map rejection and/or leaked staging buffers on failure | read |
| 13 | Candidate 3's last three differences | Temporal mismatch on capture; stale reset state for absent View; lost depth collision | reasoned |

Also: deformer.ts links shaders without `features: device.features`, unlike every other link site. I did not show a failure from it.

## Confirmed dead code and exports
Grepped across packages, examples, templates and benchmarks.

- **No caller at all:**
  - `MaterialTable.shadingBinOf` (`R/materials/material-table.ts:139`)
  - `ParticleSimulator.markReset` (`sim.ts:1192,1848,2356`)
  - `ClusterCuller.resetHistory`
  - `Ddgi.currentIrradiance` / `currentDistance` (`ddgi.ts:114,1401`)
  - published `icicle.shadowCascades` (fp:956,967; vb:1195,1205)
  - `MeshSdfPoolOptions.budget` (no production caller)
  - `void world.resource(Time)` in gi-plugin
- **Only tests call it:**
  - `RenderViews.setViewportRect` (`views.ts:119,549`), `upscalingOf` (127,579), `GeometryStreamer.flushRetired` (260)
  - `readClusterStats`, `readPageFeedback`, `GeometryPool.addStreamed`, `Ddgi.probeBuffer`, `InstancePool.clustersByMaterial/prevWorldOf`, `RenderGraphOptions.replace`
  - `GlobalSdf.feature` (duplicates GiPlugin's)
  - `octEncode/octDecode/octBorderSource/toroidalSlot/slotToGrid` (a TS mirror, so those tests do not exercise the WGSL); `decodeOctahedral`
  - `compileMaterialPasses` (81 lines; useful third-party check, better as test support)
  - `createFrameWindow` is used in production only inside its own file. Keep it: it is a good test seam.
- **Registered but unread:** `ToonFace` and `ToonLight` (`toon-plugin.ts:19`); `InstanceRecord.instanceData` is always 0.
- **Index exports unused outside their own file:** `SORT_WORKGROUP_SIZE`, `SORT_LOCAL_BLOCK`, `PARTICLE_BYTES`, `EMITTER_COUNTER_BYTES`, `EMITTER_CONFIG_BYTES`, `FORCE_FIELD_BYTES`, `SUB_EMITTER_EVENT_BYTES`, `EVENTS_PER_EMITTER`, `RENDER_MODE_INDEX`, `particleCommonWesl`, `VFX_FORMAT_V1`, `MAX_VFX_EMITTERS`, `MAX_VFX_CAPACITY`, `NO_STREAMING_PAGE_BASE`, `PAGE_FLAG_RESIDENT/PINNED`, `layerBytes`, `createDdgiBindGroupLayout`, `cameraParamsFromProjection`, `createParticleStepBuffer`. These are public surface, so dropping them is an API choice; the code inside the files is live.

## Already well designed; leave alone
- `G/render-graph.ts`, `G/pipeline-cache.ts`, `G/gpu-session.ts`, `G/feature-order.ts`: deep, small interfaces. Pipeline, async readiness and fallback logic is **not** broadly duplicated; the missing compute fallback is the one gap. One implicit rule to know: cache keys must uniquely determine shader and layout across feature instances.
- `Renderer.onSession` + `defineRenderFeaturesFrom`: device-loss rebuild has one home. The violations above are state kept outside it.
- RenderViews' single `resolve()` path, TexturePages/TextureTable, GeometryPool internals, thumbnail reuse through existing interfaces, and link-shader's isolation of wesl.
- File size alone is not the issue in ddgi.ts, sim.ts or cluster-cull.ts; splitting them by itself brings no leverage.

**Suggested order:** bugs 1, 2 and 4 now (small, independent), then candidates 5, 2, 3, 4, and 1 last, once 2-4 have shrunk both paths.