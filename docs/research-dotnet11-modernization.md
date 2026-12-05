# Research: .NET 11 WebAssembly AOT/Threads/Emscripten & C# Naming Audit

## 1. WebAssembly AOT & NativeFileReference Empirical Probe
- SDK: `.NET 11.0.100` (`wasm-tools` + `wasm-experimental` installed)
- Bundled Emscripten: `Microsoft.NET.Runtime.Emscripten.6.0.2.Sdk.linux-x64` (`clang 23.1.0`, `wasm-opt`, `node`)
- Runtime packs available:
  - `Microsoft.NETCore.App.Runtime.Mono.browser-wasm`
  - `Microsoft.NETCore.App.Runtime.Mono.multithread.browser-wasm`
  - `Microsoft.NETCore.App.Runtime.AOT.linux-x64.Cross.browser-wasm`
- Cold probe (`RunAOTCompilation=true`, `WasmStripILAfterAOT=true`, `InvariantGlobalization=true`, `<NativeFileReference Include="probe.c" />`):
  - **Exit code**: 0 (wall time **44.99s** cold)
  - Compiler flags auto-enabled: `-fwasm-exceptions -msimd128 -O2` + `wasm-opt --enable-simd --strip-dwarf`
  - Output sizes (Brotli): `dotnet.native.wasm.br` = **1.3 MB**, `System.Private.CoreLib.wasm.br` = **252 KB**
  - Confirms both **Wasm AOT SIMD** and **direct C static linking (`<NativeFileReference>`)** work cleanly with zero external installs.
- Decision input: Full engine Wasm AOT takes ~1–3 min cold, so `icicle publish --target web` should expose `--profile release|fast` (`fast` = Mono IL interpreter + trimming + `InvariantGlobalization=true` for rapid iteration/tests; `release` = full `RunAOTCompilation=true` + `WasmStripILAfterAOT=true` + SIMD for production).
- For `native/text` in Web: keeping `native/wasm/icicle-text.wasm` (built from pinned FreeType 2.15.0 + HarfBuzz 15.1.0 in `.icicle/scratch/build-wasm`) works for BOTH `--profile fast` (no Emscripten relink required!) and `--profile release`, while eliminating the per-call `new WebAssembly.Instance` bug in `textProbeFace` and using persistent scratch buffers + `JSType.MemoryView` removes the alloc/free churn without slowing down `--profile fast` links. In `release` AOT builds (or optional flag), static linking via `<NativeFileReference>` is also viable because `emcc` is bundled.

## 2. Direct `libwgpu_native.so` FFI Inspection
- `native/build/libwgpu_native.so` (9.5 MB, `wgpu-native` v29.0.1.1 pinned at `6aed50955d934ac36049ba8d002034841633ae02`) exports **232** `wgpu*` C ABI symbols.
- `native/webgpu/src/` wrapper (`ffi_api.cpp` 1,982 + `wgpu_enums.h` 461 + `mini_json.h` 252 = **2,695 LOC**, `libicicle_webgpu.so` 219 KB) exists solely because `bun:ffi` could not marshal nested structs or native callbacks.
- `native/webgpu/wgpu-native.patch` patches `wgpu-native` Rust `src/` (non-fatal drop/error handlers, `ErrorFilter::Internal`, `SinkCallback`, no-op `*SetLabel` stubs) and stays untouched.
- Note: `native/webgpu/build` was previously cleaned, so `webgpu.h` + `wgpu.h` from commit `6aed50955d934ac36049ba8d002034841633ae02` will be referenced/fetched (shallow pinned fetch matching `CMakeLists.txt`) in `T11` to verify exact byte-for-byte `sizeof`/`offsetof` of every `[StructLayout(LayoutKind.Sequential)]` binding against a C compiler check!

## 3. Repository-Wide C# Folder & File Naming Audit
- Root layout (`src/`, `tests/`, `docs/`, `native/`, `scripts/`, `examples/`, `templates/`): already idiomatic `.NET` repo convention.
- `src/` and `tests/`: all 487 `.cs` files and all C# project/code subdirectories are already `PascalCase`.
  - Non-PascalCase test fixture dir: `tests/Icicle.Importers.Tests/Fixtures/jpeg/` -> `Fixtures/Jpeg/`.
  - Single-type file mismatches:
    - `src/Icicle.Editor/Themes.cs` (`EditorThemes`) -> `EditorThemes.cs`
    - `src/Icicle.Editor/I18n/LocaleResolver.cs` (`EditorLocales`) -> `EditorLocales.cs`
    - `src/Icicle.Editor/Controls/Filter.cs` (`PanelFilter`) -> `PanelFilter.cs`
    - `src/Icicle.Editor/Controls/List.cs` (`EditorList`) -> `EditorList.cs`
    - `src/Icicle.Render/Extract/DeformExtract.cs` (`DeformExtractPlugin`) -> `DeformExtractPlugin.cs`
  - Empty wrapper project `src/Icicle.Types/` (only `Optional.cs`, `NullableValue<T>` has 0 refs in `src/`, `Optional<T>` used in 4 files of `Icicle.Core`) -> merge `Optional<T>` into `src/Icicle.Core/Optional.cs`, delete `NullableValue<T>` & `src/Icicle.Types/`.
  - Platform-standard lowercase assets preserved: `wwwroot/{index.html,main.js,icicle-browser.js}`, `I18n/{en-US.json,zh-CN.json}`, `Fonts/{fonts.json,icicle-icons.ttf,NotoSansSC-GB2312.ttf}`.
- `examples/` and `templates/` (12 projects):
  - All 12 `src/game.cs` + `src/game.cs.uid` -> `src/Game.cs` + `src/Game.cs.uid` (preserving all 10-char `Asset Id`s).
  - All 10 `examples/<kebab>` -> PascalCase (`Crowd`, `Hello`, `Orrery`, `Particles`, `PhysicsPile`, `RealtimeGi`, `Showcase`, `Swarm`, `UiUpscale`, `VirtualGeometry`).
  - Both `templates/2d` and `templates/3d` -> `templates/Template2D` and `templates/Template3D` (valid C# project/namespace identifiers for `.csproj`), while `ProjectTemplateCopier` continues to expose/accept standard kebab-case CLI slugs (`3d`, `2d`, `physics-pile`, `realtime-gi`, `virtual-geometry`, `ui-upscale`, etc.) AND PascalCase names.
  - All `examples/*/__golden__` (JS Vitest convention) -> `examples/*/Golden`.
  - Authoring asset trees (`assets/`, `project.icicle`, `*.scene`, `*.material`, `*.vfx`, `*.run`) retain canonical forward-slash `assets/...` paths to preserve TOML asset-path contract.
  - `templates/*/.gitignore` and `ProjectTemplateCopier.cs`: remove legacy `node_modules/` and `StandaloneTsconfigContent`; add `bin/`, `obj/`, `release/`.
