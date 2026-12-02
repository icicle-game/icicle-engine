# @icicle-engine/webgpu-node

WebGPU for Node: `icicle-webgpu.node`, Dawn's dawn.node bindings ported onto
[wgpu-native](https://github.com/gfx-rs/wgpu-native), on Vulkan. `loadWebGpu()` loads it; the
Node Host reaches it through `createNodeGpu`.

## Build

Needs CMake, Ninja, a C++20 compiler, git and Rust (cargo):

```sh
pnpm --filter @icicle-engine/webgpu-node build:native
```

CMake fetches wgpu-native at the tag in `native/CMakeLists.txt`, applies
`native/wgpu-native.patch` and builds it with `cargo build --release`, then builds the addon into
`native/build/`, with `libwgpu_native.so` (or `wgpu_native.dll`) beside it. To build without
fetching, pass `-DFETCHCONTENT_SOURCE_DIR_WGPU_NATIVE=<a patched checkout>`.

The patch turns wgpu-native's aborts on bad input (labels, an empty error scope stack, failed
submits and surface configuration, releases, `getMappedRange`) into WebGPU errors, and fixes a
query set released twice. To move to a newer wgpu-native, change the tag and redo the patch
against it (`git diff` in the fetched checkout, `native/build/_deps/wgpu_native-src`).

## Layout

- `native/src/`: dawn.node as of Dawn `77f9a9aa` (the source of npm `webgpu@0.6.2`); the first
  commit of this package is those files unchanged, so `git diff` against it shows the port.
- `native/gen/`: the N-API glue Dawn's idlgen generates from `native/idl/`, committed so the build
  needs no Go. After changing the IDL or the templates, regenerate it with
  `DAWN_DIR=<Dawn checkout at 77f9a9aa> native/gen.sh` (needs Go).
- `native/include/`: node-addon-api and Dawn's `webgpu_cpp.h`.

## Licenses

Dawn's sources keep their BSD-3 headers (`native/LICENSE.dawn`); wgpu-native is MIT or
Apache-2.0 (`native/LICENSE.wgpu-native-*`); node-addon-api is MIT
(`native/LICENSE.node-addon-api`); the WebGPU IDL is under the W3C Software and Document License
(`native/LICENSE.webgpu-idl`).
