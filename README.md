# Icicle Engine

**A deterministic, WebGPU-native, AI-inspectable 3D & 2D game engine built on .NET 11 (C#) for both Native Desktop (Vulkan / `wgpu-native`, NativeAOT) and Web (`.NET 11 browser-wasm` + `navigator.gpu`).**

Icicle Engine combines a pure managed data-oriented ECS core, GPU-driven WebGPU Forward+ and Visibility Buffer rendering, cross-platform bit-exact deterministic `JoltPhysics v5.7.0` (Native + SIMD128 WASM) and pure C# 2.5D NavMesh, pure C# glTF/GLB/VRM & image/SDF/ClusterDAG importers, cross-platform spatial audio, a self-hosted GPU Editor (`200` commands, `11` dockable panels, `en-US` / `zh-CN`), and a first-class JSON-RPC 2.0 Inspection Protocol & zero-dependency MCP server.

---

## Minimal Native Boundary

All other CPU algorithms live in memory-safe, pure managed `.NET 11` C# with **zero third-party runtime NuGet packages**. Only **four** tightly bounded native subsystems sit in `IcicleEngine/Native/`:

| Subsystem | Desktop (`IcicleEngine/Native/Build/`) | Web (`browser-wasm`) |
| --- | --- | --- |
| **WebGPU** | `libwgpu_native` (direct `wgpu-native` C ABI via `[LibraryImport]`) | Browser `navigator.gpu` via `icicle-browser.js` (`[JSImport]`) |
| **Window / Audio / Upscaler SDK** | `libicicle_desktop` (GLFW 3.4 + miniaudio 0.11.26 with its bundled stb_vorbis 1.22 Ogg Vorbis decoder + Vulkan upscaler probe) | DOM / Web Audio API / WGSL TSR & FSR |
| **Text Shaping & Rasterization** | `libicicle_text` (FreeType 2.15.0 + HarfBuzz 15.1.0, `itx_*` exports) | On-demand `IcicleEngine/Native/Wasm/icicle-text.wasm` (`14` `itx_*` exports) |
| **Rigid-Body & Character Physics** | On-demand `libicicle_jolt` (`JoltPhysics v5.7.0`, MIT, `CROSS_PLATFORM_DETERMINISTIC`, `32` `ij_*` exports) | On-demand `IcicleEngine/Native/Wasm/icicle-jolt.wasm` (SIMD128, `~133 KiB` `.br`, bit-exact with Native) |

Everything else — ECS, TOML 1.0, WESL shader linker, Forward+/VisBuffer/VFX/DDGI/Lightmap/TSR/FSR, 2.5D NavMesh + SSFA, PNG/JPEG/Mipmap/Mesh SDF/MikkTSpace/Meshoptimizer/glTF/VRM importers, GPU UI, Editor, IO, CLI, and MCP — is **100% pure C#**.

---

## Quick Start

### Prerequisites

- **.NET 11 SDK** (`11.0.100`, pinned in `IcicleEngine/global.json`)
- WebAssembly workloads (for `--target web` / `Icicle.WebRunner`): `dotnet workload install wasm-tools wasm-experimental`
- For building native libraries on Linux/macOS/Windows: CMake, C++20 compiler, git, Rust toolchain (`cargo`), and Vulkan drivers (`mesa-vulkan-drivers` for headless software `llvmpipe`).

### Build Native Libraries & Verify Solution

```bash
./IcicleEngine/Scripts/BuildNative.sh
dotnet build IcicleEngine/IcicleEngine.slnx -c Release
ICICLE_CHECK_BOUNDARIES=1 dotnet test IcicleEngine/IcicleEngine.slnx -v minimal
```

### Playable projects

The [gameplay guide](docs/gameplay.md) covers the two sample games, save recovery, recording, new asset formats and native mobile project exports. Both templates include a deterministic `checks.run`.

```bash
dotnet run --project IcicleEngine/Src/Icicle.Cli -- new Trail --template lantern-trail
dotnet run --project IcicleEngine/Src/Icicle.Cli -- desktop Trail --record attempt.run
dotnet run --project IcicleEngine/Src/Icicle.Cli -- run Trail --script attempt.run --executor parallel --threads 2
dotnet run --project IcicleEngine/Src/Icicle.Cli -- new Pass --template cliff-gate
dotnet run --project IcicleEngine/Src/Icicle.Cli -- run Pass --script Pass/checks.run --shot 11:Open --shot 15:Raised --shot 19:Undo
```

**Lantern Trail** uses the arrow keys or a gamepad to collect lights and reach the lighthouse. **Cliff Gate** opens after two visits to the pressure plates. Use Left and Right to move, and Space to toggle a terrain edit.

### Create, Run, Edit, and Publish a Project

```bash
# Explore Tidal Station in first person. Press T for the 96-second tour.
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- new Station --template tidal-station
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- desktop Station --adapter hardware

# Create a new 3D project from a built-in template
dotnet run --project IcicleEngine/Src/Icicle.Cli -- new my-game --template 3d

# Open the self-hosted GPU Editor (omit dir for the Start Screen)
dotnet run --project IcicleEngine/Src/Icicle.Cli -- editor my-game

# Headless Editor over HTTP JSON-RPC (/__icicle/rpc/editor)
dotnet run --project IcicleEngine/Src/Icicle.Cli -- editor my-game --serve --http 127.0.0.1:0

# Run a project directly in a native desktop window
dotnet run --project IcicleEngine/Src/Icicle.Cli -- desktop my-game

# Run a headless deterministic script with GPU screenshots
dotnet run --project IcicleEngine/Src/Icicle.Cli -- run IcicleEngine/Templates/Showcase --script IcicleEngine/Templates/Showcase/checks.run

# Run zero-dependency stress micro-benchmarks or extreme Project Templates (smoke|heavy|extreme)
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- bench --suite all --tier extreme --markdown bench-micro.md
dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- bench --templates all --tier extreme --adapter hardware --pass-timing --markdown bench-gpu.md

# Publish a standalone Desktop bundle (full NativeAOT by default, or --profile split for joint asset + game DLL updates) or a full-AOT static Web bundle
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --target desktop --profile aot
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --target desktop --profile split
dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish my-game --target web

# Build an incremental diff or selective .icpak patch (64-bit UTC Unix ms build timestamp by default; code is packaged per .dll assembly)
dotnet run --project IcicleEngine/Src/Icicle.Cli -- patch my-game --base my-game/release/my-game-linux-x64 --out patches
dotnet run --project IcicleEngine/Src/Icicle.Cli -- patch my-game --out patches --asset Assets/UI/ --assembly my-game.Game.dll

# Preview a published Web bundle with COOP/COEP headers & Brotli/Gzip negotiation
dotnet run --project IcicleEngine/Src/Icicle.Cli -- preview my-game/release/my-game-web
```

### Connect an AI Agent via MCP

```bash
# Launch a project directly under MCP (stdio, attached service on the single `icicle` executable)
dotnet run --project IcicleEngine/Src/Icicle.Cli -- mcp my-game

# Or attach to a running Editor / Desktop App
dotnet run --project IcicleEngine/Src/Icicle.Cli -- mcp --url auto my-game
```

---

## Solution Projects (`IcicleEngine/IcicleEngine.slnx`)

| Project | Role |
| --- | --- |
| `Icicle.Core` | 16B-aligned SoA ECS (`World`/`Archetype`/`Chunk`), Schedules, SIMD `Transform`, TOML 1.0, Assets, Scenes, Volumes, Animation/VRM, WL `WorldHash`, JSON-RPC 2.0 Inspection Protocol |
| `Icicle.Generators` | AOT-safe Roslyn incremental source generators (`[IcicleComponent]`, strongly-typed Editor i18n) |
| `Icicle.Gpu` | Platform-neutral WebGPU abstractions, `PipelineCache`, `RenderGraph` |
| `Icicle.WebGpu.Native` | Zero-overhead `[LibraryImport]` direct P/Invoke backend for `libwgpu_native` (`wgpu-native`) |
| `Icicle.Text` | `SfntInspector`, line breaking, layout, FreeType/HarfBuzz shaping |
| `Icicle.Text.Fonts` | Optional embedded fonts (`Inter`, `JetBrainsMono`, `NotoSansSC`, `icicle-icons`) |
| `Icicle.Audio` | Pure C# WAV/OGG/MP3 header parser, mixer buses, spatial attenuation, `AudioVolume`, `audio.*` RPCs |
| `Icicle.Physics` | 2D/3D bodies, shapes, joints, character controller, deterministic queries, Volumes, pure C# 2.5D NavMesh, `physics.*` & `nav.*` RPCs |
| `Icicle.Physics.Jolt` | Dual-target `JoltPhysics v5.7.0` (MIT) backend sharing one thin C ABI (`libicicle_jolt` via `[LibraryImport]` + `icicle-jolt.wasm` via `[JSImport]` / `JSType.MemoryView`) |
| `Icicle.Render` | Pure C# WESL linker, Forward+, Visibility Buffer & `GeometryStreamer`, 2D path, Deformer, Toon/VRM, GPU Particles/VFX, Global SDF + DDGI, Lightmap GI, Motion Vectors + TSR/WGSL-FSR/FSR1, 31+ RPCs |
| `Icicle.Importers` | 100% pure C# PNG/JPEG codecs, Mipmaps, Mesh SDF baker, MikkTSpace, Meshoptimizer, ClusterDAG, glTF 2.0/GLB & VRM 0.x/1.0 importers |
| `Icicle.UI` | Retained GPU UI: Oklch design tokens, 4 WCAG-checked themes, 135×5 icons, Flexbox layout, `UiTree`, `BuildBoundary`, `UiPortal`, `VirtualList`, Kawase backdrop blur, 2D HUD & 3D world panels |
| `Icicle.Editor` | Pure-protocol self-hosted GPU Editor (`11` panels, `201` commands, `1,068` `en-US`/`zh-CN` i18n keys, `en-XA` pseudoloc, zero dependency on `Icicle.Render`) |
| `Icicle.IO` | Root-confined `RootFs`, atomic file writes, `AssetIdScanner`, preference store, loopback HTTP server, template copier |
| `Icicle.Host.Native` | Headless `AppHost`, `HeadlessRunner`, HTTP/stdio RPC, offline `ProjectBaker` (`content/*.icpak`), `ContentPackStore` (header-only mount with CRC-32, unified `ContentPackIndex`, on-demand slice reads), `SplitGameLoader`, `ProjectIds`, Roslyn `.cs` hot-reload (excluded under `PublishAot=true`) |
| `Icicle.Host.Desktop` | GLFW window, `miniaudio` audio, Vulkan upscaler probe/adapter, input focus router (`Shift+F1`), system font fallback |
| `Icicle.Host.Browser` | `.NET 11 browser-wasm` host (including `--threads` Dedicated Worker + `OffscreenCanvas`) + zero-dep `icicle-browser.js` WebGPU/Audio/Input/Storage/Text/Jolt WASM bridge |
| `Icicle.Cli` | Single `WinExe` desktop executable `icicle` (bare launch opens Editor; subcommands: `run`, `serve`, `rpc`, `schema`, `diff`, `bake`, `ids`, `new`, `desktop`, `editor`, `editor-shot`, `theme`, `bench`, `publish`, `patch`, `preview`, `mcp`) |
| `Icicle.Mcp` | Zero-dependency AOT-safe Model Context Protocol stdio service library backing `icicle mcp` |
| `Icicle.WebRunner` | Standalone `Microsoft.NET.Sdk.WebAssembly` browser smoke/runner app (default Mono runtime) |

See [GLOSSARY.md](GLOSSARY.md) for canonical engine terminology, [docs/conventions.md](docs/conventions.md) for coding conventions, [docs/adr/0076-dotnet11-dual-target-migration.md](docs/adr/0076-dotnet11-dual-target-migration.md), [docs/adr/0077-idiomatic-dotnet11-modernization.md](docs/adr/0077-idiomatic-dotnet11-modernization.md), and [docs/adr/0078-jolt-physics-dual-target-backend.md](docs/adr/0078-jolt-physics-dual-target-backend.md) for architecture decisions.
