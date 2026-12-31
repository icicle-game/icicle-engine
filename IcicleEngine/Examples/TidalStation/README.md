# Tidal Station

Explore a coastal hydroelectric plant in first person. Start on the causeway and follow the marked lane through a 54 m turbine hall. The west door leads to the spillway. The cable gallery at the back of the hall leads to the control room.

## Controls

| Input | Action |
| --- | --- |
| W A S D | Walk |
| Left click, then move mouse | Capture the pointer and look around |
| Escape or F1 | Release the pointer and open graphics settings, or return to the game |
| Right drag or arrow keys | Look without capturing the pointer |
| Left Shift, left Control, Space | Run, crouch, jump |
| E | Toggle the nearest generator, or the channel in front of you in the control room |
| T | Start the 96-second tour or return to free movement at the current position |
| G | Toggle the indoor indirect light from the baked probe grid |
| F3 | Toggle the frame rate at the upper left. It starts visible in packaged games except on Android |
| R | Return to the causeway |
| 1 to 8 | Causeway, entrance, hall, gallery, control room, spillway, unit 04, reservoir |
| 9 | Inspect the operator chair and console |
| 0 | Read unit 03 at the control desk. Use E to stop and restart it |

## Android touch controls

Drag anywhere on the left half to move. Drag farther to run and lift your finger to stop. Swipe on the right half to look around, including while moving. Both portrait and landscape are supported.

- Tap the jumping figure to jump. Tap the crouching figure to crouch and tap it again to stand.
- Near a generator or at the control desk, tap **停止** or **启动** to switch the indicated unit off or on.
- The top-right toolbar contains Home, Camera, Play and Settings. Home returns to the causeway. Camera cycles through ten viewpoints. Play starts the tour and changes to Stop so you can resume walking.
- Tap the gear to adjust graphics or show the frame rate, then **返回游戏** to save and return.

## Graphics settings

Press **Esc** or **F1** to open the Chinese graphics panel. Click a setting or use Up and Down to select it, Left and Right to change it, and Enter or Space to toggle it. Press **R** in the panel to restore defaults. The camera stops while you adjust the live preview. Close the panel to save preferences in player storage. Click the scene to capture the pointer again.

Choose Off, Spatial or Temporal anti-aliasing. Temporal is the default and accumulates subpixel samples on a stable output grid. Spatial smooths the current frame only. The other controls toggle indirect light, ambient occlusion, screen-space reflections, reflected scenery in water, volumetric light, bloom and the FPS overlay. The FPS overlay appears during gameplay with the menu closed.

In published desktop and Android builds, select **ECS 线程** to cycle through Auto, Single and 2, 4, 6 or 8 ECS workers. Restart the game to apply the saved preference. Desktop launch arguments such as `--executor parallel --threads 4` take precedence over `runtime.toml`, which takes precedence over the saved preference. Reset restores Auto.

## Run

From a checkout, pick **Tidal Station** under **Examples** on the editor's start screen or use the CLI.

```sh
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- new Station --example tidal-station
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- desktop Station --adapter hardware
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- run Station --script Station/checks.run --adapter software --config 'icicle.render={"width":320,"height":180}'
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- run Station --script Station/touch.run --adapter software --config 'icicle.render={"width":320,"height":180}'
```

The 96-second tour uses the same camera and sounds as free movement. The visitor starts on foot. Hold W to follow the center lane through the hall and cable gallery to the consoles. Each powered machine has an animated cooling fan. Cutting power changes the indicators, and lets the fan coast down, and its hum sinks with it. The six displays show simulated power, fan speed, flow and one minute of load history.

## Scene and artwork

Expand the first eight groups in `Assets/Station.scene` to edit the 192 mesh objects. The ninth, **Rooms**, holds the Volumes that give the hall, the gallery and the control room their echo and keep the sounds of the others out. The game and editor load eight Blender exports from `Assets/Models`. The full scene needs a GPU for interactive use. On first open, allow time for mesh imports.

Use **Perspective → Lit** in Scene to preview the same indirect light, sky, water, shadows and instruments as Game. Moving a mesh refreshes its vertices and shadow maps. The indirect probes are static. Reopen the saved project to rebake them after structural edits. Orthographic views, hiding or isolating objects, wireframe, normals and depth use the standard inspection renderer.

**Triangles**, **Clusters** and **Level of Detail** inspect the engine's virtual geometry using the visibility buffer. The station's custom Lit pass draws the source mesh at full detail. The LOD palette shows the levels selected by the engine for the inspection camera. Green is level 0, cyan is 1, yellow is 2, orange is 3, red is 4 and purple is 5 or above. Black marks the background.

The source project and exporter are kept in `IcicleEngine/Art/TidalStation` in the engine checkout. The Blender file also contains a copy of the script. Export into a temporary folder before merging any edits made in the editor.

```sh
blender -b IcicleEngine/Art/TidalStation/TidalStation.blend -P IcicleEngine/Art/TidalStation/ExportStation.py -- StationExport
```

The exporter writes the model files, their import settings and the scene. Keep the PNGs, audio folder and their import settings in the project. Mesh object names serve as scene IDs. Keep names unique and preserve the rotor pivots and unit properties. The exporter applies object rotations and scales to the mesh data. Vertex paint and the Treatment and Depth attributes drive the material shader. Model imports keep all leaf clusters resident so that the camera and the probe baker use the same geometry.

- `Src/Layout.cs` defines the walking boundaries, collision areas, bookmarks and tour in metres. Update these when moving walls or equipment. Run `checks.run` to check the tour, controls, visibility and inspection paths.
- `Src/Geometry.cs` reads the scene meshes. `Src/Irradiance.cs` traces a static 21 × 12 × 65 probe grid from the structural geometry. The sun maps and bounced lighting stay fixed during play.
- `Src/StationView.cs`, `Src/StationShader.cs` and `Src/Film.cs` render the site, instrumentation, shadows and reflections. `Src/Weathering.cs` supplies surface noise. `Src/Water.cs` animates waves, absorption, foam and the spillway.
- `Src/Game.cs` handles walking, generator controls and telemetry. `Src/Soundscape.cs` makes the sounds of the machines, the water and the wind, puts them in their places, and plays the switches and the alternating boot recordings. Footfall cadence follows actual distance and speed. The game suppresses steps while airborne and plays one impact on landing.

## Artwork and recordings

- The Blender project contains the mountain relief, shoreline and folded branches. The foliage atlas maps to individual branches using the SprayUV attribute. The cliff material blends three projections across slopes and vertical faces.
- The boot clips were edited from the CC0 recordings [Concrete boots by sturmankin](https://freesound.org/people/sturmankin/sounds/272253/) and [Steps boots on metal surface by RFCaldas](https://freesound.org/people/RFCaldas/sounds/749711/). Each surface has eight cuts with trimmed starts, fades, equalization and a subtle stereo offset.
- The displacement and packed stone detail texture use [Cliff Side by Poly Haven](https://polyhaven.com/a/cliff_side) under CC0. All meshes are authored for this project.
- The frame counter measures time between rendered game frames over a half-second window. It is independent of the simulation time step and the video recording rate.

## Windows desktop

With the .NET 11 SDK installed, select **Publish → Desktop → Self-contained app (Split)** in the editor. Distribute the entire output directory with its executable, DLLs and content pack. Native AOT is also available on a Windows machine with the MSVC toolchain. From a Windows command prompt in the unpacked editor bundle, use the following command for the example.

```bat
icicle.exe publish IcicleEngine\Examples\TidalStation --target desktop --profile split --name TidalStation
```
