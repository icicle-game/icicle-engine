# Vegetation and water: how to draw and edit a lot of it

Marks: **[read]** code or document opened, **[page]** a fetched page (digest), **[search]** seen only in a search result, **[ran]** own experiment, **[proposal]**, **[unverified]**.
Paths are relative to `IcicleEngine/` in the checkout (`main` 55e46f5e); `docs/` is at the repository root.
GPU times are for 1920×1080, Release, `bench --pass-timing --gpu-sync`. "5090" is the RTX 5090 D v2 of the build machine, "iGPU" is the two-unit Radeon inside its processor, which stands for the weakest thing a player might have. Others used the machine at the same time.

## 1. What to decide

**Water first, vegetation second. Water brings more for less.** Both need one small thing first: the vertex hook `deform`, which ADR-0014 promises and no shader calls.

1. **Shared first step: build `deform`.** A Shading Model may move its vertices. Water is waves in `deform`, and wind is a push in `deform`.
2. **Water**: a Component `icicle.Water` on an Entity that has a `Volume` box; the top of the box is the calm surface.
   - The surface is a sum of eight sharpened sine waves that move points only up and down.
   - It is drawn by a Shading Model in the existing glass pass, which already offers the picture behind it.
   - The same formula in C# gives the height for floating and swimming, so nothing is read back from the GPU.
   - Floating is plain C# through the forces physics already takes: **no new native function, no new ABI version, no rebuild of the WASM module**.
3. **Vegetation**: small tufts of real geometry, never cut-out cards for grass.
   - A System on the render side writes them straight into the Instance Pool around the camera. They are not Entities and not in the World Hash.
   - Where they grow is painted density plus a few rules, in an Asset of its own (`.plants`).
   - Trees that one can bump into are ordinary static Entities for the whole area.

Why water first: my prototype already draws refraction, reflection, foam and waves on the desktop and in Chromium, and floats 1,000 crates, without an Asset kind, a brush or a new binding (the crates on the desktop only so far). Grass draws just as easily, but it is of no use to an author until three things exist that the engine lacks: a terrain that is part of a Scene, an Asset for density, and a brush that paints in the Viewport.

What a person has to decide:

- **Is a terrain that can be placed in a Scene wanted now?** Vegetation depends on it. Without it, grass can only grow on a flat box or on meshes.
- **One project or two?** I propose one project, `Icicle.Nature`, with two Optional Plugins, `icicle.water` and `icicle.plants`. ADR-0087 says that registration decides the size of a published game, not the assembly, so a game that turns on only one pays only for that one. The same ADR rejects a project for a subsystem of a few hundred lines; together these two are about 3,000 (`Icicle.Vrm` has 1,947) [read, sizes of the new parts are estimates].
- **May grass be left out of the World Hash, physics and saved games?** I assume yes. That is what makes it cheap.

## 2. What the engine has now

### Terrain

- A `.terrain` holds one integer `seed` and a sparse list of changed heights on a 1 m grid (`Src/Icicle.Core/Terrain/TerrainField.cs:12-92`) [read].
- **There are no stored vegetation seeds.** Plants are every even grid point whose hash of place and that one seed ends in two zero bits: about 4 of 16 points in each 8×8 m patch, everywhere (`TerrainPatch.cs:59-61`). No density, kind, slope, size or rotation [read].
- `TerrainStream` keeps the nearest patches around an observer (`TerrainStream.cs:21`, `:37`). `TerrainMeshes` turns each patch into a mesh and **one `Generated` Entity per plant** (`Src/Icicle.Render/Scene/TerrainMeshes.cs`) [read].
- **No Component holds a terrain.** Only game code creates one, and only `Examples/CliffGate/Src/Game.cs` does. So the Editor's Viewport cannot show it [read].
- Physics gets a flat patch as one box, and any other as one convex hull **per triangle**, 128 for a fine patch (`Src/Icicle.Physics/TerrainColliders.cs:38-39`). `MaxBodies` is 10,240 by default (`IPhysicsBackend.cs:8`), so 80 hilly fine patches, 5,120 m², fill the physics world. The ABI knows box, sphere, capsule, cylinder and hull, no height field (`Native/Jolt/IcicleJolt.h:41-45`) [read].
- "Terrain brush" is a 9×9 grid of buttons in the Inspector (`Src/Icicle.Editor/Inspector/TerrainBrush.cs`, 100 lines); the tile brush is similar. **Nothing paints in the Viewport.** What a brush needs is there: `render.pick` returns the Entity and the point in the world (`ViewportPanel.PickAtAsync`, `Viewport/ViewportPanel.cs:476`), and one Undo step can hold many changes (`Undo.GroupAsync`, `TerrainBrush.cs:87`) [read].

### What the Examples do today

| Example | Plants | Water |
| --- | --- | --- |
| TidalStation | leaves cut out by alpha, in its own renderer (`Src/StationShader.cs`) | its own (`Src/Water.cs`): 6 to 8 sine swells, a second mirrored camera, foam from a depth stored per vertex |
| DawnCloister | "grass" is a flat 800×900 m box in green; cypresses in a `.glb` | a box with roughness 0.03 (`Assets/Materials/Water.material`) |
| CliffGate | pines of 4 triangles from `TerrainStream` | none |
| LanternTrail | 2D pixel art | none |
| FeatureGallery | none | none |

All [read]. So no Example has grass, and the only real water needs a renderer of its own. That shows the gap better than any argument.

### The GPU-driven path

- Instances live in a pool of 128 bytes each, plus 48 for last frame's place. Culling runs on the GPU by instance, then by cluster, against the frustum and hierarchical depth (`Src/Icicle.Render/Cull/ClusterCull.cs:382-420`) [read].
- **Each visible cluster costs 384 vertex runs, however few triangles it has** (`ClusterCull.cs:90`). A cluster holds up to 64 vertices and 124 triangles (`Pools/Primitives.cs:20`). A mesh of 4 triangles costs as much as one of 124 [read].
- No instance is dropped for being far or small; only frustum and occlusion count [read].
- A pool slot does not need an Entity: `Allocate`, `Write` and `Free` are public and take any 64-bit key; keys with the top bit set go into a dictionary (`Pools/InstancePool.cs:126`, `:294-308`). Picking then finds no living Entity and answers "nothing" (`Capture/CaptureService.cs`, `DecodePickId`) [read]. I wrote 46,656 tufts that way [ran].
- Word 22 of the record, `instance_data`, is always 0 today: free for values per plant [read].
- After a Scene is replaced, all slots are freed (`Scene/MeshRenderer.cs:271-286`); whoever fills the pool must fill it again [read].
- `MeshRenderer` cannot turn off its shadow, but a Shading Model can leave out a pass through `Participates` (`Materials/MaterialPass.cs:59`) [read].

### Materials that move vertices: the question assumed something that does not exist

- ADR-0014 lists an optional `deform(params, vertex) -> vec3f`. The only line that knows the name is `Materials/MaterialPass.cs:67`, which then refuses the position-only program. **No shader calls it.** `VertexInput` exists (`Materials/BuiltInShadingModels.cs:65`) but only `outline_extent` receives it [read].
- So a material cannot move a vertex today. TidalStation has its own renderer for that reason.

### Shadows, glass, reflections, Volumes

- Virtual shadow pages are kept until something changes. If a material in the shadow pass asks for the time, **every page is redrawn every frame** (`OpaqueGeometry/OpaqueGeometry.cs:1249`, ADR-0081). Also, more than 4,096 changed places in a frame redraw all pages (`Pools/ChangedPlaces.cs:12`) [read].
- The glass pass gives a surface the picture behind it, with depth in alpha, at bindings 8 and 9 (`OpaqueGeometry/PictureBehind.cs`, `DrawShaders.cs:531-540`). It is sorted, only the nearest glass counts, and it takes no decals [read].
- Screen-space reflections serve opaque surfaces only (ADR-0080) [read].
- `PostProcess` and `FogVolume` blend by a `Volume` around the camera (`docs/reference/components.md:198`, `:92`). An underwater look is therefore possible today with a box; only its top is flat [read].
- `PhysicsVolume` has a crude "Fluid": a constant upward acceleration in multiples of gravity, "whatever its density", counted by the position of the body and not its shape (`Src/Icicle.Physics/PhysicsComponents.cs:434-440`, `PhysicsVolumes.cs:64-66`). Nothing comes to rest at a waterline, nothing turns upright. Characters get the same through `extra_accel` (`IcicleJolt.h:180`), and that path is good for swimming [read].
- `Generated` Entities are left out of saved Scenes but **stay in the World Hash** (`docs/reference/components.md:101-103`) [read]. Grass around a camera must therefore not be Entities, or the hash would depend on the camera and on quality settings.

### Defects met on the way

- A blended material also gets a Shading Bin (`Materials/MaterialTable.cs:385-393`). For my water that compiled a visibility-buffer resolve of 75 KB that nothing ever uses, 1.4 s in the browser [read, ran].
- With the parallel executor, `icicle.transform.propagate` spends 10 to 17 ms, summed over its tasks, on 124,000 Entities that do not move, and the Step takes 0.8 to 1 ms longer. With the single executor the whole Step is only about 0.15 ms longer [ran].

## 3. How others do it

### Vegetation

| | Where plants come from | Drawing | Wind | Far away |
| --- | --- | --- | --- | --- |
| Unreal | painted Foliage (density, radius, slope and height limits, align to normal, collision preset); Landscape Grass by material on a jittered grid [page] | instances; Nanite foliage [page] | World Position Offset, whose reach must be declared for culling [page]; can be switched off by distance per kind [search] | start and end of a cull distance per kind [page] |
| Unity Terrain | painted density or coverage per detail, with jitter, a seed, align to ground [page] | instanced meshes recommended, in batches of 1,023; cards as an option [page] | in the shader | billboards [page] |
| Godot | the author fills a `MultiMesh` [page] | one draw, all or nothing: "no per-instance culling", split it by area [page] | in the shader | up to the author |
| Horizon Zero Dawn | painted density maps, evaluated on the GPU around the camera, deterministic and "locally stable" [read] | instances | in the shader | placement by footprint, larger things from farther away [read] |
| Ghost of Tsushima | generated on the GPU, blade by blade [page] | own pipeline | in the shader | fewer blades [search] |

Facts that matter here:

- Horizon's rule is the one to copy: a fixed pattern of thresholds, scaled to the size of the plant, compared with the painted density. More paint only **adds** plants; the ones that were there stay. Its maps have 1 m cells for trees and undergrowth or 2 m, about 4 MB per km² for all layers, and with more than 100,000 objects in the scene, placement keeps the GPU busy for about 250 µs on average [read: van Muijden, GDC 2017].
- Unreal's documentation ties foliage to opaque geometry and declared reach; Epic's articles call cut-out materials expensive in Nanite and say that moving foliage spoils the shadow cache [page, search]. My numbers in section 5 show the same two effects in this engine.
- Numbers for Ghost of Tsushima that circulate (83,000 blades, 2.5 ms) are third-hand [unverified]. The official page of the talk names none [page].
- Not looked into: SpeedTree's format and Pivot Painter's textures. Neither is needed for the proposal [unverified].

### Water

| Wave model | Same height on the CPU | Look | Fits here |
| --- | --- | --- | --- |
| Sum of sharpened sines, up and down only | closed formula at any x, z | good for ponds, lakes, a moderate sea | **yes** |
| Gerstner (points also move sideways) | needs a search for the point that ended up at x, z | sharp crests | later, if a stormy sea is wanted |
| FFT ocean | second simulation on the CPU, or read back | best open sea | no |
| Shallow water simulation | the simulation itself, on the CPU | flows round things | no |

- GPU Gems, chapter 1, gives the formulas and the relation of speed to length in deep water, `ω = sqrt(g·k)`; it uses four waves for geometry and about fifteen in a texture [page].
- Unity's HDRP shows the price of the richer models: height on the CPU comes from a **duplicate** simulation and a search with up to 8 rounds, and "masks" are ignored there, so things float wrongly near them [page].
- Reading back from the GPU is out: when a value arrives depends on the machine, and ADR-0003 wants the same result from the same input [read].
- Unreal builds its surface from a quadtree each frame with rings around the camera whose vertices slide into the next coarser grid, uses one depth layer for water, and floats things on spheres called pontoons [page]. The slide between rings is the CDLOD method [search, paper not opened].

## 4. The proposed design

All [proposal] unless marked.

### 4.1 Shared: `deform`

The contract, in the words of ADR-0014, with one more field:

```wesl
struct VertexInput { position: vec3f, normal: vec3f, uv0: vec2f, color: vec4f, instance: u32, origin: vec3f }
fn deform(p: Params, i: VertexInput) -> vec3f   // an offset in the world, in meters
```

`origin` is the place of the instance, so that "height above the root" costs nothing to compute.

What changes, taken from my working prototype (7 files, +83/−29 lines [ran]):

- One function `moved()` that every vertex entry calls: `OpaqueGeometry/DrawShaders.cs` (picking, prepass, shadow, opaque, glass, outline), `ForwardPlus/ForwardPlus.cs`, `VisibilityBufferRenderer.cs`, `TextureFeedback.cs`.
- The resolve splits `triangle_at` into "three corners" and "the triangle of them", and moves the corners in between.
- `MaterialPass.cs:67` keeps the position-only program when the material's own Part is off, not whenever the model has the function.
- A Shading Model declares its reach (`DeformReach`, in meters, from the params). The instance's sphere grows by it, as `OutlineReach` does today (`Scene/MeshRenderer.cs:61`). The cone test is off for such materials.
- **Virtual shadow pages do not call `deform`.** The shadow of a tree there stands still, and pages stay cached. Cascades do move. Why: see the 4.30 ms in section 5.
- Motion vectors, first version: such materials count as `reactive`, which exists (`Upscale/MotionVectorsFeature.cs:80`). Calling `deform` a second time with last frame's time is the later step.

Nobody pays who does not use it: the code is compiled only for models that have the function.

### 4.2 Water

**Component** `icicle.Water`, on an Entity with `Transform` and `Volume` (box). The top of the box is the calm surface, its floor the depth down to which things float. The Volume's existing flag "reach everywhere" makes it a sea. Only turning around Y is allowed.

| Field | Default | Meaning |
| --- | --- | --- |
| `waveHeight` | 0.2 m | from trough to crest of all waves together; 0 is a still pond and draws no waves |
| `waveLength` | 10 m | of the longest wave; the others are shorter by a fixed factor each |
| `waveHeading` | 0 | the way the waves run, in radians around Y |
| `flow` | 0, 0 | a current in m/s; carries ripples, foam and bodies |
| `color` | dark blue-green | what deep water shows |
| `clarity` | 8 m | depth at which about a third of the light is left |
| `foam` | 0.4 m | how deep water may be to foam at the shore; 0 is none |

Seven fields. Density is that of water, 1000, which is also the default density of a Collider (`PhysicsComponents.cs:98`).

**Height**, one file, used by all: `WaterWaves` turns the Component into eight `Vector4` (direction times wave number, height, speed).

```csharp
float s = 0.5f * MathF.Sin(x * w.X + z * w.Y - w.W * time) + 0.5f;
sum += 2 * w.Z * s * s - 0.75f * w.Z;     // sharp crests, flat troughs, mean 0
```

The shader holds the same eight values as params of a material that a System makes from the Component when it changes, and the same two lines. The slope for lighting is their derivative. `Time.Elapsed` is a 32-bit float (`App/TimeAndRng.cs:53`): after a day the clock steps by 8 ms, and small waves would start to tremble. I would accept that.

**Drawing**, System `icicle.water.surface` on `CoreSchedules.Extract`, after `icicle.meshRenderer.extract`:

- One small grid mesh of 7×7 cells, exactly one cluster (64 vertices, 98 triangles), written into the Instance Pool many times: small near the camera, twice as large in each ring further out, cut to the box. In `deform`, vertices near the end of a ring slide to the coarser grid, so there are no cracks. Tessellation is not in WebGPU, and none is needed.
- Short waves fade out with distance. Without that, the far water of the prototype flickers with fine noise [ran, visible in `pics/lagoon.png`].

**Shading Model** `icicle.water`, in the glass pass. Two additions to the pass, only for models that ask for them:

- `through(surface, input, v, picture, meters)` receives the picture behind and how many meters of water the ray crosses. The model darkens by depth and adds foam where it is shallow. In the prototype this is one condition in `DrawShaders.cs` and needs no new binding [ran].
- A short march through the same picture for reflections (20 steps, then 5 halvings), falling back to Reflection Probes and the sky. **It is about 70 % of the cost**, so it follows the existing switch `ssrEnabled`.

**Floating**, System `icicle.water.float` in FixedUpdate before the set `icicle.physics.volume`. This is what I ran, from a game project, without touching the engine:

- Each dynamic body in the box is cut into eight equal parts. Each part looks up the height at its own place, and gets lift for the share of it that is under water, plus drag against its speed relative to `flow`. The sum goes to physics as one force and one torque.
- Eight lookups also let a long boat lie across two waves, which one plane under the whole body cannot do.
- The prototype wrote the Component `ExternalForce`. The real one hands the force to the physics sync beside the forces of a PhysicsVolume, so that the author's own `ExternalForce` stays theirs.
- Volume: exact for box, sphere, capsule and cylinder; the box around the points for a hull, times a filling of 0.6 for want of better.

**Swimming**: the same System gives a character lift by depth and drag through `CharacterVolumeForces` (`PhysicsVolumes.cs:114`), which reaches Jolt already. The game asks `Water.DepthAt(world, position)` to choose its animation; no state is stored, so there is nothing new in the World Hash.

**Under water**: the same Entity may carry `PostProcess` and `FogVolume`, as today. What is new: while a camera is in a Water box, the weight follows the height of the waves at the camera instead of the flat top. The surface seen from below is drawn double-sided with the sky refracted; total reflection is left out.

**Least an author does.** In the Editor: turn on the plugin, *Add ▸ Water*, pull the box to size. In code:

```csharp
world.Spawn(new Transform(new(0, -5, 0)), new Volume { HalfExtents = new(60, 5, 60) }, new Water { WaveHeight = 0.6f });
```

**Editor**: the seven fields in the Inspector, the box handles that Volumes have (`Viewport/VolumeGizmo.cs`), and the real surface in the Viewport. Time stands still in Edit Mode (`dt` is 0, ADR-0027), so the waves are frozen there and move in Play. That is enough for a first version.

**Web**: nothing special. The pass uses bindings that exist.

**Rejected**

| Alternative | Why not |
| --- | --- |
| A new export around Jolt's `Body::ApplyBuoyancyImpulse` | Works for any shape, but the rules allow native code only where managed code cannot do it, and managed code does. It would also need ABI 6 and new WASM. It has a trap: lift is multiplied by the body's gravity factor, which the engine sets to 0 for any body inside a PhysicsVolume (`Native/Jolt/IcicleJolt.cpp:2045`) [read], so nothing would float there |
| Gerstner, FFT, shallow water | section 3 |
| A second mirrored camera, as in TidalStation | draws the whole Scene twice |
| Rivers along a curve | a later piece; a box with `flow` covers canals and slow rivers |
| Caustics | they would need a term in every surface under water; not nearly free |

Left out, because nobody asked: rain rings, wakes, waves that break on a beach, water that rises, waterfalls.

### 4.3 Vegetation

**Before it**: a Component `icicle.Terrain { field, material }` whose System streams the patches around each camera for drawing. Physics needs patches that do not depend on a camera, and a height field shape instead of 128 hulls per patch. That is a question of its own; I did not work it out.

**Asset** `.plants`, text, one per terrain, with kinds and paint:

```json
{ "format": "icicle.plants@1", "seed": 7,
  "kinds": [ { "mesh": "icicle.mesh:…", "material": "icicle.material:…",
               "perSquareMeter": 10, "size": [0.8, 1.3], "slope": [0, 35], "height": [-2, 80],
               "align": 0.5, "range": 60, "shadow": false, "trunk": null } ],
  "paint": { "3,-1": { "0": "base64 of 64 bytes, one per square meter" } } }
```

- One byte per square meter and kind, in the 8×8 m patches the terrain has. A patch of one value is written as that number. Worst case 1 MB per km² and kind before base64.
- Not in the `.terrain`: one ground can carry several kinds, and painting must not mark the ground as changed.
- `trunk` is `{ radius, height }` for kinds one can bump into.

**Placement**, one pure function `PlantScatter.Fill(kind, patch, field, paint)`, used for drawing, for trees and in tests:

- A grid with one cell per plant at full density. The hash of seed, kind and cell gives a place in the cell, a turn, a size, and a **rank** from 0 to 1.
- The plant stands if its rank is below the painted density and slope and height allow it. So painting more never moves what is there.

**Drawing**, System `icicle.plants.draw`, after `icicle.meshRenderer.extract`:

- Keeps the patches within the largest `range` around each camera and writes their plants into the Instance Pool, at most two new patches per frame. One patch of 729 tufts takes 0.38 to 0.43 ms with the JIT [ran].
- Word 22 of the record holds the distance at which this plant vanishes: `range` times a factor from its rank. `cull_instances` drops it beyond that, about 15 lines of shader. Plants thin out one after the other, without a second mesh and without rewriting a patch.
- Over its last fifth, `deform` shrinks the plant into the ground. No crossfade is needed.
- A new instance flag, bit 2, "casts no shadow", from `shadow`. Shadows are the largest cost of grass (section 5).

**What a tuft is**: about nine blades of seven vertices, 63 vertices, one full cluster. Fewer triangles in a cluster save nothing. The engine ships one tuft and one bush built in code; anything else is a `.glb`.

**Wind**: a Part `wind` of `icicle.pbr` (params: how far it bends, how stiff) plus one Component `icicle.Wind` (heading, speed, gusts) that goes into the View uniform with the 16 nearest `icicle.PlantPusher { radius }`, which bend plants away from characters. A uniform grows, no binding is added. Grass does not stay pressed down.

Grass and the ground under it should use materials with the same Parts. Two different resolve programs on the same tiles cost more than the wind itself (section 5).

**Trees**: kinds with a `trunk` become `Generated` Entities with `MeshRenderer`, `RigidBody` static and a capsule Collider, **for the whole painted area, never around a camera**, because they are part of the simulation. 124,000 rows that do not move cost about 0.15 ms per Step with the single executor, but 53 ms for each World Hash, about 0.43 µs per Entity [ran]. Thousands of trees are fine, and `MaxBodies` is the limit to watch.

A single tree that matters stays an ordinary Entity in the Scene.

Leaves may be cut out by alpha, since real leaf geometry is much work for an author. For grass this is six times dearer to rasterize on a weak GPU.

**Editor**, the least that is useful:

- In the Inspector of the `.plants`: the list of kinds, with add, remove and the fields above.
- One brush in the Viewport: radius, strength, and Shift to erase. It works on the chosen kind. While the button is held, `render.pick` gives points on the ground, and one drag is one Undo step.
- The preview is the real thing, since the drawing System also runs in Edit Mode.

**Web**: the same code. No storage buffer is added to a vertex shader.

**Rejected**

| Alternative | Why not |
| --- | --- |
| Grass as Entities | in the World Hash (it differs with and without grass [ran]), so camera and quality would change it; 53 ms per hash |
| Blades made on the GPU, as in Ghost of Tsushima | needs its own way into the visibility buffer, shadows and picking; the pool gives all three for nothing |
| Cut-out cards for grass | 6.6 times the raster time on the iGPU [ran] |
| Impostors and crossfades | shrinking and the cluster levels come first; add when a forest shows the need |
| Placing on the GPU, as in Horizon | the CPU does two patches a frame easily, and trees need the same result on the CPU |

Left out, because nobody asked: seasons, growth, cutting grass, forests made by rules alone, trampled paths.

## 5. Risks and measurements

### Grass [ran]

Tufts of nine blades, one every 0.3 m in a circle around the camera. 30 m is 30,757 tufts with 277,000 blades. Total GPU time per frame, in ms:

| | 5090 | iGPU |
| --- | --- | --- |
| Ground only | 0.38 | 22.9 |
| 30 m, blades, four shadow cascades | 0.94 | 44.4 |
| the same, no sun shadows | 0.37 | 18.3 |
| the same, virtual shadow pages, still | 0.69 | not measured |
| the same, virtual shadow pages, **in the wind** | **4.30** | not measured |
| 30 m, cut-out cards, cascades | 1.06 | 75.0 |
| 60 m (124,381 tufts), no shadows | 0.62 | not measured |
| 60 m, cascades | 1.87 | not measured |

The row "no sun shadows" is below "ground only" because the ground was measured with shadows on.

- Rasterizing alone, on the iGPU: blades 1.95 ms, cards 12.8 ms. On the 5090: 0.071 and 0.099.
- Triangles hardly matter: tufts of 3 triangles took 0.188 ms to rasterize, tufts of 45 took 0.222. Clusters are what counts.
- Wind left raster and shadow passes as they were. The resolve grew by 0.09 to 0.13 ms (iGPU 9.8), but a material with any other Part and no wind grew just as much. The second program is the price, not the wind.
- Written into the pool instead of the world: the World Hash is the same as without grass. As Entities it is not.

### Water [ran]

About a fifth of the screen is water. Glass pass, in ms:

| | 5090 | iGPU |
| --- | --- | --- |
| Everything | 0.46 to 0.57 | about 49 |
| Without the march for reflections | 0.14 | 15.6 |
| Three waves instead of eight | 0.42 | 44.8 |
| A grid of 60×60 cells instead of 240×240 | 0.38 | 39.1 |
| The three savings and no small noise, together | 0.105 | 10.8 |

### Floating [ran]

- Six bodies dropped into the waves, looked at from 4 to 10 seconds: a cube of density 100 rests 0.34 to 0.43 m above the surface by its centre (by Archimedes, upright and in still water: 0.32), a flat boat of density 400 at 0.08 to 0.23 (0.07), a ball of 500 at −0.13 to 0.08 (0), a cube of 1000 stays where it stopped sinking, a cube of 2000 sinks.
- Two runs gave the same World Hash, `f36d1beab64fa377`.
- 1.5 µs per body with 1,000 bodies, on one thread, with the JIT and the slow way of writing Components. On the desktop only; in the browser it was not run.

### Browser [ran]

- Both prototypes were published and ran in Chromium 161: right pictures at 60 frames per second on the 5090; the water also with software rendering, at 3.
- Shader sizes: resolve of `icicle.pbr` 81 KB, water 79 KB. That is large but no larger than what is there. The browser compiles three pipelines at a time since Dawn Cloister ended the GPU process (`Src/Icicle.Host.Browser/wwwroot/icicle-browser.js:615`) [read]. I saw no such end. Fixing the needless Shading Bin of blended materials saves one program of 75 KB per game with water.
- Bindings: no stage needs one more. The resolve already uses all 16 sampled textures that WebGPU promises, so anything that wants a texture there (a wind map, a caustics picture) has no room [read].

### Risks

- **The iGPU is too slow for this renderer even without plants**: 22.9 ms for bare ground. Grass and water with reflections cannot be made for it. The switches are `range`, `shadow` and `ssrEnabled`. I have no numbers for the middle, such as a laptop card or a phone.
- Water shows nothing that is transparent behind it: the picture is taken before blended things are drawn. Particles under water stay on top.
- Overlapping Water boxes: only the nearest surface shows. For floating, the highest surface should win; this needs a test.
- `deform` touches every pass that computes a position. If one is forgotten, picking, shadow and picture come apart. One test should draw a moved mesh through all passes and compare the silhouettes.

### Open, not verified

- Any GPU between the 5090 and the iGPU; Firefox, Safari, phones, Windows.
- Moving plants with temporal upscaling: whether `reactive` alone looks good.
- Tree crowns under the simplification of the cluster levels, which may eat leaves.
- The rings of the water grid with sliding vertices, the view from below, swimming, and floating in the browser: designed, not built or not run.
- Filling patches with NativeAOT and in WASM: only measured with the JIT. WASM on one thread may need one patch per frame.
- Rewind and recordings in the Editor with thousands of tree Entities.
- All sizes in lines below.

## 6. How to cut the work

Each piece can be tested alone and is useful alone. Sizes include tests.

| # | Piece | Done when | Lines |
| --- | --- | --- | --- |
| 1 | `deform` in all passes, reach, still shadow pages, `reactive`; no Shading Bin for blended materials | a moved mesh has the same silhouette in picture, picking and shadow in both renderers; a game without it compiles the same shaders as before | 250 |
| 2 | Project `Icicle.Nature`, plugin `icicle.water`: Component, `WaterWaves`, `through` in the glass pass, Shading Model, one fixed grid | a picture test on the software GPU; the height in C# equals the drawn one to a millimeter; a hall in FeatureGallery | 600 |
| 3 | Rings around the camera, fading of short waves, sea without an edge | no cracks in a picture from above; cost does not grow with the size of the box | 250 |
| 4 | Floating and swimming | the bodies of section 5 as tests with their heights; two runs, one hash; works in the browser | 350 |
| 5 | Under water: weight by the waves at the camera, the surface from below | a camera crossing the surface sees one clean change | 120 |
| 6 | Component `icicle.Terrain`, shown in the Viewport; height field for physics | the terrain of CliffGate comes from its Scene | 500 (not worked out) |
| 7 | Plugin `icicle.plants`: Asset, `PlantScatter`, drawing System, vanish distance, no-shadow flag, tuft and bush | the hash is the same with and without grass; painting more moves nothing | 700 |
| 8 | Wind Part, `icicle.Wind`, `icicle.PlantPusher` | pages stay cached while grass moves | 250 |
| 9 | Brush in the Viewport, list of kinds | one drag, one Undo step | 450 |
| 10 | Trees with trunks | a character walks into a painted tree; the same trees wherever the camera is | 200 |

Water is pieces 1 to 5, about 1,600 lines. Vegetation is 6 to 10, about 2,100 more, and nothing of it is usable by an author before piece 7.

**If only one thing is done**: pieces 1, 2 and 4, about 1,200 lines. They replace the flat boxes in DawnCloister by water that moves and carries things.

## Sources

| Source | Used for | Licence |
| --- | --- | --- |
| [GPU Gems, chapter 1](https://developer.nvidia.com/gpugems/gpugems/part-i-natural-effects/chapter-1-effective-water-simulation-physical-models) | wave formulas | formulas only, no code taken |
| [Horizon Zero Dawn placement, van Muijden, GDC 2017](https://www.guerrilla-games.com/media/News/Files/GDC2017_VanMuijden_GPUBasedProceduralPlacementInHorizonZeroDawn.pdf) | density by thresholds, times | idea only |
| [Ghost of Tsushima grass, GDC Vault](https://www.gdcvault.com/play/1027214/Advanced-Graphics-Summit-Procedural-Grass) | blades made on the GPU | abstract only |
| [Unreal: Nanite](https://dev.epicgames.com/documentation/unreal-engine/nanite-virtualized-geometry-in-unreal-engine), [water meshing](https://dev.epicgames.com/documentation/unreal-engine/water-meshing-system-and-surface-rendering-in-unreal-engine), [buoyancy](https://dev.epicgames.com/documentation/unreal-engine/water-buoyancy-component-in-unreal-engine), [foliage settings](https://dev.epicgames.com/documentation/unreal-engine/open-world-tools-property-reference-in-unreal-engine) | tables in section 3 | documentation only |
| [Unity HDRP water on the CPU](https://docs.unity3d.com/Packages/com.unity.render-pipelines.high-definition@14.0/manual/WaterSystem-scripting.html), [terrain grass](https://docs.unity.com/en-us/engine/current/manual/creating-environments/script-terrain/terrain-grass) | tables in section 3 | documentation only |
| [Godot MultiMesh](https://docs.godotengine.org/en/stable/tutorials/performance/using_multimesh.html) | table in section 3 | documentation only |
| Jolt Physics 5.7.0, `Body.cpp`, `BoatTest.cpp` | the rejected export | MIT, nothing copied |

Prototypes, all written for this research, nothing taken from elsewhere: the scratch folder `nature/`. `patch.py` is the `deform` hook and wind, `patch2.py` the additions to the glass pass, `water.wesl` the water shader, `buoy/Src/Game.cs` the floating, `meadow/` and `meadoww/` the grass, `pics/` the pictures. The patched copy of the engine is in `engine/` there, never in the checkout.
