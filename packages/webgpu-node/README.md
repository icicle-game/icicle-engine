# @icicle-engine/webgpu-node

WebGPU for Node: `icicle-webgpu.node`, Dawn's `dawn.node` C++ N-API bindings ported onto
[wgpu-native](https://github.com/gfx-rs/wgpu-native) on Vulkan, including direct native window
presentation via `GPUCanvasContext` (X11 / Win32). `loadWebGpu()` loads the addon; the Node Host
and Desktop Host reach it through `createNodeGpu`.

## Prerequisites & Build

Building the native addon requires CMake (>= 3.20), Ninja, a C++20 compiler, `git`, and a Rust
toolchain (`rustup` / `cargo`, any recent `stable`):

```sh
pnpm --filter @icicle-engine/webgpu-node build:native
```

CMake fetches `wgpu-native` at the `GIT_TAG` pinned in `native/CMakeLists.txt`, applies
`native/wgpu-native.patch`, builds `wgpu-native` with `cargo build --release --locked`, and builds
`native/build/icicle-webgpu.node` with `libwgpu_native.so` (Linux) or `wgpu_native.dll` (Windows)
beside it.

To build offline or reuse an already-fetched checkout without hitting the network, pass a
checkout that already has its `ffi/webgpu-headers` submodule initialized and `native/wgpu-native.patch`
applied (`FETCHCONTENT_SOURCE_DIR_WGPU_NATIVE` skips FetchContent's download, submodule init, and
`PATCH_COMMAND`), with Cargo's crate cache already populated:

```sh
cmake -S packages/webgpu-node/native -B packages/webgpu-node/native/build -G Ninja \
  -DCMAKE_BUILD_TYPE=Release \
  -DFETCHCONTENT_SOURCE_DIR_WGPU_NATIVE=/path/to/wgpu_native-src
cmake --build packages/webgpu-node/native/build
```

## Windows x64 Cross-Compilation (from Linux with llvm-mingw)

1. Install the Rust `x86_64-pc-windows-gnullvm` target for the toolchain CMake invokes (`stable`
   by default, or whatever `RUSTUP_TOOLCHAIN` names):
   ```sh
   rustup target add --toolchain stable x86_64-pc-windows-gnullvm
   ```
2. Configure and build with `llvm-mingw` (UCRT + Clang/LLD) and the matching Windows `node.lib` and
   Node N-API headers:
   ```sh
   export PATH=/path/to/llvm-mingw/bin:$PATH
   export CARGO_TARGET_X86_64_PC_WINDOWS_GNULLVM_LINKER=/path/to/llvm-mingw/bin/x86_64-w64-mingw32-clang
   export CC_x86_64_pc_windows_gnullvm=/path/to/llvm-mingw/bin/x86_64-w64-mingw32-clang
   export CXX_x86_64_pc_windows_gnullvm=/path/to/llvm-mingw/bin/x86_64-w64-mingw32-clang++
   export AR_x86_64_pc_windows_gnullvm=/path/to/llvm-mingw/bin/x86_64-w64-mingw32-ar

   cmake -S packages/webgpu-node/native -B build-win -G Ninja \
     -DCMAKE_BUILD_TYPE=Release \
     -DCMAKE_TOOLCHAIN_FILE=/path/to/mingw.cmake \
     -DNODE_INCLUDE_DIR=/path/to/node/include/node \
     -DNODE_LIB_PATH=/path/to/node.lib
   cmake --build build-win
   ```

When `MINGW` + `Clang` is detected, `native/CMakeLists.txt` automatically selects
`x86_64-pc-windows-gnullvm`, sets `BINDGEN_EXTRA_CLANG_ARGS=--target=x86_64-w64-windows-gnu`, and
passes `-C target-feature=+crt-static` so `wgpu_native.dll` links `libunwind` statically; for all
`MINGW` builds it also passes `-static -static-libgcc -static-libstdc++` to `icicle-webgpu.node`,
so both binaries depend only on standard Windows / UCRT DLLs. Set
`-DWGPU_RUST_TARGET=x86_64-pc-windows-gnu` if building with GCC MinGW instead of `llvm-mingw`.

## Regenerating the N-API Glue (`native/gen/`)

The N-API interop bindings in `native/gen/src/dawn/node/interop/WebGPU.{h,cpp}` are generated from
the WebIDL files in `native/idl/` (`Browser.idl`, `webgpu.idl`, `Extensions.idl`) using Dawn's
`idlgen` (Go) and committed to the repository so normal builds need neither Go nor a Dawn checkout.

You only need to regenerate them when editing `native/idl/*.idl` or
`native/src/dawn/node/interop/WebGPU.{h,cpp}.tmpl`:

1. Check out Dawn at commit `77f9a9aa` (the upstream base of `native/src/`) and ensure Go is
   installed.
2. Run:
   ```sh
   DAWN_DIR=/path/to/dawn packages/webgpu-node/native/gen.sh
   ```
3. Rebuild (`pnpm --filter @icicle-engine/webgpu-node build:native`) and inspect `git diff
   packages/webgpu-node/native/gen/` to confirm only the intended IDL changes were emitted.

## Upgrading `wgpu-native`

1. Update `GIT_TAG` in `native/CMakeLists.txt` to the target `wgpu-native` release tag.
2. Check out that tag (or let CMake fetch it into `native/build/_deps/wgpu_native-src` with
   `git submodule update --init ffi/webgpu-headers`).
3. Rebase `native/wgpu-native.patch` onto the new tag and regenerate the patch file from
   `git diff > packages/webgpu-node/native/wgpu-native.patch`. Verify each patched path still
   converts aborts on bad input into WebGPU errors rather than terminating the process:
   - uncaptured error default handler, dropping `error_sink` mutex before callbacks and firing `device_lost_handler` at most once (`.take()`), plus drop paths (`WGPUDeviceImpl`, `WGPUTextureImpl`),
   - `wgpuBufferGetMappedRange` / `wgpuBufferGetConstMappedRange` returning `NULL` and `wgpuBufferMapAsync` rejecting invalid map modes without panicking,
   - `wgpuDevicePushErrorScope` supporting `ErrorFilter_Internal` and `wgpuDevicePopErrorScope` handling an empty stack (and releasing `error_sink` lock before invoking the callback),
   - `wgpuQueueSubmit`, `wgpuSurfaceConfigure`, `wgpuSurfaceGetCurrentTexture`, `wgpuInstanceCreateSurface`, and `wgpuInstanceProcessEvents` error paths,
   - `wgpuQuerySetDestroy` avoiding double release,
   - `setLabel` stubs in `src/unimplemented.rs`.
4. Diff `ffi/webgpu-headers/webgpu.h` and `ffi/wgpu.h` against `native/include/webgpu/webgpu_cpp.h`
   and update `webgpu_cpp.h`, `Converter.cpp`, `GPU.cpp`, or `GPUCanvasContext.cpp` for any enum,
   struct, or callback signature changes.
5. Rebuild for both Linux and Windows (`llvm-mingw`), then run:
   ```sh
   pnpm vitest run --project gpu-node packages/gpu packages/host-desktop packages/render/src/extract
   pnpm vitest run --project gpu-node
   ```

## Layout

- `native/src/`: `dawn.node` C++ bindings ported from Dawn `77f9a9aa` (the base of npm
  `webgpu@0.6.2`) onto `wgpu-native`, plus `GPUCanvasContext` and `AsyncRunner` extensions.
- `native/idl/`: WebGPU and native-window WebIDL definitions.
- `native/gen/`: committed `idlgen` output (`WebGPU.h`, `WebGPU.cpp`).
- `native/include/`: `node-addon-api` headers and `webgpu_cpp.h`.
- `native/wgpu-native.patch`: patch applied to `wgpu-native` during CMake configure.

## Licenses

Dawn's sources keep their BSD-3 headers (`native/LICENSE.dawn`); `wgpu-native` is dual-licensed
MIT / Apache-2.0 (`native/LICENSE.wgpu-native-MIT`, `native/LICENSE.wgpu-native-APACHE`);
`node-addon-api` is MIT (`native/LICENSE.node-addon-api`); the WebGPU IDL is under the W3C Software
and Document License (`native/LICENSE.webgpu-idl`). All license files are copied into desktop
portable packages alongside the native binaries.
