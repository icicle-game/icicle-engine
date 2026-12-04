# icicle-engine

## Communication

Chat replies use Chinese (简体中文).

## Ponytail

All coding tasks load the `ponytail` skill.

## TDD

All coding tasks follow TDD.

## Commands

Bun 1.4+ is required (`engines.bun`). Install dependencies with `bun install` (`bun.lock`). Inside the repo run tools with `bun run` / `bunx`; `npx` and `pnpm` are not used.

- TDD loop: `bun test` (`bun run test` runs unit + gpu-node with per-file process isolation, no browser). Unit only: `bun run test:unit`. GPU-node only: `bun run test:gpu`. One file: `bun run scripts/test-bun.ts --unit <file>` or `bun run scripts/test-bun.ts --gpu <file>`.
- `bun run typecheck` (incremental `tsc -b`), `bun run check --reporter=concise` (Biome), `bun run fix` (apply Biome fixes and formatting).
- Before committing: `bun run verify` (check + typecheck + test + test:browser).
- Every `icicle` command takes `--help`, which lists its flags (`bun packages/cli/src/bin.ts --help` lists the commands). `--scene` is an Asset Path, relative to the Project root like every other, in all of them.
- New Project: `bun packages/cli/src/bin.ts new <dir> [--template 3d|2d|virtual-geometry|realtime-gi|particles|showcase|crowd|orrery|swarm|physics-pile]` copies a Project Template from `templates/` or `examples/` (an example is stripped to a standalone Project; no `package.json`; the Bundled Engine resolves `@icicle-engine/*`).
- Publish Project: `bun packages/cli/src/bin.ts publish [projectDir] [--target desktop|web] [--out <dir>] [--name <name>] [--no-bake]` publishes a Project as a standalone Desktop bundle (a single compiled executable via `bun build --compile` beside its native shared libraries and Baked Data, with no external `runtime/`, `engine/`, or `node_modules/`) or a static Web bundle with Baked Data (also available in the Editor via `File > Publish Project…`, the Project menu, or `editor.run_command` `project.publish`).
- Preview Web Bundle: `bun packages/cli/src/bin.ts preview [dir] [--port <port>] [--host <host>]` serves a published Web bundle over HTTP with `Cross-Origin-Opener-Policy: same-origin` and `Cross-Origin-Embedder-Policy: require-corp`.
- Asset Ids: `bun packages/cli/src/bin.ts ids <projectDir> [--list|--check|--fix]` gives a Project's files their ids and refers to them by id (`--check` writes nothing). Run it after adding or copying Assets outside the Editor; a test checks every example, template and test Project.
- Run the self-hosted GPU Editor (the Editor App in `packages/editor`; native GLFW + WebGPU): `bun packages/cli/src/bin.ts editor [projectDir] [--adapter hardware|software] [--upscaler auto|none|tsr|wgsl-fsr|fsr3] [--theme glacier|glacier-light|basalt|glacier-contrast]` (or `bun run editor [projectDir]`); without `projectDir` it opens on the Start Screen. Without a window: `editor [projectDir] --serve [--http [host:]port] [--adapter …] [--theme …]` serves `main` (Edit Mode) and the Editor App `editor` over HTTP; agents drive it with `editor.state`, `editor.commands` and `editor.run_command` at `/__icicle/rpc/editor`.
- Editor screenshots: `bun packages/cli/src/bin.ts editor-shot <projectDir> | --demo --out <dir> [--theme all] [--state default,selected]` writes `<out>/<theme>-<state>.png` from a headless App Host (`--help` lists every state).
- MCP server for a Project: `bun packages/mcp/src/bin.ts <projectDir> [--read-only] [icicle serve's App flags]` (stdio), or for a running App (page, Editor, `icicle serve --http`): `bun packages/mcp/src/bin.ts --url <endpoint> [projectDir]`, where `--url auto[/<appId>] <projectDir>` reads the endpoint from the Project's `.icicle/endpoint.json` (also `icicle rpc --url auto --project <dir>`); hooking it into Claude Code and other clients is in `packages/mcp/README.md`.

Test layers, chosen by file suffix:

- `*.test.ts`: unit, Bun, no GPU.
- `*.gpu.test.ts`: gpu-node, Bun + wgpu-native on Vulkan (`@icicle-engine/webgpu-node` via `bun:ffi`). `navigator.gpu` is preinstalled and selects lavapipe (`llvmpipe`); `ICICLE_GPU=hardware` switches to the real GPU. Needs `mesa-vulkan-drivers` (for lavapipe) and the native FFI libraries, built once with `bun run --cwd packages/webgpu-node build:native` (CMake, a C++20 compiler, git, and a Rust toolchain / `cargo`) and `bun run --cwd packages/host-desktop build:native` (for Desktop Host tests).
- Unit and gpu-node tests run with `ICICLE_CHECK_BOUNDARIES` set: an Editor Panel whose reused Build Boundary differs from what it would build now throws `Build Boundary "panel:..." is stale at ...`; what it names changed without that Panel's `rebuild`.
- `os.tmpdir()` in a unit or gpu-node test file is the file's own directory, removed after its last hook, so a test removes nothing it makes there. It is inside the run's own, removed when the run ends; a run that leaves an `icicle-*` in it, such as from a browser command that does not remove what it makes, fails with `The test run left temporary directories behind: ...`.
- `*.browser.test.ts`: browser, headless Chromium (`bun run test:browser`), cross-origin isolated. Real GPU by default; `WEBGPU_ADAPTER=swiftshader` for the CPU fallback CI uses.

A new package needs a row in the allowed-edge table in `test/package-graph.test.ts`, a `tsconfig.json` whose `references` match its `@icicle-engine/*` dependencies, and an entry in the root `tsconfig.json`.

## Conventions

@docs/conventions.md

## Agent skills

### Issue tracker

Issues live in GitHub Issues for `icicle-game/icicle-engine`, used via the `gh` CLI. See `docs/agents/issue-tracker.md`.

### Triage labels

Uses the five default labels: `needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`. See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: one `GLOSSARY.md` and `docs/adr/` at the repo root. See `docs/agents/domain.md`.
