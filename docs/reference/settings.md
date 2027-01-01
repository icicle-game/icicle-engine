# Plugins in project.icicle

A table turns an Optional Plugin on, and its keys are the options:

```toml
[plugins."icicle.audio"]

[plugins."icicle.physics.jolt"]
maxBodies = 20000
```

The Editor writes these tables in **File ▸ Project Settings…**. Written by a test from the engine itself, do not edit.

## Optional Plugins

### icicle.animation

Plays Animation Clips, blends them in Animation Graphs, and moves skeletons.

### icicle.audio

Plays sounds and music, in 3D space and through a mixer.

### icicle.cutscene

Plays story scenes: shots, what figures do, sounds, texts and events.

### icicle.footIk

Plants a walking character's feet on slopes and steps.

### icicle.logic

Runs small rule graphs on Entities, such as a gate that opens at a score.

### icicle.nav

Finds ways around obstacles and walks Nav Agents along them.

### icicle.net

Lets up to 8 people play one game over a network.

| Option | Value | Default | Meaning |
| --- | --- | --- | --- |
| `ahead` | whole number, 0 to 30 | `8` | How far the game may guess ahead, in ticks of a 60th of a second. What the connection needs beyond that becomes delay. With 0 it waits for all. |
| `leastDelay` | whole number, 0 to 30 | `0` | The fewest ticks until what a player does counts. The later, the less has to be guessed. |
| `mostDelay` | whole number, 1 to 30 | `15` | The most ticks until what a player does counts. On a worse connection it comes late, for that player alone. |

### icicle.particles

Simulates and draws VFX Effects: smoke, sparks, trails and force fields.

| Option | Value | Default | Meaning |
| --- | --- | --- | --- |
| `budget` | whole number, at least 1 |  | The most GPU memory for all particles, in bytes. Without it only the GPU sets a limit. |

### icicle.physics.jolt

Moves rigid bodies, characters and joints, and answers ray casts.

| Option | Value | Default | Meaning |
| --- | --- | --- | --- |
| `substeps` | whole number, at least 1 | `1` | Into how many parts each Step is split. More keeps fast bodies and tall stacks steady, and costs as many times the work. |
| `velocityIterations` | whole number, at least 1 | `8` | How often one Step works out the speeds of touching and joined bodies. More makes stacks and joints firmer, and a Step slower. |
| `interpolate` | true or false | `true` | Draws bodies between their last two Steps, so that they move smoothly at every frame rate. |
| `workerThreads` | `auto` or whole number, at least 0 | `0` | How many more threads a Step uses. auto takes as many as the CPU has to spare. |
| `maxBodies` | whole number, 1 to 8388608 | `10240` | How many bodies there can be at once. Bodies beyond it are not simulated. |
| `maxBodyPairs` | whole number, 1 to 107374182 | `65536` | How many pairs of bodies close to each other one Step can look at. Pairs beyond it pass through each other. |
| `maxContactConstraints` | whole number, 1 to 8521760 | `10240` | How many touching pairs of bodies one Step can keep apart. Pairs beyond it pass through each other. |

### icicle.plants

Grows grass, flowers, bushes and trees on a Terrain, which move in the wind.

### icicle.ragdoll

Lets figures fall limp and get up again.

### icicle.rootMotion

Lets the clips of a figure move its character, so that the feet do not slide.

### icicle.soundOcclusion

Muffles the sounds behind walls and other Colliders.

### icicle.stateTree

Decides what a character does next, from State Tree files.

### icicle.terrain

Shapes ground with hills and valleys by a brush in the Viewport.

### icicle.ui

Draws the Game's menus and HUD, and hands them the input.

### icicle.vrm.materials

Lets the expressions of VRM characters change colors and textures.

### icicle.water

Draws seas, lakes and ponds with waves, in which things float and characters swim.

## Plugins that are always on

They take a table only to be given options.

### icicle.app

The clock and the random numbers of the Game.

| Option | Value | Default | Meaning |
| --- | --- | --- | --- |
| `seed` | whole number, at least 0 | `0` | The same seed gives the same random numbers in every run. |
| `fixedStep` | number, at least 0, in s | `0.016666666666666666` | The time between two runs of Fixed Update, whatever the frame rate. 0 turns Fixed Update off. |
| `maxFixedSteps` | whole number, at least 0 | `4` | How often Fixed Update runs in one frame at most. After a longer frame the Game skips time instead of catching up. |

### icicle.assetResidency

Keeps meshes and textures in GPU memory while something draws them.

| Option | Value | Default | Meaning |
| --- | --- | --- | --- |
| `budgets` | table | `{}` | The most bytes of GPU memory for `geometry`, `textures` and the sprite `atlas`. Without a number textures may take 256 MiB, and the others have no limit. |

### icicle.render

How the picture is drawn while you edit, play and in the published game.

| Option | Value | Default | Meaning |
| --- | --- | --- | --- |
| `upscaler` | `none`, `auto`, `tsr`, `wgsl-fsr`, `wgsl-fsr1` | `"none"` | Draws the 3D picture with fewer pixels, scales it up and smooths its edges. Auto takes the one of the GPU, or TSR without one. Without an upscaler every pixel is drawn and nothing is smoothed. |
| `quality` | `nativeAA`, `ultraQuality`, `quality`, `balanced`, `performance`, `ultraPerformance` | `"quality"` | How large the picture is drawn before it is scaled up. Quality draws two thirds of the width and height, Performance half. Native AA draws every pixel and only smooths the edges. |
| `sharpness` | number, 0 to 1 | `0` | How much the picture is sharpened after it was scaled up. 0 does not sharpen it. |
| `width` | whole number, at least 1 | `1280` | The width of the picture in a run without a window. A window has its own size. |
| `height` | whole number, at least 1 | `720` | The height of the picture in a run without a window. A window has its own size. |
