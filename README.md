<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/logo-dark.svg">
    <img src="docs/images/logo-light.svg" alt="Icicle Engine" height="96">
  </picture>
</h1>

**English** | [简体中文](README.zh-CN.md)

**A deterministic, WebGPU-native, AI-inspectable 3D & 2D game engine built on .NET 11 (C#) for Native Desktop (Vulkan / `wgpu-native`, NativeAOT), Web (`.NET 11 browser-wasm` + `navigator.gpu`), and Mobile project exports (Android Vulkan / iOS Metal).**

Icicle Engine combines a pure managed data-oriented ECS core, GPU-driven WebGPU Forward+ and Deferred (Visibility Buffer) rendering, cross-platform bit-exact deterministic `JoltPhysics v5.7.0` (Native + SIMD128 WASM) and pure C# 2.5D NavMesh, pure C# glTF/GLB/VRM & image/SDF/ClusterDAG importers, cross-platform spatial audio, a self-hosted GPU Editor (`12` dockable panels, `258` commands, `2,311` `en-US` / `zh-CN` i18n keys), and a first-class JSON-RPC 2.0 Inspection Protocol & zero-dependency MCP server.

![Icicle Engine Editor — Tidal Station in Glacier dark theme](docs/images/editor-glacier-en.webp)

---

## Self-Hosted GPU Editor

The Editor (`Icicle.Editor`) is built on Icicle's retained GPU UI (`Icicle.UI`) and talks to the running engine strictly over JSON-RPC 2.0 with **zero direct dependency on `Icicle.Render`**. It ships with 4 WCAG-checked Oklch themes (`Glacier`, `Glacier Light`, `Basalt`, `Glacier Contrast`), a live Theme Editor, visual **VFX Graph** and **Animation Graph** editors, built-in `en-US` / `zh-CN` localization, and deterministic headless screenshots (`icicle editor-shot`).

| Glacier Light Theme (`Tidal Station`) | Live Oklch Theme Editor & WCAG Audit (`Basalt`) |
| :---: | :---: |
| ![Glacier Light theme](docs/images/editor-glacier-light-en.webp) | ![Basalt theme and live Oklch Theme Editor](docs/images/editor-theme-editor-en.webp) |
| **VFX Graph Editor (`Particles`)** | **Animation Graph Editor (`CharacterRig`)** |
| ![VFX Graph visual node editor](docs/images/editor-vfx-graph-en.webp) | ![Animation Graph state machine and blend tree editor](docs/images/editor-anim-graph-en.webp) |

---

## Minimal Native Boundary

All other CPU algorithms live in memory-safe, pure managed `.NET 11` C# with **zero third-party runtime NuGet packages**. Only **four** tightly bounded native subsystems sit in `IcicleEngine/Native/`:

| Subsystem | Desktop (`IcicleEngine/Native/Build/`) | Web (`browser-wasm`) |
| --- | --- | --- |
| **WebGPU** | `libwgpu_native` (direct `wgpu-native` C ABI via `[LibraryImport]`) | Browser `navigator.gpu` via `icicle-browser.js` (`[JSImport]`) |
| **Window / Audio / Upscaler SDK** | `libicicle_desktop` (GLFW 3.4 + miniaudio 0.11.26 with its bundled stb_vorbis 1.22 Ogg Vorbis decoder + Vulkan upscaler probe) | DOM / Web Audio API / WGSL TSR & FSR |
| **Text Shaping & Rasterization** | `libicicle_text` (FreeType 2.15.0 + HarfBuzz 15.1.0, `itx_*` exports) | On-demand `IcicleEngine/Native/Wasm/icicle-text.wasm` (`14` `itx_*` exports) |
| **Rigid-Body & Character Physics** | On-demand `libicicle_jolt` (`JoltPhysics v5.7.0`, MIT, `CROSS_PLATFORM_DETERMINISTIC`, `35` `ij_*` exports) | On-demand `IcicleEngine/Native/Wasm/icicle-jolt.wasm` (SIMD128, `~140 KiB` `.br`, bit-exact with Native) |

Everything else — ECS, TOML 1.0, WESL shader linker, Forward+/VisBuffer/VFX/DDGI/Lightmap/TSR/FSR, 2.5D NavMesh + SSFA, PNG/JPEG/Mipmap/Mesh SDF/MikkTSpace/Meshoptimizer/glTF/VRM importers, GPU UI, Editor, CLI, and MCP — is **100% pure C#**.

---

## Quick Start

### Prerequisites

- **.NET 11 SDK** (`11.0.100`, pinned in `IcicleEngine/global.json`)
- WebAssembly workloads (for `--target web` / `Icicle.WebRunner`): `dotnet workload install wasm-tools wasm-experimental`
- For building native libraries on Linux/macOS/Windows: CMake, C++20 compiler, git, Rust toolchain (`cargo`), and Vulkan drivers (`mesa-vulkan-drivers` for headless software `llvmpipe`).
- For the tests: Node.js 22 or later (`node` on the `PATH`), which runs `icicle-browser.js`.

### Build Native Libraries & Verify Solution

```bash
./IcicleEngine/Scripts/BuildNative.sh
dotnet build IcicleEngine/IcicleEngine.slnx -c Release
ICICLE_CHECK_BOUNDARIES=1 dotnet test IcicleEngine/IcicleEngine.slnx -v minimal
```

### Examples

Examples are finished projects that show what the engine does. Copy one with `new <dir> --example <name>` and change it. [Examples](docs/examples.md) says what each of them shows. Every example ships with a deterministic `checks.run`.

```bash
# Tidal Station: first-person coastal hydroelectric plant with real-time GI, water, and fog (press T for the 96-second tour)
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- new Station --example tidal-station
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- desktop Station --adapter hardware

# Lantern Trail: two-level collection game with input recording & parallel replay
dotnet run --project IcicleEngine/Src/Icicle.Cli -- new Trail --example lantern-trail
dotnet run --project IcicleEngine/Src/Icicle.Cli -- desktop Trail --record attempt.run
dotnet run --project IcicleEngine/Src/Icicle.Cli -- run Trail --script attempt.run --executor parallel --threads 2

# Cliff Gate: a painted valley, pressure plates, and typed logic graph rules
dotnet run --project IcicleEngine/Src/Icicle.Cli -- new Pass --example cliff-gate
dotnet run --project IcicleEngine/Src/Icicle.Cli -- run Pass --script Pass/checks.run --shot 11:Open --shot 15:Raised --shot 19:Undo

# Lake Lights: two skaters with a string of lights between them, over a network
dotnet run --project IcicleEngine/Src/Icicle.Cli -- new Lake --example lake-lights
dotnet run --project IcicleEngine/Src/Icicle.Cli -- relay                    # both players join at ws://127.0.0.1:7777
dotnet run --project IcicleEngine/Src/Icicle.Cli -- desktop Lake --adapter hardware

# Night Watch: a guard whose rounds, chases, and searches are decided by a State Tree
dotnet run --project IcicleEngine/Src/Icicle.Cli -- new Watch --example night-watch
dotnet run --project IcicleEngine/Src/Icicle.Cli -- desktop Watch

# Dawn Cloister: volumetric fog, page-based shadows, screen-space light, decals, and layered materials in one scene
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- new Cloister --example dawn-cloister
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- desktop Cloister --adapter hardware
```

- **[Tidal Station](IcicleEngine/Examples/TidalStation/README.md)**: explore the causeway, turbine hall, spillway, and control room in first person (`WASD` to move, `T` for the 96-second tour, `Esc`/`F1` for live graphics settings).
- **Star Catch** (`star-catch`): the game of the [tutorial](docs/tutorial/star-catch.md). Catch falling stars with a basket.
- **Lantern Trail**: use arrow keys or a gamepad to collect lights and reach the lighthouse.
- **Lake Lights** (`lake-lights`): sweep up the sparks on the lake and light the tree before time runs out (`WASD`, `Space` draws the string in). Two meet in a room by a word; alone, a lantern holds the other end.
- **Cliff Gate**: open the gate after two visits to the pressure plates (`Left`/`Right` to move, `Space` to raise a hill).
- **Night Watch**: steal the relic and bring it back to the green mat without being caught (`WASD`, arrow keys, or a gamepad stick). Select the guard in the Editor while playing to see which states are active and why they changed.
- **Dawn Cloister**: six views, each about one group of effects (`Left`/`Right` or `1` to `6`). `Space` turns all of them off to compare, and `` ` `` opens the Dev Console to change them one by one.
- **Feature Gallery** (`feature-gallery`): eleven halls, each about one feature: real-time GI, virtual geometry, particles, reflections, toon shading, animation, world streaming, UI in the world, a ragdoll, water, and a meadow in the wind.
- **Benchmark** (`benchmark`): six stress loads in four tiers. `Left`/`Right` changes the load, `Up`/`Down` the tier.
- **Crowd**, **Physics Pile**, **Orrery**, **Swarm**: thousands of animated characters, rigid bodies, nested entities, and sprites.

### Choose the Plugins of a Project

`project.icicle` lists the optional Plugins of a Project: animation, audio, cutscenes, foot IK, logic graphs, navigation, particles, physics, plants, ragdolls, Root Motion, several players, sound occlusion, State Trees, terrain, UI, VRM materials, and water. A Plugin is on when it has a table, and the keys of the table are its options. The Editor, the CLI, and the published game all follow this list, and a release carries only what the list needs.

```toml
[plugins."icicle.animation"]

[plugins."icicle.physics.jolt"]
workerThreads = 2
```

In the Editor, use **File → Project Settings…**. [Optional Plugins](docs/concepts/plugins.md) has the details (in Chinese).

### Create, Run, Edit, Benchmark, and Publish a Project

```bash
# Create a new project from a template: empty, 3d, 2d, first-person, third-person, or platformer
dotnet run --project IcicleEngine/Src/Icicle.Cli -- new my-game --template 3d

# Open the self-hosted GPU Editor (omit dir for the Start Screen)
dotnet run --project IcicleEngine/Src/Icicle.Cli -- editor my-game

# Headless Editor over HTTP JSON-RPC (/__icicle/rpc/editor)
dotnet run --project IcicleEngine/Src/Icicle.Cli -- editor my-game --serve --http 127.0.0.1:0

# Capture headless Editor screenshots across themes, locales, and UI states
dotnet run --project IcicleEngine/Src/Icicle.Cli -- editor-shot my-game --out shots --theme glacier,glacier-light --locale en-US,zh-CN

# Run a project directly in a native desktop window
dotnet run --project IcicleEngine/Src/Icicle.Cli -- desktop my-game

# Run a headless deterministic script with GPU screenshots
dotnet run --project IcicleEngine/Src/Icicle.Cli -- run IcicleEngine/Examples/FeatureGallery --script IcicleEngine/Examples/FeatureGallery/checks.run

# Run zero-dependency micro-benchmarks (22 cases) or the loads of the Benchmark example (smoke|heavy|extreme)
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- bench --suite all --tier extreme --markdown bench-micro.md
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- bench --stress all --tier extreme --adapter hardware --pass-timing --markdown bench-gpu.md

# Publish standalone Desktop (NativeAOT or Split), full-AOT Web, or export native Android / iOS projects
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --target desktop --profile aot
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --target desktop --profile split
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --target web
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --target android
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --target ios

# Let players open the Dev Console with ` in the published game (off by default)
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --dev-console

# Publish without the logo and the name of the engine while the game starts
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --no-splash

# Build an incremental diff or selective .icpak patch (64-bit UTC Unix ms build timestamp by default; code is packaged per .dll assembly; a NativeAOT or Web release takes --assets-only alone)
dotnet run --project IcicleEngine/Src/Icicle.Cli -- patch my-game --base my-game/release/my-game-linux-x64 --out patches
dotnet run --project IcicleEngine/Src/Icicle.Cli -- patch my-game --out patches --asset Assets/UI/ --assembly my-game.Game.dll

# Preview a published Web bundle with COOP/COEP headers & Brotli/Gzip negotiation
dotnet run --project IcicleEngine/Src/Icicle.Cli -- preview my-game/release/my-game-web
```

### Connect an AI Agent via MCP

```bash
# Launch a project directly under MCP (stdio, attached service on the single `icicle` executable)
dotnet run --project IcicleEngine/Src/Icicle.Cli -- mcp my-game

# Or attach to a running Editor, or a Desktop App started with --http
dotnet run --project IcicleEngine/Src/Icicle.Cli -- mcp --url auto my-game
```

---

## Solution Projects (`IcicleEngine/IcicleEngine.slnx`)

| Project | Role |
| --- | --- |
| `Icicle.Core` | 16B-aligned SoA ECS (`World`/`Archetype`/`Chunk`), Schedules, SIMD `Transform`, TOML 1.0, PNG codec, Assets, Scenes, Skeletons, Volumes, Gameplay modules (`SceneTransition`, `SaveStore`, `LogicGraph`, `StateTree`, `TileMap`, `Terrain`, `GameLocale`), WL `WorldHash`, JSON-RPC 2.0 Inspection Protocol |
| `Icicle.Generators` | AOT-safe Roslyn incremental source generators (`[IcicleComponent]`, strongly-typed Editor i18n) |
| `Icicle.Gpu` | Platform-neutral WebGPU abstractions, `PipelineCache`, `RenderGraph` |
| `Icicle.WebGpu.Native` | Zero-overhead `[LibraryImport]` direct P/Invoke backend for `libwgpu_native` (`wgpu-native`) |
| `Icicle.Text` | `SfntInspector`, line breaking, layout, FreeType/HarfBuzz shaping |
| `Icicle.Text.Fonts` | Optional embedded fonts (`Inter`, `JetBrainsMono`, `NotoSansSC`, `icicle-icons`) |
| `Icicle.Animation` | Animation Players, Animation Graphs, IK, sprite frame animation, the `.cutscene` file; the skeleton itself is in `Icicle.Core` |
| `Icicle.Cutscenes` | Plays `.cutscene` files: shots, clips of figures, sounds, texts, events, keys, fades; `cutscene.*` RPCs |
| `Icicle.Audio` | Pure C# WAV/OGG/MP3 header parser, mixer buses, what the ears hear of each sound (side, distance, walls, echo of rooms, headphones), `AudioVolume`, `audio.*` RPCs |
| `Icicle.Physics` | 2D/3D bodies, shapes, joints, character controller, deterministic queries, Volumes, pure C# 2.5D NavMesh, `physics.*` & `nav.*` RPCs |
| `Icicle.Physics.Jolt` | Dual-target `JoltPhysics v5.7.0` (MIT) backend sharing one thin C ABI (`libicicle_jolt` via `[LibraryImport]` + `icicle-jolt.wasm` via `[JSImport]` / `JSType.MemoryView`) |
| `Icicle.Render` | Pure C# WESL linker, Forward+, Deferred & `GeometryStreamer`, page-cached Texture Streaming, 2D path, Deformer, Toon, Global SDF + DDGI, Lightmap GI, Sun Cascades + Virtual Shadows, Soft Shadows, Decals, PBR layers & Transmission, Height/Volumetric Fog, GTAO + SSIL, SSR, Color Grading/LUT, Depth of Field, Motion Blur, Motion Vectors + TSR/WGSL-FSR/FSR1, 31+ RPCs |
| `Icicle.Particles` | GPU particles, `.vfx` assets, `particles.*` RPCs |
| `Icicle.Net` | Several players in one game: the same input for every World, playing on before the others are heard and correcting it, rooms, the relay, joining late and coming back |
| `Icicle.Nature` | Terrain with hills, grass and trees in the wind, and water in which bodies float and characters swim |
| `Icicle.Vrm` | VRM humanoids: expressions, look-at, spring bones, and materials that expressions drive |
| `Icicle.Importers` | 100% pure C# JPEG codec, Mipmaps, Mesh SDF baker, MikkTSpace, Meshoptimizer, ClusterDAG, glTF 2.0/GLB & VRM 0.x/1.0 importers |
| `Icicle.UI` | Retained GPU UI: Oklch design tokens, 4 WCAG-checked themes, 135×5 icons, Flexbox layout, `UiTree`, `BuildBoundary`, `UiPortal`, `VirtualList`, Kawase backdrop blur, 2D HUD & 3D world panels |
| `Icicle.Editor` | Pure-protocol self-hosted GPU Editor (`12` panels, `258` commands, `2,311` `en-US`/`zh-CN` i18n keys, `en-XA` pseudoloc, zero dependency on `Icicle.Render`) |
| `Icicle.Host.Native` | Root-confined `RootFs`, atomic file writes, preference store, template copier, headless `AppHost`, `HeadlessRunner`, HTTP/stdio RPC, offline `ProjectBaker` (`content/*.icpak`), `ContentPackStore` (header-only mount with CRC-32, unified `ContentPackIndex`, on-demand slice reads), `SplitGameLoader`, `ProjectIds`, Roslyn `.cs` hot-reload (excluded under `PublishAot=true`) |
| `Icicle.Host.Desktop` | GLFW window, `miniaudio` audio, Vulkan upscaler probe/adapter, input focus router (`Shift+F1`), system font fallback |
| `Icicle.Host.Browser` | `.NET 11 browser-wasm` host (including `publish --wasm-threads` Dedicated Worker + `OffscreenCanvas`) + zero-dep `icicle-browser.js` WebGPU/Audio/Input/Storage/Text/Jolt WASM bridge |
| `Icicle.Cli` | Single `WinExe` desktop executable `icicle` (bare launch opens Editor; subcommands: `run`, `serve`, `rpc`, `schema`, `diff`, `bake`, `ids`, `new`, `desktop`, `editor`, `editor-shot`, `theme`, `bench`, `publish`, `patch`, `preview`, `relay`, and `mcp`, a zero-dependency Model Context Protocol stdio server) |
| `Icicle.WebRunner` | Standalone `Microsoft.NET.Sdk.WebAssembly` browser smoke/runner app (default Mono runtime) |

---

## Documentation

- [GLOSSARY.md](GLOSSARY.md) — Canonical engine terminology
- [docs/README.md](docs/README.md) — The tutorial, guides, reference and concepts. Start with [your first game](docs/tutorial/star-catch.md)
- [docs/conventions.md](docs/conventions.md) — Coding conventions and architecture boundaries
- [docs/no-older-versions.md](docs/no-older-versions.md) — Nothing is kept for older versions of the engine
- [docs/benchmarks/baseline-2026-12-05.md](docs/benchmarks/baseline-2026-12-05.md) & [docs/benchmarks/optimization-2026-12-05.md](docs/benchmarks/optimization-2026-12-05.md) — Stress benchmark baselines & optimization comparisons
- Architecture decisions: [0076 — .NET 11 Dual-Target Migration](docs/adr/0076-dotnet11-dual-target-migration.md), [0077 — Idiomatic .NET 11 Modernization](docs/adr/0077-idiomatic-dotnet11-modernization.md), [0078 — Jolt Physics Dual-Target Backend](docs/adr/0078-jolt-physics-dual-target-backend.md), [0087 — Modules a Game Can Leave Out](docs/adr/0087-modules-a-game-can-leave-out.md)
