# Methods

What an App answers over the Inspection Protocol: `icicle rpc <method>`, a script of `icicle run --script`, and the MCP server call these. Written by a test from the engine itself, do not edit.

*read* changes nothing, *write* changes the World or files, *control* changes how the App runs. A published Game has none of them.

## ai

### ai.send_event

*control* Sends an event to an Entity's State Tree, which acts on it in the next Step.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |
| `event` (needed) | text |  |  |

### ai.state_tree

*read* Tells which states of an Entity's State Tree are active, outermost first and for how many seconds, and its last transitions with what caused them.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |

## animation

### animation.assign_clip

*write* Assigns an Animation Clip to the first empty slot of an Entity's icicle.AnimationPlayer (slot 0 when none is empty), with weight 1 when that slot has none; returns the slot and inverse ops for undo.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |
| `clip` (needed) | text |  |  |

### animation.clear_preview

*write* Restores untouched fields written by the active Edit Mode pose preview.

### animation.clip_channels

*read* Reads a ready Animation Clip as a .anim file holds it: duration, targetPaths, events, and its Channels by Target Id then Property Path, each with its interpolation, key times in seconds and values one key after another; with at, also each Channel's value sampled at that second.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `clip` (needed) | text |  |  |
| `at` | number |  |  |

### animation.clip_keys

*read* Reads a ready Animation Clip's key times by Animation Target: the Property Paths its Channels drive and every key time of them, merged.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `clip` (needed) | text |  |  |

### animation.controller_set_param

*write* Sets a named float, bool, or trigger parameter on an Entity's icicle.AnimationController.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |
| `name` (needed) | text |  |  |
| `value` | number or true or false |  |  |

### animation.controller_state

*read* Inspects the resolved active state, transition progress, and named parameters of an Entity's icicle.AnimationController.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |

### animation.find_player

*read* Finds the icicle.AnimationPlayer that drives an Entity (the one an Animation Target is bound to while it is still a Player, else the nearest of the Entity and its ChildOf ancestors carrying one, as Animation Targets bind) and the nearest icicle.SceneInstance at or above it. Returns player (null when none), its non-empty clip slots, sceneInstance (null when none) and that instance's scene; Entities are their Scene Id when they have one.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |

### animation.preview

*write* In Edit Mode, poses a Scene Instance's subtree as an Animation Clip does at a time in seconds, clamped to the clip, without modifying authored state.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |
| `clip` (needed) | text |  |  |
| `time` (needed) | number |  |  |

### animation.preview_state

*read* Reads the pose preview (null when there is none) and the state of the Scene Instance entity names; with the cursor of an earlier read as since, only when either changed (subscribable via since).

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` | Entity |  |  |
| `since` | text |  |  |

## audio

### audio.listen

*read* Lets a World in Edit Mode be heard from a place, facing the -Z axis of the rotation: every AudioSource that plays or has Autoplay. Call it again as the place or the World changes, and without a place to end it. Does not change the World.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `position` | 3 × number |  |  |
| `rotation` | 4 × number |  |  |

### audio.pause

*write* Pauses an Entity's AudioSource, preserving its playback position.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |

### audio.play

*write* Plays an Entity's AudioSource or auditions a clip as a transient one-shot voice.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` | Entity |  |  |
| `clip` | text |  |  |
| `bus` | `master`, `music`, `sfx`, `voice`, `ui` |  |  |
| `gain` | number |  |  |
| `pitch` | number |  |  |
| `loop` | true or false |  |  |
| `offset` | number |  |  |

### audio.resume

*write* Resumes the Host audio backend and, when `entity` is given, resumes its paused AudioSource.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` | Entity |  |  |

### audio.set_bus

*write* Sets the gain or mute state of an AudioMixer bus.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `bus` (needed) | `master`, `music`, `sfx`, `voice`, `ui` |  |  |
| `gain` | number, at least 0 |  |  |
| `muted` | true or false |  |  |

### audio.status

*read* Returns the Host audio backend status, mixer bus gains, active listener, the rooms whose echo is heard, and the active voices with what the ears hear of each.

### audio.stop

*write* Stops active Entity AudioSources and/or transient voices matching the filter.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` | Entity |  |  |
| `voiceId` | whole number |  |  |
| `bus` | `master`, `music`, `sfx`, `voice`, `ui` |  |  |

## console

### console.open

*control* Opens the Dev Console in window, where it takes the keyboard, or closes it when window is null.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `window` (needed) | text or null |  |  |

### console.run

*control* Runs a line of the Dev Console and returns what it said. "help \<text>" lists the variables and commands whose names contain a text.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `line` (needed) | text |  |  |

### console.state

*read* Tells the window in which the Dev Console is open, or null while it is closed.

## cutscene

### cutscene.clear_preview

*write* Ends cutscene.preview: from the next Step on the picture shows the World as authored.

### cutscene.preview

*write* In Edit Mode, shows the Cutscene of an Entity as it is at a time in seconds, clamped to its length: shots, places, poses, keys, fade and bars. It is there only for the picture; between Steps the World is as authored, and sounds and events stay away.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |
| `time` (needed) | number |  |  |

### cutscene.state

*read* Reads the Cutscene of an Entity, null when it has none: state, whether it is previewed, time and duration in seconds, the index of the shot it shows (null for the Camera of the game before the first), the indices of the clips, sounds and texts that are on, problem, which tells why it cannot be played (null when it can), and blocks, which names each block of the file that this is about by its list and its index there. With the cursor of an earlier read as since, only when it changed (subscribable via since).

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |
| `since` | text |  |  |

## gi

### gi.stats

*read* Current real-time Global Illumination state: enabled flag, active preset, Global SDF cascades, DDGI probe dimensions, ray counts, and Mesh SDF pool usage.

## lightmap

### lightmap.bake

*write* Deterministically raytraces multi-bounce RGBM Lightmap GI atlases and a 3D volumetric probe grid on the CPU, writes them with scene to the .lighting file beside it, and refers to them in BakedLightmap components and icicle.LightmapGI. They show from the next Step on. Returns inverse ops, which undo it in the World, but not in the file.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `scene` | text |  | The Asset Path of the Scene's file. With it the baked light is kept in the .lighting file beside it, which the Scene refers to once it is saved; without it the light is gone with the App. |
| `bounces` | whole number, 0 to 6 |  |  |
| `samples` | whole number, 1 to 512 |  |  |
| `texelsPerUnit` | number, 0.25 to 64 |  |  |
| `atlasSize` | whole number, 16 to 2048 |  |  |
| `bakeDirect` | true or false |  |  |
| `intensity` | number, 0 to 16 |  |  |
| `probeSpacing` | number, 0.25 to 64 |  |  |
| `denoise` | true or false |  |  |
| `includeAllStatic` | true or false | `false` |  |

### lightmap.clear

*write* Removes BakedLightmap components and the reference to baked Light Probes, and with scene takes both out of the .lighting file beside it. Returns inverse ops, which undo it in the World, but not in the file.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `scene` | text |  | The Asset Path of the Scene's file. With it the light is also taken out of the .lighting file beside it. |

### lightmap.sample_probe

*read* Trilinearly samples the baked 3D volumetric light probe grid at a world-space point.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `position` (needed) | 3 × number |  |  |

### lightmap.stats

*read* Current Lightmap GI settings, and how many atlases, Entities and Light Probes with baked light the Scene finds in its lighting file.

## nav

### nav.bake

*write* Bakes the World's static Colliders (filtered by Nav volumes) into the active NavMesh.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `cellSize` | number | `0.25` |  |
| `agentRadius` | number | `0.35` |  |
| `agentHeight` | number | `1.8` |  |
| `maxClimb` | number | `0.45` |  |
| `maxSlopeAngle` | number | `0.7853982` |  |

### nav.clear

*write* Clears the active baked NavMesh.

### nav.find_path

*read* Computes a smoothed 3D NavMesh path from start to goal.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `start` (needed) | list of number |  |  |
| `goal` (needed) | list of number |  |  |
| `maxPoints` | whole number, 1 to 65536 | `512` |  |

### nav.nearest_point

*read* Projects a 3D point onto the nearest walkable NavMesh polygon.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `point` (needed) | list of number |  |  |

### nav.polygons

*read* Returns the walkable axis-aligned polygon rectangles of the active baked NavMesh.

### nav.stats

*read* Reports polygon and portal counts of the active baked NavMesh.

## net

### net.state

*read* Reads how the game with others goes on this machine: state (alone, connecting, joining, playing or returning), the player's number, the tick played last, how many ticks it is ahead of what is certain (0 when it waits for the others), how many ticks later what the player does counts, how many ticks have come that it has not played yet, how often it went back because another player did something else than was guessed, and problem, which tells why there is no game with others (null when nothing went wrong).

## particles

### particles.burst

*write* Queues a deterministic burst of particles on a ParticleSystem entity for the next step: of the Emitter with that name, or of every one.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |
| `emitter` | text |  |  |
| `count` (needed) | whole number |  |  |

### particles.preview

*control* Controls render-side particle preview playback or time scrubbing in Edit Mode without modifying ECS components or World Hash.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` | Entity |  |  |
| `time` | number |  |  |
| `playing` | true or false |  |  |
| `reset` | true or false | `false` |  |

### particles.stats

*read* Active particle systems, emitters, capacity, deterministic last-step spawn count, GPU arena bytes, and force field count. Zero GPU readback by default; pass readback: true for exact GPU live particle counts.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` | Entity |  |  |
| `readback` | true or false | `false` |  |

## physics

### physics.bodies

*read* Lists every RigidBody currently resident in the Physics World in ascending Entity order.

### physics.body

*read* Describes an Entity's RigidBody as held by the Physics World: handle, sleep, mass, pose, and velocity.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |

### physics.discover

*read* Describes the active physics Backend contract, build mode, supported shapes, joints, and physics.* RPC methods.

### physics.overlap

*read* Returns the Entities whose Colliders overlap a convex shape, in ascending Entity order.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `dim` | `3d`, `2d` | `"3d"` |  |
| `shape` (needed) | table |  |  |
| `pose` (needed) | table |  |  |
| `mask` | whole number, at least 0 | `4294967295` |  |
| `exclude` | list of Entity |  |  |

### physics.point_query

*read* Returns the Entities whose Colliders contain a point, in ascending Entity order.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `dim` | `3d`, `2d` | `"3d"` |  |
| `point` (needed) | list of number |  |  |
| `mask` | whole number, at least 0 | `4294967295` |  |
| `exclude` | list of Entity |  |  |

### physics.raycast

*read* Casts a ray through the Physics World; gives the nearest hit, or with `all` every hit sorted by (distance, entity).

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `dim` | `3d`, `2d` | `"3d"` |  |
| `origin` (needed) | list of number |  |  |
| `direction` (needed) | list of number |  |  |
| `maxDistance` (needed) | number |  |  |
| `all` | true or false | `false` |  |
| `mask` | whole number, at least 0 | `4294967295` |  |
| `exclude` | list of Entity |  |  |

### physics.shape_cast

*read* Sweeps a convex shape through the Physics World; gives the first hit, if any.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `dim` | `3d`, `2d` | `"3d"` |  |
| `shape` (needed) | table |  |  |
| `pose` (needed) | table |  |  |
| `direction` (needed) | list of number |  |  |
| `maxDistance` (needed) | number |  |  |
| `mask` | whole number, at least 0 | `4294967295` |  |
| `exclude` | list of Entity |  |  |

### physics.stats

*read* Reports counts of bodies, active bodies, reported contacts, dropped events, heap bytes, build, workers, characters, and joints.

## render

### render.add_window

*control* Adds a Window (up to 4 total, including main). No-op if already present.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `window` (needed) | text |  |  |
| `width` | whole number |  |  |
| `height` | whole number |  |  |

### render.bake_reflection_probes

*write* Captures 6 HDR cubemap faces for local icicle.ReflectionProbe entities (or a single entity) and prefilters them into Environment Maps. With scene it keeps them in the .lighting file beside it and refers to them in BakedReflection components; it then returns inverse ops, which undo that in the World, but not in the file.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `scene` | text |  | The Asset Path of the Scene's file. With it the baked light is kept in the .lighting file beside it, which the Scene refers to once it is saved; without it the light is gone with the App. |
| `entity` | Entity |  |  |
| `faceSize` | whole number, 16 to 1024 | `128` |  |

### render.bounds

*read* The world-space axis-aligned box around the resident Meshes and Sprites the given Entities draw; null when none draws one.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entities` (needed) | list of Entity |  |  |

### render.clear_reflection_probes

*write* Clears what was baked for local reflection probes (all or a single entity), with their BakedReflection components, and with scene takes it out of the .lighting file beside it. Returns inverse ops, which undo it in the World, but not in the file.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `scene` | text |  | The Asset Path of the Scene's file. With it the light is also taken out of the .lighting file beside it. |
| `entity` | Entity |  |  |

### render.cluster_stats

*read* Reads GPU Virtual Geometry cluster culling and LOD distribution counters for a 3D View (by default the one that shows the Scene).

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `view` | text |  |  |

### render.debug_draw

*control* Sets the shapes of one Debug Draw layer (polylines, arcs, filled meshes), or clears it with null. Does not mutate the World.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `layer` (needed) | text |  |  |
| `shapes` (needed) | list of table |  |  |
| `windows` | list of text |  |  |

### render.device_info

*read* The GPU adapter metadata, native graphics backend, and Capability Tier.

### render.frame_stats

*read* Frame rate and GPU frame time over the last second of window frames, or gpuUnavailable when there is none (unsupported or no_samples), live GPU buffer and texture memory (estimated), and Capability Tier.

### render.get_path

*read* Returns a Render Path's active Render Features and options.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `id` (needed) | text |  |  |

### render.gpu_profiles

*read* Reads GPU timing profiles of up to 300 recent timed frames from a cursor.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `since` | whole number | `0` |  |
| `limit` | whole number, at least 1 |  |  |

### render.graph_snapshot

*read* The Graph Snapshot of the last rendered frame: Views, passes, draw/dispatch counts, resources, and pipeline statuses.

### render.lighting_info

*read* Returns active lighting (sun/hemisphere), dynamic light count, shadow settings, sky environment, and post-process state.

### render.paths

*read* Lists every registered Render Path and every registered Render Feature id. Answers without a GPU.

### render.pick

*read* Returns the Entity drawn at pixel (x, y) of a Window (`main` by default) and world-space point if depth is present; null if none. Grass answers with the ground it grows on and the point where it does.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `x` (needed) | whole number |  |  |
| `y` (needed) | whole number |  |  |
| `window` | text |  |  |
| `view` | text |  |  |

### render.pick_rect

*read* Returns all Entities visible inside the rectangle (x, y, width, height) of a Window, ordered by descending pixel count.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `window` | text | `"main"` |  |
| `x` (needed) | whole number |  |  |
| `y` (needed) | whole number |  |  |
| `width` (needed) | whole number |  |  |
| `height` (needed) | whole number |  |  |

### render.ready

*read* Resolves once every pipeline requested so far has compiled or failed.

### render.remove_window

*control* Removes a Window added via render.add_window along with its View Override, View Mode, and grid.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `window` (needed) | text |  |  |

### render.residency

*read* Reports live GPU memory usage, page group stats, residency budgets, and per-asset placement status, of ref alone when given.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `ref` | text |  |  |

### render.screenshot

*read* Captures the last frame as a PNG file and returns its path, dimensions, pixelHash, meanColor, and optional base64 preview.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `name` | text |  |  |
| `path` | text |  |  |
| `view` | text |  |  |
| `window` | text |  |  |
| `inline` | `preview` |  |  |
| `messages` | true or false | `false` |  |

### render.set_enabled

*control* Stops or restarts rendering globally or for a specific Window without changing the World.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `enabled` (needed) | true or false |  |  |
| `window` | text |  |  |

### render.set_grid

*control* Sets or, with null, clears a Window's Ground Grid: lines on a world plane through the origin every cell meters and every cell·subdivisions^k.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `window` | text | `"main"` |  |
| `grid` (needed) | table or null |  |  |

### render.set_hidden

*control* Sets Render Hiding: hides the given Entities (or with only=true isolates them) without modifying the World.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entities` (needed) | list of Entity |  |  |
| `only` | true or false | `false` |  |

### render.set_highlight

*control* Sets a layer of the Highlight (`selection` by default) to outline the given Entities without mutating the World.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entities` (needed) | list of Entity |  |  |
| `layer` | text | `"selection"` |  |
| `order` | number | `0` |  |
| `color` | 4 × number |  |  |
| `windows` | list of text |  |  |

### render.set_pass_timing

*control* Enables or disables per-pass GPU timestamp queries on window frames.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `enabled` (needed) | true or false |  |  |

### render.set_path

*control* Replaces a registered Render Path's features and options for subsequent frames.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `id` (needed) | text |  |  |
| `features` (needed) | list of text |  |  |
| `options` | table |  |  |

### render.set_screen_layout

*control* Sets where screen.print messages go in a Window (`main` by default): logical scale and edge insets. The World is unchanged.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `window` | text | `"main"` |  |
| `scale` | number |  |  |
| `inset` | table |  |  |

### render.set_upscaling

*control* Turns upscaling on or off for the 3D View that shows the Scene in a Window, or for the Camera that camera names, which only the main Window has.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `window` | text | `"main"` |  |
| `camera` | Entity |  |  |
| `enabled` (needed) | true or false |  |  |
| `backend` | `auto`, `none`, `tsr`, `wgsl-fsr1`, `wgsl-fsr`, `dlss`, `fsr3`, `fsr4`, `xess`, `directsr`, `metalfx` | `"auto"` |  |
| `quality` | `nativeAA`, `ultraQuality`, `quality`, `balanced`, `performance`, `ultraPerformance` | `"quality"` |  |
| `renderScale` | number, 0.1 to 1 |  |  |
| `sharpness` | number, 0 to 1 | `0` |  |

### render.set_view_mode

*control* Sets the View Mode of a Window, or of the Camera that camera names, which only the main Window has; lit clears it.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `window` | text | `"main"` |  |
| `camera` | Entity |  |  |
| `mode` (needed) | `lit`, `unlit`, `lighting`, `wireframe`, `litWireframe`, `normals`, `depth`, `instances`, `clusters`, `lod`, `triangles`, `giIrradiance`, `giProbes`, `globalSdf`, `lightmap`, `lightmapDensity`, `motionVectors`, `reactiveMask` |  |  |

### render.set_view_override

*control* Sets or, with null, clears a Window's View Override: one View's pose and projection, that of the View that shows the Scene in the Window unless camera names a Camera, which only the main Window has. A Window without Cameras gets a View of its own for it.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `window` | text | `"main"` |  |
| `override` (needed) | table or null |  |  |

### render.set_window_size

*control* Resizes a Window (`main` by default) from the next frame without changing the World.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `window` | text | `"main"` |  |
| `width` (needed) | whole number |  |  |
| `height` (needed) | whole number |  |  |
| `scaleFactor` | number |  | Pixels for each unit of the interface; left out, it stays. |

### render.shading_models

*read* Lists every enabled Shading Model as \<id>@\<version> with its Material JSON Schema, plus the default id. Answers without a GPU.

### render.thumbnail

*read* Draws a ready Asset as a Thumbnail at most size pixels a side, cached per size and dependency generations.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `ref` (needed) | text |  |  |
| `size` | whole number, 1 to 256 | `128` |  |
| `path` | text |  |  |
| `inline` | `preview` |  |  |
| `file` | `false` |  |  |
| `skipPng` | true or false | `false` |  |

### render.view_info

*read* Returns the current Windows, each with the Ground Grid and the upscaling asked of it, and Views, each with its View Mode, the upscaler it runs, what its Render Path draws (3d, 2d or interface) and whether it is the one that shows the Scene in its Window.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `window` | text |  |  |

## scene

### scene.streaming_pin

*write* Pins or unpins an icicle.SubScene Entity via world.apply and returns reversible inverse ops and cursor.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |
| `pin` (needed) | true or false |  |  |

### scene.streaming_status

*read* Reports World Streaming configuration, active Streaming Sources (or primary Camera fallback) with the places that Cameras show for now, per-SubScene state, and state counts.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` | Entity |  |  |

## ui

### ui.fonts

*read* Reports Text Engine versions and digest, loaded font faces, instance count, Glyph Atlas statistics, and up to 64 recently missing code points.

### ui.surfaces

*read* Lists bound GPU UI surfaces (2D window HUDs, offscreen image UIs, and 3D world-space panels) with viewport size, scale, and live focus/hover/drag state.

### ui.tree

*read* Returns the laid-out GPU UI node tree (ids, roles, names, rects, states, tooltips, layers) for a window HUD (default "main") or offscreen image surface.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `window` | text | `"main"` |  |
| `image` | whole number, at least 0 |  |  |
| `root` | text |  |  |
| `depth` | whole number, at least 0 |  |  |

## volume

### volume.evaluate

*read* Evaluates signed distance and smoothstep blend weight of a single Volume Entity at a world-space point.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |
| `point` (needed) | 3 × number |  |  |

### volume.list

*read* Lists every Volume Entity in deterministic Entity order with dimensions, world matrix, and domain component ids.

### volume.overlaps

*read* Returns active TriggerVolume / VolumeTarget overlaps from the last Step, sorted by (volume, target).

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `volume` | Entity |  |  |
| `target` | Entity |  |  |

### volume.query_point

*read* Returns enabled Volumes affecting a world-space point, sorted by ascending (priority, entity).

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `point` (needed) | 3 × number |  |  |
| `channelMask` | whole number, at least 0 |  |  |
| `includeUnbound` | true or false | `true` |  |

## vrm

### vrm.expression_state

*read* Reads each Expression of a VRM root (null when entity is none): its input weight, from the Edit Mode preview or from icicle.vrm.Expressions in Play Mode, and its weight after isBinary and the overrides; with the cursor of an earlier read as since, only when they changed (subscribable via since).

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |
| `since` | text |  |  |

### vrm.preview_expressions

*write* In Edit Mode, sets the Expression layer of the pose preview on a VRM root that is a Scene Instance, from input weights by Expression name. Expressions left out weigh 0; no weights at all end the layer and keep the pose. Returns what vrm.expression_state tells.

| Parameter | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` (needed) | Entity |  |  |
| `weights` (needed) | table |  |  |
