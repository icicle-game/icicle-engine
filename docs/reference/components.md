# Components

The Components of the engine, with the switch in `project.icicle` that brings them. Written by a test from the engine itself, do not edit.

A field that a Scene leaves out has its default; where the table shows none, that is 0, the first of the names, or nothing. A derived Component is written by the engine: a Game reads it, and a Scene does not store it.

## In every Game

### icicle.AnimationTarget

Lets Animation Clips move this Entity: a Clip finds it by Id under its AnimationPlayer.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `player` | Entity |  | The Entity with the AnimationPlayer that moves this one. When empty, the engine writes the nearest one here, from the Entity itself upwards. |
| `id` | whole number, at least 0 |  | Hash of the name path by which Clips name this Entity. The importer writes it. |

### icicle.BakedLightmap

Where the baked light of an Entity is. The lightmap bake writes it.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `lighting` | `icicle.bakedLighting` Asset |  | The file that holds the light. |
| `atlas` | whole number, at least 0 |  | The name of the atlas in that file. When the file has none of this name, it is from another bake and the Entity shows no baked light. |
| `st` | 4 × number | `[1, 1, 0, 0]` | The part of the atlas that belongs to the Entity: x and y scale its second texture coordinates, z and w move them. |
| `intensity` | number, 0 to 16 | `1` | Multiplies the baked light of this Entity, on top of that of all baked light. A bake sets it back to 1. |
| `flags` | sum of flags: 1 `includesDirect` |  | IncludesDirect when the atlas also holds direct light, so that lights leave this Entity out. |

### icicle.BakedReflection

Where the surroundings baked for a Reflection Probe are. Baking the Reflection Probes writes it. Brings `icicle.ReflectionProbe`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `lighting` | `icicle.bakedLighting` Asset |  | The file that holds them. |
| `map` | whole number, at least 0 |  | The name of the Environment Map in that file. When the file has none of this name, it is from another bake and the probe does nothing. |

### icicle.Camera

Draws the World as its Entity sees it, looking along -Z with +Y up. Brings `icicle.Projection`, `icicle.Transform`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `order` | whole number |  | Cameras with the same target draw from the lowest to the highest, each over those before it. |
| `target` | `window`, `image` |  | Where the picture goes. |
| `image` | whole number, at least 0 |  | Number of the Image Target to draw, with the Target Image. A Material shows it as icicle.image: and the number. |
| `width` | whole number, at least 0 |  | Width of the Image Target in pixels; 0 takes that of the window. Cameras that share an Image Target must give the same. |
| `height` | whole number, at least 0 |  | Height of the Image Target in pixels; 0 takes that of the window. Cameras that share an Image Target must give the same. |
| `viewport` | 4 × number | `[0, 0, 1, 1]` | The part of the target to draw into: x, y, width and height from its top left, as shares from 0 to 1. |
| `clear` | `color`, `none` |  | What is behind everything the Camera draws. |
| `clearColor` | 4 × number, a color | `[0, 0, 0, 1]` | The color behind everything, with the Clear Color. Where its alpha is below 1, earlier Cameras show through. |
| `path` | text | `"icicle.forwardPlus"` | The Render Path that draws the picture: icicle.forwardPlus or icicle.deferred for 3D, icicle.2d for Sprites. An unknown one is an error. |
| `player` | whole number, at least 0 |  | In a game for several, the number of the player who sees its picture, from 1; 0 is for all. It is drawn on no other machine. |

### icicle.CameraShown

What a Camera shows for now in place of what its own Components say. A Cutscene and a FollowCamera write it, and none of it is kept in a Scene. Who draws or hears goes by it; who plays goes by where the Camera is. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `place` | 3 × number, in m |  | Where the Camera looks from in place of where it is, when it has a Turn. |
| `turn` | 4 × number |  | Which way it looks from its Place; all 0 leaves it where it is. |
| `fovY` | number, in rad |  | Angle that a perspective Camera sees from bottom to top in place of its own; 0 leaves its own. |
| `cut` | whole number, at least 0 |  | Another number than in the frame before says that the Camera jumped: nothing smears over the way, and the exposure fits at once. |
| `cover` | 4 × number, a color |  | A color over the picture, with how much of it as alpha: 1 shows nothing but the color. What later Cameras draw, such as the UI, is over it. |
| `bars` | number |  | Width to height of the picture between two black bars; 0 for none. |
| `barsIn` | number |  | How much of the Bars has come in, from 0 to 1. |

### icicle.ChildOf

Makes an Entity a child of Parent: it moves with it, and despawns with it. Spawn or insert it to attach, remove it to detach.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `parent` | Entity |  | The Entity it belongs to. |

### icicle.Decal

The box is 1 m wide and scales with the Transform. It throws the Material along its -Z, with +Y up. Brings `icicle.Transform`, `icicle.InheritedVisibility`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `material` | `icicle.material` Asset |  | The Material laid over surfaces. It must be of the Shading Model icicle.pbr, or nothing shows. |
| `opacity` | number, 0 to 1 | `1` | How much the Decal covers what is under it; 0 hides it. |
| `maxAngle` | number, 0 to 3.141592653589793, in rad | `1.5707964` | The largest angle between a surface and the Decal's +Z at which the Decal shows; it fades out over the last 10 degrees. At π it also covers sides and backs. |
| `sortOrder` | whole number |  | Where Decals overlap, the higher one lies on top. |

### icicle.Deformed

Gives the mesh of this Entity vertices of its own on the GPU, which are posed each frame. Skinned meshes and meshes with morph weights have them without it.

### icicle.DirectionalLight

Light from far away that shines along the Entity's -Z everywhere. The one of the lowest Entity is the sun, and only the sun draws shadows. Brings `icicle.Transform`, `icicle.InheritedVisibility`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `color` | 3 × number, a color | `[1, 1, 1]` | Color of the light, multiplied by Intensity. |
| `intensity` | number, 0 to 1000 | `3` | Brightness of the light: a white surface that faces it shows about a third of this, before exposure. |
| `castShadows` | whole number, 0 to 1 | `1` | Whether things cast shadows in this light. For lights other than the sun it only counts in a lightmap bake. |
| `shadowDistance` | number, 1 to 1000, in m | `100` | How far from the Camera shadows show; they fade out over the last tenth. |
| `shadowCascades` | whole number, 1 to 4 | `4` | How many shadow maps share ShadowDistance, each for a deeper part of it than the one before. More make near shadows finer; VirtualShadows takes their place. |
| `virtualShadows` | whole number, 0 to 1 |  | Draws shadows about as fine as the pixels of the picture at any distance. Only Cameras on the Render Path icicle.deferred do so; others keep cascades. |
| `sourceAngle` | number, 0 to 0.5, in rad | `0.0093` | How wide the light looks in the sky. The wider, the softer a shadow gets away from what casts it; 0 makes hard edges. |

### icicle.FogVolume

Adds fog inside its Volume or clears it there. It only shows with volumetric fog in the post-processing, and at most 64 do at once. Brings `icicle.Volume`, `icicle.InheritedVisibility`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `density` | number, -10 to 10 | `0.1` | Thickness per meter that the Volume adds; below 0 it takes fog away. Volumes that overlap add up. |
| `color` | 3 × number, a color | `[1, 1, 1]` | Color of the fog in white light. Without light from the sky or lights this fog is black. |

### icicle.Generated

Omit this runtime-generated subtree from scene files. It remains part of the World Hash. Derived.

### icicle.GlobalTransform

Where an Entity is in the world. The engine works it out from the Transform and the parents of the Entity. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `matrix` | 12 × number |  | Three rows, one for each axis of the world: the turned and scaled axes of the Entity, then its position. |

### icicle.InheritedVisibility

Whether an Entity shows once all its parents are counted in. The engine writes it; a Game only reads it. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `state` | `visible`, `hidden` |  | Hidden when the Entity or any of its parents is. |

### icicle.Joint

One bone of a Model: its Transform moves the vertices of a SkinnedMesh that are bound to it. Brings `icicle.Transform`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `skeleton` | Entity |  | The Entity with the Skeleton that it belongs to. |
| `index` | whole number, at least 0 |  | Number by which the vertices of the Mesh name this Joint. The importer writes it. |

### icicle.KillVolume

Sends VolumeHazard in every Step for each VolumeTarget inside. The Game decides what that does to it. Brings `icicle.Volume`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `filterMask` | whole number, at least 0 | `4294967295` | Notices only an Entity whose Mask shares a bit with this. |
| `damagePerSecond` | number, at least 0 |  | Damage that an Entity takes per second inside; 0 reports it as lethal instead. |

### icicle.LightmapImportanceVolume

Gives meshes that touch its Volume other lightmap detail, and limits Light Probes to the box around all such Volumes. Brings `icicle.Volume`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `texelScale` | number, 0.1 to 16 | `1` | Multiplies the texels per meter of meshes that touch the Volume. Where several overlap, the largest counts. |
| `probeSpacing` | number, 0 to 64, in m |  | Distance between the Light Probes in the Volume; 0 leaves it to the lightmap settings. Where several Volumes that name one overlap, the smallest counts. |

### icicle.LightmapStatic

Takes a mesh that does not move into the lightmap bake. Brings `icicle.MeshRenderer`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `scale` | number, 0.1 to 16 | `1` | Multiplies the texels per meter that this mesh gets in a bake. |
| `castShadow` | whole number, 0 to 1 | `1` | Whether the mesh blocks and bounces light in a bake. Glowing surfaces give off light either way. |
| `receiveLightmap` | whole number, 0 to 1 | `1` | Whether the mesh gets a lightmap. Off, it still affects others and is lit by Light Probes. |

### icicle.MaterialOverrides

Swaps Materials on the mesh of this Entity only, up to 8 pairs.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `from` | 8 × `icicle.material` Asset |  | The Materials to replace, as the mesh shows them without this Component. |
| `to` | 8 × `icicle.material` Asset |  | The Material to show instead of the one at the same place in From. An empty one, or one that is not loaded, changes nothing. |

### icicle.MeshRenderer

Draws a mesh where its Entity is. Brings `icicle.Transform`, `icicle.InheritedVisibility`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `mesh` | `icicle.mesh` Asset |  | The mesh to draw; empty draws nothing. |
| `material` | `icicle.material` Asset |  | Material of the whole mesh; empty takes those that the sections of the mesh name. The mesh does not show while a section has none that is loaded. |
| `receivesDecals` | whole number, 0 to 1 | `1` | Whether Decals show on the mesh. |
| `number` | whole number, 0 to 65535 |  | A number of your own, by which a Shading Model of the game tells objects with the same Material apart, such as several screens. |

### icicle.MorphWeights

How far the Mesh of this Entity is changed towards its morph targets, such as the expressions of a face.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `weights` | 128 × number |  | Share of each morph target, in the order of the Mesh: 0 leaves it out, 1 applies it in full. |

### icicle.PointLight

Light that shines from the Entity in all directions. Brings `icicle.Transform`, `icicle.InheritedVisibility`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `color` | 3 × number, a color | `[1, 1, 1]` | Color of the light, multiplied by Intensity. |
| `intensity` | number, 0 to 10000 | `10` | Brightness one meter away; it falls with the square of the distance. 0 turns the light off. |
| `range` | number, 0.01 to 1000, in m | `10` | Distance at which the light has faded to nothing. |
| `castShadows` | whole number, 0 to 1 |  | Whether things cast shadows in this light. A Scene has room for 64 shadow maps, of which a Point Light takes 6; a light that finds too few left casts none. |
| `shadowBias` | number, 0 to 0.1, in m | `0.002` | How far a point is moved off its surface before it is tested for shadow, so that the surface does not shadow itself. It is never less than one and a half texels of the shadow map. |
| `sourceRadius` | number, 0 to 10, in m |  | Radius of the lamp, for shadows only. The larger, the softer a shadow gets away from what casts it; 0 makes hard edges. |

### icicle.PostProcess

Fog, screen effects, exposure and colors of the picture, for Cameras on a 3D Render Path. The lowest Entity with one counts everywhere; one with a Volume blends over it while the Camera is in reach of that Volume. Brings `icicle.InheritedVisibility`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `tonemap` | `pbrNeutral`, `aces`, `agx`, `reinhard`, `none` |  | How light of any brightness is brought into the range a display shows. |
| `exposure` | number, -10 to 10 |  | Brightness of the picture in stops: each 1 more doubles it. It also applies on top of AutoExposure. |
| `bloomEnabled` | whole number, 0 to 1 |  | Lets bright parts of the picture glow into what is around them. |
| `bloomThreshold` | number, 0 to 10 | `1` | Brightness after exposure from which a pixel glows. |
| `bloomIntensity` | number, 0 to 4 | `0.35` | How strong the glow is; 0 turns it off. |
| `bloomKnee` | number, 0 to 1 | `0.5` | How gradually the glow sets in around BloomThreshold, as a share of it; 0 is a sharp limit. |
| `fogMode` | `none`, `linear`, `exp2`, `height` |  | How the fog that fills the whole Scene thickens. |
| `fogColor` | 3 × number, a color | `[0.62, 0.74, 0.88]` | Color of the fog. It stays the same in the dark; FogScattering adds the light of the lights to it. |
| `fogStart` | number, 0 to 5000, in m | `20` | Distance at which Linear fog begins. |
| `fogEnd` | number, 0.1 to 10000, in m | `120` | Distance at which Linear fog is at its thickest. |
| `fogDensity` | number, 0 to 1 | `0.015` | Thickness per meter of Exp2 fog, and of Height fog at FogHeight. |
| `fogHeight` | number, -10000 to 10000, in m |  | World height at which Height fog is as thick as FogDensity says; it is thicker below. |
| `fogHeightFalloff` | number, 0 to 10 | `0.2` | How fast Height fog thins out upward: at 0.2 it halves every 3.5 meters, at 0 it is the same at all heights. |
| `fogMaxOpacity` | number, 0 to 1 | `1` | The largest share of what is behind it that fog hides; at 1 it can hide everything. |
| `fogScattering` | number, 0 to 10 | `1` | How strongly Height fog lights up in the light of the sun, and of all lights where VolumetricFog reaches. Fog Volumes ignore it. |
| `fogAnisotropy` | number, -0.9 to 0.9 | `0.2` | Where fog lights up most: above 0 when looking toward a light, below 0 when looking away from it, at 0 equally. |
| `volumetricFog` | whole number, 0 to 1 |  | Computes the fog near the Camera so that lights and shadows show in it as shafts. It needs Height fog or a Fog Volume. |
| `volumetricFogDistance` | number, 1 to 1000, in m | `64` | How far from the Camera VolumetricFog reaches. Beyond it Fog Volumes do not show; Linear and Exp2 fog only begin there. |
| `gradeTemperature` | number, -100 to 100 |  | White balance: above 0 the picture gets warmer, below 0 cooler. |
| `gradeTint` | number, -100 to 100 |  | White balance: above 0 the picture turns toward magenta, below 0 toward green. |
| `gradeContrast` | number, 0 to 4 | `1` | Contrast around middle gray: 1 changes nothing, 0 makes all brightness the same. |
| `gradeSaturation` | number, 0 to 4 | `1` | Strength of colors: 1 changes nothing, 0 is black and white. |
| `gradeShadows` | 3 × number, a color | `[1, 1, 1]` | Color that the dark parts of the picture are multiplied by; white changes nothing. |
| `gradeMidtones` | 3 × number, a color | `[1, 1, 1]` | Color that the parts of medium brightness are multiplied by; white changes nothing. |
| `gradeHighlights` | 3 × number, a color | `[1, 1, 1]` | Color that the bright parts of the picture are multiplied by; white changes nothing. |
| `gradeLut` | `icicle.colorLut` Asset |  | Color LUT that replaces each color after tone mapping; empty changes nothing. |
| `gradeLutIntensity` | number, 0 to 1 | `1` | How much of the colors of GradeLut is mixed in; 0 turns it off. |
| `vignetteIntensity` | number, 0 to 1 |  | How much the picture darkens toward its corners: 0 not at all, 1 to black. |
| `vignetteSmoothness` | number, 0.01 to 1 | `0.5` | How far the darkening reaches in from the corners; at 1 it begins in the middle of the picture. |
| `autoExposure` | whole number, 0 to 1 |  | Adapts the exposure to the average brightness of the picture, in which the middle counts most. |
| `autoExposureMinEv` | number, -12 to 12 | `-4` | The darkest average the exposure adapts to, as a power of 2; darker pictures stay dark. |
| `autoExposureMaxEv` | number, -12 to 16 | `6` | The brightest average the exposure adapts to, as a power of 2; brighter pictures stay bright. |
| `autoExposureSpeedUp` | number, 0.01 to 20 | `3` | How fast the exposure adapts when the picture gets brighter: at 1 it covers 63 % of the way in a second, at 3 it covers 95 %. |
| `autoExposureSpeedDown` | number, 0.01 to 20 | `1.5` | How fast the exposure adapts when the picture gets darker: at 1 it covers 63 % of the way in a second, at 3 it covers 95 %. |
| `aoEnabled` | whole number, 0 to 1 |  | Darkens corners and places where opaque surfaces come close to each other (ambient occlusion). |
| `aoRadius` | number, 0.05 to 10, in m | `0.75` | How far surfaces darken each other, up to 64 pixels of the picture. |
| `aoIntensity` | number, 0 to 4 | `1` | How strong the darkening is; 0 shows none. |
| `aoPower` | number, 0.25 to 8 | `1.5` | Exponent of the darkening: above 1 it gets deeper, below 1 lighter. |
| `ssilEnabled` | whole number, 0 to 1 |  | Lets what is bright in the picture light the opaque surfaces near it (screen-space indirect light). |
| `ssilIntensity` | number, 0 to 8 | `1` | Multiplies that light; 0 turns it off. |
| `ssilRadius` | number, 0.05 to 50, in m | `3` | How far surfaces light each other. |
| `ssrEnabled` | whole number, 0 to 1 |  | Lets smooth opaque surfaces reflect what the picture shows (screen-space reflections). Where it shows nothing fitting, Reflection Probes and the sky stay. |
| `ssrIntensity` | number, 0 to 1 | `1` | How much of these reflections replaces those of Reflection Probes and the sky; 0 turns them off. |
| `ssrMaxRoughness` | number, 0 to 1 | `0.6` | Roughness from which surfaces no longer reflect the picture; the reflection fades out over the last quarter below it. |
| `ssrThickness` | number, 0.001 to 10, in m | `0.25` | How thick things in the picture count as. A reflected ray that passes farther behind them goes on. |
| `dofEnabled` | whole number, 0 to 1 |  | Blurs what is nearer or farther than DofFocusDistance (depth of field). It does nothing for an orthographic Camera. |
| `dofFocusDistance` | number, 0.01 to 100000, in m | `10` | Distance at which things are sharp. |
| `dofAperture` | number, 0.5 to 64 | `2.8` | The f-number of the lens: the smaller, the stronger the blur. |
| `dofBlurScale` | number, 0 to 16 | `1` | Multiplies the blur: 1 is that of a full-frame camera with the same field of view, 0 turns it off. |
| `motionBlurEnabled` | whole number, 0 to 1 |  | Blurs what moves across the picture along its way, also when only the Camera moves. While game time stands still there is no blur. |
| `motionBlurShutter` | number, 0 to 0.1, in s | `0.008333334` | How long the shutter is open, in game time: the longer, the longer the streaks. 0 turns the blur off. |

### icicle.Projection

How a Camera maps the World to its picture.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `kind` | `perspective`, `orthographic`, `custom` |  | How distance changes the size of things. |
| `fovY` | number, in rad | `0.7853982` | Angle that a Perspective Camera sees from bottom to top. |
| `near` | number, in m | `0.1` | Distance before which nothing shows. It must be above 0 for Perspective and may be below 0 for Orthographic. |
| `far` | number, in m | `1000` | Distance beyond which nothing shows. |
| `scaling` | `pixelsPerUnit`, `fixedHeight` |  | What decides how much an Orthographic Camera shows. |
| `pixelsPerUnit` | number | `100` | Pixels that a meter takes on the target, with the Scaling PixelsPerUnit. |
| `height` | number, in m | `10` | How much shows from bottom to top, with the Scaling FixedHeight. |
| `matrix` | 16 × number | `[1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]` | The matrix from view space to clip space of a Custom projection, column by column. Depth is 1 at the near plane and 0 at the far one. |

### icicle.ReflectionProbe

A box in which shiny surfaces reflect what is around its Entity instead of the sky. At most 16 count at once. Brings `icicle.Transform`, `icicle.InheritedVisibility`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `envMap` | `icicle.envMap` Asset |  | The Environment Map to reflect. Empty takes the one baked for this Entity, which its Baked Reflection names; without either the probe does nothing. |
| `halfExtents` | 3 × number, in m | `[5, 5, 5]` | Half the size of the box along the Entity's axes, before its scale. |
| `blendDistance` | number, 0 to 100, in m | `1` | How far inside the box the reflection reaches full strength; 0 makes a sharp edge. |
| `boxProjection` | whole number, 0 to 1 | `1` | Reflects as if the surroundings were on the sides of the box, as in a room. Off, they are infinitely far away. |
| `intensity` | number, 0 to 10 | `1` | Multiplies the reflection; 0 turns the probe off. |
| `priority` | whole number |  | Where probes overlap, the higher one covers the lower; of equal ones the smallest box does. |
| `captureOffset` | 3 × number, in m |  | How far from the Entity, along its axes and before its scale, the surroundings are baked from. |

### icicle.SceneId

### icicle.SceneInstance

Spawns the referenced icicle.scene asset as a derived child subtree.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `scene` | `icicle.scene` Asset |  | The Scene to spawn. A different one replaces the children, and none removes them. |

### icicle.SceneOverrides

### icicle.Skeleton

Marks the Entity that stands for a whole set of Joints: each Joint and each SkinnedMesh that belong together name it.

### icicle.SkinnedMesh

Draws the Mesh of this Entity bent by the Joints of a Skeleton, which also place it: its own Transform does not move it.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `skeleton` | Entity |  | The Entity with the Skeleton whose Joints bend the Mesh. |

### icicle.SkyEnvironment

The sky behind a 3D Scene, with the ambient light and the reflections it gives. The lowest Entity with one counts everywhere; one with a Volume blends over it while the Camera is in reach of that Volume. Brings `icicle.InheritedVisibility`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `mode` | `procedural`, `gradient`, `solid`, `hdri` |  | What the sky looks like. Each mode uses only some of the fields. |
| `zenithColor` | 3 × number, a color | `[0.16, 0.34, 0.72]` | Color of the sky straight up. Ambient light from above is the mean of it and HorizonColor. |
| `horizonColor` | 3 × number, a color | `[0.62, 0.76, 0.92]` | Color of the sky at the horizon, and of all of it in the mode Solid. |
| `groundColor` | 3 × number, a color | `[0.14, 0.12, 0.1]` | Color of the sky straight down, and of the ambient light from below. |
| `sunDiscSize` | number, 0 to 0.5, in rad | `0.02` | Radius of the sun's disc in the mode Procedural. It does not change how soft shadows are. |
| `sunDiscIntensity` | number, 0 to 200 | `20` | Brightness of the sun's disc in the mode Procedural. 0 leaves only the halo around it. |
| `ambientIntensity` | number, 0 to 10 | `1` | Multiplies the ambient light and the reflections of the sky. In the mode Hdri the visible sky too. |
| `envMap` | `icicle.envMap` Asset |  | The Environment Map that is the sky in the mode Hdri; other modes ignore it. |
| `envRotation` | number, -6.2831855 to 6.2831855, in rad |  | Turns EnvMap around the vertical axis. |
| `sunHaloIntensity` | number, 0 to 10 | `1` | Brightness of the glow around the sun in the mode Procedural. |
| `cloudCover` | number, 0 to 1 |  | How much of the sky is behind clouds, in the modes Procedural and Gradient. 0 is a clear sky. |
| `cloudColor` | 3 × number, a color | `[1, 1, 1]` | Color of the clouds where the sun shines on them. Where they are thick they are as dark as the sky behind them. |
| `cloudSize` | number, 10 to 10000, in m | `1000` | How far it is from one cloud to the next, when they are 1000 meters up. |
| `cloudDrift` | 2 × number, in m/s | `[8, 4]` | Where the clouds move, along X and Z. |

### icicle.SortKey

The place of a Sprite in the drawing order; the lowest draws first. The engine works it out from Sorting and the position each Step, and a Game only reads it. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `hi` | whole number, at least 0 |  | The upper 32 bits: Sorting Layer, order in it, and the start of the position along the Sort Axis. |
| `lo` | whole number, at least 0 |  | The lower 32 bits: the rest of the position along the Sort Axis. |

### icicle.Sorting

Which Sprites cover which: first by layer, then by order, then by the position along the layer's Sort Axis. Brings `icicle.SortKey`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `layer` | whole number, at least 0 |  | Index of the Sorting Layer in icicle.SortingLayers, at most 255; a higher one covers a lower one. An index without a layer sorts along +Z. |
| `order` | whole number |  | Order within the layer: the higher covers the lower. It is held between -32768 and 32767. |

### icicle.SpawnedScene

Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `scene` | whole number, at least 0 |  |  |
| `spawn` | whole number, at least 0 |  |  |
| `overrideHash` | whole number, at least 0 |  |  |

### icicle.SpotLight

Light that shines from the Entity in a cone along its -Z. Brings `icicle.Transform`, `icicle.InheritedVisibility`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `color` | 3 × number, a color | `[1, 1, 1]` | Color of the light, multiplied by Intensity. |
| `intensity` | number, 0 to 10000 | `20` | Brightness one meter away in the middle of the cone; it falls with the square of the distance. 0 turns the light off. |
| `range` | number, 0.01 to 1000, in m | `15` | Distance at which the light has faded to nothing. |
| `innerAngle` | number, 0 to 1.55, in rad | `0.35` | Angle from the middle of the cone up to which the light is at full brightness. It counts as OuterAngle when it is larger. |
| `outerAngle` | number, 0.01 to 1.56, in rad | `0.55` | Angle from the middle of the cone to its edge, where the light ends: half of the whole opening. |
| `castShadows` | whole number, 0 to 1 |  | Whether things cast shadows in this light. A Scene has room for 64 shadow maps, of which a Spot Light takes 1; a light that finds none left casts none. |
| `shadowBias` | number, 0 to 0.1, in m | `0.002` | How far a point is moved off its surface before it is tested for shadow, so that the surface does not shadow itself. It is never less than one and a half texels of the shadow map. |
| `sourceRadius` | number, 0 to 10, in m |  | Radius of the lamp, for shadows only. The larger, the softer a shadow gets away from what casts it; 0 makes hard edges. |

### icicle.Sprite

A rectangle that shows a texture or a part of it. Only Cameras on the Render Path icicle.2d draw it. Brings `icicle.Transform`, `icicle.Sorting`, `icicle.InheritedVisibility`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `source` | `texture`, `image` |  | Whether Texture or Image is shown. |
| `texture` | `icicle.texture` Asset |  | The texture to show; empty is plain white and needs a Size. |
| `image` | whole number, at least 0 |  | Number of the Image Target to show, with the Source Image: that of the Camera that draws it. |
| `rect` | 4 × number | `[0, 0, 1, 1]` | The part of the texture to show: x, y, width and height from its top left, as shares from 0 to 1. |
| `color` | 4 × number, a color | `[1, 1, 1, 1]` | Multiplies the colors and the opacity of the texture. |
| `size` | 2 × number, in m |  | Width and height; 0, 0 takes the size of the shown part of the texture, or of the Image Target at 100 pixels a meter. |
| `anchor` | 2 × number | `[0.5, 0.5]` | The point of the rectangle that lies on the Entity: 0, 0 is the bottom left and 1, 1 the top right. |
| `flags` | sum of flags: 1 `flipX`, 2 `flipY` |  | FlipX mirrors left and right, FlipY top and bottom. |
| `material` | `icicle.material` Asset |  | Material that draws the rectangle. Empty shows the texture unlit. |

### icicle.StreamingSource

A place around which each SubScene loads, such as the player. Without any, the Camera that shows the Scene in the window takes its place. Brings `icicle.Transform`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `enabled` | true or false | `true` | Off, nothing loads around this Entity. |
| `radiusScale` | number, at least 0.01 | `1` | Factor on the radii of every SubScene as seen from here: 2 loads from twice as far away. |
| `channelMask` | whole number, at least 0 | `4294967295` | Loads only a SubScene whose Channel shares a bit with this. |

### icicle.SubScene

Loads a Scene under this Entity while a StreamingSource is near its Volume, and takes it away again when none is. Brings `icicle.Volume`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `scene` | `icicle.scene` Asset |  | The Scene to load; empty loads none and takes away the one that is there. |
| `loadRadius` | number, at least 0, in m | `50` | Distance from the surface of the Volume to a source at which the Scene loads. |
| `unloadRadius` | number, at least 0, in m | `65` | Distance beyond which the Scene is taken away again. Less than LoadRadius counts as that. |
| `priority` | whole number |  | When several wait, higher ones load and spawn first, after those with Pin; equal ones go by distance. |
| `pin` | true or false |  | Keeps the Scene loaded at any distance, also in Edit Mode and with the Volume switched off. |
| `cascadeRelease` | true or false | `true` | Whether the Assets that nothing else uses are released once the Scene is gone. Off keeps them in memory, so that it comes back sooner. |

### icicle.SubSceneState

How far the SubScene of this Entity is loaded. World Streaming writes it, and a Game only reads it. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `state` | `unloaded`, `loading`, `spawning`, `loaded`, `unloading`, `failed` |  | Whether the Scene is away, on its way in, there, on its way out, or could not be loaded. |
| `sceneHandle` | whole number, at least 0 |  | Asset handle of the Scene while it is in use; 0 when unloaded. |
| `spawnedEntities` | whole number, at least 0 |  | Entities of the Scene that exist so far; while unloading, those still to be despawned. |
| `totalEntities` | whole number, at least 0 |  | Entities that the Scene has in all; 0 until it has been read. |
| `distance` | number, in m |  | Distance from the surface of the Volume to the nearest source, divided by its RadiusScale and negative inside. The largest number there is when no source counts. |

### icicle.TileMapInstance

Puts a TileMap into the World: the lower left corner of its first tile is at the Entity, and a tile is as big as the scale of the Entity says, 1 m by 1 m without one. Painting the map changes what is there. Brings `icicle.Transform`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `map` | `icicle.tileMap` Asset |  | The Tile Map that is here. While another one loads, the old tiles stay. |
| `drawn` | true or false | `true` | Whether its tiles are drawn: one Sprite for each, in front of those of the layers below. A tile that the Tile Set does not have is magenta. |
| `solid` | true or false | `true` | Whether 2D physics stops at the tiles that are solid in the Tile Set. |
| `areaCenter` | 2 × number |  | The middle of the part of the map that is there, in tiles from its lower left corner. A game lets it follow the player on a large map. |
| `areaSize` | 2 × number, at least 0 |  | How many tiles wide and high that part is at least: blocks of 16 by 16 tiles come and go as a whole. 0 is all there are in that direction. |

### icicle.TileMapPiece

An Entity that the engine made for some tiles of a TileMapInstance: a Sprite or a Collider. Derived.

### icicle.Transform

Where an Entity is, how it is turned and how large it is, relative to its parent. Brings `icicle.GlobalTransform`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `translation` | 3 × number, in m |  | Position relative to the parent, or in the world without one. |
| `rotation` | 4 × number | `[0, 0, 0, 1]` | Rotation relative to the parent, or in the world without one, as a unit quaternion in the order X, Y, Z, W. |
| `scale` | 3 × number | `[1, 1, 1]` | Size factor along each of its own axes, which its children take over; a negative value mirrors. |

### icicle.TriggerVolume

Sends VolumeEntered, VolumeStayed and VolumeExited as each VolumeTarget comes, stays and goes. It needs no physics. Brings `icicle.Volume`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `filterMask` | whole number, at least 0 | `4294967295` | Notices only an Entity whose Mask shares a bit with this. |
| `flags` | sum of flags: 1 `once` |  | Once notices only the first entry of all, and no other after it. |
| `cooldown` | number, at least 0, in s |  | Time after an entry in which the same Entity does not count as entering again; if it is inside when the time is over, it enters then. |
| `fired` | true or false |  | Whether a trigger that notices only the first entry has noticed it. The engine writes it, and a Scene keeps it; off again, the trigger waits for its first entry anew. |

### icicle.Visibility

Hides an Entity and everything below it in the Hierarchy. Simulation, physics and animation go on.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `mode` | `inherited`, `hidden` |  | Whether this Entity hides itself. |

### icicle.Volume

A region of space around the Entity, in which the other Components on it that need one act, such as a TriggerVolume or fog. Brings `icicle.Transform`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `shape` | `box`, `sphere`, `capsule` |  | The form of the region, with a capsule along Y. It turns and scales with the Transform. |
| `halfExtents` | 3 × number, in m | `[1, 1, 1]` | Half the size of a box along each of its axes. |
| `radius` | number, at least 0, in m | `1` | Radius of a sphere or capsule. |
| `halfHeight` | number, at least 0, in m | `1` | Half the height of the straight part of a capsule, without its round ends. |
| `priority` | whole number |  | Where Volumes overlap, higher ones are applied later and so win over lower ones. |
| `blendRadius` | number, at least 0, in m |  | How far outside the shape the effect fades out; 0 ends it at the surface. Triggers, blockers and streaming take the shape alone. |
| `weight` | number | `1` | Strength of the effect inside, from 0 to 1, on settings, sound, fog and physics. Triggers, blockers and streaming do not look at it. |
| `channel` | whole number, at least 0 | `1` | Bits that a StreamingSource picks a SubScene by, and that the Messages of a TriggerVolume carry. |
| `flags` | sum of flags: 1 `enabled`, 2 `unbound` | `1` | Enabled switches the Volume on; Unbound lets it reach everywhere instead of filling its shape, which a BlockingVolume cannot. |

### icicle.VolumeTarget

Lets a TriggerVolume and a KillVolume notice this Entity, by the position of its Transform. Brings `icicle.Transform`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `mask` | whole number, at least 0 | `4294967295` | Bits of the groups it belongs to; a Volume notices it when its FilterMask shares one of them. |

### icicle.VolumeVisits

What the TriggerVolumes know of this VolumeTarget, so that a saved game goes on as it was. The engine adds, writes and removes it.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `triggers` | 8 × Entity |  | The Entities with the triggers that it is inside of, or that do not notice it again yet; none in a place that is free. |
| `waits` | 8 × number, in s |  | For each of the triggers, the time until an entry counts again. |
| `inside` | whole number, at least 0 |  | One bit for each of the triggers, set while it is inside. |

## With `[plugins."icicle.animation"]`

### icicle.AnimationController

Drives the AnimationPlayer of its Entity by an Animation Graph. Brings `icicle.AnimationPlayer`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `graph` | `icicle.animationGraph` Asset |  | The Animation Graph to run. Without one, the Animation Player plays on as it is. |
| `enabled` | whole number, 0 to 1 | `1` | Off, the graph stands still and the Animation Player plays on with the slots it has. |
| `stateIndex` | whole number | `-1` | Index of the current state in the graph, written by the engine. -1 enters the default state in the next Step. |
| `nextStateIndex` | whole number | `-1` | Index of the state a transition is fading to, written by the engine; -1 when no transition runs. |
| `stateTime` | number, in s |  | Time spent in the current state, multiplied by the speed of the state. The engine writes it and compares it with exit times. |
| `transitionTime` | number, in s |  | Time since the running transition began, written by the engine. |
| `transitionDuration` | number, in s |  | Length of the running transition, written by the engine; 0 when none runs. |
| `param0` | number |  | Value of the first parameter of the graph. A bool or trigger is on when it is not 0; a trigger returns to 0 when a transition uses it. |
| `param1` | number |  | Value of the second parameter of the graph, as Param0. |
| `param2` | number |  | Value of the third parameter of the graph, as Param0. |
| `param3` | number |  | Value of the fourth parameter of the graph, as Param0. |
| `param4` | number |  | Value of the fifth parameter of the graph, as Param0. |
| `param5` | number |  | Value of the sixth parameter of the graph, as Param0. |
| `param6` | number |  | Value of the seventh parameter of the graph, as Param0. |
| `param7` | number |  | Value of the eighth parameter of the graph, as Param0. |
| `setParams` | whole number, at least 0 |  | Which parameters were set, one bit each, the lowest for Param0. One that is 0 and has no bit here starts at the default of the graph. |

### icicle.AnimationLayers

Plays up to three layers of Animation Clips over the AnimationPlayer of its Entity, with four slots each. The engine adds it when the Animation Graph has layers, and an enabled AnimationController then writes all of it. Brings `icicle.AnimationPlayer`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `stateIndex` | 3 × whole number | `[-1, -1, -1]` | Index of the current state of each layer in the graph, written by the engine; -1 before the first Step and for a layer the graph does not have. |
| `nextStateIndex` | 3 × whole number | `[-1, -1, -1]` | Index of the state each layer is fading to, written by the engine; -1 when no transition runs. |
| `stateTime` | 3 × number, in s |  | Time each layer has spent in its current state, multiplied by the speed of the state. The engine writes it. |
| `transitionTime` | 3 × number, in s |  | Time since the running transition of each layer began, written by the engine. |
| `transitionDuration` | 3 × number, in s |  | Length of the running transition of each layer, written by the engine; 0 when none runs. |
| `layerWeight` | 3 × number | `[1, 1, 1]` | How strongly each layer applies over what is below it, from 0 to 1. 0 turns the layer off. |
| `blendMode` | 3 × `override`, `additive` |  | How each layer combines with what is below it. |
| `clip` | 12 × `icicle.animationClip` Asset |  | The Animation Clip of each slot: four slots of the first layer, then of the second, then of the third. An empty slot plays nothing. |
| `time` | 12 × number, in s |  | Position of each slot in its clip. The engine advances it by Speed. |
| `speed` | 12 × number | `[1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1]` | Playback rate of each slot: 1 is normal, 0 holds the pose, a negative value plays backwards. |
| `weight` | 12 × number |  | Share of each slot in the blend of its own layer, relative to the other slots of that layer. At 0 the slot has no effect. |
| `mode` | 12 × `loop`, `once` |  | What each slot does when its clip ends. |

### icicle.AnimationOverride

Up to two Animation Clips over everything that the AnimationPlayer of the Entity plays, which goes on beneath. A Cutscene writes it in every Step and takes it away again. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `clip` | 2 × `icicle.animationClip` Asset |  | The Animation Clips. An empty place plays nothing. |
| `time` | 2 × number, in s |  | Position in each clip. |
| `share` | 2 × number |  | Share of each clip, relative to the other. |
| `weight` | number |  | How much of the pose is theirs, from 0 to 1. What they do not drive stays as it is beneath. |

### icicle.AnimationPlayer

Plays up to four Animation Clips at once, each at a weight.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `clip` | 4 × `icicle.animationClip` Asset |  | The Animation Clip of each slot. An empty slot plays nothing. |
| `time` | 4 × number, in s |  | Position of each slot in its clip. The engine advances it by Speed; write it to jump. |
| `speed` | 4 × number | `[1, 1, 1, 1]` | Playback rate of each slot: 1 is normal, 0 holds the pose, a negative value plays backwards. |
| `weight` | 4 × number |  | Share of each slot in the blend, relative to the other slots that drive the same property. At 0 the slot has no effect and sends no AnimationEvent. |
| `weightRate` | 4 × number |  | Change of Weight per second, for fades. A rising Weight stops at 1; a falling one that reaches 0 empties the slot. |
| `mode` | 4 × `loop`, `once` |  | What each slot does when its clip ends. |

### icicle.FabrikIk

Bends a chain of joints so that its end reaches a target.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `endJoint` | Entity |  | The last Joint of the chain, brought to the target; without one nothing happens. Out of reach, the chain stretches straight toward the target. |
| `chainLength` | whole number, 2 to 8 | `3` | How many Joints above EndJoint turn, counted up through its parents. The chain is shorter when there are fewer parents. |
| `targetEntity` | Entity |  | The Entity whose position EndJoint reaches for. Without one, TargetPos is used. |
| `targetPos` | 3 × number, in m |  | World position that EndJoint reaches for when there is no TargetEntity. |
| `iterations` | whole number, 1 to 32 | `10` | The most passes the solver makes in a Step; more bring a long chain closer to the target. It stops earlier within Tolerance. |
| `tolerance` | number, 0.0001 to 1, in m | `0.001` | Distance from the target at which the solver stops. |
| `weight` | number, 0 to 1 | `1` | How far the Joints turn from their animated pose to the solved one: 0 leaves the pose, 1 reaches the target. |
| `enabled` | true or false | `true` | Off, the Joints keep their animated pose. |

### icicle.RootMotion

Moves and turns something by the travel of the Animation Clips that the AnimationPlayer plays. Without it such clips walk on the spot, and clips that have no travel never move anything. Brings `icicle.AnimationPlayer`, `icicle.RootMotionStep`, `icicle.Transform`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `drive` | `transform`, `character` |  | What moves: the Entity itself, or the character it is the figure of. |

### icicle.RootMotionStep

How far the clips of a Player with RootMotion went when they last advanced. The engine writes it, and a Game only reads it. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `move` | 3 × number, in m |  | The way along the axes the Player had before it turned and before its scale. |
| `turn` | number, in rad |  | The turn about the Y axis of the Player, to the left when positive. |
| `share` | number |  | Part of the pose that comes from clips with travel, from 0 to 1. A character adds the rest of the velocity in its CharacterMove: none of it at 1, all at 0. |
| `height` | true or false |  | Whether one of the clips moves up and down as well. A character then goes exactly that high, and gravity rests. |

### icicle.TwoBoneIk

Bends the middle joint of three so that the end joint reaches a target: an arm or a leg.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `rootJoint` | Entity |  | The upper Joint, such as a shoulder or hip: it turns and stays in place. Nothing happens unless all three Joints are set. |
| `midJoint` | Entity |  | The Joint that bends, such as an elbow or knee; a descendant of RootJoint. |
| `endJoint` | Entity |  | The Joint brought to the target, such as a hand or foot; a descendant of MidJoint. Out of reach, the limb stretches straight toward the target. |
| `targetEntity` | Entity |  | The Entity whose position EndJoint reaches for. Without one, TargetPos is used. |
| `targetPos` | 3 × number, in m |  | World position that EndJoint reaches for when there is no TargetEntity. |
| `poleEntity` | Entity |  | The Entity toward which MidJoint bends. Without one, PolePos is used. |
| `polePos` | 3 × number, in m | `[0, 0, 1]` | World position toward which MidJoint bends when there is no PoleEntity. It is a point, not a direction. |
| `weight` | number, 0 to 1 | `1` | How far the Joints turn from their animated pose to the solved one: 0 leaves the pose, 1 reaches the target. |
| `enabled` | true or false | `true` | Off, the Joints keep their animated pose. |

## With `[plugins."icicle.audio"]`

### icicle.AudioListener

The ears of the game: Spatial sources are heard from its position, facing its -Z axis. One listener is used at a time; without any, the ears are at the Camera of the window. Brings `icicle.Transform`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `gain` | number, at least 0 | `1` | Loudness factor of everything heard, Spatial or not, while this listener is the one in use. |
| `active` | `inactive`, `active` | `"active"` | An Inactive listener is never used. |
| `priority` | whole number |  | The Active listener with the highest Priority is used; on a tie, the one with the lowest Entity id. |
| `player` | whole number, at least 0 |  | In a game for several, the number of the player who hears with it, from 1; 0 is for all. |

### icicle.AudioSource

Plays one audio clip, either the same everywhere or from the position of its Entity.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `clip` | `icicle.audio` Asset |  | The audio clip to play. Without one nothing plays. |
| `bus` | `master`, `music`, `sfx`, `voice`, `ui` | `"sfx"` | The bus whose gain in AudioMixer and AudioVolume applies to this source. |
| `state` | `stopped`, `playing`, `paused` |  | Set Playing to start the sound, and Paused or Stopped to silence it. The engine sets Stopped at the end of a clip that does not loop. |
| `time` | number, at least 0, in s |  | Position in the clip. The engine advances it while the source plays and sets it to 0 when it stops; write it while the source plays to move the sound there. |
| `gain` | number, at least 0 | `1` | Loudness factor, multiplied by the gain of the bus: 0 is silent, 1 leaves the clip as it is. |
| `pitch` | number, 0.01 to 16 | `1` | Playback rate: 2 plays twice as fast and an octave higher, 0.5 half as fast and an octave lower. |
| `flags` | sum of flags: 1 `loop`, 2 `spatial`, 4 `autoplay`, 8 `muted` |  | Loop starts over at the end, Spatial is heard from the position of the Entity, Autoplay starts by itself, and Muted goes on in silence. |
| `refDistance` | number, at least 0.001, in m | `1` | Up to this distance from the listener a Spatial source is at full gain; beyond it, the source fades by Rolloff. |
| `maxDistance` | number, at least 0.001, in m | `50` | From this distance on a Spatial source is silent. |
| `rolloff` | number, at least 0 | `1` | How fast a Spatial source fades beyond RefDistance: at 1 it is about half as loud at twice the distance, and 0 keeps full gain up to MaxDistance. |
| `doppler` | number, at least 0 |  | How far movement bends the pitch of a Spatial source, higher as it comes closer and lower as it goes away: 1 as in air, 0 not at all. |

### icicle.AudioVolume

Gives the Volume of its Entity a sound of its own while the ears are in it: an echo, walls that keep other sounds out, and other gains of the buses. Where Volumes overlap, the one with the higher Priority goes over the others. Brings `icicle.Volume`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `master` | number, 0 to 4 | `1` | Factor on the Master gain of AudioMixer, and so on every bus: 0 silences, 1 changes nothing. |
| `music` | number, 0 to 4 | `1` | Factor on the Music gain: 0 silences, 1 changes nothing. |
| `sfx` | number, 0 to 4 | `1` | Factor on the Sfx gain: 0 silences, 1 changes nothing. |
| `voice` | number, 0 to 4 | `1` | Factor on the Voice gain: 0 silences, 1 changes nothing. |
| `ui` | number, 0 to 4 | `1` | Factor on the Ui gain: 0 silences, 1 changes nothing. |
| `echo` | number, at least 0 |  | Loudness of the echo of Spatial sounds: at 1 it is as loud as the source from its RefDistance, and 0 is none. |
| `echoTime` | number, 0 to 10, in s |  | Time in which the echo loses 60 dB, which is until nobody hears it any more. 0 takes it from the size of the Volume. |
| `echoBrightness` | number, 0 to 1 | `0.5` | How long high tones ring compared with low ones: little in a room with carpets, 1 for as long. |
| `walls` | number, 0 to 1 |  | How much of a Spatial sound the surface of the Volume keeps out, and in: 0 nothing, 1 as much as a closed wall. |

## With `[plugins."icicle.cutscene"]`

### icicle.Cutscene

Plays a Cutscene when it is sent PlayCutscene, or at once when its State is Playing. Only one that is not inside a Scene Instance is kept in a save.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `asset` | `icicle.cutscene` Asset |  | The Cutscene to play. |
| `state` | `stopped`, `playing`, `paused` |  | Whether it is on. The engine sets Stopped at the end. |
| `time` | number, at least 0, in s |  | The second it is at, which the engine moves on. Write it to jump: events on the way are still sent, as skipped ones. |
| `camera` | Entity |  | The Camera that shows the shots, for whoever sees its picture; without one, the main Camera of every player. A Camera shows one Cutscene at a time. |
| `cast` | 8 × Entity |  | Who plays the parts that the Cutscene lists under cast, in that order. A part without an Entity is played by the one with that name as its Scene Id. |
| `told` | number, in s | `-1` | The second up to which its events were sent, or -1 before it starts. The engine writes it, and a Scene keeps it. |

### icicle.CutsceneSound

Marks an Entity with an AudioSource that a Cutscene plays. The engine spawns it when the sound begins and takes it away when it is over. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `cutscene` | Entity |  | The Entity with the Cutscene. |
| `index` | whole number |  | Index of the sound in its file. |

### icicle.Shot

A place that a Cutscene shows the World from, looking along -Z. It draws nothing by itself. As a child of what it films it moves along, and keys on its Transform make it travel. Brings `icicle.Transform`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `fovY` | number, 0 to 3.1, in rad |  | Angle seen from bottom to top; 0 takes that of the Camera of the game. |
| `lookAt` | Entity |  | Whom it turns to, wherever that goes; without one it looks as its Transform is turned. |
| `lookOffset` | 3 × number, in m |  | The point that LookAt means, seen from the place of that Entity along the axes of the world: 1.6 upwards is the face of a standing person. |
| `shake` | number, at least 0, in rad |  | How far it sways to each side at most; 0 for a still picture. |
| `shakeSpeed` | number, at least 0 | `1` | About how often it sways in a second: 1 for a camera held in the hand, 10 for an explosion. |

## With `[plugins."icicle.footIk"]`

### icicle.FootIk

Plants a foot on the ground below it: finds the ground with a ray and aims the leg's TwoBoneIk there. Brings `icicle.TwoBoneIk`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `rayOriginOffset` | number, at least 0, in m | `0.5` | How far above the animated foot the ray starts, so that it also finds ground higher than the foot. |
| `rayDistance` | number, at least 0.01, in m | `1.2` | Length of the ray down from its start. Ground further below leaves the foot to the animation. |
| `footHeightOffset` | number, at least 0, in m | `0.05` | Height at which the foot Joint is held above the ground, such as that of the ankle. |
| `layerMask` | whole number, at least 0 | `4294967295` | Bits of the Layers of the Colliders that count as ground. Sensors and the character itself never do. |
| `maxWeight` | number, 0 to 1 | `1` | How far the leg follows the ground while there is some, given to the TwoBoneIk as its weight; 0 leaves the leg to the animation. |
| `enabled` | true or false | `true` | Whether the foot follows the ground. Off, the weight of the TwoBoneIk is 0 and the leg is left to the animation. |

## With `[plugins."icicle.logic"]`

### icicle.Logic

Evaluates a Logic Graph for this Entity in every Step: the Game says whether something is inside, and reads the score and whether the gate is open.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `graph` | `icicle.logicGraph` Asset |  | The Logic Graph to evaluate; without one nothing changes. |
| `inside` | true or false |  | Whether something is in the zone that the rules are about. The Game writes it. |
| `previous` | true or false |  | What Inside was in the Step before, by which the graph notices an entry. The engine writes it. |
| `score` | whole number |  | The score that the graph worked out, which it gets back in the next Step. |
| `open` | true or false |  | Whether the graph has the gate open, which it gets back in the next Step. |

## With `[plugins."icicle.nav"]`

### icicle.NavAgent

Walks a root Entity over the baked NavMesh, through its CharacterMove when it has one and by writing its Transform when not. Brings `icicle.NavAgentState`, `icicle.Transform`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `target` | 3 × number, in m |  | Where to walk, in the world. For a place off the NavMesh the agent walks to the nearest point of the mesh and has arrived there. |
| `speed` | number, at least 0, in m/s | `4` | Walking speed. |
| `stoppingDistance` | number, at least 0.01, in m | `0.25` | Distance to Target, without height, at which the agent has arrived and stops. |
| `active` | whole number, 0 to 1 |  | Whether the agent walks. Switched off, it stops its character once and then leaves the CharacterMove to the Game. |

### icicle.NavAgentState

How a NavAgent gets on. The navigation System writes it in every fixed update, and a Game only reads it. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `status` | `idle`, `moving`, `arrived`, `unreachable` |  | Whether the agent is off, on its way, there, or without a way to its target. |
| `remainingDistance` | number, in m |  | What is left of the path to the target, without height; 0 when idle or unreachable. |
| `nextWaypoint` | 3 × number, in m |  | Corner of the path in the world that the agent walks to; its target once it is there, its own position when idle or unreachable. |

### icicle.NavBoundsVolume

Restricts NavMesh triangle collection to static geometry inside enabled bounds volumes. Brings `icicle.Volume`.

### icicle.NavModifierVolume

Excludes (or re-includes at higher priority) static triangles during NavMesh baking. Brings `icicle.Volume`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `mode` | `exclude`, `include` |  | Exclude takes ground out of the NavMesh, Include puts back what a Volume of lower priority took out. Each triangle counts as a whole, by its center, so a small Volume can miss a large floor. |

## With `[plugins."icicle.particles"]`

### icicle.ParticleForceField

Pushes the particles of all Particle Systems that are inside its shape. At most 64 count at once. Brings `icicle.Transform`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `kind` | `wind`, `attractor`, `repulsor`, `vortex`, `turbulence` |  | Which way particles are pushed. |
| `shape` | `global`, `sphere`, `box` |  | Where the field works. |
| `strength` | number, in m/s² | `5` | Acceleration; below 0 it pushes the other way. |
| `radius` | number, 0.001 to 10000, in m | `5` | Radius of the Sphere. The Entity's scale does not change it. |
| `falloff` | number, 0 to 4 | `1` | How the field weakens toward the edge of a Sphere or Box: 0 not at all, 1 evenly, more keeps it to the middle. |
| `direction` | 3 × number | `[1, 0, 0]` | The way Wind blows and the axis of a Vortex, in the Entity's axes. Its length does not matter. |
| `halfExtents` | 3 × number, in m | `[1, 1, 1]` | Half the size of the Box along the world's axes. The Entity's rotation and scale do not change it. |
| `frequency` | number, 0.001 to 100 | `1` | How fine Turbulence is, per meter: the higher, the smaller the swirls. |
| `enabled` | whole number, 0 to 1 | `1` | Off, the field pushes nothing. |

### icicle.ParticleSystem

Plays a VFX Effect where its Entity is. Brings `icicle.Transform`, `icicle.InheritedVisibility`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `effect` | `icicle.vfx` Asset |  | The VFX Effect to play; empty shows no particles. |
| `playing` | whole number, 0 to 1 | `1` | Off, time stands still for the effect and its particles stay where they are. |
| `loop` | `asset`, `on`, `off` |  | Whether Emitters start over at their end. |
| `playbackSpeed` | number, 0 to 10 | `1` | How fast time passes for the effect: 2 is twice as fast, 0 stands still. |
| `seed` | whole number, at least 0 |  | Picks a random variation; the same one always looks the same. 0 takes one from the Entity. |
| `emissionScale` | number, 0 to 100 | `1` | Multiplies the steady rate at which Emitters emit; bursts stay as they are. |
| `time` | number, in s |  | How long the effect has played, which the engine counts up each Step. What is emitted follows from it. To start over, set it to 0 and change ResetNonce. |
| `stepCount` | whole number, at least 0 |  | Steps the effect has played, counted by the engine. It varies the particles that other particles give off. |
| `resetNonce` | whole number, at least 0 |  | Any change to this number removes all living particles. It leaves Time as it is. |

## With `[plugins."icicle.physics.jolt"]`

### icicle.BlockingVolume

Invisible static barrier whose RigidBody and Collider track its Volume. Brings `icicle.Volume`, `icicle.RigidBody`, `icicle.Collider`.

### icicle.CharacterController

A capsule that walks, climbs steps and pushes bodies as CharacterMove says, without a RigidBody. Only a root Entity gets a character: a child is left out with a warning. Brings `icicle.CharacterMove`, `icicle.CharacterState`, `icicle.StepPoses`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `radius` | number, at least 0.01, in m | `0.35` | Radius of the capsule. The scale of the Transform does not change it. |
| `halfHeight` | number, at least 0.01, in m | `0.55` | Half the height of the straight part of the capsule: the whole is twice HalfHeight plus Radius high, with the Entity at its center. |
| `maxSlopeAngle` | number, 0 to 1.56, in rad | `0.7853982` | Steepest ground it can walk on; level ground is 0. |
| `stepUpHeight` | number, at least 0, in m | `0.4` | Highest step that it climbs without a jump; 0 climbs none. |
| `stickToFloorDistance` | number, at least 0, in m | `0.5` | How far the ground may drop away under a walking character, as on stairs, before it falls instead of following; 0 follows no drop. |
| `mass` | number, at least 0 | `70` | Kilograms with which it presses on the dynamic body it stands on. 0 counts as 70. |
| `maxStrength` | number, at least 0 | `100` | Largest force in newtons with which it pushes dynamic bodies out of its way; 0 pushes none. |
| `gravityScale` | number | `1` | How strongly Gravity pulls it while it is in the air; 0 lets it float. |
| `layers` | whole number, at least 0 | `1` | Bits of the groups it belongs to; a Collider stops it only when the Mask of that Collider shares one of them. |
| `mask` | whole number, at least 0 | `4294967295` | Bits of the groups of Colliders that stop it. Sensors and other characters never do. |

### icicle.CharacterController2D

A capsule that walks, climbs steps and pushes 2D bodies as CharacterMove2D says, without a RigidBody2D. Only a root Entity gets a character: a child is left out with a warning. Brings `icicle.CharacterMove2D`, `icicle.CharacterState2D`, `icicle.StepPoses`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `radius` | number, at least 0.01, in m | `0.35` | Radius of the capsule. The scale of the Transform does not change it. |
| `halfHeight` | number, at least 0.01, in m | `0.55` | Half the height of the straight part of the capsule: the whole is twice HalfHeight plus Radius high, with the Entity at its center. |
| `maxSlopeAngle` | number, 0 to 1.56, in rad | `0.7853982` | Steepest ground it can walk on; level ground is 0. |
| `stepUpHeight` | number, at least 0, in m | `0.4` | Highest step that it climbs without a jump; 0 climbs none. |
| `stickToFloorDistance` | number, at least 0, in m | `0.5` | How far the ground may drop away under a walking character, as on stairs, before it falls instead of following; 0 follows no drop. |
| `mass` | number, at least 0 | `70` | Kilograms with which it presses on the dynamic body it stands on. 0 counts as 70. |
| `maxStrength` | number, at least 0 | `100` | Largest force in newtons with which it pushes dynamic bodies out of its way; 0 pushes none. |
| `gravityScale` | number | `1` | How strongly Gravity pulls it while it is in the air; 0 lets it float. |
| `layers` | whole number, at least 0 | `1` | Bits of the groups it belongs to; a Collider stops it only when the Mask of that Collider shares one of them. |
| `mask` | whole number, at least 0 | `4294967295` | Bits of the groups of Colliders that stop it. Sensors and other characters never do. |

### icicle.CharacterMove

What the Game wants a CharacterController to do in the next physics step.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `velocity` | 3 × number, in m/s |  | Wanted velocity, which stays until the Game changes it. X and Z add to the velocity of the ground it stands on; Y counts only together with the jump flag. |
| `flags` | sum of flags: 1 `jump`, 2 `teleport` |  | Jump goes up with the Y of Velocity, also in the air; Teleport puts the character where its Transform is and stops its fall. The next physics step switches both off. |

### icicle.CharacterMove2D

What the Game wants a CharacterController2D to do in the next physics step.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `velocity` | 2 × number, in m/s |  | Wanted velocity, which stays until the Game changes it. X adds to the velocity of the ground it stands on; Y counts only together with the jump flag. |
| `flags` | sum of flags: 1 `jump`, 2 `teleport` |  | Jump goes up with the Y of Velocity, also in the air; Teleport puts the character where its Transform is and stops its fall. The next physics step switches both off. |

### icicle.CharacterState

What became of a CharacterController in the latest physics step. Physics writes it, and a Game only reads it. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `groundState` | `inAir`, `onGround`, `onSteepGround`, `notSupported` |  | What it stands on after the latest physics step: nothing, walkable ground, ground steeper than MaxSlopeAngle, or something it touches that does not carry it. |
| `groundNormal` | 3 × number |  | Direction away from the ground it touches, of length 1; zero in the air. |
| `groundVelocity` | 3 × number, in m/s |  | Velocity of the ground under it, such as that of a moving platform; zero in the air. |
| `velocity` | 3 × number, in m/s |  | Velocity that the latest physics step moved it with, including gravity, the ground and Volumes. The character may have moved less, as against a wall. |

### icicle.CharacterState2D

What became of a CharacterController2D in the latest physics step. Physics writes it, and a Game only reads it. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `groundState` | `inAir`, `onGround`, `onSteepGround`, `notSupported` |  | What it stands on after the latest physics step: nothing, walkable ground, ground steeper than MaxSlopeAngle, or something it touches that does not carry it. |
| `groundNormal` | 2 × number |  | Direction away from the ground it touches, of length 1; zero in the air. |
| `groundVelocity` | 2 × number, in m/s |  | Velocity of the ground under it, such as that of a moving platform; zero in the air. |
| `velocity` | 2 × number, in m/s |  | Velocity that the latest physics step moved it with, including gravity, the ground and Volumes. The character may have moved less, as against a wall. |

### icicle.Collider

Shape and surface of a RigidBody, without which it does nothing. Its size follows the scale of the Transform.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `shape` | `box`, `sphere`, `capsule`, `cylinder`, `convexHull`, `heightField` |  | The shape around the Entity, with capsules and cylinders along Y. ConvexHull wraps the points of an icicle.ConvexHull Component, HeightField is the ground of a Terrain. |
| `halfExtents` | 3 × number, at least 0, in m | `[0.5, 0.5, 0.5]` | Half the size of a box along each of its axes. |
| `radius` | number, at least 0, in m | `0.5` | Radius of a sphere, capsule or cylinder. |
| `halfHeight` | number, at least 0, in m | `0.5` | Half the height of a cylinder, or of the straight part of a capsule without its round ends. |
| `friction` | number, at least 0 | `0.2` | Grip of the surface: 0 slides, 1 holds well. A contact takes the square root of the product of the values of both Colliders. |
| `restitution` | number, 0 to 1 |  | Share of its speed that a hit gives back: 0 does not bounce, 1 bounces back in full. A contact takes the larger value of both Colliders. |
| `density` | number, at least 0 | `1000` | Kilograms per cubic meter, used when the Mass is 0. 0 counts as 1000, the density of water. |
| `layers` | whole number, at least 0 | `1` | Bits of the groups this Collider belongs to, which the masks of other Colliders, of queries and of a PhysicsVolume are compared with. |
| `mask` | whole number, at least 0 | `4294967295` | Bits of the groups it collides with. Two Colliders meet only when the mask of each shares a bit with the Layers of the other. |
| `flags` | sum of flags: 1 `sensor`, 2 `events` |  | Sensor makes it stop nothing and send SensorEntered; Events makes it send CollisionStarted when it touches something. Character controllers set off neither. |

### icicle.Collider2D

Shape and surface of a RigidBody2D, without which it does nothing. Its size follows the X and Y of the scale of the Transform.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `shape` | `circle`, `box`, `capsule`, `polygon` |  | The shape around the Entity, with a capsule along Y. Polygon takes its corners from Vertices. |
| `halfExtents` | 2 × number, at least 0, in m | `[0.5, 0.5]` | Half the width and half the height of a box. |
| `radius` | number, at least 0, in m | `0.5` | Radius of a circle or capsule. |
| `halfHeight` | number, at least 0, in m | `0.5` | Half the height of the straight part of a capsule without its round ends. |
| `vertices` | 8 × 2 × number, in m |  | Corners of a polygon as seen from the Entity, in any order. Dents are filled: the shape is the convex outline around them. |
| `vertexCount` | whole number, at least 0 |  | How many of the Vertices count, from 3 to 8; with fewer than 3 a polygon gets no body. |
| `friction` | number, at least 0 | `0.2` | Grip of the surface: 0 slides, 1 holds well. A contact takes the square root of the product of the values of both Colliders. |
| `restitution` | number, 0 to 1 |  | Share of its speed that a hit gives back: 0 does not bounce, 1 bounces back in full. A contact takes the larger value of both Colliders. |
| `density` | number, at least 0 | `1000` | Kilograms per cubic meter of a shape that counts as 1 m deep, used when the Mass is 0. 0 counts as 1000. |
| `layers` | whole number, at least 0 | `1` | Bits of the groups this Collider belongs to, which the masks of other Colliders, of queries and of a PhysicsVolume are compared with. |
| `mask` | whole number, at least 0 | `4294967295` | Bits of the groups it collides with. Two Colliders meet only when the mask of each shares a bit with the Layers of the other. |
| `flags` | sum of flags: 1 `sensor`, 2 `events` |  | Sensor makes it stop nothing and send SensorEntered; Events makes it send CollisionStarted when it touches something. Character controllers set off neither. |

### icicle.ConvexHull

### icicle.ExternalForce

Pushes a dynamic body, or a part of a limp figure, in every physics step for as long as the values stay.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `force` | 3 × number |  | Newtons along the axes of the world, at the center of mass. |
| `torque` | 3 × number |  | Newton meters around the axes of the world. |

### icicle.ExternalForce2D

Pushes a dynamic 2D body in every physics step for as long as the values stay.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `force` | 2 × number |  | Newtons along the X and Y of the world, at the center of mass. |
| `torque` | number |  | Newton meters, counterclockwise when positive. |

### icicle.ExternalImpulse

Pushes a dynamic body, or a part of a limp figure, once: the next physics step applies the values and sets them to 0.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `linear` | 3 × number |  | Newton seconds along the axes of the world, at the center of mass; the velocity changes by this divided by the mass. |
| `angular` | 3 × number |  | Newton meter seconds around the axes of the world, which change how fast the body turns. |

### icicle.ExternalImpulse2D

Pushes a dynamic 2D body once: the next physics step applies the values and sets them to 0.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `linear` | 2 × number |  | Newton seconds along the X and Y of the world, at the center of mass; the velocity changes by this divided by the mass. |
| `angular` | number |  | Newton meter seconds that change how fast the body turns, counterclockwise when positive. |

### icicle.FollowCamera

Lets a Camera follow an Entity from a distance and come closer when something is in the way, after physics has moved the Entity. The Camera glides to where this says, so a Game only sets Yaw and Pitch as the player turns the view. It must be a root Entity. Brings `icicle.Transform`, `icicle.FollowCameraState`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `target` | Entity |  | The Entity it follows. Without one the Camera stays where it is; for another one it glides over. |
| `distance` | number, at least 0.01, in m | `5` | How far it is from the point it looks at. |
| `yaw` | number, in rad |  | How far its view is turned to the left; at 0 it looks along -Z. |
| `pitch` | number, in rad |  | How far above the target it is, as an angle. |
| `pivot` | 3 × number, in m |  | The point it looks at, from the origin of the target. |
| `radius` | number, at least 0.01, in m | `0.2` | The room it needs around itself. |
| `clearance` | number, at least 0, in m | `0.05` | How much further than that it stays away from what is in the way. |
| `halfLife` | number, at least 0, in s | `0.12` | The time in which it halves the way that is left; 0 takes it there at once. |
| `layers` | whole number, at least 0 | `4294967295` | The physics layers that are in its way. |
| `jumps` | true or false |  | Has it jump to its place instead of gliding there, for a target that was put somewhere else. It does so in this Step, and that switches this off. |

### icicle.FollowCameraState

How far a FollowCamera is on its way. The engine writes it, and a Game only reads it. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `pivot` | 3 × number, in m |  | The point it looks at now. |
| `rotation` | 4 × number | `[0, 0, 0, 1]` | Which way it is turned now, before it makes room for what is in the way. |
| `distance` | number, in m |  | How far from that point it is now. |
| `obstructed` | true or false |  | Whether something was in its way in the last Step. |
| `hasTarget` | true or false |  | Whether there was a target in the last Step. Without one before, it jumps to its place. |

### icicle.HeightField

Derived.

### icicle.PhysicsHandle

Stable handle assigned by the physics backend; NoBodyHandle until built. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `handle` | whole number, at least 0 | `4294967295` | Number of the body in the physics backend, which physics writes and a Game only reads; 4294967295 while the Entity has no body. |

### icicle.PhysicsJoint

Ties two bodies together, or one body to a place in the world. Bodies that are joined do not collide with each other unless Flags lets them.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `kind` | `fixed`, `point`, `distance`, `hinge`, `slider` |  | What the bodies may still do: Fixed nothing, Point turn freely, Distance all but change the distance of the anchors, Hinge turn around the axis, Slider move along the axis. |
| `bodyA` | Entity |  | The first body, which must be given unless Flags ties the joint to the world. |
| `bodyB` | Entity |  | The second body, which must always be given. |
| `anchorA` | 3 × number |  | Where the joint holds BodyA, in the space of that Entity, or a place in the world in meters when Flags ties the joint to it. |
| `anchorB` | 3 × number |  | Where the joint holds BodyB, in the space of that Entity. |
| `axisA` | 3 × number | `[0, 1, 0]` | Axis of a hinge or slider as seen from BodyA, or from the world when Flags ties the joint to it. |
| `axisB` | 3 × number | `[0, 1, 0]` | Axis of a hinge or slider as seen from BodyB; the joint turns the bodies until both axes point the same way. |
| `minLimit` | number | `1` | Lower limit, in meters for distance and slider and in radians for a hinge. Above MaxLimit there are no limits, and a distance joint keeps the distance it starts with. |
| `maxLimit` | number | `-1` | Upper limit, in the same unit. A slider is at 0 where its anchors meet, a hinge with equal axes where both bodies have the same rotation. |
| `motorTarget` | number |  | Speed that the motor of a hinge or slider aims for, in radians or meters per second. With the motor position flag it is an angle in radians or a position in meters. |
| `motorMaxForce` | number, at least 0 |  | Largest torque in newton meters of the motor of a hinge, or largest force in newtons of that of a slider; 0 turns the motor off. |
| `springFrequency` | number, at least 0 |  | Swings per second of the spring that softens the limits of a distance, hinge or slider joint; 0 makes them hard. It also drives a motor that aims for a position, for which 0 counts as 8. |
| `springDamping` | number, at least 0 | `1` | How soon the spring of SpringFrequency and a motor that aims for a position come to rest: 0 swings on, 1 stops without swinging back. |
| `flags` | sum of flags: 1 `motorPosition`, 2 `fixedToWorld`, 4 `bodiesCollide` |  | MotorPosition makes MotorTarget a position instead of a speed, FixedToWorld ties BodyB to the world instead of to BodyA, and BodiesCollide lets the two bodies collide with each other, which joined bodies otherwise do not. |

### icicle.PhysicsVolume

Spatial region modifying gravity, drag, buoyancy, and acceleration without rebuilding bodies. Brings `icicle.Volume`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `gravity` | 3 × number, in m/s² | `[0, -9.81, 0]` | What replaces gravity and the GravityScale of a dynamic body inside, when Flags has the bit 1. Characters do not feel it. |
| `gravityScale` | number | `1` | Factor on the gravity of dynamic bodies inside, when Flags does not have the bit 1. Characters do not feel it. |
| `linearDrag` | number, at least 0 |  | Added to the LinearDamping of dynamic bodies inside. On a character it slows the fall and what Acceleration adds, but not the walk. |
| `angularDrag` | number, at least 0 |  | Added to the AngularDamping of dynamic bodies inside. |
| `acceleration` | 3 × number, in m/s² |  | Wind or current along the axes of the world. It speeds up a light and a heavy body alike. |
| `buoyancy` | number, at least 0 |  | Lift in multiples of the gravity of the World, when Flags has the bit 2: 1 lets a body float in place, more makes it rise, whatever its density. |
| `flags` | sum of flags: 1 `overrideGravity`, 2 `fluid`, 4 `affectCharacters` | `4` | OverrideGravity replaces gravity by Gravity, Fluid turns on Buoyancy, and AffectCharacters acts on characters as well. |
| `filterMask` | whole number, at least 0 | `4294967295` | Acts only on bodies and characters whose Layers share a bit with this. They count as inside by their position, a part of a limp figure by the middle of its capsule, not by their shape. |

### icicle.RigidBody

Makes an Entity with a Collider take part in 3D physics. Only a root Entity gets a body: a child is left out with a warning. Brings `icicle.Velocity`, `icicle.PhysicsHandle`, `icicle.StepPoses`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `kind` | `static`, `dynamic`, `kinematic` |  | What moves the body: Static nothing, Dynamic physics, Kinematic the Game by writing its Transform, which pushes dynamic bodies aside. |
| `mass` | number, at least 0 |  | Kilograms of a dynamic body. 0 takes them from the size and the Density of its Collider. |
| `linearDamping` | number, at least 0 | `0.05` | How quickly a dynamic body slows down by itself, per second: 0 not at all, 1 to about a third of its speed in a second. |
| `angularDamping` | number, at least 0 | `0.05` | How quickly a dynamic body stops turning by itself, per second: 0 not at all, 1 to about a third of its spin in a second. |
| `gravityScale` | number | `1` | How strongly Gravity pulls a dynamic body: 0 lets it float, a negative value makes it rise. |
| `flags` | sum of flags: 1 `canSleep`, 2 `ccd` | `1` | CanSleep lets the body sleep once it rests, which saves time; Ccd sweeps a fast dynamic body along its way so that it does not pass through thin Colliders. |

### icicle.RigidBody2D

Makes an Entity with a Collider2D take part in 2D physics, in the XY plane and apart from all 3D bodies. Only a root Entity gets a body: a child is left out with a warning. Brings `icicle.Velocity2D`, `icicle.PhysicsHandle`, `icicle.StepPoses`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `kind` | `static`, `dynamic`, `kinematic` |  | What moves the body: Static nothing, Dynamic physics, Kinematic the Game by writing its Transform, which pushes dynamic bodies aside. |
| `mass` | number, at least 0 |  | Kilograms of a dynamic body. 0 takes them from the size and the Density of its Collider2D. |
| `linearDamping` | number, at least 0 | `0.05` | How quickly a dynamic body slows down by itself, per second: 0 not at all, 1 to about a third of its speed in a second. |
| `angularDamping` | number, at least 0 | `0.05` | How quickly a dynamic body stops turning by itself, per second: 0 not at all, 1 to about a third of its spin in a second. |
| `gravityScale` | number | `1` | How strongly Gravity pulls a dynamic body: 0 lets it float, a negative value makes it rise. |
| `flags` | sum of flags: 1 `canSleep`, 2 `ccd` | `1` | CanSleep lets the body sleep once it rests, which saves time; Ccd sweeps a fast dynamic body along its way so that it does not pass through thin Colliders. |

### icicle.StepPoses

A moving body's poses after the latest two physics steps; zero rotation means none recorded yet. Physics writes them to draw the body smoothly between steps, and a Game only reads them. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `previousTranslation` | 3 × number, in m |  | Position after the physics step before the latest one. |
| `previousRotation` | 4 × number |  | Rotation after the physics step before the latest one. |
| `translation` | 3 × number, in m |  | Position after the latest physics step. |
| `rotation` | 4 × number |  | Rotation after the latest physics step. |

### icicle.Velocity

How fast a body moves and turns. Physics writes it after every physics step; what a Game writes changes the speed of a dynamic body, but not of a static or kinematic one.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `linear` | 3 × number, in m/s |  | Speed along the axes of the world. |
| `angular` | 3 × number, in rad/s |  | How fast it turns around the axes of the world. |

### icicle.Velocity2D

How fast a 2D body moves and turns. Physics writes it after every physics step; what a Game writes changes the speed of a dynamic body, but not of a static or kinematic one.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `linear` | 2 × number, in m/s |  | Speed along the X and Y of the world. |
| `angular` | number, in rad/s |  | How fast it turns, counterclockwise when positive. |

## With `[plugins."icicle.plants"]`

### icicle.PlantPusher

Pushes the plants around its Entity aside, such as grass around the feet of who walks through it. Of all in a World the 16 nearest to the camera do.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `radius` | number, at least 0.01, in m | `0.7` | How far around the Entity. |

### icicle.PlantTrunk

A tree or another plant with a trunk that a Plants has made. It stands in the world, not under its ground, since only such Entities are solid. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `of` | Entity |  | The Entity with the Plants. |
| `kind` | whole number |  | The number of its kind. |
| `x` | whole number |  | The number of its square of 32 meters along X, from the middle. |
| `z` | whole number |  | The number of its square of 32 meters along Z, from the middle. |

### icicle.Plants

Lets grass, flowers, bushes and trees grow on the Terrain of the same Entity, where the brush of the Viewport paints them. Brings `icicle.Terrain`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `paint` | `icicle.plants` Asset |  | The kinds of plants and where they grow. |

### icicle.Wind

The wind in the whole World, which moves plants and whatever has a Material with Wind Sway. It pushes no bodies. Of several the first counts; without one the air stands still.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `heading` | number, in rad | `0.7853982` | Where it blows, as an Entity that is turned that far around Y looks: 0 is along -Z. |
| `speed` | number, at least 0, in m/s | `4` | How fast it blows. At 3 grass moves a little, at 12 and more it lies down as far as its Material lets it. |
| `gusts` | number, 0 to 1 | `0.6` | How much it comes in gusts that run over the field: 0 blows evenly. |

## With `[plugins."icicle.ragdoll"]`

### icicle.Ragdoll

Lets the figure below this Entity fall down limp: physics then moves every Joint that has a RagdollPart. It belongs on the Animation Player. Brings `icicle.RagdollState`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `limp` | true or false |  | On, the figure falls and lies the way physics moves it, and a CharacterController above it takes no part in physics. Off, the figure goes back to its animation. |
| `velocity` | 3 × number, in m/s |  | The speed along the axes of the world that every part gets once, on top of its own: how the figure moved before it fell, and the blow that felled it. It goes back to 0 once a limp figure has it. |
| `friction` | number, at least 0 | `3` | Newton meters with which every joint resists turning. A little lets the figure come to rest, a lot makes it stiff. |
| `blendOut` | number, at least 0, in s | `0.3` | How long the figure takes to go from the way it lay to its animation once Limp is off. |
| `layers` | whole number, at least 0 | `1` | Bits of the groups the parts belong to, which the masks of Colliders and queries are compared with. |
| `mask` | whole number, at least 0 | `4294967295` | Bits of the groups the parts collide with. |

### icicle.RagdollPart

The capsule that stands for a Joint of a limp figure, and how far it may turn. A part hangs on the nearest Joint above it that is a part too; one part has none, and the whole figure hangs on it. Brings `icicle.Velocity`, `icicle.StepPoses`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `from` | 3 × number, in m |  | Where the middle line of the capsule starts, in the space of the Joint. |
| `to` | 3 × number, in m | `[0, 0.2, 0]` | Where the middle line of the capsule ends, in the space of the Joint. The Joint turns around the direction from From to here when it twists. |
| `radius` | number, at least 0, in m | `0.05` | Radius of the capsule. |
| `mass` | number, at least 0 | `1` | Kilograms. Parts that hang on each other hold best when one is not more than a few times as heavy as the other. |
| `axis` | 3 × number | `[1, 0, 0]` | The axis around which the Joint bends, in its own space: for a knee, from one side of the leg to the other. |
| `bendMin` | number, -3.141592653589793 to 3.141592653589793, in rad | `-0.5` | How far it bends one way from Rest: the least angle around Axis. |
| `bendMax` | number, -3.141592653589793 to 3.141592653589793, in rad | `0.5` | How far it bends the other way from Rest: the largest angle around Axis. |
| `side` | number, 0 to 3.141592653589793, in rad | `0.3` | How far it swings to either side, square to the bend. 0 makes it a hinge, like a knee. |
| `twist` | number, 0 to 3.141592653589793, in rad | `0.3` | How far it turns around its own length either way. |
| `rest` | 4 × number | `[0, 0, 0, 1]` | The rotation from which all angles count, relative to the part it hangs on. For the part that hangs on none, the one it has below the Ragdoll when the figure stands upright and looks along -Z. |

### icicle.RagdollState

How much of a figure is limp now. The engine writes it, and a Game only reads it. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `weight` | number |  | 1 while physics moves the figure, then down to 0 while it goes back to its animation. |

## With `[plugins."icicle.stateTree"]`

### icicle.StateTree

Runs a State Tree on this Entity: its active states give the Entity the Components that make it act.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `tree` | `icicle.stateTree` Asset |  | The State Tree to run. A different one starts from its beginning, while a changed file goes on in the same state. |
| `enabled` | true or false | `true` | Off, the tree stands still: its states and what they gave stay, their time does not pass, and events are lost. |
| `state` | whole number, at least 0 |  | The innermost active state, as the hash of its name; 0 before the tree has started. The engine writes it, and a Scene keeps it. |
| `seconds` | 8 × number |  | For how many seconds each active state has been active, outermost first. The engine writes it, and a Scene keeps it. |

## With `[plugins."icicle.terrain"]`

### icicle.Terrain

Ground with hills and valleys, painted with the brush of the Viewport. Its Entity may be moved, but not turned or scaled. A static RigidBody and a Collider of the shape heightField beside it make it solid. Brings `icicle.Transform`, `icicle.InheritedVisibility`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `heights` | `icicle.terrain` Asset |  | The heights of the ground, around the Entity in the middle. While another file loads, the old ground stays. |
| `material` | `icicle.material` Asset |  | Material of the ground. Its texture coordinates count meters: a UV Scale of 0.25 repeats a texture every 4 m. |

### icicle.TerrainTile

A square of 64 by 64 meters of the Terrain that is the parent of its Entity. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `x` | whole number |  | The number of the square along X, from the edge. |
| `z` | whole number |  | The number of the square along Z, from the edge. |

## With `[plugins."icicle.vrm.materials"]`

### icicle.vrm.ExpressionPreview

The Expression weights that Edit Mode previews on a VRM character. The engine writes it; a Game only reads it. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `weights` | 128 × number |  | Previewed weight of each Expression, in the order of VrmExpressions. |

### icicle.vrm.Expressions

How strongly a VRM character shows each of its Expressions.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `weights` | 128 × number, 0 to 1 |  | Weight of each Expression, in this order: happy, angry, sad, relaxed, surprised, aa, ih, ou, ee, oh, blink, blinkLeft, blinkRight, lookUp, lookDown, lookLeft, lookRight, neutral, then those the VRM adds. One it declares binary is on above 0.5 and off below. |

### icicle.vrm.LookAt

Turns the eyes of the VRM character on this Entity toward a target, within the limits of the VRM. A VRM that looks by Expression gets its lookUp, lookDown, lookLeft and lookRight weights written instead. Brings `icicle.vrm.Model`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `mode` | `off`, `entity`, `point` |  | What the eyes follow. |
| `target` | Entity |  | The Entity to look at in Entity mode. The Step fails when that mode has none. |
| `point` | 3 × number, in m |  | World position to look at in Point mode. |

### icicle.vrm.Model

Makes the Entity the root of a VRM character: Expressions, Look At and Spring Bones act on the Entities below it. Brings `icicle.vrm.Expressions`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `vrm` | `icicle.vrm` Asset |  | The VRM Asset with the Expressions, humanoid Joints, Look At limits and Spring Bones of the character. Without it none of these run. |

### icicle.vrm.SpringChain

Simulates a Spring Bone: a row of Joints that swings, starting at Root. The engine adds it from the VRM.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `root` | Entity |  | The first Joint of the chain, with a VrmSpringJoint. |
| `model` | Entity |  | The root Entity of the VRM character; the chain collides only with colliders that have the same Model. |
| `space` | `world`, `center` |  | Which movement swings the chain. |
| `center` | Entity |  | The Entity the motion is measured against in Center space. Without one the chain swings as in World space. |
| `colliderGroups` | whole number, at least 0 |  | The collider groups the chain collides with, one bit each. 0 collides with nothing. |
| `status` | `active`, `duplicate`, `nested`, `invalid` |  | Whether the chain is simulated, written by the engine in every Step. |

### icicle.vrm.SpringCollider

A shape that Spring Bones cannot enter, such as a head or a leg; it moves with its Entity. The engine adds it from the VRM. Brings `icicle.vrm.SpringColliderWorld`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `model` | Entity |  | The root Entity of the VRM character; only chains with the same Model collide with it. |
| `groups` | whole number, at least 0 |  | The collider groups it belongs to, one bit each. A chain collides with it when its ColliderGroups has one of these bits. |
| `shape` | `sphere`, `capsule` |  | Whether it is a sphere at Offset or a capsule from Offset to Tail. |
| `offset` | 3 × number, in m |  | Center of the sphere, or first end of the capsule, in the local space of the Entity. |
| `tail` | 3 × number, in m |  | Second end of the capsule, in the local space of the Entity. A sphere ignores it. |
| `radius` | number, in m |  | Radius of the shape, multiplied by the scale of the Entity. |

### icicle.vrm.SpringColliderWorld

Where a VrmSpringCollider is in the world. The engine writes it; a Game only reads it. Derived.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `from` | 3 × number, in m |  | World position of the center of the sphere, or of the first end of the capsule. |
| `to` | 3 × number, in m |  | World position of the second end of the capsule; the same as From for a sphere. |
| `radius` | number, in m |  | Radius, with the scale of the Entity. |

### icicle.vrm.SpringJoint

Lets one Joint of a VrmSpringChain swing, as for hair or a skirt. The engine adds it from the VRM; the position of Next is the end that swings.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `next` | Entity |  | The next Joint of the chain, a descendant of this one. The chain ends at a Joint without this Component. |
| `stiffness` | number | `1` | How strongly the Joint returns to its rest rotation: the pull moves its end by this many meters per second. 0 lets it hang freely. |
| `gravityPower` | number |  | How strongly GravityDir pulls: it moves the end of the Joint by this many meters per second. 0 turns the pull off. |
| `gravityDir` | 3 × number | `[0, -1, 0]` | Direction of the pull in the world. Its length multiplies GravityPower. |
| `dragForce` | number | `0.5` | Share of its motion the end of the Joint loses in every simulation step of at most 1/60 second: 0 keeps swinging, 1 has no momentum. |
| `hitRadius` | number, in m |  | Radius around the end of the Joint that a VrmSpringCollider pushes away. The scale of the character does not change it. |
| `tail` | 3 × number, in m |  | Where the end of the Joint is, in the world or, in Center space, relative to the Center Entity. The engine writes it. |
| `prevTail` | 3 × number, in m |  | Where the end of the Joint was one simulation step earlier, in the same space as Tail. The engine writes it. |
| `rest` | 4 × number |  | The local rotation the Joint returns to. The engine takes it from the Transform while it is all zeros, so set it to zeros to start over from the present pose. |

## With `[plugins."icicle.water"]`

### icicle.Water

Fills the box of its Volume with water that has waves on top. Rigid Bodies float in it and characters swim. The box lies level: it may only be turned around Y. Where two overlap, the higher surface counts. A PostProcess or a FogVolume on the same Entity is what it looks like from under the waves. Brings `icicle.Volume`, `icicle.InheritedVisibility`.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `waveHeight` | number, at least 0, in m | `0.2` | From the deepest trough to the highest crest of all waves together; 0 is a still pond. |
| `waveLength` | number, at least 0.1, in m | `10` | Length of the longest waves; the others are shorter. |
| `waveHeading` | number, in rad |  | Where the waves run, as an Entity that is turned that far around Y looks: 0 is along -Z. |
| `flow` | 2 × number, in m/s |  | The current along X and Z. It takes ripples, foam, bodies and characters with it. |
| `color` | 3 × number, a color | `[0.012, 0.055, 0.06]` | What deep water looks like in white light. |
| `clarity` | number, at least 0.01, in m | `8` | How deep one looks into it: from this deep about a third of the light comes back. |
| `foam` | number, at least 0, in m | `0.4` | How deep the water may be to foam at a shore; 0 is no foam. |
