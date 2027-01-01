# Console Variables

What the command line behind the ` key can change, in the Editor, in a Game started with `icicle desktop`, and in one published with `--dev-console`. A name alone shows the value, a name and a value sets it, and a Game adds its own with `ConsoleVariable` and `ConsoleCommand`. Written by a test from the engine itself, do not edit.

| Variable | Value | Default | Meaning |
| --- | --- | --- | --- |
| `app.paused` | true or false |  | Stops the game; its menus still run. |
| `app.timeScale` | number, at least 0 | `1` | How fast the game runs. |
| `audio.headphones` | true or false |  | Whether the player wears headphones: Spatial sounds then come from ahead, behind, above and below as well, as the shape of a head tells. On loudspeakers that sounds wrong. |
| `audio.master` | number, at least 0 | `1` | Gain of all sound, multiplied into every other bus: 0 is silent, 1 changes nothing. |
| `audio.music` | number, at least 0 | `1` | Gain of the sources on the Music bus, multiplied by Master. |
| `audio.muted` | sum of flags: 1 `master`, 2 `music`, 4 `sfx`, 8 `voice`, 16 `ui` |  | The buses that are silent whatever their gain; Master silences all of them. |
| `audio.sfx` | number, at least 0 | `1` | Gain of the sources on the Sfx bus, multiplied by Master. |
| `audio.ui` | number, at least 0 | `1` | Gain of the sources on the Ui bus, multiplied by Master. |
| `audio.voice` | number, at least 0 | `1` | Gain of the sources on the Voice bus, multiplied by Master. |
| `gi.bounceIntensity` | number, 0 to 2 | `1` | Multiplies the light of every bounce after the first; 0 leaves one bounce. |
| `gi.cascadeRadii` | 3 × number, in m |  | How far each cascade reaches from its middle, the finest first. 0 keeps the value of Preset. The lower presets have fewer cascades and use the first ones. |
| `gi.debugProbeRadius` | number, 0.01 to 2, in m | `0.15` | Radius of the spheres that stand for probes in the View Mode giProbes. |
| `gi.enabled` | true or false |  | Computes the bounced light. Off, indirect light comes only from the sky and from lightmaps. |
| `gi.giIntensity` | number, 0 to 16 | `1` | Multiplies the light that surfaces get from the probes. |
| `gi.hysteresis` | number, 0 to 0.99 | `0.98` | The share of its former light that a probe keeps each frame. Higher is steadier, but follows changes more slowly. |
| `gi.normalBias` | number, 0 to 2 | `0.2` | How far off its surface a point looks the probes up, as a share of their spacing, so that the surface does not block its own light. |
| `gi.preset` | `medium`, `test`, `low`, `high` |  | How much is computed: the number of cascades, of probes and of rays. |
| `gi.relocationEnabled` | true or false | `true` | Moves probes out of walls and away from surfaces. Off, probes inside walls are left out instead. |
| `gi.viewBias` | number, 0 to 2 | `0.1` | How far toward the Camera a point looks the probes up, as a share of their spacing; it adds to NormalBias. |
| `physics.gravity` | 3 × number, in m/s² | `[0, -9.81, 0]` | Acceleration along the axes of the world. Characters feel only the Y of it. |
| `render.aoEnabled` | whole number, 0 to 1 |  | Darkens corners and places where opaque surfaces come close to each other (ambient occlusion). |
| `render.aoIntensity` | number, 0 to 4 | `1` | How strong the darkening is; 0 shows none. |
| `render.aoPower` | number, 0.25 to 8 | `1.5` | Exponent of the darkening: above 1 it gets deeper, below 1 lighter. |
| `render.aoRadius` | number, 0.05 to 10, in m | `0.75` | How far surfaces darken each other, up to 64 pixels of the picture. |
| `render.autoExposure` | whole number, 0 to 1 |  | Adapts the exposure to the average brightness of the picture, in which the middle counts most. |
| `render.autoExposureMaxEv` | number, -12 to 16 | `6` | The brightest average the exposure adapts to, as a power of 2; brighter pictures stay bright. |
| `render.autoExposureMinEv` | number, -12 to 12 | `-4` | The darkest average the exposure adapts to, as a power of 2; darker pictures stay dark. |
| `render.autoExposureSpeedDown` | number, 0.01 to 20 | `1.5` | How fast the exposure adapts when the picture gets darker: at 1 it covers 63 % of the way in a second, at 3 it covers 95 %. |
| `render.autoExposureSpeedUp` | number, 0.01 to 20 | `3` | How fast the exposure adapts when the picture gets brighter: at 1 it covers 63 % of the way in a second, at 3 it covers 95 %. |
| `render.bloomEnabled` | whole number, 0 to 1 |  | Lets bright parts of the picture glow into what is around them. |
| `render.bloomIntensity` | number, 0 to 4 | `0.35` | How strong the glow is; 0 turns it off. |
| `render.bloomKnee` | number, 0 to 1 | `0.5` | How gradually the glow sets in around BloomThreshold, as a share of it; 0 is a sharp limit. |
| `render.bloomThreshold` | number, 0 to 10 | `1` | Brightness after exposure from which a pixel glows. |
| `render.dofAperture` | number, 0.5 to 64 | `2.8` | The f-number of the lens: the smaller, the stronger the blur. |
| `render.dofBlurScale` | number, 0 to 16 | `1` | Multiplies the blur: 1 is that of a full-frame camera with the same field of view, 0 turns it off. |
| `render.dofEnabled` | whole number, 0 to 1 |  | Blurs what is nearer or farther than DofFocusDistance (depth of field). It does nothing for an orthographic Camera. |
| `render.dofFocusDistance` | number, 0.01 to 100000, in m | `10` | Distance at which things are sharp. |
| `render.exposure` | number, -10 to 10 |  | Brightness of the picture in stops: each 1 more doubles it. It also applies on top of AutoExposure. |
| `render.fogAnisotropy` | number, -0.9 to 0.9 | `0.2` | Where fog lights up most: above 0 when looking toward a light, below 0 when looking away from it, at 0 equally. |
| `render.fogColor` | 3 × number, a color | `[0.62, 0.74, 0.88]` | Color of the fog. It stays the same in the dark; FogScattering adds the light of the lights to it. |
| `render.fogDensity` | number, 0 to 1 | `0.015` | Thickness per meter of Exp2 fog, and of Height fog at FogHeight. |
| `render.fogEnd` | number, 0.1 to 10000, in m | `120` | Distance at which Linear fog is at its thickest. |
| `render.fogHeight` | number, -10000 to 10000, in m |  | World height at which Height fog is as thick as FogDensity says; it is thicker below. |
| `render.fogHeightFalloff` | number, 0 to 10 | `0.2` | How fast Height fog thins out upward: at 0.2 it halves every 3.5 meters, at 0 it is the same at all heights. |
| `render.fogMaxOpacity` | number, 0 to 1 | `1` | The largest share of what is behind it that fog hides; at 1 it can hide everything. |
| `render.fogMode` | `none`, `linear`, `exp2`, `height` |  | How the fog that fills the whole Scene thickens. |
| `render.fogScattering` | number, 0 to 10 | `1` | How strongly Height fog lights up in the light of the sun, and of all lights where VolumetricFog reaches. Fog Volumes ignore it. |
| `render.fogStart` | number, 0 to 5000, in m | `20` | Distance at which Linear fog begins. |
| `render.gradeContrast` | number, 0 to 4 | `1` | Contrast around middle gray: 1 changes nothing, 0 makes all brightness the same. |
| `render.gradeHighlights` | 3 × number, a color | `[1, 1, 1]` | Color that the bright parts of the picture are multiplied by; white changes nothing. |
| `render.gradeLutIntensity` | number, 0 to 1 | `1` | How much of the colors of GradeLut is mixed in; 0 turns it off. |
| `render.gradeMidtones` | 3 × number, a color | `[1, 1, 1]` | Color that the parts of medium brightness are multiplied by; white changes nothing. |
| `render.gradeSaturation` | number, 0 to 4 | `1` | Strength of colors: 1 changes nothing, 0 is black and white. |
| `render.gradeShadows` | 3 × number, a color | `[1, 1, 1]` | Color that the dark parts of the picture are multiplied by; white changes nothing. |
| `render.gradeTemperature` | number, -100 to 100 |  | White balance: above 0 the picture gets warmer, below 0 cooler. |
| `render.gradeTint` | number, -100 to 100 |  | White balance: above 0 the picture turns toward magenta, below 0 toward green. |
| `render.motionBlurEnabled` | whole number, 0 to 1 |  | Blurs what moves across the picture along its way, also when only the Camera moves. While game time stands still there is no blur. |
| `render.motionBlurShutter` | number, 0 to 0.1, in s | `0.008333334` | How long the shutter is open, in game time: the longer, the longer the streaks. 0 turns the blur off. |
| `render.renderScale` | number, 0.1 to 1 | `1` | The part of the width and height that is drawn while render.upscaler is not none, in place of render.upscaleQuality. |
| `render.sky.ambientIntensity` | number, 0 to 10 | `1` | Multiplies the ambient light and the reflections of the sky. In the mode Hdri the visible sky too. |
| `render.sky.cloudColor` | 3 × number, a color | `[1, 1, 1]` | Color of the clouds where the sun shines on them. Where they are thick they are as dark as the sky behind them. |
| `render.sky.cloudCover` | number, 0 to 1 |  | How much of the sky is behind clouds, in the modes Procedural and Gradient. 0 is a clear sky. |
| `render.sky.cloudDrift` | 2 × number, in m/s | `[8, 4]` | Where the clouds move, along X and Z. |
| `render.sky.cloudSize` | number, 10 to 10000, in m | `1000` | How far it is from one cloud to the next, when they are 1000 meters up. |
| `render.sky.envRotation` | number, -6.2831855 to 6.2831855, in rad |  | Turns EnvMap around the vertical axis. |
| `render.sky.groundColor` | 3 × number, a color | `[0.14, 0.12, 0.1]` | Color of the sky straight down, and of the ambient light from below. |
| `render.sky.horizonColor` | 3 × number, a color | `[0.62, 0.76, 0.92]` | Color of the sky at the horizon, and of all of it in the mode Solid. |
| `render.sky.mode` | `procedural`, `gradient`, `solid`, `hdri` |  | What the sky looks like. Each mode uses only some of the fields. |
| `render.sky.sunDiscIntensity` | number, 0 to 200 | `20` | Brightness of the sun's disc in the mode Procedural. 0 leaves only the halo around it. |
| `render.sky.sunDiscSize` | number, 0 to 0.5, in rad | `0.02` | Radius of the sun's disc in the mode Procedural. It does not change how soft shadows are. |
| `render.sky.sunHaloIntensity` | number, 0 to 10 | `1` | Brightness of the glow around the sun in the mode Procedural. |
| `render.sky.zenithColor` | 3 × number, a color | `[0.16, 0.34, 0.72]` | Color of the sky straight up. Ambient light from above is the mean of it and HorizonColor. |
| `render.ssilEnabled` | whole number, 0 to 1 |  | Lets what is bright in the picture light the opaque surfaces near it (screen-space indirect light). |
| `render.ssilIntensity` | number, 0 to 8 | `1` | Multiplies that light; 0 turns it off. |
| `render.ssilRadius` | number, 0.05 to 50, in m | `3` | How far surfaces light each other. |
| `render.ssrEnabled` | whole number, 0 to 1 |  | Lets smooth opaque surfaces reflect what the picture shows (screen-space reflections). Where it shows nothing fitting, Reflection Probes and the sky stay. |
| `render.ssrIntensity` | number, 0 to 1 | `1` | How much of these reflections replaces those of Reflection Probes and the sky; 0 turns them off. |
| `render.ssrMaxRoughness` | number, 0 to 1 | `0.6` | Roughness from which surfaces no longer reflect the picture; the reflection fades out over the last quarter below it. |
| `render.ssrThickness` | number, 0.001 to 10, in m | `0.25` | How thick things in the picture count as. A reflected ray that passes farther behind them goes on. |
| `render.sun.castShadows` | whole number, 0 to 1 | `1` | Whether things cast shadows in this light. For lights other than the sun it only counts in a lightmap bake. |
| `render.sun.color` | 3 × number, a color | `[1, 1, 1]` | Color of the light, multiplied by Intensity. |
| `render.sun.intensity` | number, 0 to 1000 | `3` | Brightness of the light: a white surface that faces it shows about a third of this, before exposure. |
| `render.sun.shadowCascades` | whole number, 1 to 4 | `4` | How many shadow maps share ShadowDistance, each for a deeper part of it than the one before. More make near shadows finer; VirtualShadows takes their place. |
| `render.sun.shadowDistance` | number, 1 to 1000, in m | `100` | How far from the Camera shadows show; they fade out over the last tenth. |
| `render.sun.sourceAngle` | number, 0 to 0.5, in rad | `0.0093` | How wide the light looks in the sky. The wider, the softer a shadow gets away from what casts it; 0 makes hard edges. |
| `render.sun.virtualShadows` | whole number, 0 to 1 |  | Draws shadows about as fine as the pixels of the picture at any distance. Only Cameras on the Render Path icicle.deferred do so; others keep cascades. |
| `render.tonemap` | `pbrNeutral`, `aces`, `agx`, `reinhard`, `none` |  | How light of any brightness is brought into the range a display shows. |
| `render.upscaleQuality` | `nativeAA`, `ultraQuality`, `quality`, `balanced`, `performance`, `ultraPerformance` | `"quality"` | How many pixels are drawn while render.upscaler is not none. |
| `render.upscaler` | `auto`, `none`, `tsr`, `wgsl-fsr1`, `wgsl-fsr`, `dlss`, `fsr3`, `fsr4`, `xess`, `directsr`, `metalfx` | `"none"` | What turns fewer drawn pixels into those of the main Window. |
| `render.viewMode` | `lit`, `unlit`, `lighting`, `wireframe`, `litWireframe`, `normals`, `depth`, `instances`, `clusters`, `lod`, `triangles`, `giIrradiance`, `giProbes`, `globalSdf`, `lightmap`, `lightmapDensity`, `motionVectors`, `reactiveMask` |  | What the 3D Views of the main Window show. |
| `render.vignetteIntensity` | number, 0 to 1 |  | How much the picture darkens toward its corners: 0 not at all, 1 to black. |
| `render.vignetteSmoothness` | number, 0.01 to 1 | `0.5` | How far the darkening reaches in from the corners; at 1 it begins in the middle of the picture. |
| `render.volumetricFog` | whole number, 0 to 1 |  | Computes the fog near the Camera so that lights and shadows show in it as shafts. It needs Height fog or a Fog Volume. |
| `render.volumetricFogDistance` | number, 1 to 1000, in m | `64` | How far from the Camera VolumetricFog reaches. Beyond it Fog Volumes do not show; Linear and Exp2 fog only begin there. |
