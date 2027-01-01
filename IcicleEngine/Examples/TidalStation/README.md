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
| G | Toggle the indirect light |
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

Anti-aliasing is off, over several pictures of full size (the default), or over several smaller ones, which is faster. The other rows switch indirect light, ambient occlusion, screen-space reflections, volumetric light, bloom and the FPS overlay. They are the engine's own effects: the game only turns them on and off in the Scene's **Post Process** and **Global Illumination**. The FPS overlay appears during gameplay with the menu closed.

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

The engine draws the station with its own Render Path **3D · Forward+**, so what you see in the Viewport is what the game shows. All of it can be changed in the Inspector:

- **Afternoon** is the sun. **Sky** holds the sky with its clouds, the ambient light, and the picture's exposure, fog, bloom and colors outdoors.
- **River** is the engine's Water. **Spray** and **HallDust** are Fog Volumes over the spillways and in the hall.
- **Rooms** holds the Volumes of the hall, the gallery and the control room, each with its echo and its own exposure, and beside them the Reflection Probes, whose baked surroundings are in `Assets/Station.lighting`. Bake them again with **Bake Reflection Probes** (Ctrl+K) after changing a room, then save the Scene.
- **Lamps** holds all lights indoors. The game turns the six **Status** lights green or red.
- The other eight groups hold the 191 mesh objects. The game and editor load them from eight Blender exports in `Assets/Models`. On first open, allow time for mesh imports. The full scene needs a GPU for interactive use, and about 250 MB of its memory for the meshes alone; with less, distant trees and mountains show fewer details.

What only this station has is in the game:

- `Src/Surfaces.cs` has Shading Models for concrete, weathered metal, cliffs and foam. They say what a surface looks like; the engine lights it as it does its own materials. The Materials in `Assets/Materials` set them up. Lamps, leaves, bark and fabric are the engine's standard material.
- `Src/Panels.cs` has those of the monitors, the lamps on the machines and the water of the spillways. Each goes by the **Number** of its object in the Inspector, 0 for the first machine, so a console, a machine or a spillway can stand anywhere and takes its lights, rotor and foam along.
- `Src/Telemetry.cs` keeps the load of the last minute in the World and paints it into the texture from which the monitors and lamps read. When you look back at a past Step in the editor, they show what they showed then.
- `Src/Layout.cs` defines the walking boundaries, collision areas, bookmarks and tour in metres. Update these when moving walls or equipment: where a visitor can walk and which machine E switches do not follow the objects. Run `checks.run` to check the tour and the controls.
- `Src/Game.cs` handles walking, generator controls and telemetry, and `Src/GraphicsMenu.cs` the menu. `Src/Soundscape.cs` makes the sounds of the machines, the water and the wind, puts them in their places, and plays the switches and the alternating boot recordings. Footfall cadence follows actual distance and speed. The game suppresses steps while airborne and plays one impact on landing.

The source project and exporter are kept in `IcicleEngine/Art/TidalStation` in the engine checkout. Use the script beside the Blender file: the copy inside it is older.

```sh
blender -b IcicleEngine/Art/TidalStation/TidalStation.blend -P IcicleEngine/Art/TidalStation/ExportStation.py -- StationExport
```

The exporter writes the model files and their import settings. Of a `Station.scene` that is in the folder it only replaces the mesh objects. Mesh object names serve as scene IDs. Keep names unique and preserve the rotor pivots and unit properties. The exporter applies object rotations and scales to the mesh data. Each value of the Treatment attribute becomes a part of its own with the Material that the script lists for it, and the vertex paint its color.

## Artwork and recordings

- The Blender project contains the mountain relief, shoreline and folded branches. The foliage atlas maps to individual branches using the SprayUV attribute. The cliff material blends three projections across slopes and vertical faces.
- The boot clips were edited from the CC0 recordings [Concrete boots by sturmankin](https://freesound.org/people/sturmankin/sounds/272253/) and [Steps boots on metal surface by RFCaldas](https://freesound.org/people/RFCaldas/sounds/749711/). Each surface has eight cuts with trimmed starts, fades, equalization and a subtle stereo offset.
- The displacement and packed stone detail texture use [Cliff Side by Poly Haven](https://polyhaven.com/a/cliff_side) under CC0. All meshes are authored for this project.
- The frame counter measures the time between frames over a half-second window.

## Windows desktop

With the .NET 11 SDK installed, select **Publish → Desktop → Self-contained app (Split)** in the editor. Distribute the entire output directory with its executable, DLLs and content pack. Native AOT is also available on a Windows machine with the MSVC toolchain. From a Windows command prompt in the unpacked editor bundle, use the following command for the example.

```bat
icicle.exe publish IcicleEngine\Examples\TidalStation --target desktop --profile split --name TidalStation
```
