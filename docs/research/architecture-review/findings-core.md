# Architecture walk: core, physics, physics-jolt, types, test, examples

I wrote no files. I checked bugs with in-memory `node -e` runs, and schema/type drift with the TypeScript 7 API over a virtual overlay. I did not run the test suite. All paths are under ``; "core/" means `packages/core/src/`.

I read the named ADRs, but long ones were truncated in output (0012, 0023 and 0049 cut mid-text). I grepped `GLOSSARY.md` through other files only; I did not read it.

**Overall:** core is mostly deep and well kept. The friction sits at the write path (Component values → World) and around `Connection` and `Effect`. Method params/results are declared twice, but they are almost perfectly in sync (details in candidate 3).

---

## Candidates, ranked

### 1. Validate Component writes in one place, ChildOf included — **Strong** (data loss)

**Files**
- core/world-methods.ts:116-137 (`decodeJson`), :276-299 (`decode`), :363-408 (`change`), :483-553 (reparent)
- core/scene.ts:476-493 (`decode`), :521-556 (load)
- core/component-snippet.ts:145-189 (`prepareSnippet`), :226-243
- core/world.ts:643-652 (`attach`), :715-755 (`insert`)
- core/commands.ts:54-62

**Problem**
- Hierarchy rules (live parent, no cycle, not inside a Scene Instance) are only checked in the `reparent` op.
- Every other door (spawn, insert, mutate, paste, `scene.load`) hands ChildOf straight to `World.insert`. With a dead parent, that silently despawns the Entity (world.ts `attach`: `if (list === undefined) world.despawn(e)`).
- `change()` then calls `buildInverse()` outside its `try` (world-methods.ts:407), which throws on the dead Entity. No inverse is recorded.

**Reproduced**

| Call | Outcome |
|---|---|
| `world.insert_components {"icicle.ChildOf":{"parent":999999}}` | `icicle.method_failed`, but the Entity **and its subtree are gone**; "all or nothing" broken |
| Same inside a batch after a mutate of that Entity | Entity destroyed; rollback itself throws, so the caller sees a misleading `no_entity` |
| `scene.paste_components` of ChildOf whose parent is absent | **Destroys the target**; ADR-0047 says the field is cleared and listed in `unresolved` |
| `scene.load replace`, ChildOf cycle x↔y | Old World already wiped, half-loaded, `method_failed`; contradicts "whole Scene is checked before the World changes" |
| `scene.load replace`, `ChildOf {}` plus another Entity field | Same, World half-loaded |
| `scene.load`, `ChildOf {}` alone | Succeeds and returns a dead Entity number in `entities` |

**How the three decoders differ**

| | protocol (`decodeJson`) | `loadScene` | snippet |
|---|---|---|---|
| Entity field omitted | Entity 0, which may be alive | none | none |
| Entity field wrong type | `true` → "No Entity has Scene Id "true""; `-1.5` accepted and stored as 18446744073709552000 | rejected | rejected |
| Object Component, `null` | → `undefined` | passed to `load(null)` | → `undefined` |
| Object without serializer | error | silently undefined | error |
| `null` in mutate | merge patch deletes the key, so it becomes Entity 0 | – | – |
| Asset commit | load | commit after despawn | commit before apply |

Omitted fields being zero is the documented protocol rule. Changing the protocol column for Entities needs a decision.

**Change:** one "prepared writes" module. It decodes, validates (including ChildOf liveness and cycles against the planned state) and then commits. Callers give only how to resolve an Entity leaf. `applyBatch`, `loadScene`, paste and `write_messages` become callers. Also move `buildInverse` inside the guarded region.

**Tests:** one table of bad ChildOf values × doors, instead of none today. hierarchy.test.ts:158 covers only the raw World.

**Net lines:** about -40 to +20. **Risk:** medium. **ADR:** none; it restores 0018, 0019 and 0047.

### 2. World gives Scene Id lookup and next sibling — **Strong** (quadratic batches)

**Files:** core/value-codec.ts:176-188 (`sceneIds`), core/world-methods.ts:57-77, :181-185 (`nextOf`), :285, :369, :429, :521-551, core/scene.ts:457, core/component-snippet.ts:163

**Problem**
- `nextOf` does `w.roots()` then `indexOf`, for **every** insert or mutate, though only a ChildOf change needs it. The links are already O(1) in world.ts.
- Each Scene Id reference rebuilds a Map of all Scene Ids.

| Ops in one `world.apply` | 1,000 | 4,000 |
|---|---|---|
| mutate by number | 67 ms | 666 ms |
| set Scene Ids | 75 ms | 1,055 ms |
| mutate by Scene Id | 86 ms | 1,340 ms |
| undo of despawning half | 56 ms | 732 ms |

**Change:** add `nextSibling(e)` to World. Keep a Scene Id → Entity index inside World or a WeakMap module, instead of scanning per call. Also drop the linear `named()` scan (world-methods.ts:80-96).

**Edge case it exposes:** re-inserting an Entity's own Scene Id fails with `icicle.conflict … already names Entity <itself>` (reproduced), because `decode` ignores who the owner is. Uniqueness is enforced only in the protocol, not in `World.insert`; a duplicate today resolves to the last one scanned.

**Tests:** direct unit tests, plus a complexity guard.

**Net lines:** about +30. **Risk:** low-medium (the index must follow spawn/insert/remove/despawn). **ADR:** none.

### 3. Make method/type drift a compile error — **Strong**, small

**Files:** core/inspection-method.ts:76-84, core/schema.ts; casts at core/world-methods.ts:627, 679, 688, 710, 780, 808, 836, 994, 1088, core/asset-methods.ts:503, core/component-snippet.ts:256

**Problem**
- `defineMethod`'s second overload takes `MethodSpec<string, P, R>`. A known id with a wrong schema falls through to it. A `host.dispose_app` with entirely wrong params and result compiled with **0 diagnostics**.
- The first overload is covariant in params, so "client type optional, server requires it" passes.
- Nothing validates results at runtime. `result.check` has three call sites, all in tests (perf.test.ts:231 and :233, declarative.test.ts:273).

**Actual drift found**, checking both directions across core, physics, render, ui and editor:
- `log.read` — `data` is `unknown` on one side, `JsonValue` on the other.
- `editor.input` — client type allows more than the server accepts.
- Three methods silently use the fall-through overload: `asset.jobs`, `app.step`, `app.info`.
- Five results are hidden by `as never`: `world.hash`, `query`, `get_components`, `duplicate` and the single-op methods.
- A runtime sweep of the read methods I could call without setup found 0 result mismatches.

**Change:** reject known ids in overload 2, check params contravariantly, fix the three signatures, remove the casts. Optionally check results in tests.

**Not recommended:** deriving `InspectionMethods` from schemas. `isolatedDeclarations` forces explicit types, and the client side holds the docs.

**Net lines:** about +10. **Risk:** low. **ADR:** none.

### 4. A `read` method must not write files on a read-only connection — **Strong**

**Files:** core/inspection.ts:245-257, core/world-methods.ts:1021-1050 (`scene.save`), packages/render/src/extract/render-plugin.ts:766-810 (`render.screenshot`), packages/render/src/extract/thumbnails.ts:119-123

**Problem:** `Effect` is per method, but these methods write a file depending on a param. Reproduced: on `serveInspection(app, {readOnly: true})`, `scene.save {path: "project.iproject"}` **called the Host's write for the Project Manifest**. `render.screenshot` always writes a file, at `path` if given; `render.thumbnail` also takes `path`. I did not run those two. MCP also advertises `readOnlyHint` from the same field.

**Change:** let a method's effect depend on its params (`scene.save` with `path` is `write`), or put `readOnly` on `Connection` and refuse `path`.

**Net lines:** about +15. **Risk:** low; agents that screenshot read-only need a decision (allow `.icicle/out/` only?). **ADR:** aligns with 0018.

### 5. `Connection` needs an end — **Worth exploring**

**Files:** core/subscription.ts:23-54, 86-96; core/inspection.ts:205-243; packages/host-browser/src/app-worker.ts:178-192; packages/host-browser/src/page-bridge.ts:925-962; packages/host-node/src/app-host.ts:494-508

**Problem:** `serveInspection` returns only `Send`. There is no way to say a client left. Page Bridge's abort just stops delivery (`activeNotify = undefined`) and never closes the port. The subscription is read after every Step and write until the App is disposed. No production code sends `rpc.unsubscribe`.

**Change:** return `{ send, close }`, or take an `AbortSignal` in `ServeOptions`; the Host ends it once.

**Tests:** abort a client, assert its method is no longer called. Not expressible through the interface today.

**Net lines:** about +30. **Risk:** low. Found by reading, not measured. **ADR:** none.

### 6. One builder for protocol errors — **Worth exploring**

**Files:** identical `Invalid params: "${path}" ${message}.` helpers at core/world-methods.ts:104, component-snippet.ts:42, subscription.ts:56, vrm.ts:663, animation.ts:726, asset-authoring.ts:257, packages/physics/src/methods.ts:73; inline at packages/render/src/extract/debug-draw.ts:188 and value-codec.ts:75. `"icicle.invalid_params"` appears 41 times in 23 source files.

**Differences among the copies**
- **Kind:** unknown Component is `unknown_name` in `world.get_components` but `invalid_params` in `scene.copy_components`. Unknown Asset is `unknown_name` in `asset.info` but `invalid_params` in `asset.release` (asset-methods.ts:337-349, a copy of `requested()` at :39). An unknown subscribe method is `invalid_params`, not `method_not_found`. The first two pairs were reproduced.
- **`path` format:** `weights.0.name` in vrm.ts:781 and 782; everywhere else `weights[0].name`. vrm-preview.test.ts:233 and :239 pin the odd form.
- **Missing `path`:** `requested()` gives none.
- **Missing prefix:** views.ts:658, 946, 954, host-method.ts:125.

**Change:** export `invalidParams(path, why, extra)` and `unknownName(what, name, known, path)` next to `IcicleError`. Share `requested()` with `asset.release`.

**Net lines:** about -60. **Risk:** low, but kinds are public, so decide each. **ADR:** supports 0018.

### 7. One bounded feed behind the cursor reads — **Worth exploring**

**Files:** core/log.ts:23-50, core/change-feed.ts:37-75, core/asset.ts (`changes` and `fileChanges`, :1209-1225), core/perf.ts:83-104, packages/render/src/extract/render-plugin.ts:1313-1329

Each copy drops records and counts cursors by hand. Behaviour differs:

| Feed | Older than kept | Beyond the end (App rebuilt) |
|---|---|---|
| `world.changes` | error with hint | error |
| `log.read` | skips silently | **keeps the stale cursor** (`since: 500` → `cursor: 500`), so records before 500 are never seen |
| `asset.changes`, `asset.file_changes` | skips silently | resets to the end |
| `perf.profiles` | skips silently | resets |

The Editor works around it by comparing `app.info.instance` first (packages/editor/src/cache.ts:90, status-feed.ts:92).

**Change:** a small `createFeed(capacity)` with `push` and `read(since)`, one documented rule for both edges.

**Net lines:** about -15. **Risk:** low. **ADR:** none.

I stop at seven; an eighth would be padding.

---

## Confirmed bugs (reproduced unless marked)

1. All of candidate 1's table; read-only writes (4); stale log cursor (7); own Scene Id conflict (2).
2. `world.apply {ops:[{op:"constructor"}]}` → error with **no `code` and no `kind`** (core/world-methods.ts:661 looks up by plain object; `params.check` runs outside the `try`, inspection.ts:258). Related: schema.ts:51 uses `key in shape`, so `app.info {toString: 1}` passes; value-codec.ts:405 gives a TypeError for a field named `toString`.
3. `world.query`: `limit: 0` returns `next: "0"` for ever; `limit: -1` returns all but the last and `next: "-1"`, which the next call rejects (world-methods.ts:856-867). No integer bounds in the schema.
4. `physics.body` takes only an integer (packages/physics/src/methods.ts:231), and `exclude` likewise (:26). ADR-0019 says params take Scene Ids too. A dead Entity gives `bad_state`, not `no_entity`.
5. physics-jolt: a body is tried once (packages/physics-jolt/src/index.ts, `added` in `prepare`). RigidBody and Collider first, Transform later: **never gets a body**, no warning. A body refused for having a parent stays bodiless after ChildOf is removed. A root body that gains a parent keeps its body, against the contract.
6. Task Pool number tagging: an object value `{"#": "text"}` decodes to a number, so Parallel and Single-Thread differ (core/task-pool.ts:76-83). By reading.

## Confirmed dead code and exports

Word-level grep over packages, examples and test; `templates/` was checked only for the items in the second and third bullets.

- core/upscale.ts `vendorJitterSign` and `vendorMotionVectorScale`: only their test and index.ts use them. The real adapter says "each C++ backend applies its own convention once" (packages/host-desktop/src/native-upscaler.ts:481). The comment on `jitterPx` telling backends to use `vendorJitterSign` is stale. About 25 lines plus tests.
- core/run-script.ts `runScript`: tests only; the CLI uses `createScriptRunner`. Public API, so your call.
- Used only in their own file, could drop `export`: `editDistance`, `normalizeAnchors`, `attachRegistrable` (registry.ts), `claimedExtensions` (asset.ts), `hostMethod` (host-method.ts), `ApplyOp` (world-methods.ts), `emptyEntities` and `fieldJson` (value-codec.ts), `refParts`, `replaceRefs`, `AssetRefParts` (asset-authoring.ts), `DEATH_BYTES` (task-pool.ts).
- Test-only exports: `documentRefs`, `rewriteRefs` (asset-authoring.ts).
- core/inspection.ts:42 re-exports `closest`; index.ts already takes it from registry.ts, and no source file imports it from there.
- Many index.ts types have no outside user, but they are the public surface. I do not call them dead.

## Already well designed; leave alone

- **index.ts and protocol-client re-exports:** all 44 exports present, 0 missing. Biome's `noReExportAll` makes the list explicit on purpose.
- **executor.ts, task-pool.ts, registry.ts, asset.ts, host-method.ts:** large but deep. `hostMethods` gets its types from `InspectionMethods` through `HostHandlers`.
- **toml.ts, hash.ts, schedule ordering, canonical World Hash:** one implementation each.
- **physics / physics-jolt:** 2D and 3D already share code through `planar` and `lift`. The polygon area test is repeated (methods.ts `polygonVertices`, queries.ts `shape2dOf`), not worth a candidate.
- **packages/types:** tiny, but gpu cannot depend on core, so it earns its place.
- **Path checks:** Asset Path, Project path and Host path rules differ for real reasons.
- **test/ and templates:** package-graph.test.ts and templates.test.ts guard structure well. `runProjectPage` and `runPhysicsPage` share about 15 lines; low value.