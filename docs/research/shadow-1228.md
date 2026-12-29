# Shadows: cascades, soft shadows without noise, virtual shadow maps in WebGPU

Research of 2026-12-28. Sources are engine source at pinned commits, official docs, specs and original papers.
**[derived]** marks my own arithmetic or design advice; everything else is cited. "Not found" means looked for and not public or not reachable.

## Source keys

Cite form `key:path:lines`. Full URL = prefix + path + `#Lx-Ly`.

| Key | Prefix |
|---|---|
| `bevy` | `https://github.com/bevyengine/bevy/blob/0c53517e488368e0b9c4ffa907e10a982e72d4dd/crates/` |
| `godot` | `https://github.com/godotengine/godot/blob/b729a56c899680fdc5093270d727c5c8f31479a9/` |
| `hdrp` | `https://github.com/Unity-Technologies/Graphics/blob/09e812d2cbd497aa507fe67c07319cd9e384388c/Packages/com.unity.render-pipelines.high-definition/Runtime/Lighting/` |
| `urp` | same commit, `Packages/com.unity.render-pipelines.universal/` |
| `srpcore` | same commit, `Packages/com.unity.render-pipelines.core/ShaderLibrary/Shadow/` |
| `flax` | `https://github.com/FlaxEngine/FlaxEngine/blob/9967750453ad86e5625007ea454fb5528cb42ddf/Source/` |
| `spec` / `wgsl` | `https://github.com/gpuweb/gpuweb/blob/375fd01398683db48c8b2fadab482d0abce0a9d9/spec/index.bs` / `.../wgsl/index.bs` |
| `wgpu` | `https://github.com/gfx-rs/wgpu/blob/2cbe919ce41d8ce7d82481485e553ed2ac84ec07/wgpu-types/src/features.rs` |
| `sundial` | `https://github.com/increasinglyHuman/poqpoq-sundial/blob/124a4fdee3ef975e451bfc1e263e970b93eef88f/` (MIT) |
| `bevyfork` | `https://github.com/project-blue-fox/bevy/blob/e812c728b3a9681a07db69a7e7e63e9082ec37c4/crates/` (third-party fork, **not** upstream Bevy) |
| `blender` | `https://github.com/blender/blender/blob/c02872fa9bb10f199691b3a8fba99e81fd78694c/source/blender/draw/engines/eevee/` |
| `ue-cvar` | https://dev.epicgames.com/documentation/en-us/unreal-engine/unreal-engine-console-variables-reference (5.9; lists values as set in the build that generated the page) |
| `ue-vsm` | https://dev.epicgames.com/documentation/en-us/unreal-engine/virtual-shadow-maps-in-unreal-engine |
| `ue-dir` | https://dev.epicgames.com/documentation/en-us/unreal-engine/directional-lights-in-unreal-engine |
| `ue-api` | https://dev.epicgames.com/documentation/en-us/unreal-engine/python-api/class/DirectionalLightComponent |
| `ms-csm` / `ms-depth` | https://learn.microsoft.com/en-us/windows/win32/dxtecharts/cascaded-shadow-maps / `.../common-techniques-to-improve-shadow-depth-maps` |
| `gems3` | https://developer.nvidia.com/gpugems/gpugems3/part-ii-light-and-shadows/chapter-10-parallel-split-shadow-maps-programmable-gpus |
| `pcss` | https://developer.download.nvidia.com/shaderlibrary/docs/shadow_PCSS.pdf (Fernando) |
| `thesis` | https://dcgi.fel.cvut.cz/wp-content/wpallimport-dist/theses/pdf/theses-2025-sakmamat-thesis.pdf (Sakmary) |
| `olsson` | https://www.cse.chalmers.se/~uffe/ClusteredWithShadows.pdf (I3D 2014) |
| `stephano` | https://ktstephano.github.io/rendering/stratusgfx/svsm |

Unreal's engine source is not public, so only its docs were read.

---

## 1. Directional light cascades

### 1.1 Defaults

| | Count | Resolution | Max distance | Splits (far bounds) | Blend | Far fade |
|---|---|---|---|---|---|---|
| Bevy | 4 | 2048² each | 150 m | 10, 24.7, 60.8, 150 m | last 20%, linear | **none** (jumps to lit) |
| Godot 4 | 4 | one 4096² atlas (mobile 2048²), 16-bit | 100 m | 10, 20, 50, 100 m | **off**; if on, last 10% | from 80% of max |
| HDRP | 4 | tiers 256/512/1024/2048 each | 500 m | 25, 75, 150, 500 m | borders 0 (off) | last 20% of squared range |
| URP | 1 (max 4) | one 2048² atlas (4 cascades: 1024² each) | 50 m | 6.7%, 20%, 46.7%, 100% | **none** | border 0.2 |
| Flax | 4 | atlas 1024-8192² by quality, cascade = atlas/4 | 5000 units | 5%, 15%, 50%, 100% | 10%, but **off** by default | last 500 units |
| Unreal | max 10; default not found | max 2048² | not found | exponent, see 1.2 | light's transition fraction × 1 | light's fadeout fraction |

Sources: `bevy:bevy_light/src/cascade.rs:137-158`, `bevy:bevy_light/src/directional_light.rs:204`; `godot:scene/3d/light_3d.cpp:519-523,633-642`, `godot:servers/rendering/rendering_server.cpp:3689-3693`; `hdrp:Shadow/HDShadowSettings.cs:99-128` and `:66` (0.2), `hdrp:Shadow/HDShadowManager.cs:388,398`; `urp:Runtime/Overrides/ShadowsVolumeOverride.cs:17-47`; `flax:Engine/Level/Actors/DirectionalLight.h:31-61`, `Light.h:130-136`; `ue-cvar` `r.Shadow.CSM.MaxCascades` = 10, `r.Shadow.MaxCSMResolution` = 2048, `r.Shadow.CSM.TransitionScale` = 1.
Bevy's comment gives others' values: Unity first bound 10.05 m / 150 m, UE5 200 m, Godot 10 m / 100 m (`cascade.rs:138-141`).

### 1.2 Split formulas

| Engine | Formula |
|---|---|
| Bevy | `bound_i = first · (max/first)^(i/(n−1))`. Purely logarithmic, but anchored at `first` = 10 m, not at the near plane (`cascade.rs:41-56`) |
| Godot, HDRP, URP | fixed fractions of max distance |
| Flax | fixed fractions; optional PSSM: `lerp(uniform, log, 1−λ)`, λ = 0.5. Its "Logarithmic" mode sets λ = 1, which by this code gives the *uniform* split (`flax:Engine/Renderer/Lighting/ShadowsPass.cpp:1042-1059`) |
| PSSM original | `C_i = λ·C_log + (1−λ)·C_uni`, `C_log = n(f/n)^(i/m)`, `C_uni = n + (f−n)i/m` (`gems3` §10.2.1; the equations are images there, the form is from Flax's code and the text). The text warns that pure log with n = 1, f = 1000 gives the first two of three splits only 1% and 10% of the distance |
| Unreal | "An exponent of 1 means that cascade transitions will happen at a distance proportional to their resolution"; larger = closer to the camera (`ue-api` `cascade_distribution_exponent`). The code and the default are not public. From memory only, **unverified**: exponent 3, 3 cascades, transition 0.1, fadeout 0.1, 200 m |

### 1.3 Fit and stabilisation

| Engine | Fit | Snapping |
|---|---|---|
| Bevy | square with side `ceil(max(body diagonal, far-plane diagonal))`: size constant under rotation | centre `floor`ed to a texel in light space; light matrix is rotation only (`cascade.rs:285-352`) |
| Godot | sphere round the mean of the 8 corners, `radius ·= size/(size−2)`; widened by `tan(angle)·z_range` for a soft sun | extents snapped to `4·radius/size` = 2 texels (`godot:servers/rendering/renderer_scene_cull.cpp:2325-2364`) |
| Flax | sphere round the mean, radius rounded **up to 1/16** | centre floored to a texel, then the shadow origin rounded to a texel (`ShadowsPass.cpp:1160-1208`) |
| HDRP, URP | culling **spheres** | in the native `ComputeDirectionalShadowMatricesAndCullingPrimitives`, not public |
| Unreal | not found | not found |

- Microsoft: a tight fit changes size with the view and shimmers; pad to a constant size, then floor the bounds to `worldUnitsPerTexel` (`ms-depth` "Moving the Light in Texel-Sized Increments").
- Casters in front of the slice: Bevy's near plane is the slice's own (`cascade.rs:320`), so it relies on unclipped depth; Godot adds a 20 m pancake (`light_3d.cpp:524`); Flax culls ±1000 m (`ShadowsPass.cpp:1184-1186`).

### 1.4 Selection, blending, end of range

| Engine | Selection | Blend |
|---|---|---|
| Bevy | first `far_bound > view depth` (`bevy:bevy_pbr/src/render/shadows.wesl:134-143`) | `mix` of two samples over the last 20% (243-258) |
| Godot | view depth (`godot:servers/rendering/renderer_rd/shaders/forward_clustered/scene_forward_clustered.glsl:2535-2565`) | PCF: `smoothstep(0.9·split, split, z)` (2572-2604); PCSS: `smoothstep` over the whole split (2475-2525) |
| HDRP | first **sphere** with `dist²/r² ≤ 1` (`hdrp:Shadow/HDShadowAlgorithms.hlsl:218-262`) | `alpha = saturate((rel−(1−b))/b)` on squared distance; variants: lerp (285-342) and IGN dither (350-399) |
| URP | smallest containing sphere (`urp:ShaderLibrary/Shadows.hlsl:822-835`) | none |
| Flax | view depth (`flax:Shaders/Shadows/ShadowsSampling.hlsl:450`) | lerp, or a dither its comment says is "cleaned out by TAA" (463-485) |

- Microsoft compares the two: interval-based (view depth) is "slightly faster"; map-based (tightest map that contains the point) "uses the cascade more efficiently when shadow maps do not align perfectly". For seams it recommends a band where both are sampled and linearly interpolated (`ms-csm`, "Interval-Based Selection vs. Map-Based Selection", "Blend between Cascades").
- **Dithered blends need temporal filtering, so they are out for us.** Interpolation costs a second filter in the band only.
- Far fades: Godot `smoothstep(0.8·far, far)` (`godot:servers/rendering/renderer_rd/storage_rd/light_storage.cpp:879-881`); Flax linear over `FadeDistance` (`ShadowsSampling.hlsl:443,489`); URP linear in squared distance from `(1−border)²·d²` (`urp:Runtime/ShadowUtils.cs:992`).

### 1.5 Bias

| Engine | Exact form |
|---|---|
| Bevy | `P' = P + N·(1.8·√2)·texel_i + L·0.02 m`. The normal part scales per cascade, the depth part is a **constant in metres** (`shadows.wesl:189-191`; √2 in `bevy:bevy_pbr/src/render/light.rs:867`) |
| Godot | `P' = P + L·(0.1/100)·z_range_i·max(soft_scale,1) + b`, where `b = N·(1−max(0,L·N))·2.0·texel_i` minus its component along L (`light_storage.cpp:849-851`; `scene_forward_clustered.glsl:2428-2434`) |
| HDRP | `P' = P + N·0.75·w_i`, `w_i = (2/m00)/res·√2`; rasteriser slope bias = 0.5·5 (`hdrp:Light/HDGpuLightsBuilder.LightLoop.cs:934-943,1102-1126`; 0.75 in `HDAdditionalLightData.cs:2924`). When blending, the bias is rescaled by the ratio of texel sizes (`HDShadowAlgorithms.hlsl:326-327`) |
| URP | depth 1.0 and normal 1.0, in texels × filter radius (1.5/2.5/3.5); slope 2.5, or `lerp(2.5, 5·radius, x)` in slope-scale mode (`urp:Runtime/ShadowUtils.cs:270-273,323-335,635-657,727-733`) |
| Flax | constant 0.05 + 0.001-0.012 by quality in shadow depth; normal offset `10·(100/res)·saturate(1−N·L)` (`ShadowsPass.cpp:766-841`) |
| Unreal | `CSMDepthBias` 10, `CSMSlopeScaleDepthBias` 3, `CSMReceiverBias` 0.9 (`ue-cvar`); bias distribution 1 = scaled by cascade size, 0 = uniform (`ue-api`) |

Spot / point: Bevy 0.02 m / 1.8 and 0.08 m / 0.6, normal part × distance to the light; Godot normal = `param·texel·10`, spot depth = `param/100` (`light_storage.cpp:1213-1218`).

---

## 2. Soft shadows

### 2.1 Every engine's PCSS is noisy without a temporal filter

| Engine | What its source says or does |
|---|---|
| Bevy | "soft shadows are rather noisy if not using the temporal mode" (`directional_light.rs:106`). 8 blocker + 8 filter taps. A comment suggests a mip chain of the shadow map as the fix (`shadow_sampling.wesl:299-304`) |
| Godot | Vogel disk (golden angle 2.4, `r = √((i+0.5)/n)`), rotated per pixel by a screen-space hash even for plain PCF (`godot:servers/rendering/renderer_rd/shaders/scene_forward_lights_inc.glsl:306-442`). Docs: low quality "may result in shadows looking grainy" (`godot:doc/classes/ProjectSettings.xml:3206`) |
| HDRP, URP | Fibonacci disk rotated by interleaved gradient noise with a TAA frame index (`srpcore:PCSS.hlsl:511-513`). URP: "The rotation only resolves under a temporal filter" (`GetPCSSTemporalFrameIndex`) |
| Flax | 32 blocker + 32 filter taps, rotated by a hash (`ShadowsSampling.hlsl:220,327,359`) |
| Unreal | default is **uniform PCF** (`r.Shadow.FilterMethod` 0); PCSS is "experimental" (`ue-cvar`) |

So no engine ships a noise-free PCSS to copy. The noise-free parts they ship are fixed-kernel PCF filters.

### 2.2 Deterministic filters

| Filter | Hardware bilinear compares | Radius (texels) | Source |
|---|---|---|---|
| Hardware 2×2 | 1 | 1 | Bevy `Hardware2x2` |
| Tent 3×3 / 5×5 / 7×7 | 4 / 9 / 16 | 1.5 / 2.5 / 3.5 | `srpcore:ShadowSamplingTent.hlsl` |
| Castaño ("The Witness") 5×5, weights /144 | **9** | 2.5 | `bevy:bevy_pbr/src/render/shadow_sampling.wesl:101-143` |
| Castaño 3×3 (/16), 7×7 (/2704) | 4, 16 | 1.5, 3.5 | `flax:Shaders/Shadows/ShadowsSampling.hlsl` `SampleShadowMapOptimizedPCF` |
| **Variable-radius tent**, n×n fetches | 4 / 9 / 16 | **any** up to n−0.5 | `urp:ShaderLibrary/Shadows.hlsl:469-526` |
| Bevy "Gaussian" for point lights | 8, D3D MSAA positions | fixed | `shadow_sampling.wesl:75-98,415` |

- **"13-tap" is a misreading.** Bevy names it `castano_thirteen` after the year of the article (2013). The 5×5 filter takes 9 taps.
- The variable tent, per axis, with `I(x) = 0.5 + t(1−0.5|t|)`, `t = clamp(x/R, −1, 1)`: a texel's weight is the difference of `I` at its two edges; a texel pair is one bilinear fetch with weight `w0+w1` at `edge + 0.5 + w1/(w0+w1)`. I compared it with a brute-force sum over texels: difference < 1e-15 **[derived]**.
- URP switches to a *rotated* disk (noise) above that radius. A disk of radius 0.8165·R has the variance of a tent of radius R (`Shadows.hlsl:453`).

### 2.3 Fixed (unrotated) Vogel disk: how many taps before banding is small **[derived]**

No source gives this, so I computed it: N bilinear compares on a fixed Vogel disk against 2048 taps on the same disk, over a hard-edged map, 12 edge directions. Values are max / 95th percentile error in visibility (0..1).

| Disk radius (texels) | 8 taps | 16 | 32 | 64 |
|---|---|---|---|---|
| 3.5, straight edge | .130/.076 | .065/.036 | .031/.016 | .013/.008 |
| 8, straight edge | .181/.098 | .097/.052 | .045/.027 | .022/.013 |
| 16, straight edge | .198/.107 | .107/.060 | .054/.034 | .037/.018 |
| 8, caster 1.5 texels thin | .264/.123 | .168/.073 | .073/.037 | .036/.016 |

One 8-bit step is 0.004. So 8-16 fixed taps band visibly, 32 is borderline, 64 is close to clean up to about 8 texels. The tent is exact at 9-16 taps, but stops at 3.5 texels. I did not test on rendered images.

### 2.4 Quality tiers

| | Low | Medium | High |
|---|---|---|---|
| HDRP directional | tent 5×5 (9) | **tent 7×7 (16), default** | PCSS 24 blocker + 16 filter |
| HDRP punctual | tent 3×3 | tent 5×5 | PCSS |
| URP | 3×3 (4) | **5×5 (9), default** | 7×7 (16) |
| URP PCSS (blocker / filter) | 12/8 | 24/16 | 32/24 |

Godot's six levels, Hard to Ultra: PCF 0/1/4/8/16/32 taps, PCSS 4/4/8/12/24/32, default level 2 (Soft Low) for both kinds of light.
Sources: `HDShadowAlgorithms.hlsl:36-54`, `hdrp:Light/HDAdditionalLightData.cs:1180,1203`; `urp:Runtime/UniversalAdditionalLightData.cs:186-200`; `godot:servers/rendering/renderer_rd/renderer_scene_render_rd.cpp:1177-1262`, `rendering_server.cpp:3691,3697`.

### 2.5 Penumbra formulas

| Case | Formula |
|---|---|
| Original PCSS (area light) | `w = (d_receiver − d_blocker)·w_light / d_blocker`; the search region depends on light size and receiver distance; the paper used 36 blocker samples (`pcss` p. 1) |
| Directional, HDRP/URP | `r_uv = min(0.9·abs(z_b−z_r), maxDist)·tan(θ/2)·abs(m00/m22)`, at least 1.5 texels; each tap's receiver depth is pushed along the light's cone, capped at 25% of the blocker distance (`LightLoop.cs:988-1000`, `PCSS.hlsl:440-520`) |
| Punctual, HDRP | `abs(z_r−z_b)/z_b` × fitted softness (`PCSS.hlsl:119-122`) |
| Directional, Godot | `(blocker − z)/(1 − blocker)` × search radius (`scene_forward_lights_inc.glsl:435`); omni/spot the same with `light_size` (574) |
| Directional, Bevy | `max((z_b − z)·size/z, 0.5)`: the perspective formula applied to an orthographic map (`shadow_sampling.wesl:298`). Do not copy |

**Clamps.** HDRP: max penumbra 0.56 m ("max blocker distance at 64m for a light angular diameter of 0.5"), max sampling distance 0.5 m, min filter 1.5 texels, blocker-search cone at least 12° (`HDAdditionalLightData.cs:1225,1244,1262,1279,1297`). Unreal: `MaxSoftKernelSize` 40 px, `CSMSplitPenumbraScale` 0.5. Godot, without blending, scales the blur by `split_0/split_i` so its width in metres stays alike (`scene_forward_clustered.glsl:2549-2565`). Flax: min 0.3 texel.

### 2.6 Default sun size

| Unreal | Flax | HDRP, URP | Bevy | Godot |
|---|---|---|---|---|
| 0.5357° | 0.5332° (its comment says 0.5357) | 0.5° | disk 0.00930842 rad = 0.533°, **soft shadows off** | **0 (off)** |

`ue-dir` "Source Angle"; `DirectionalLight.h:16-19`; `HDAdditionalLightData.cs:665`, `UniversalAdditionalLightData.cs:184`; `directional_light.rs:158,287`; `godot:doc/classes/Light3D.xml:57-58`.

---

## 3. Virtual shadow maps

### 3.1 Implementations compared

| | Unreal 5 VSM | Sundial (public, WebGPU) | Bevy fork (wgpu native) | Blender EEVEE | Sakmary thesis (Vulkan) |
|---|---|---|---|---|---|
| Page | 128² | 128² | 128² | 256² | (not noted) |
| Virtual size | 16k² per level | 2048² window per level (16×16 pages) | 16k² per level | 8192² per tilemap (32×32) | 4096² directional, 2048² local |
| Clipmap | levels 6-22: 64 cm to ~40 km | 7 levels: 16 m to 1024 m wide | 13 levels, first half-size 1 m | up to 8 LODs | yes |
| Pool | 4096 pages | 1024 pages = one 4096² depth32float, **64 MiB**; second one for statics | 2048 pages | up to 8192 pages | 16384² texels in the quality tests |
| Raster | Nanite, 64-bit atomics | **hardware depth, no atomics** | fragment `textureAtomicMax` r32uint | fragment `imageAtomicMin` r32ui | fragment |
| Filter | SMRT, stochastic | 3×3 bilinear PCF, **deterministic** | SMRT / Vogel, stochastic + mask filter | rays, stochastic | 1-8 taps |

Sources: `ue-vsm` (overview, "Clipmaps"), `ue-cvar`; `sundial:README.md`, `src/core/PagedShadowCore.ts:341-347,593-603`; `bevyfork:bevy_light/src/virtual_shadow.rs`, `bevy_pbr/src/virtual_shadows/*.wesl`; `blender:eevee_defines.hh:72-119`; `thesis` ch. 3-5.
**Upstream Bevy has no VSM** (repository tree searched). JMS55's public work is virtual *geometry*; I found no VSM by that author.

### 3.2 Unreal's settings (`ue-cvar`)

| Setting | Value |
|---|---|
| `ResolutionLodBiasDirectional` (also `...Moving`) | −1.5 (−1 doubles the resolution) |
| `MaxPhysicalPages` | 4096 |
| `Clipmap.FirstLevel` / `LastLevel`; coarse pages marked for levels | 6 / 22; 15-18 |
| `PageDilationBorderSizeDirectional` | 0.05 of a page |
| `NormalBias` | 0.5, scaled by distance to the camera |
| `Clipmap.ZRangeScale` | 1000 × level radius (below 10 causes invalidations) |
| `Cache.StaticSeparate` | 1; doubles pool memory. Static after 100 frames without change |
| `Cache.MaxPageAgeSinceLastRequest` | 3 frames |
| `DynamicRes.MaxPagePoolLoadFactor` / `MaxResolutionLodBias` | 0.85 / 2: above 85% full, resolution drops by up to 2 levels |
| `SMRT.RayCountDirectional` / `SamplesPerRayDirectional` | 8 / 4; ray count 0 disables ray filtering |
| `SMRT.RayLengthScaleDirectional` / `TexelDitherScaleDirectional` | 1.5 / 2 |

Local lights: spot = one 16k map with mips, point = six (`ue-vsm`). Requires Shader Model 6.6 atomics or `VK_KHR_shader_atomic_int64` (`ue-vsm`, requirements).

### 3.3 Marking, page table, allocation

- **Marking.** Compute over the depth buffer. Level from the pixel footprint: Sundial `ceil(log2(footprint/texel_0) + bias)`, then coarser until a page is valid (`sundial:src/core/wgsl.ts:194`). Stephano: `ceil(log2(max(|ndc|,1)))`, larger of x and y. The fork also requests neighbours when a receiver is within the filter margin of a page edge, and skips duplicate requests inside a workgroup tile (`management.wesl:194-281`).
- **Page table, 32 bits per entry.** Fork: 16-bit physical page + flags (mapped, dirty, render, requested, static-render, dynamic…) (`types.wesl:9-47`). Sakmary: 16-bit physical coordinates + allocated, request, failed, dirty, visible. Sundial: `vec2u`, the second word tags the owning world page.
- **Toroidal addressing.** Slot = world page mod table width, so a moving camera only exposes a strip.
- **Allocation.** Free pages first, then the least recently requested.

### 3.4 Caching and invalidation

- Unreal: "Any light movement or rotation will invalidate all cached pages for that light"; casters that move, appear or vanish invalidate the pages under their bounds (`ue-vsm`). World-position-offset, pixel-depth-offset and skeletal materials do so constantly. Per primitive: Auto / Always / Rigid / Static.
- Sundial keeps the light basis **per level** and re-renders a level only once the sun has drifted `0.05°·2^level`, one level per frame at most (`PagedShadowCore.ts:345,1679-1684`). This suits a slow day cycle, but the result depends on previous frames' state (a cache, not a history blend).
- Static and dynamic casters: two pools. Moving casters redraw only over a copy of static depth. Depth textures cannot be copied by sub-rectangle, so Sundial draws a quad per page that writes `frag_depth` (`README.md:298-310`). RTX 5060, 40 movers in a forest: 0.05 ms against 0.37 ms without the cache.

### 3.5 Culling per page

- HPB (thesis): a 2×2 OR pyramid of the dirty bits. Project the bounds, pick the mip where they cover at most 2×2 texels, reject if no bit is set. Applied to meshes, meshlets and triangles.
- Fork: the same with three bits per cell (render, static-render, requested) (`types.wesl:64-68`, `management.wesl:485-534`).
- Unreal adds two-pass HZB occlusion on the shadow pages (`UseHZB` 2).
- Sundial has no pyramid: every cluster instance × every rendered page, in compute.

### 3.6 Rasterising into pages in WebGPU

| Option | Works in browsers? | Notes |
|---|---|---|
| **A. One pass on a depth32float pool; one instance per (cluster, page) pair; vertex shader moves the triangle into the page's rectangle; 4 `clip_distances` cut it** | **Yes** | Sundial, `src/core/raster.ts:36-250`. Opaque casters need **no fragment shader**. One indirect draw per class. Fallback without `clip-distances`: fragment discard. Its vertex stage binds 8 storage buffers, exactly the default limit |
| B. `setViewport` per page | Yes | Viewports are set by the CPU, so one draw per page: not GPU-driven **[derived]** |
| C. Fragment shader, `atomicMax` on `array<atomic<u32>>` | Yes, core WGSL | Reversed-Z `bitcast<u32>(z)` orders correctly for z ≥ 0. No early-Z, no hardware PCF. Needs a dummy attachment. A pool over 2048 pages exceeds the 128 MiB binding default **[derived]** |
| D. `textureAtomicMax` on r32uint | **No** | wgpu native only (`TEXTURE_ATOMIC`). The fork also needs a 16384² R8Uint dummy target: 256 MiB if transient attachments are not lazy (`mod.rs:1077-1080`), and over the default texture limit |
| E. 64-bit atomics | Only with the new optional feature | A depth-only map does not need it |

Texture atomics are not in WGSL (no `textureAtomic*` in `wgsl`). The request is gpuweb issue [#4329](https://github.com/gpuweb/gpuweb/issues/4329): open, "Milestone 3", last updated 2025-02-19.

**Correction to the premise:** WebGPU now has a 64-bit atomic min/max, the optional feature `atomic-vec2u-min-max` (`atomic<vec2<u32>>`, storage buffers only; `wgsl:3163-3178`, `spec:17640`). Chrome announced it on 2026-12-15 ([157-160 notes](https://developer.chrome.com/blog/new-in-webgpu-157-160)). I did not find it in wgpu's `features.rs`.

### 3.7 Filtering across pages

- Hardware PCF breaks at page edges because neighbours in the pool are unrelated. Options (`stephano`): a 1-texel border, manual filtering everywhere, or hardware inside and manual at edges.
- Sundial: 16 `textureLoad`s for 3×3 bilinear PCF with separable weights (1−f, 1, 1, f), looking up the page per texel when the footprint crosses an edge. A min/max depth atlas lets 60-79% of fragments skip PCF with identical output (`README.md` "Every frame").
- SMRT (Unreal, fork) is stochastic. The fork's comment: "Noise per pixel and frame; the mask filter and the temporal anti-aliasing resolve it" (`sample.wesl`). Not usable here.

### 3.8 Reported costs

| Who | Setup | Result |
|---|---|---|
| Sundial | 1600×900, 4× MSAA, 1,400 alpha-tested trees; shadow cost over no shadows | RTX 5060: **0.98-1.54 ms** vs 3×2048² cascades 2.12-2.61. Intel Xe-LPG: **1.30-3.38** vs 3.98-6.68. Marking 0.03 / 0.3-0.4 ms; static raster ~0.05 ms |
| Sakmary | RTX 4070 Ti SUPER, Bistro 4.14M triangles, 1 sun + 59 local lights; screen size not noted | total 2.61 ms (sun 4096²), 1.81 ms (all halved); marking 0.49, sun raster 0.18, sampling 0.30 (1 tap) to 0.93 ms (8 taps); caching 5-10× |
| Olsson | GTX Titan, 1080p, whole frame | 23 ms (256 lights), 34 ms (356), 16 ms (65) |
| Bevy fork PRs #33-#62 | whole VSM, RX 6600 XT | 5.5 ms soft, 8.3 ms ray traced |
| Unreal, Fortnite blog | – | not read (site refuses automated fetches) |

Sundial's measured warnings (Intel): a storage write in a material shader, **even one never executed**, cost +13 ms because it disables early-Z; a dynamically indexed 4×4 array in PCF cost ~45 ms (`README.md:329-340`).

---

## 4. WebGPU limits

Defaults from `spec:1660-1900`; compatibility mode in brackets where lower.

| Limit | Default | Limit | Default |
|---|---|---|---|
| maxTextureDimension2D | 8192 [4096] | maxUniformBuffersPerShaderStage | 12 |
| maxTextureArrayLayers | 256 | maxUniformBufferBindingSize | 64 KiB [16] |
| maxBindGroups | 4 | maxStorageBufferBindingSize | 128 MiB |
| maxSampledTexturesPerShaderStage | 16 | maxBufferSize | 256 MiB |
| maxSamplersPerShaderStage | 16 | maxInterStageShaderVariables | 16 [15] |
| maxStorageBuffersPerShaderStage | 8 [vertex 0, fragment 4] | maxColorAttachments | 8 [4] |
| maxStorageTexturesPerShaderStage | 4 [vertex 0] | maxDynamicUniform / StorageBuffers | 8 / 4 |

| Capability | Status |
|---|---|
| Multi-view / layered rendering | **Not in WebGPU.** `view-instancing` is a Draft of 2026-04-29 (`gpuweb/proposals/view-instancing.md`). Shaders cannot pick a layer. wgpu `MULTIVIEW` is native only (`wgpu:716-726`). So one pass per cascade layer, or an atlas |
| `indirect-first-instance` | Optional. Without it a non-zero `firstInstance` makes the indirect draw a **no-op** (`spec:13522-13524`) |
| `clip-distances` | Optional, at most 8 values (`wgsl:10682-10698`); takes inter-stage slots (`spec:8902-8905`). wgpu: Vulkan "mainly on Desktop GPUs", Metal, GL, WebGPU (`wgpu:1530-1541`). **Its DX12 backend does not offer it** (no mention in `wgpu-hal/src/dx12/adapter.rs` at the same commit; Vulkan sets it at `vulkan/adapter.rs:989`), so wgpu-native on DX12 needs the discard fallback |
| `depth-clip-control` (`unclippedDepth`) | Optional (`spec:9024-9047`). wgpu: desktops and some mobile (`wgpu:1256-1270`) |
| Atomics | `u32`/`i32` in workgroup and storage buffers only (`wgsl:3153-3178`) |
| Attachment-less pass | Not allowed (`spec:8860,12549`) |

---

## 5. Recommendation **[derived]**

### (a) Cascades

- **4 × 2048² depth32float array** (64 MiB), max 150 m, `bound_i = 10·(max/10)^(i/3)`: 10 / 24.7 / 60.8 / 150 m.
- **Fit: minimal sphere of the slice.** With `k² = tan²(fov_y/2)·(1+aspect²)`: `c = min(f, (n+f)(1+k²)/2)`, `r = sqrt((f−c)² + k²f²)`. Round `r` up to 1/16 m, then multiply by `2048/(2048−2m)`, m = 5 texels of margin for the filter. Before the margin, a 60° 16:9 view gives texels of about 11.5 / 28 / 70 / 172 mm.
- **Stabilise:** rotation-only light matrix; `centre_xy = floor(centre_xy/texel)·texel` in light space.
- **Casters in front of the slice:** clamp z in the vertex shader (Sundial does), or use `unclippedDepth` where present. The clamp needs no optional feature, but it bends large triangles that cross the near plane, so prefer `unclippedDepth` when the device has it.
- **Select the smallest cascade that contains the point** with the filter margin inside. It uses the sphere's spare area and matches HDRP/URP.
- **Blend by interpolation, never dither.** With `e = max(|ndc.x|,|ndc.y|)`, blend over the last 10% to the next cascade that contains the point. Fade to lit with `smoothstep(0.8·max, max, distance)`.
- **Bias, all in texels of the sampled cascade:** `P' = P + N·texel_i·(R+1)·sin(angle(N,L)) + L·0.5·texel_i` (L points to the light), where R is the filter radius in texels. For R = 2.5 that is at most 3.5 texels (Bevy uses 2.55, HDRP 1.06 plus slope bias 2.5). Recompute it for the second cascade when blending. Tune on low sun angles.

### (b) Soft shadows without noise

1. **Default: Castaño/tent 5×5, 9 taps.** High: 7×7, 16 taps. No noise, no banding.
2. **Contact hardening: a tent of variable radius.** `R = 1.22·tan(θ/2)·Δd/texel_i`, with θ = 0.53° and Δd the blocker distance in metres along the light, clamped to [1.5, 3.5] texels, 4×4 fetches. (1.22 = 1/0.8165 matches the variance of the sun's disk.)
3. With a 0.53° sun, R reaches 3.5 texels at Δd ≈ 7.1 / 17 / 43 / 106 m in cascades 0-3. Only tall casters in the first two cascades exceed it. For those, sample the next coarser cascade (texels 2.5× larger) and blend by R, or clamp.
4. **Blocker search: a fixed pattern of 16 taps** over `tan(θ/2)·maxDist`, never rotated. The mean blocker depth can still jump as taps cross an edge. No source I read tests a fixed search; prototype it, and try a min/max or averaged depth mip chain if it bands.
5. Wide artistic suns (over ~1°): a fixed Vogel disk needs 32-64 taps (§2.3).
6. **Spot/point:** `R = 1.22·radius·(d_r − d_b)/d_b`, projected to texels at the receiver, same tent and clamps. Cube faces need the filter margin rendered into each face.

### (c) Virtual shadow maps

- **Build option A of §3.6.** It is GPU-driven, runs in browsers today and keeps early-Z and hardware depth (option C runs too, but loses both). It fits existing cluster culling: extend that to output (cluster, page) pairs.
- **Layout:** pages 128²; 7 levels, 16×16-page windows, level 0 = 16 m wide (7.8 mm texels), toroidal; pool 4096² depth32float = 1024 pages = 64 MiB, plus 64 MiB for the static copy. 8192² (4096 pages, 256 MiB) is the ceiling at default limits.
- **Pool sizing:** 1080p at one texel per pixel needs at least 127 pages; slopes, overlap and levels multiply that. When over 85% full, raise the level bias, as Unreal does, and report it.
- **Table:** one `u32` per page (16-bit page + flags) plus a `u32` owner tag: 7·256·8 B = 14 KiB.
- **Frame:** mark (compute, this frame's depth) → invalidate → allocate → page-mask pyramid → cull clusters to pairs → clear quads (`depthCompare: always`, reversed-Z clears to 0) → opaque → alpha-tested → sample.
  - Marking from *this* frame's depth needs a depth prepass in Forward+; the visibility buffer already has it. Sundial reads last frame's depth, which our no-history rule excludes.
- **Sampling:** the 9-tap tent when the footprint is inside a page; per-texel page lookup at the edges; dilate marking by the filter radius. Never write storage from a material shader. The variable tent of (b) works the same way.
- **Invalidate** by caster bounds. For a moving sun, re-render per level on a drift threshold; a freely rotating sun re-renders everything, and cascades are then the better choice.
- **Fallbacks:** no `clip-distances` → fragment discard. This is not a corner case: wgpu's DX12 backend lacks the feature (§4), so measure that path too. In compatibility mode (0 vertex storage buffers) → cascades.
- **Order:** do (a) and (b) first. (c) reuses their bias, filter and blend, and is worth it mainly for large, mostly static scenes.

## 6. Not verified

- Unreal's cascade split code and light defaults, and Fortnite's VSM numbers.
- Castaño's original article (archive not reachable); its weights are quoted from Bevy and Flax code.
- Unity's native cascade fit and snapping.
- wgpu-native: feature names were read from trunk, not checked against a specific release.
- Sundial's and the fork's timings are the authors' own; I ran neither.
