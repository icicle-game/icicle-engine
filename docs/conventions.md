# Conventions

## Source text

Code comments, log and error messages, and test names describe behavior directly. They never cite a document, ADR, issue or PR (no `See docs/...`, `Fixes #42`, `issue_42_...`, `ADR-0076`).

Commit messages and PR descriptions may reference issues (e.g. `Fixes #42`).

## Optional and Nullable types

All projects compile with `<Nullable>enable</Nullable>`, `<IsAotCompatible>true</IsAotCompatible>`, and `<IsTrimmable>true</IsTrimmable>` (outside test and WebAssembly projects).

- Use standard C# nullable annotations (`T?`) for ordinary optional values and parameters.
- When wire protocols or component/schema patches must distinguish **omitted** from **explicit `null`**, use `Optional<T>` from `Icicle.Core` (e.g. `Optional<T?>`).
- Native interop uses source-generated `[LibraryImport]` only (never `[DllImport]`).
- JSON serialization is zero-reflection (`Utf8JsonWriter`, `JsonDocument`, `JsonNode`/`JsonObject`/`JsonArray`; never reflection `JsonSerializer`).

## Repository layout and naming

- The repository root contains only non-implementation files and directories (`docs/`, `README.md`, `AGENTS.md`, `CLAUDE.md`, `GLOSSARY.md`, dotfiles, etc.).
- All concrete engine implementation lives under `IcicleEngine/` (`IcicleEngine.slnx`, `Directory.Build.props`, `Directory.Packages.props`, `global.json`, `Src/`, `Tests/`, `Templates/`, `Examples/`, `Native/`, `Scripts/`).
- Every directory, `.cs` source file, and `.sh` script inside `IcicleEngine/` uses `PascalCase` (excluding build/tool directories `bin/`, `obj/`, `.icicle/`, `.vscode/`, `_deps/`, `TestResults/`, `Build/` internals, and `wwwroot/` as the documented `Microsoft.NET.Sdk.WebAssembly` default).
- Templates and examples place scripts in `Src/Game.cs` and authoring assets in `Assets/{Materials,Models,Scenes,Sprites,Textures,Vfx}/`, preserving 10-character `Asset Id` values.
