# Icicle Engine

**A deterministic, WebGPU-native, AI-inspectable 3D & 2D game engine built for TypeScript, Bun, Desktop (Vulkan/wgpu-native), and Web.**

Icicle Engine combines a data-oriented ECS core, hardware-accelerated WebGPU Forward+ and Visibility Buffer rendering, Jolt Physics, native Rust/Wasm navigation, cross-platform spatial audio, a self-hosted GPU Editor, and a first-class JSON-RPC Inspection Protocol & MCP server so both humans and AI agents can build, inspect, profile, and publish games deterministically.

---

## Key Capabilities

- **Deterministic Data-Oriented ECS (`@icicle-engine/core`)**
  - SoA chunked storage, parallel task-pool execution, deterministic `world.hash` verification, scene serialization/instancing, and runtime `InputPlugin` (keyboard, mouse, native GLFW/W3C gamepad, multi-touch, rebindable action maps) + `StoragePlugin` (versioned save slots with schema migration).
- **Modern WebGPU Rendering (`@icicle-engine/gpu`, `@icicle-engine/render`)**
  - Dual 3D render paths (**Forward+** and **Visibility Buffer**) + 2D sprite path (`icicle.2d`), GPU cluster culling & two-pass HZB occlusion, real-time DDGI global illumination, GPU particles, VRM/MToon + glTF PBR shading, multi-light (`DirectionalLight`, `PointLight`, `SpotLight`), procedural `SkyEnvironment`, HDR `PostProcess` (Bloom, Distance Fog, Exposure, ACES/AgX/Reinhard/PBR Neutral tonemapping, Vignette), and built-in primitive mesh generators (`Box`, `Sphere`, `Plane`, `Capsule`).
- **Native Physics & Rust/Wasm Navigation (`@icicle-engine/physics`, `@icicle-engine/physics-jolt`)**
  - Powered by native Jolt Physics (3D & 2D rigid bodies, convex queries, `CharacterController` / `CharacterController2D` via `CharacterVirtual`, `PhysicsJoint` Fixed/Point/Distance/Hinge/Slider constraints with limits, motors, and springs).
  - Native **Rust → WebAssembly** 2.5D heightfield NavMesh baker, greedy convex quad merging, deterministic A* + Simple Stupid Funnel pathfinding, `NavAgent` steering, and `nav.*` inspection methods.
- **Cross-Platform Spatial Audio (`@icicle-engine/audio`)**
  - Native C++ **miniaudio** backend on Desktop (`libicicle_desktop`), Web Audio API bridge on Browser, and deterministic headless null backend — WAV/OGG/MP3 header parsing, mixer buses (`master`/`sfx`/`music`/`voice`/`ui`), and 3D spatialization.
- **Self-Hosted GPU Editor (`@icicle-engine/editor`)**
  - Native GLFW + WebGPU window with Hierarchy, Viewport, Game View, Inspector, Asset Browser, Console, Timeline, VFX Graph, **CPU/GPU Profiler**, Theme Editor, en-US / zh-CN localization, and one-click Desktop & Web Project Publishing.
- **AI-Native Inspection Protocol & MCP (`@icicle-engine/mcp`)**
  - Inspect entities, mutate worlds, bake NavMeshes, capture screenshots, profile CPU/GPU frames, and drive Editor commands over JSON-RPC or Model Context Protocol (MCP).

---

## Quick Start

### Prerequisites

- **Bun 1.4+** (`engines.bun`)
- For native desktop & GPU tests on Linux/macOS/Windows: CMake, C++20 compiler, Rust toolchain (`cargo` + `wasm32-unknown-unknown` for rebuilding Wasm kernels), and Vulkan drivers (or `mesa-vulkan-drivers` lavapipe for headless software Vulkan).

### Install & Build Native Libraries

```bash
bun install
bun run --cwd packages/webgpu-node build:native
bun run --cwd packages/host-desktop build:native
```

### Create, Run, and Publish a Project

```bash
# Create a new 3D project from a built-in template
bun packages/cli/src/bin.ts new my-game --template 3d

# Open the self-hosted GPU Editor
bun packages/cli/src/bin.ts editor my-game

# Run a project directly in a native desktop window
bun packages/cli/src/bin.ts desktop my-game

# Publish a standalone Desktop bundle (single compiled executable + native libs + Baked Data) or static Web bundle
bun packages/cli/src/bin.ts publish my-game --target desktop
bun packages/cli/src/bin.ts publish my-game --target web

# Preview a published Web bundle locally with COOP/COEP headers (for SharedArrayBuffer)
bun packages/cli/src/bin.ts preview my-game/release/my-game-web
```

### Connect an AI Agent via MCP

```bash
# Launch a project directly under MCP (stdio)
bun packages/mcp/src/bin.ts my-game

# Or attach to a running Editor / Desktop App
bun packages/mcp/src/bin.ts --url auto my-game
```

---

## Workspace Packages

| Package | Role |
| --- | --- |
| `@icicle-engine/core` | ECS World, Schedules, Plugins, Assets, Scenes, Input Actions, Save Storage, Inspection Protocol |
| `@icicle-engine/gpu` | WebGPU Session, Render Graph, Pipeline Cache, Frame/Pass Profiler |
| `@icicle-engine/render` | Forward+, Visibility Buffer, 2D Path, Multi-Light, Sky, PostProcess, GI, Particles, Primitives |
| `@icicle-engine/audio` | Cross-platform AudioClip importer, AudioSource/AudioListener/AudioMixer, `audio.*` protocol |
| `@icicle-engine/physics` | Backend-neutral 3D/2D RigidBody, CharacterController, PhysicsJoint, Native Rust/Wasm NavMesh |
| `@icicle-engine/physics-jolt` | Native Jolt Physics Wasm backend (bodies, queries, `CharacterVirtual`, constraints) |
| `@icicle-engine/animation` | Skeletal animation, state machines, blending, clip assets |
| `@icicle-engine/vrm` | VRM 1.0 avatars, spring bones, expressions, MToon integration |
| `@icicle-engine/ui` | Retained GPU UI engine, Flexbox layout, text shaping, theming, design tokens |
| `@icicle-engine/editor` | Self-hosted GPU Editor (Viewport, Hierarchy, Inspector, VFX Graph, Timeline, Profiler) |
| `@icicle-engine/host-desktop` | Native GLFW window, `miniaudio` audio, GLFW gamepad polling, vendor upscalers, desktop packager |
| `@icicle-engine/host-browser` | OffscreenCanvas App Worker, Web Audio bridge, DOM/Touch input, `localStorage` bridge |
| `@icicle-engine/host-node` | Headless runner, HTTP/stdio Inspection server, atomic disk storage, asset baker |
| `@icicle-engine/cli` | `icicle` CLI (`new`, `editor`, `desktop`, `run`, `serve`, `publish`, `preview`, `bake`, `ids`, `rpc`) |
| `@icicle-engine/mcp` | Model Context Protocol server for AI-driven inspection and editing |

---

## Development & Verification

```bash
bun run check        # Biome lint & formatting check
bun run typecheck    # Incremental TypeScript build (tsc -b)
bun run test:unit    # Unit test suite (per-file process isolation)
bun run test:gpu     # Headless WebGPU tests via wgpu-native + Vulkan (lavapipe)
bun run test:browser # Headless Chromium browser tests
bun run verify       # Full check + typecheck + unit + gpu + browser verification
```

See [GLOSSARY.md](GLOSSARY.md) for canonical engine terminology and [docs/conventions.md](docs/conventions.md) for contributor conventions.
