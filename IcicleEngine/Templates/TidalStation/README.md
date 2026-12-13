# Tidal Station

Explore a coastal hydroelectric plant in first person. Start on the causeway and follow the marked lane through a 54 m turbine hall. The west door leads to the spillway. The cable gallery at the back of the hall leads to the control room.

## Controls

| Input | Action |
| --- | --- |
| W A S D | Walk |
| Left click, then move mouse | Capture the pointer and look around |
| Escape | Release the pointer |
| Right drag or arrow keys | Look without capturing the pointer |
| Left Shift, left Control, Space | Run, crouch, jump |
| E | Toggle the nearest generator, or the channel in front of you in the control room |
| T | Start the 96-second tour or return to free movement at the current position |
| G | Toggle the indoor indirect light from the baked probe grid |
| R | Return to the causeway |
| 1 to 8 | Causeway, entrance, hall, gallery, control room, spillway, unit 04, reservoir |
| 9 | Inspect the operator chair and console |

## Run

From a checkout, use the editor's **Tidal Station** template or the CLI.

```sh
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- new Station --template tidal-station
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- desktop Station --adapter hardware
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- run Station --script Station/checks.run --adapter software --config 'icicle.render={"width":320,"height":180}'
```

The tour uses the same camera and environmental sound mix as free movement. The final frame returns control to the visitor. Use the Game viewport in the editor for the complete scene. The station uses a project-specific render path and its meshes are generated at runtime. Individual bolts, cables, buildings and terrain are edited in source code.

## Project files

- `Assets/Station.scene` stores the first-person camera. `Src/Game.cs` handles input, inspection and switching generators.
- `Src/Layout.cs` contains the layout in meters, walkable areas, bookmarks and the tour. `checks.run` checks movement, generator control, ambient voices and the clearance of the route at 60 samples per second.
- `Src/Geometry.cs` and `Src/Fittings.cs` build the indexed mesh, including the lettering. `Src/Architecture.cs` assembles the site from the other partial Station definitions.
- `Src/Chairs.cs` builds the curved upholstery, frame, adjustment hardware and casters. The floor uses a local clearance map for soft contact shadows.
- `Src/Valley.cs`, `Src/Canopy.cs` and `Src/Weathering.cs` generate the terrain, spruce boughs, distant tree silhouettes and material variation from fixed seeds.
- `Src/Irradiance.cs` sends the large structural surfaces, their paint and the fixed lamp emissions to the engine lightmap baker. It traces a 21 × 12 × 65 probe grid once when the view is created. Direct lights respond to generator switches. The baked indirect light remains static.
- `Src/Spillway.cs` and `Src/Water.cs` model the water surface and chutes. Depth comes from the terrain height field. Displacement, shading, reflections and foam use the same water level.
- `Src/StationView.cs`, `Src/StationShader.cs` and `Src/Film.cs` implement the Icicle render graph passes. The sun map is static. An eight-sample jitter sequence and depth-checked history smooth edges in motion. The reservoir uses a mirrored view, while reflective metal and wet paving sample the visible image and can lose offscreen reflections.
- `Src/Soundscape.cs` synthesizes the stereo loops, footsteps and control sounds, then plays them through Icicle.Audio.

The project requires a GPU for interactive use. Its geometry and textures are generated on the first rendered frame. No model, font, image or audio downloads are required.
