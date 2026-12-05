# icicle-engine

## Communication

Chat replies use Chinese (简体中文).

## Ponytail

All coding tasks load the `ponytail` skill.

## TDD

All coding tasks follow TDD.

## Commands

**.NET 11 SDK** (`global.json`, `11.0.100`, `net11.0` / C# latest) is required. For WebAssembly builds install the `wasm-tools` and `wasm-experimental` workloads (`dotnet workload install wasm-tools wasm-experimental`). Native shared libraries (`libwgpu_native`, `libicicle_webgpu`, `libicicle_desktop`, `libicicle_text`) are built once into `native/build/` with `./scripts/build-native.sh` (CMake, C++20 compiler, git, Rust `cargo`, and `mesa-vulkan-drivers` for headless software Vulkan `llvmpipe`).

- Solution: `IcicleEngine.slnx` (17 `src/Icicle.*` projects + 12 `tests/Icicle.*.Tests` projects) plus standalone `src/Icicle.WebRunner` (`Microsoft.NET.Sdk.WebAssembly`, default Mono runtime `UseMonoRuntime=true`).
- Build (Release, AOT/Trim analyzers, `NuGetAudit` error gate): `dotnet build IcicleEngine.slnx -c Release` and `dotnet build src/Icicle.WebRunner -c Release`.
- Test (all unit + real `llvmpipe` Vulkan GPU tests with UI boundary staleness check): `ICICLE_CHECK_BOUNDARIES=1 dotnet test IcicleEngine.slnx -v minimal`. Single suite: `ICICLE_CHECK_BOUNDARIES=1 dotnet test tests/Icicle.Core.Tests -v minimal`.
- Vulnerability audit: `dotnet list IcicleEngine.slnx package --vulnerable --include-transitive`.
- Every `icicle` command takes `--help`, which lists its flags (`dotnet run --project src/Icicle.Cli -- --help`). `--scene` is an Asset Path, relative to the Project root like every other, in all of them.
- New Project: `dotnet run --project src/Icicle.Cli -- new <dir> [--template 3d|2d|virtual-geometry|realtime-gi|particles|showcase|crowd|orrery|swarm|physics-pile]` copies a Project Template from `templates/` or `examples/` into a standalone Project (`project.icicle` + `src/Game.cs` + `assets/`).
- Publish Project: `dotnet run --project src/Icicle.Cli -- publish [projectDir] [--target desktop|web] [--out <dir>] [--name <name>] [--no-bake] [--no-aot]` publishes either a standalone Desktop bundle (single `PublishAot=true` native executable beside the 4 native shared libraries, `LICENSES/`, and `baked/`) or a static Web bundle (`.NET 11` Mono `browser-wasm` + `icicle-browser.js` + `icicle-text.wasm` + `baked/`, pre-compressed `.br`/`.gz`, also callable via Editor `project.publish`).
- Preview Web Bundle: `dotnet run --project src/Icicle.Cli -- preview [dir] [--port <port>] [--host <host>]` serves a published Web bundle over HTTP with `Cross-Origin-Opener-Policy: same-origin` and `Cross-Origin-Embedder-Policy: require-corp`.
- Asset Ids: `dotnet run --project src/Icicle.Cli -- ids <projectDir> [--list|--check|--fix]` assigns and validates 10-char `Asset Id`s (`--check` writes nothing). `ExamplesAndTemplatesTests` verifies every template and example.
- Run the self-hosted GPU Editor (`src/Icicle.Editor`; pure JSON-RPC client, zero dependency on `Icicle.Render`): `dotnet run --project src/Icicle.Cli -- editor [projectDir] [--adapter hardware|software] [--upscaler auto|none|tsr|wgsl-fsr|fsr3] [--theme glacier|glacier-light|basalt|glacier-contrast]`. Without `projectDir` it opens on the Start Screen. Headless HTTP mode: `editor [projectDir] --serve [--http [host:]port] [--adapter …] [--theme …]` serves `main` and `editor` at `/__icicle/rpc/editor`.
- Editor screenshots: `dotnet run --project src/Icicle.Cli -- editor-shot <projectDir> | --demo --out <dir> [--theme all] [--state default,selected]` writes `<out>/<theme>-<state>.png` from a headless App Host (`--help` lists all 33 states).
- MCP server (stdio, zero-dep AOT-safe): `dotnet run --project src/Icicle.Mcp -- <projectDir> [--read-only]`, or attach to a running App: `dotnet run --project src/Icicle.Mcp -- --url auto[/<appId>] <projectDir>`.

## Architecture & Supply-Chain Guards

- Enforced by `tests/Icicle.Architecture.Tests`:
  - Package dependency graph allowlist (add a new row when adding a project, plus add to `IcicleEngine.slnx`).
  - Zero third-party dependencies in core/engine libraries; approved NuGet allowlist centralized in `Directory.Packages.props` (`NuGetAudit=true`, `NU1901–NU1904` as errors).
  - Minimal native boundary: only `native/{webgpu,desktop,text}` (plus `native/wasm/icicle-text.wasm` for browser text shaping). All CPU algorithms (ECS, NavMesh, `BepuPhysics`, WESL linker, TOML, glTF/VRM, PNG/JPEG/Mipmap/Mesh SDF/MikkTSpace/Meshoptimizer) are pure managed C# shared across Native and Web.
  - `Icicle.UI` never depends on `Icicle.Editor`; `Icicle.Editor` never depends on `Icicle.Render`.
  - No `ADR-xxxx`, `Fixes #`, `issue_xx_`, or `See docs/` tokens in `.cs` sources, comments, logs, or test names.
  - `[LibraryImport]` only (no `[DllImport]`), zero-reflection JSON (`Utf8JsonWriter`/`JsonDocument`/`JsonNode`), `IsAotCompatible` & `IsTrimmable` 0 warnings.
  - `ICICLE_CHECK_BOUNDARIES=1`: an Editor Panel whose reused `BuildBoundary` differs from what it would build now throws `Build Boundary "panel:..." is stale at ...`.

## Conventions

@docs/conventions.md

## Agent skills

### Issue tracker

Issues live in GitHub Issues for `icicle-game/icicle-engine`, used via the `gh` CLI. See `docs/agents/issue-tracker.md`.

### Triage labels

Uses the five default labels: `needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`. See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: one `GLOSSARY.md` and `docs/adr/` at the repo root. See `docs/agents/domain.md`.
