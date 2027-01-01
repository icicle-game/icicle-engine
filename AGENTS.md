# icicle-engine

## Communication

Chat replies use Chinese (简体中文).

## Ponytail

All coding tasks load the `ponytail` skill.

## TDD

All coding tasks follow TDD.

## Commands

**.NET 11 SDK** (`IcicleEngine/global.json`, `11.0.100`, `net11.0` / C# latest) is required. For WebAssembly builds install the `wasm-tools` and `wasm-experimental` workloads (`dotnet workload install wasm-tools wasm-experimental`). Native shared libraries (`libwgpu_native`, `libicicle_desktop`, `libicicle_text`, `libicicle_jolt`) are built once into `IcicleEngine/Native/Build/` with `./IcicleEngine/Scripts/BuildNative.sh` (CMake, C++20 compiler, git, Rust `cargo`, and `mesa-vulkan-drivers` for headless software Vulkan `llvmpipe`); standalone browser WASM modules (`icicle-text.wasm`, `icicle-jolt.wasm`) are rebuilt with `./IcicleEngine/Scripts/BuildTextWasm.sh` and `./IcicleEngine/Scripts/BuildJoltWasm.sh` (or `BuildNative.sh text-wasm|jolt-wasm`).

- Solution: `IcicleEngine/IcicleEngine.slnx` (23 `IcicleEngine/Src/Icicle.*` projects + 15 `IcicleEngine/Tests/Icicle.*.Tests` projects). All concrete engine implementation lives under `IcicleEngine/` with PascalCase directories, `.cs` files, and `.sh` scripts (only `wwwroot/` stays lowercase as the documented WebAssembly SDK default); the repository root holds only non-implementation items (`docs/`, `README.md`, `AGENTS.md`, `CLAUDE.md`, `GLOSSARY.md`, dotfiles, etc.).
- Build (Release, AOT/Trim analyzers): `dotnet build IcicleEngine/IcicleEngine.slnx -c Release`. What a browser runs is compiled by a web publish alone: `./IcicleEngine/Scripts/SmokeWeb.sh IcicleEngine/Src/Icicle.Cli/bin/Release/net11.0/icicle` publishes the smallest template to the web, as CI does.
- Test (all unit + real `llvmpipe` Vulkan GPU tests with UI boundary staleness check): `ICICLE_CHECK_BOUNDARIES=1 dotnet test IcicleEngine/IcicleEngine.slnx -v minimal`. Single suite: `ICICLE_CHECK_BOUNDARIES=1 dotnet test IcicleEngine/Tests/Icicle.Core.Tests -v minimal`. `Icicle.Hosts.Tests` runs `icicle-browser.js` in Node.js (22+), so `node` must be on the `PATH`.
- Every `icicle` command takes `--help`, which lists its flags (`dotnet run --project IcicleEngine/Src/Icicle.Cli -- --help`). `--scene` is an Asset Path, relative to the Project root or the `.cs` Game module's folder, in all of them.
- New Project: `dotnet run --project IcicleEngine/Src/Icicle.Cli -- new <dir> [--template empty|3d|2d|first-person|third-person|platformer | --example star-catch|tidal-station|dawn-cloister|night-watch|lantern-trail|lake-lights|cliff-gate|crowd|physics-pile|orrery|swarm|feature-gallery|benchmark]` copies a Project Template (a starting point, from `IcicleEngine/Templates/`; `3d` by default) or an Example (a finished piece, from `IcicleEngine/Examples/`) into a standalone Project (`project.icicle` + `<dir>.csproj` + `Src/Game.cs` + `Assets/`).
- Stress Benchmarks: `dotnet run --project IcicleEngine/Src/Icicle.Cli -c Release -- bench [projectDir] [--suite <id|category|all>] [--stress <geometry|particles|physics|sprites|lighting|ui-animation|all>] [--tier smoke|heavy|extreme] [--warmup <n>] [--iterations <n>] [--frames <n>] [--adapter software|hardware] [--executor auto|single|parallel] [--threads <n>] [--pass-timing] [--gpu-sync] [--list] [--out <json>] [--markdown <md>] [--compare <baseline.json>]` runs zero-dependency micro-benchmarks (22 cases) and/or the loads of `Examples/Benchmark` or a Project end to end, with P50/P95/P99, GC/RSS, `Step Profile`, and `GPU Frame Profile` stats (latest baseline in `docs/benchmarks/baseline-2026-12-05.md`; optimization comparison in `docs/benchmarks/optimization-2026-12-05.md`).
- Publish Project: `dotnet run --project IcicleEngine/Src/Icicle.Cli -- publish [projectDir] [--target desktop|web|android|ios] [--profile aot|split] [--timestamp <int64>] [--rid <rid>] [--wasm-threads] [--include-fonts] [--dev-console] [--no-splash] [--no-crash-recordings] [--out <dir>] [--name <name>] [--no-bake]` publishes either a standalone Desktop bundle (`--profile aot` [default]: single `PublishAot=true` native executable; or `--profile split`: self-contained ReadyToRun engine with customer `<Name>.Game.dll` + referenced user DLLs merged with assets into `content/base-<timestamp>.icpak` stamped with a positive 64-bit `Int64` build timestamp [default: UTC Unix ms] for joint asset+code updates, highest timestamp overrides older packs, duplicate timestamps fail closed; beside the 3 base native shared libraries plus `libicicle_jolt` when the Project turns `icicle.physics.jolt` on, `LICENSES/`, and `content/`) or a static Web bundle (**full AOT only**, `--profile aot`: `.NET 11` Mono `browser-wasm` LLVM Wasm AOT SIMD with `WasmStripILAfterAOT=true`, `--wasm-threads` Dedicated Worker + `OffscreenCanvas` `worker.js` + `icicle-browser.js` + on-demand `icicle-text.wasm` / `icicle-jolt.wasm` + `content/base-<timestamp>.icpak` & `content/packs.json`, pre-compressed `.br`/`.gz`, `InvariantGlobalization=true`). `[plugins]` in `project.icicle` decides which engine projects, native libraries, and `.wasm` modules a release carries; fonts come with `icicle.ui`, with code that prints text on the screen, or with `--include-fonts`.
- Mobile builds use `publish --target android|ios` to export a native SDK project with baked content. Build target libraries from a source checkout with `./IcicleEngine/Scripts/BuildMobileNative.sh <android-arm64|android-x64|ios-arm64|iossimulator-arm64>`. Use a separate `dotnet publish --artifacts-path` for the device build. Commands and verification scope are in [the mobile guide](docs/guides/mobile.md).
- Playable checks use `run <project> --script <project>/checks.run` for every Example (`Examples/FeatureGallery` and `Examples/Benchmark` also have one script per scene in `Checks/`). What a player does in the templates is checked by `Tests/Icicle.Cli.Tests/Templates/*.run`. Capture input using `desktop <project> --record attempt.run` and replay the same build with `run <project> --script attempt.run`. `--sync-test <n>` goes back `n` Steps after every Step and stops at state that is kept outside the World. Lake Lights is for two: `run <project> --players 2 --script <project>/checks.run --script <project>/Checks/Blue.run`.
- Relay for games of several players: `dotnet run --project IcicleEngine/Src/Icicle.Cli -- relay [--port 7777] [--host <address>]` (listens on `127.0.0.1` unless `--host` says otherwise).
- Patch Bundle: `dotnet run --project IcicleEngine/Src/Icicle.Cli -- patch [projectDir] [--base <releaseDir|packDir|pack.icpak>] [--out <dir|pack.icpak>] [--asset <path|dir/>]... [--assembly <Name.dll>]... [--delete <path|Name.dll>]... [--timestamp <int64>] [--name <name>] [--assets-only]` builds a single offline incremental or selective `.icpak` archive (`patch-<timestamp>.icpak`, positive 64-bit build timestamp strictly greater than base highest when `--base` is set, refused when the base release cannot take the change: other `[plugins]` in `project.icicle`, code for a release that has it compiled in (`aot` and web take `--assets-only` alone), text without fonts, or a mobile app; a patch of a web release comes with a new `packs.json`, front-loaded header TOC with CRC-32, deduplicated payloads, `deleted` tombstones; code is packaged strictly per compiled `.dll` assembly—individual `.cs` source files are rejected).
- Release Bundles: GitHub Actions `Release` workflow (`.github/workflows/release.yml`, started by hand with a `version` and optional `publish: false` dry run) builds on `ubuntu-22.04` (linux-x64) and `windows-2025` (win-x64, MSVC) one full Editor bundle per platform (self-contained, with Roslyn), smoke-tests it (`Scripts/SmokeRelease.sh`: `new` from a template and from an example, `run`, `publish --profile split|aot` from the unpacked bundle) and publishes it plus `SHA256SUMS`. Locally: `./IcicleEngine/Scripts/BuildNative.sh && ./IcicleEngine/Scripts/PackRelease.sh <version> <linux-x64|win-x64> <outDir>` on the target platform.
- Preview Web Bundle: `dotnet run --project IcicleEngine/Src/Icicle.Cli -- preview [dir] [--port <port>] [--host <host>]` serves a published Web bundle over HTTP with `Cross-Origin-Opener-Policy: same-origin`, `Cross-Origin-Embedder-Policy: require-corp`, and single-range `206 Partial Content` support for lazy `.icpak` header/slice reads.
- Asset Ids: `dotnet run --project IcicleEngine/Src/Icicle.Cli -- ids <projectDir> [--list|--check|--fix]` assigns and validates 10-char `Asset Id`s and the required `settings.storageId` in `project.icicle` (`--fix` writes a missing one; `--check` writes nothing). `ExamplesAndTemplatesTests` verifies every Project under `IcicleEngine/Templates/` and `IcicleEngine/Examples/`.
- Run the self-hosted GPU Editor (`IcicleEngine/Src/Icicle.Editor`; pure JSON-RPC client, zero dependency on `Icicle.Render`): double-click `icicle.exe` / run `icicle` with no arguments (single `WinExe` desktop entry point, no console popup on Windows), or `dotnet run --project IcicleEngine/Src/Icicle.Cli -- editor [projectDir] [--adapter hardware|software] [--upscaler auto|none|tsr|wgsl-fsr1|wgsl-fsr|dlss|fsr3|fsr4|xess|directsr|metalfx] [--theme glacier|glacier-light|basalt|glacier-contrast]`. Without `projectDir` it opens on the Start Screen. Headless HTTP mode: `editor [projectDir] --serve [--http [host:]port] [--adapter …] [--theme …]` serves `main` and `editor` at `/__icicle/rpc/editor`.
- Editor screenshots: `dotnet run --project IcicleEngine/Src/Icicle.Cli -- editor-shot <projectDir> | --demo --out <dir> [--theme all] [--state default,selected]` writes `<out>/<theme>-<state>.png` from a headless App Host (`--help` lists all 41 states).
- MCP server (attached stdio service, zero-dep and AOT-safe, in `Icicle.Cli/Mcp`): `dotnet run --project IcicleEngine/Src/Icicle.Cli -- mcp <projectDir> [--read-only]`, or attach to a running App: `dotnet run --project IcicleEngine/Src/Icicle.Cli -- mcp --url auto[/<appId>] <projectDir>`.

## Architecture Guards

- Enforced by `IcicleEngine/Tests/Icicle.Architecture.Tests`:
  - Package dependency graph allowlist (add a new row when adding a project, plus add to `IcicleEngine/IcicleEngine.slnx`).
  - Single desktop executable (`Icicle.Cli`, `<OutputType>WinExe</OutputType>`, `icicle` / `icicle.exe`); all other desktop `Src/` projects are libraries.
  - Zero third-party dependencies in core/engine libraries; approved NuGet allowlist centralized in `IcicleEngine/Directory.Packages.props`.
  - Minimal native boundary: only `IcicleEngine/Native/{WebGpu,Desktop,Text,Jolt}` (plus standalone on-demand `IcicleEngine/Native/Wasm/{icicle-text.wasm,icicle-jolt.wasm}` for browser text shaping and `JoltPhysics v5.7.0` SIMD128 deterministic physics). Zero third-party runtime NuGet packages across all engine libraries; all other CPU algorithms (ECS, NavMesh, WESL linker, TOML, glTF/VRM, PNG/JPEG/Mipmap/Mesh SDF/MikkTSpace/Meshoptimizer) are pure managed C# shared across Native and Web.
  - Repository layout & naming: concrete engine implementation stays under `IcicleEngine/` (no legacy `src/`, `tests/`, `templates/`, `examples/`, `native/`, `scripts/` at repo root), and all directories, `.cs` files, and `.sh` scripts inside `IcicleEngine/` use `PascalCase` (excluding tool/build dirs and `wwwroot/`).
  - `Icicle.UI` never depends on `Icicle.Editor`; `Icicle.Editor` never depends on `Icicle.Render`.
  - No `ADR-xxxx`, `Fixes #`, `issue_xx_`, or `See docs/` tokens in `.cs` sources, comments, logs, or test names.
  - `[LibraryImport]` only (no `[DllImport]`), zero-reflection JSON (`Utf8JsonWriter`/`JsonDocument`/`JsonNode`), `IsAotCompatible` & `IsTrimmable` 0 warnings.
  - `ICICLE_CHECK_BOUNDARIES=1`: an Editor Panel whose reused `BuildBoundary` differs from what it would build now throws `Build Boundary "panel:..." is stale at ...`.

## Conventions

@docs/conventions.md

@docs/no-older-versions.md

## Agent skills

### Issue tracker

Issues live in GitHub Issues for `icicle-game/icicle-engine`, used via the `gh` CLI. See `docs/agents/issue-tracker.md`.

### Triage labels

Uses the five default labels: `needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`. See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: one `GLOSSARY.md` and `docs/adr/` at the repo root. See `docs/agents/domain.md`.
