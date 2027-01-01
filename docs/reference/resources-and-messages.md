# Resources and Messages

Written by a test from the engine itself, do not edit.

## Resources

What a World has one of. Those that hold a C# object have no fields here; the page of their module shows what they do.

### In every Game

#### icicle.AssetResidency

#### icicle.Assets

#### icicle.ConsoleValues

#### icicle.Deferred

#### icicle.Deformer

#### icicle.DevConsole

#### icicle.ExtractedDecals

#### icicle.ExtractedLighting

#### icicle.FixedTime

How often FixedUpdate runs, in which physics and characters move.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `step` | number |  | Seconds of one FixedUpdate. 0 switches FixedUpdate off. |
| `accumulator` | number |  | Seconds that wait for the next FixedUpdate. The engine writes it. |
| `maxSteps` | whole number, at least 0 |  | The most FixedUpdates in one Step. Time beyond that is dropped, so a slow machine does not fall further and further behind. |

#### icicle.ForwardPlus

#### icicle.FramePacing

#### icicle.GameClock

#### icicle.GiRuntime

#### icicle.GlobalIllumination

Light that bounces between surfaces around the Camera, computed while the Game runs, so it follows lights and things that move.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `enabled` | true or false |  | Computes the bounced light. Off, indirect light comes only from the sky and from lightmaps. |
| `preset` | `medium`, `test`, `low`, `high` |  | How much is computed: the number of cascades, of probes and of rays. |
| `giIntensity` | number, 0 to 16 | `1` | Multiplies the light that surfaces get from the probes. |
| `hysteresis` | number, 0 to 0.99 | `0.98` | The share of its former light that a probe keeps each frame. Higher is steadier, but follows changes more slowly. |
| `normalBias` | number, 0 to 2 | `0.2` | How far off its surface a point looks the probes up, as a share of their spacing, so that the surface does not block its own light. |
| `viewBias` | number, 0 to 2 | `0.1` | How far toward the Camera a point looks the probes up, as a share of their spacing; it adds to NormalBias. |
| `bounceIntensity` | number, 0 to 2 | `1` | Multiplies the light of every bounce after the first; 0 leaves one bounce. |
| `relocationEnabled` | true or false | `true` | Moves probes out of walls and away from surfaces. Off, probes inside walls are left out instead. |
| `cascadeRadii` | 3 × number, in m |  | How far each cascade reaches from its middle, the finest first. 0 keeps the value of Preset. The lower presets have fewer cascades and use the first ones. |
| `debugProbeRadius` | number, 0.01 to 2, in m | `0.15` | Radius of the spheres that stand for probes in the View Mode giProbes. |

#### icicle.InputActions

#### icicle.InputFrame

#### icicle.InputState

#### icicle.LaunchPolicy

#### icicle.LightmapGI

How lightmaps and Light Probes are baked, and how what was baked shows.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `enabled` | whole number, 0 to 1 | `1` | Shows baked light. Off, what was baked is kept but not used. |
| `mode` | `baked`, `hybrid`, `realtime` |  | How baked light and real-time GI go together. |
| `bakeDirect` | whole number, 0 to 1 |  | Bakes the direct light of all lights too. Such surfaces then get no direct light while the Game runs, so nothing that moves casts a shadow on them. |
| `bounces` | whole number, 0 to 6 | `2` | How many times a bake follows light from surface to surface, for lightmaps and Light Probes alike. 0 gives the light of the sky with nothing in its way, and that of glowing surfaces. |
| `samples` | whole number, 1 to 512 | `32` | Rays per texel in a bake: more take longer and leave less noise. |
| `texelsPerUnit` | number, 0.25 to 64 | `4` | Texels per meter of surface in a bake. One Entity gets at most a whole atlas. |
| `atlasSize` | whole number, 16 to 2048 | `256` | Texels along each side of an atlas; a bake makes as many atlases as it needs. |
| `intensity` | number, 0 to 16 | `1` | Multiplies all baked light, without a new bake. |
| `probeSpacing` | number, 0.25 to 64, in m | `2` | Distance between the baked Light Probes, which light what has no lightmap. A Lightmap Importance Volume can ask for another one. |
| `maxRange` | number, 1 to 64 | `16` | The brightest light a bake keeps; what is brighter is cut off. A larger value keeps bright spots and shows dark places in coarser steps. |
| `lighting` | `icicle.bakedLighting` Asset |  | The file with the baked Light Probes. The lightmap bake writes it. |
| `probes` | whole number, at least 0 |  | The name of the Light Probes in that file; 0 without any. The lightmap bake writes it. |

#### icicle.LightmapRuntime

#### icicle.LocalPlayer

#### icicle.MeshExtract

#### icicle.Path2d

#### icicle.RedrawRequest

#### icicle.ReflectionProbeRuntime

#### icicle.RenderHidden

#### icicle.RenderViews

#### icicle.Renderer

#### icicle.Rng

The random numbers of the game: the same seed gives the same ones.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `state` | whole number, at least 0 |  | The seed the game was started with. |
| `s` | 8 × whole number, at least 0 |  | Where the sequence of random numbers is. |

#### icicle.SceneLighting

#### icicle.ScreenMessages

#### icicle.SortingLayers

#### icicle.SpritePool

#### icicle.StartData

#### icicle.StepNumber

#### icicle.StepSource

#### icicle.Storage

#### icicle.Time

The clock of the game. The engine writes it.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `dt` | number |  | Seconds that the running Schedule moves the game on: the time since the last Step, or the fixed timestep in FixedUpdate. |
| `elapsed` | number |  | Seconds the game has run, without pauses. |
| `frame` | whole number, at least 0 |  | How many Steps the game has run. |

#### icicle.VolumeOverlapState

#### icicle.WorldStreamingConfig

Whether World Streaming runs, and how much it does at a time.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `enabled` | true or false | `true` | Off, no SubScene loads or unloads any more; what is there stays. |
| `maxConcurrentLoads` | whole number, at least 1 | `4` | How many Scenes are read at the same time; the others wait. |
| `maxSpawnEntitiesPerStep` | whole number, at least 1 | `64` | How many Entities of loaded Scenes are spawned in one Step. Fewer keep the Step short, and a Scene takes longer to appear. |
| `maxDespawnEntitiesPerStep` | whole number, at least 1 | `128` | How many Entities of unloading Scenes are despawned in one Step. |
| `editModeStream` | true or false |  | Whether distance counts in Edit Mode as well. Off, only a SubScene with Pin is loaded there. |

#### icicle.WorldStreamingRuntime

#### icicle.tiles.sprites

### With `[plugins."icicle.animation"]`

#### icicle.FixedAnimation

#### icicle.RestPoses

### With `[plugins."icicle.audio"]`

#### icicle.AudioMixer

How loud each audio bus is, for the whole game.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `master` | number, at least 0 | `1` | Gain of all sound, multiplied into every other bus: 0 is silent, 1 changes nothing. |
| `music` | number, at least 0 | `1` | Gain of the sources on the Music bus, multiplied by Master. |
| `sfx` | number, at least 0 | `1` | Gain of the sources on the Sfx bus, multiplied by Master. |
| `voice` | number, at least 0 | `1` | Gain of the sources on the Voice bus, multiplied by Master. |
| `ui` | number, at least 0 | `1` | Gain of the sources on the Ui bus, multiplied by Master. |
| `muted` | sum of flags: 1 `master`, 2 `music`, 4 `sfx`, 8 `voice`, 16 `ui` |  | The buses that are silent whatever their gain; Master silences all of them. |
| `headphones` | true or false |  | Whether the player wears headphones: Spatial sounds then come from ahead, behind, above and below as well, as the shape of a head tells. On loudspeakers that sounds wrong. |

#### icicle.AudioRuntime

### With `[plugins."icicle.cutscene"]`

#### icicle.CutsceneNow

What the Cutscenes show now, for the Systems of the game that stand back for them and for the one that draws the text.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `playing` | true or false |  | Whether a Cutscene is on, playing or paused. |
| `text` | text |  | The line that is said now, as written in the file: often a key of the game's .locale. Empty when nobody speaks. |
| `speaker` | text |  | Who says it, as written in the file; empty when the file does not tell. |

#### icicle.Cutscenes

### With `[plugins."icicle.nav"]`

#### icicle.NavMesh

### With `[plugins."icicle.net"]`

#### icicle.net.LocalInput

#### icicle.net.Session

### With `[plugins."icicle.particles"]`

#### icicle.ParticleRuntime

### With `[plugins."icicle.physics.jolt"]`

#### icicle.Gravity

The acceleration that pulls dynamic bodies and characters everywhere.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `value` | 3 × number, in m/s² | `[0, -9.81, 0]` | Acceleration along the axes of the world. Characters feel only the Y of it. |

#### icicle.PhysicsQueries

#### icicle.PhysicsSettings

How exactly the physics is worked out.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `collisionSteps` | whole number, at least 0 | `1` | In how many parts each FixedUpdate moves the bodies, at least 1. More of them keep fast bodies, piles and joints steadier and cost as much more time. |

#### icicle.PhysicsWorld

#### icicle.physics.SyncState

#### icicle.tiles.colliders

### With `[plugins."icicle.plants"]`

#### icicle.movingAir

#### icicle.plants.drawing

#### icicle.plants.trunks

### With `[plugins."icicle.ragdoll"]`

#### icicle.ragdoll.figures

### With `[plugins."icicle.soundOcclusion"]`

#### icicle.SoundOcclusion

Which Colliders muffle the Spatial sounds behind them.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `layerMask` | whole number, at least 0 | `4294967295` | Bits of the Layers of the Colliders that muffle a sound. Without the Layer of the characters, one that walks past does not. Sensors never do. |

### With `[plugins."icicle.stateTree"]`

#### icicle.StateTrees

### With `[plugins."icicle.terrain"]`

#### icicle.terrain.ground

### With `[plugins."icicle.ui"]`

#### icicle.UiRuntime

### With `[plugins."icicle.water"]`

#### icicle.VolumesAtCamera

#### icicle.water.surface

#### icicle.water.told

## Messages

What one System tells others.

### In every Game

#### icicle.AssetEvent

Sent when an Asset has loaded, reloaded, failed or been released. In a game of several players, a System that all of them have hears only of what has happened for all.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `asset` | whole number, at least 0 |  | Handle of the Asset, the number that an Asset field of a Component holds. |
| `event` | `loaded`, `failed`, `reloaded`, `released` |  | What happened to it. |

#### icicle.VolumeEntered

Sent in the Step in which a VolumeTarget comes into a TriggerVolume.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `volume` | Entity |  | The Entity with the TriggerVolume. |
| `target` | Entity |  | The Entity that came in. |
| `channel` | whole number, at least 0 |  | The Channel of the Volume, to tell triggers apart. |

#### icicle.VolumeExited

Sent when a VolumeTarget leaves a TriggerVolume, or when either of them is switched off or gone.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `volume` | Entity |  | The Entity with the TriggerVolume; it may no longer exist. |
| `target` | Entity |  | The Entity that left; it may no longer exist. |
| `channel` | whole number, at least 0 |  | The Channel that the Volume had while the Entity was inside, to tell triggers apart. |

#### icicle.VolumeHazard

Sent in every Step for each VolumeTarget inside a KillVolume.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `volume` | Entity |  | The Entity with the KillVolume. |
| `target` | Entity |  | The Entity that is inside. |
| `damage` | number |  | Damage for this Step alone; 0 when lethal. |
| `lethal` | whole number, at least 0 |  | 1 when the Volume kills at once, because its DamagePerSecond is 0; otherwise 0. |

#### icicle.VolumeStayed

Sent in every Step after the first in which a VolumeTarget is still inside a TriggerVolume.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `volume` | Entity |  | The Entity with the TriggerVolume. |
| `target` | Entity |  | The Entity that is inside. |
| `channel` | whole number, at least 0 |  | The Channel of the Volume, to tell triggers apart. |

### With `[plugins."icicle.animation"]`

#### icicle.AnimationEvent

Playback passed an event placed in an Animation Clip. A slot or layer at weight 0 sends none.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `player` | Entity |  | The Entity with the AnimationPlayer or AnimationLayers that plays the clip. |
| `clip` | `icicle.animationClip` Asset |  | The Animation Clip that holds the event. |
| `slot` | whole number, at least 0 |  | Index of the slot that plays the clip, from 0 to 3 within its Layer. |
| `layer` | whole number, at least 0 |  | 0 for a slot of the AnimationPlayer, 1 to 3 for the layers of AnimationLayers, 4 for a clip that a Cutscene plays. |
| `time` | number |  | Where the event is in the clip, in seconds. |
| `name` | text |  | Name of the event, as written in the clip. |
| `payload` | text |  | Free text of the event, as written in the clip; empty when it has none. |
| `value` | number |  | Number of the event, as written in the clip; 0 when it has none. |

#### icicle.AnimationFinished

A slot of an AnimationPlayer in Once mode reached the end of its clip, or its beginning when it plays backwards. Slots of AnimationLayers send none.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `player` | Entity |  | The Entity with the AnimationPlayer. |
| `slot` | whole number, at least 0 |  | Index of the slot that ended, from 0 to 3. |

### With `[plugins."icicle.audio"]`

#### icicle.AudioFinished

A non-looping icicle.AudioSource reached the end of its clip.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` | Entity |  | The Entity whose AudioSource ended. |
| `clip` | `icicle.audio` Asset |  | The audio clip that ended. |

#### icicle.PlaySound

Send it to play a sound once: a click, a coin, a hit. With a Position it is heard from there, and without one it is as loud everywhere. Nothing is left to stop. An Entity with an AudioSource plays a sound that moves with it, in a loop, or until it is told to stop.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `clip` | `icicle.audio` Asset |  | The sound. |
| `bus` | `master`, `music`, `sfx`, `voice`, `ui` | `"sfx"` | The bus of the mixer it goes through. |
| `gain` | number, at least 0 | `1` | How loud: 1 is as recorded. |
| `pitch` | number, 0.01 to 16 | `1` | How fast and how high: 2 is an octave up. |
| `spatial` | true or false |  | Whether it is heard from Position: panned, and quieter with distance. |
| `position` | 3 × number, in m |  | Where a Spatial sound is. It stays there. |
| `refDistance` | number, at least 0.001, in m | `1` | Up to this distance from the ears a Spatial sound is at full loudness. |
| `maxDistance` | number, at least 0.001, in m | `50` | From this distance on a Spatial sound is silent. |

### With `[plugins."icicle.cutscene"]`

#### icicle.CutsceneEvent

A Cutscene came to an event of its file. Each is sent once, also when it was skipped.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `cutscene` | Entity |  | The Entity with the Cutscene. |
| `name` | text |  | Name of the event, as written in the file. |
| `payload` | text |  | Free text of the event; empty when it has none. |
| `value` | number |  | Number of the event; 0 when it has none. |
| `skipped` | true or false |  | Whether the player never saw that second. What the event changes has to happen all the same; what is only for show can be left out. |

#### icicle.CutsceneFinished

A Cutscene is over. One that is given up sends none.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `cutscene` | Entity |  | The Entity with the Cutscene. |
| `skipped` | true or false |  | Whether it jumped to the end. |

#### icicle.PlayCutscene

Starts a Cutscene from its beginning, also one that is on.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `cutscene` | Entity |  | The Entity with the Cutscene. |

#### icicle.SkipCutscene

Jumps to the end of a Cutscene: every event that has not come yet is sent, and keys and marks are as at its last second.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `cutscene` | Entity |  | The Entity with the Cutscene; without one, all that are on are skipped. |

### With `[plugins."icicle.particles"]`

#### icicle.EmitParticles

Send it to have a ParticleSystem emit particles at once, on top of those that its effect emits: the sparks of a hit, a splash.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `system` | Entity |  | The Entity with the ParticleSystem. |
| `emitter` | text |  | The name of an Emitter in the effect; empty for every one. |
| `count` | whole number, at least 0 |  | How many particles each Emitter adds. |

### With `[plugins."icicle.physics.jolt"]`

#### icicle.CollisionEnded

Sent when two Colliders that sent CollisionStarted stop touching, or when one of their bodies goes away.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `a` | Entity |  | The Entity with the lower id of the two; it may no longer exist. |
| `b` | Entity |  | The other Entity; it may no longer exist. |
| `flags` | whole number, at least 0 |  | The flags of both Colliders together: 1 when one is a sensor, 2 when one reports events, 3 for both. |

#### icicle.CollisionStarted

Sent when two Colliders begin to touch, one of which is a sensor or has the events flag. Character controllers send none.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `a` | Entity |  | The Entity with the lower id of the two. |
| `b` | Entity |  | The other Entity. |
| `point` | 3 × number |  | Where they touch, in the world. |
| `normal` | 3 × number |  | Direction from A to B at that point, of length 1. |
| `flags` | whole number, at least 0 |  | The flags of both Colliders together: 1 when one is a sensor, 2 when one reports events, 3 for both. |

#### icicle.SensorEntered

Sent when a body comes into a sensor, a Collider or Collider2D with the sensor flag. Character controllers set off none.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `a` | Entity |  | The Entity with the lower id of the two. |
| `b` | Entity |  | The Entity of the two that is not A. |
| `sensor` | Entity |  | The Entity with the sensor; A when both are sensors. |
| `other` | Entity |  | The Entity that came into it. |
| `point` | 3 × number |  | Where they touch, in the world. |
| `normal` | 3 × number |  | Direction from A to B at that point, of length 1. |
| `flags` | whole number, at least 0 |  | The flags of both Colliders together: 1 for the sensor, and 2 more when one also reports events. |

#### icicle.SensorExited

Sent when a body leaves a sensor, or when one of the two goes away.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `a` | Entity |  | The Entity with the lower id of the two; it may no longer exist. |
| `b` | Entity |  | The Entity of the two that is not A; it may no longer exist. |
| `sensor` | Entity |  | The Entity with the sensor; A when both are sensors. |
| `other` | Entity |  | The Entity that left it. |
| `flags` | whole number, at least 0 |  | The flags of both Colliders together: 1 for the sensor, and 2 more when one also reports events. |

### With `[plugins."icicle.stateTree"]`

#### icicle.StateTreeEvent

Something that happened to an Entity, for its tree to act on. One that no transition waits for now is forgotten.

| Field | Value | Default | Meaning |
| --- | --- | --- | --- |
| `entity` | Entity |  | The Entity whose State Tree gets the event. |
| `name` | text |  | Name of the event, which a transition waits for with on; at most 32 bytes. |
