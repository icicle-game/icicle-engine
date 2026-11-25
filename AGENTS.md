# icicle-engine

## Communication

Chat replies use Chinese (简体中文).

## Ponytail

All coding tasks load the `ponytail` skill.

## TDD

All coding tasks follow TDD.

## Commands

pnpm 12.21.0 is required (`engines.pnpm` makes older pnpm fail). Get it with `corepack enable pnpm` (set `COREPACK_ENABLE_DOWNLOAD_PROMPT=0` when not on a TTY) or `npm i -g pnpm@12.21.0`. Inside the repo run tools with `pnpm exec` / `pnpm dlx`; `npx` is rejected.

- TDD loop: `pnpm test` (unit + gpu-node + editor, no browser). One file: `pnpm vitest run <file>`. Watch: `pnpm vitest --project unit` (Editor: `--project editor`). Rerun failures: `pnpm vitest run --last-failed`.
- `pnpm typecheck` (incremental `tsc -b`), `pnpm check --reporter=concise` (Biome), `pnpm fix` (apply Biome fixes and formatting).
- Before committing: `pnpm verify` (check + typecheck + test + test:browser).
- New Project: `node packages/cli/src/bin.ts new <dir> [--template 3d|2d]` copies a Project Template from `templates/` (no `package.json`; the Editor resolves `@icicle-engine/*` to the Bundled Engine).
- Package the Editor: `pnpm package:editor [--platform linux|win32|all]` builds the Linux tar.xz and the Windows zip (both by default) in `dist/editor/`, each also unpacked there; needs `cc` with static glibc, `unzip`, `zip`, `tar`, `xz`. Then `pnpm test:artifact` checks both and runs the Linux one headless (minutes, about 1 GB of disk; not in `pnpm verify`).
- MCP server for a Project: `node packages/mcp/src/bin.ts <projectDir> [--read-only] [icicle serve's App flags]` (stdio), or for a running App (page, Editor, `icicle serve --http`): `node packages/mcp/src/bin.ts --url <endpoint> [projectDir]`, where `--url auto[/<appId>] <projectDir>` reads the endpoint from the Project's `.icicle/endpoint.json` (also `icicle rpc --url auto --project <dir>`); hooking it into Claude Code and other clients is in `packages/mcp/README.md`.

Test layers, chosen by file suffix:

- `*.test.ts`: unit, Node, no GPU (outside `packages/editor`).
- `packages/editor/src/**/*.test.{ts,tsx}`: editor, happy-dom + the Solid plugin (solid-js under plain Node is its server build, with no reactivity). `pnpm test` includes it.
- `*.gpu.test.ts`: gpu-node, Node + Dawn. `navigator.gpu` is preinstalled and is lavapipe; `ICICLE_GPU=hardware` switches to the real GPU. Needs `mesa-vulkan-drivers`.
- `*.browser.test.ts` (`.tsx` for Editor components): browser, headless Chromium (`pnpm test:browser`), cross-origin isolated. Real GPU by default; `WEBGPU_ADAPTER=swiftshader` for the CPU fallback CI uses.
- `*.electron.test.ts`: electron, the Editor in Electron via Playwright `_electron` (`pnpm test:electron`; not in `pnpm verify`). Headless when `DISPLAY` is unset. Real GPU by default; CI runs it with `WEBGPU_ADAPTER=swiftshader`.
- `packages/*/scripts/**/*.artifact.test.ts`: artifact, the packaged Editor in `dist/editor/` (`pnpm test:artifact`, after `pnpm package:editor`; not in `pnpm verify`). Structure of both artifacts, and the Linux one run headless through its launcher. Real GPU by default; `WEBGPU_ADAPTER=swiftshader` for the CPU fallback.

Run the Editor on a Project: `pnpm --filter @icicle-engine/editor-electron dev [<projectDir>] [electron switches]` (no `--`: Chromium ignores switches after it); without a directory it opens the start screen. On Linux without a setuid `chrome-sandbox`, add `--no-sandbox`.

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
