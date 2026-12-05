# ADR-0077: Idiomatic .NET 11 Modernization & Naming Conventions

- **Status**: Accepted
- **Date**: 2026-12-05
- **Supersedes (in part)**: JS/TS-era compatibility workarounds retained during the initial 1:1 port (ADR-0076)
- **Context**: Full 1:1 `.NET 11` migration (`feat/dotnet11-migration`) achieved green dual-target builds, 897/897 passing tests, and feature parity, but kept several JavaScript/Bun-shaped designs: untyped `Dictionary<string, object?>` ECS reads, `double`-based schema validation, `bun:ffi` JSON wrappers (`libicicle_webgpu.so`, `libicicle_desktop.so` TLS-JSON), no-`.dispose()` GPU view lifetimes, Mono IL interpreter-only WebAssembly output, in-process JSON string RPC polling for the Editor, serial single-threaded scalar importers, no-`.csproj` game projects, embedded 5.26 MB fonts, and leftover lowercase/Vitest filenames (`src/game.cs`, `__golden__`, kebab-case example project folders).

## Decisions

### 1. Full Wave 1 + Wave 2 + Wave 3 Autonomous Scope
Execute all three waves of modernization while keeping zero unvetted third-party NuGet dependencies, zero `[DllImport]`, zero reflection `JsonSerializer.`, strict `IsAotCompatible` & `IsTrimmable` (0 warnings), `Icicle.UI` independent of `Icicle.Editor`, and `Icicle.Editor` independent of `Icicle.Render`:
- **Wave 1 (Correctness, Leaks & Quick Wins)**: Fix `JsonSchemaValidator` `double` overflow/equality bugs; add `itx_face_unload` & reusable `hb_buffer_t` + batch C ABI to `libicicle_text`; split embedded TTF fonts into optional `Icicle.Text.Fonts`; eliminate per-frame GPU `TextureView`/`BindGroupLayout`/`BindGroup` finalizer churn; unify 4 duplicate PNG codecs; eliminate unnecessary `DeepClone()` & string composite keys.
- **Wave 2 (Throughput, Concurrency & Bundle Size)**: Add strongly-typed `unmanaged` ECS definitions (`ComponentDefinition<T>`, `ObjectComponentDefinition<T>`, `ResourceDefinition<T>`, `MessageDefinition<T>`, `AsSpan<T>()`, `GetRef<T>()`) plus an AOT-safe Roslyn incremental Source Generator project (`src/Icicle.Generators`) supporting `[IcicleComponent]` and strongly-typed Editor i18n; unpin thread-safe object resources (`AssetStore`); migrate `Animation`, `Vrm`, `PhysicsSync`, and all Render `Extract` systems to `ForEachChunk` + `ColumnView`; eliminate `ParallelExecutor` per-frame DAG rebuilds and 8-row false sharing; parallelize & vectorize `Icicle.Importers` (`Parallel.For`, `Vector128/256`, `ArrayPool<T>`, `JsonDocument`) and eliminate O(N²) meshlet/cluster fallbacks; modernize `UiTree` & `Layout` caching; add an in-process direct transport + push notifications for Editor ↔ Main App while preserving external HTTP/MCP JSON-RPC; share GPU texture handles for Editor thumbnails; clean up fire-and-forget async and bare `catch {}` in `Icicle.Editor`; batch Browser WebGPU calls into a single binary command stream per frame and cache `ResizeObserver` dimensions; switch `libicicle_desktop` hot paths to blittable structs; unify `IRenderHost` adapters (restoring hardware upscalers in published desktop builds).
- **Wave 3 (Zero-Wrapper Native WebGPU)**: Bind `libwgpu_native.so` directly via `[LibraryImport("wgpu_native")]`, `[StructLayout(LayoutKind.Sequential)]`, and `[UnmanagedCallersOnly]`, deleting the 2,695-line `native/webgpu/src/{ffi_api.cpp,wgpu_enums.h,mini_json.h}` wrapper (`libicicle_webgpu.so`) while keeping `wgpu-native` build and `wgpu-native.patch`. Desktop native distribution drops from 4 shared libraries to 3 (`libwgpu_native`, `libicicle_desktop`, `libicicle_text`).

### 2. Determinism & `WorldHash` / Golden Updates
- `TransformMath` upgrades from `f32 -> f64 -> f32` widening to `Vector256<float>` / `Vector128<float>` (strictly deterministic IEEE-754 `float` ops without platform-divergent FMA contraction) and `Matrix3x4` value structs.
- `TimeAndRng` upgrades deterministic PRNG from 32-bit `Mulberry32` to 64-bit `Xoshiro256**` (seeded deterministically via `SplitMix64`), keeping 100% bit-exact cross-platform parity between Native x64/ARM64 and `browser-wasm`.
- `Entity` widens generation from 21-bit (JS `2^53 - 1` limit) to 31-bit (`1024x` reuse lifetime) while keeping the 1-bit alive/reserved marker and serializing values exceeding `2^53 - 1` safely at JSON boundaries (accepting both numeric and string forms on input).
- Expected `WorldHash` literals and reference screenshots affected by float-SIMD transform order or PRNG changes are re-baselined deterministically once verified across tests and GPU runs.

### 3. Project Model (`.csproj` + Cached Hot Reload)
- Every template, example, and newly created project (`icicle new`) ships with a minimal SDK-style `<ProjectName>.csproj` referencing the engine assemblies for full VS Code C# Dev Kit / Rider / Visual Studio IntelliSense, analyzer diagnostics, and F5 debugging.
- `RoslynGameLoader` remains supported for instant runtime script hot reload, augmented with static `PortableExecutableReference` caching and incremental `SyntaxTree` updates.
- `icicle publish` replaces regex/brace-counting entry discovery with Roslyn syntax-tree inspection and persists build artifacts under `<project>/.icicle/publish-cache/` instead of ephemeral `/tmp` directories.
- Published bundles apply `InvariantGlobalization=true`, `StripSymbols=true`, `DebuggerSupport=false`, `EventSourceSupport=false`, `PublishTrimmed=true` (including `--no-aot`), and link only the engine plugins and fonts used by the project.

### 4. WebAssembly Publishing Profiles & Browser Runtime
- Empirical probe on `.NET 11.0.100` (`Microsoft.NET.Runtime.Emscripten.6.0.2.Sdk.linux-x64`) confirmed `RunAOTCompilation=true` + `WasmStripILAfterAOT=true` + `InvariantGlobalization=true` + `<NativeFileReference>` succeeds cleanly (`-msimd128 -fwasm-exceptions -O2`, cold probe 45 s, `1.3 MB .br` `dotnet.native.wasm`).
- `icicle publish --target web` adds `--profile release|fast` (defaulting to `release` for production SIMD Wasm AOT; `--no-aot` maps to `--profile fast` to match desktop publishing):
  - `--profile fast`: Mono IL interpreter (`RunAOTCompilation=false`), `PublishTrimmed=true`, `InvariantGlobalization=true`, on-demand plugins/fonts (~seconds).
  - `--profile release`: Full LLVM Wasm AOT (`RunAOTCompilation=true`, `WasmStripILAfterAOT=true`), SIMD128, `PublishTrimmed=true`, `InvariantGlobalization=true`, on-demand plugins/fonts.
  - `--threads`: Optional `WasmEnableThreads=true` for COOP/COEP multi-threaded Dedicated Worker execution (`OffscreenCanvas` supported via worker bootstrap; `BrowserHost` accurately detects `WorkerGlobalScope` and compile-time thread capability instead of `!IsBrowser()`).
- Browser text shaping keeps sandboxed `native/wasm/icicle-text.wasm` compatible with both `fast` and `release` profiles, fixing the per-call `new WebAssembly.Instance` bug in `textProbeFace` and switching `Shape`/`Rasterize` to persistent scratch memory + `JSType.MemoryView`.

### 5. Idiomatic C# Repository Folder & File Naming
- Standard `.NET` root directories remain lowercase: `src/`, `tests/`, `docs/`, `native/`, `scripts/`, `examples/`, `templates/`.
- All C# project directories, C# source subdirectories, and `.cs` files across `src/`, `tests/`, `examples/`, and `templates/` MUST be `PascalCase`, enforced by `tests/Icicle.Architecture.Tests`:
  - `src/Icicle.Types/` (single-file shell; `NullableValue<T>` has zero production callers) is removed; `Optional<T>` moves to `src/Icicle.Core/Optional.cs`.
  - Single-type file mismatches renamed: `Themes.cs -> EditorThemes.cs`, `LocaleResolver.cs -> EditorLocales.cs`, `Filter.cs -> PanelFilter.cs`, `List.cs -> EditorList.cs`, `DeformExtract.cs -> DeformExtractPlugin.cs`.
  - `tests/Icicle.Importers.Tests/Fixtures/jpeg/` -> `Fixtures/Jpeg/`.
  - All 12 project entry scripts `src/game.cs` (+ `.uid`) -> `src/Game.cs` (+ `src/Game.cs.uid`), preserving every existing 10-character `Asset Id`.
  - All 10 example directories renamed to `PascalCase`: `Crowd`, `Hello`, `Orrery`, `Particles`, `PhysicsPile`, `RealtimeGi`, `Showcase`, `Swarm`, `UiUpscale`, `VirtualGeometry`.
  - Both template directories renamed to valid C# identifiers: `templates/Template2D`, `templates/Template3D`. `ProjectTemplateCopier` continues exposing canonical CLI slugs (`3d`, `2d`, `physics-pile`, `realtime-gi`, `virtual-geometry`, `ui-upscale`, `crowd`, `orrery`, `particles`, `showcase`, `swarm`) and accepts both kebab-case slugs and `PascalCase` folder names.
  - JS/Vitest snapshot folder `examples/*/__golden__/` -> `examples/*/Golden/`.
  - Platform-standard lowercase assets stay as required by web/locale/TOML specs: `wwwroot/{index.html,main.js,icicle-browser.js}`, `I18n/{en-US.json,zh-CN.json}`, `Fonts/{fonts.json,icicle-icons.ttf,NotoSansSC-GB2312.ttf}`, `project.icicle`, and authoring `assets/...` TOML asset paths.
  - Template `.gitignore` drops `node_modules/` and ignores `bin/`, `obj/`, `release/`.

## Consequences

- Significant GC allocation drop (target 80–95% in ECS/Animation/Physics/Extract hot paths), multi-core importer & baker speedups, smaller Web/Desktop bundles (eliminating ~792 KB `.br` ICU + optional 2.10 MB `.br` CJK font + unused plugins), one fewer native shared library (`-2,695` LOC C++), and native C# IDE/F5 developer ergonomics.
- `icicle publish --target web` uses `--profile release` by default and accepts `--profile fast` (or `--no-aot`, matching `--target desktop`) for rapid iteration and unit tests.
