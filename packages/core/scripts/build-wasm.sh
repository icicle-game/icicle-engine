#!/usr/bin/env bash
# Rebuilds packages/core/src/ecs-wasm.ts from native/ecs.cpp with wasi-sdk at a pinned version. Run by
# hand when it changes; needs curl, tar and sha256sum. Downloads go to the repo's ignored .icicle/,
# unless WASI_SDK names a directory that has it.
set -euo pipefail

core="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
work="$core/../../.icicle/scratch/build-ecs"
sdk_version=34
sdk_sha256=b761e3a0721dbae9c09a0059e5fdb2bf917d1b4a8a7b430fb3b5aafb0984b2c4
name="wasi-sdk-$sdk_version.0-x86_64-linux"
sdk="${WASI_SDK:-$work/$name}"
mkdir -p "$work"
if [ ! -x "$sdk/bin/clang++" ]; then
  curl -fsSL -o "$work/$name.tar.gz" \
    "https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-$sdk_version/$name.tar.gz"
  echo "$sdk_sha256  $work/$name.tar.gz" | sha256sum -c --quiet
  tar -xzf "$work/$name.tar.gz" -C "$work"
fi

wasm="$work/ecs.wasm"
"$sdk/bin/clang++" --target=wasm32-unknown-unknown -O3 -msimd128 -mnontrapping-fptoint -mbulk-memory \
  -matomics -std=c++20 -fno-exceptions -fno-rtti -ffp-contract=off -nostdlib -ffreestanding \
  -Wall -Wextra -Werror "$core/native/ecs.cpp" -o "$wasm" \
  -Wl,--no-entry,--import-memory,--shared-memory,--max-memory=4294967296,--strip-all,--export=__stack_pointer
cat > "$core/src/ecs-wasm.ts" <<END
/** The sha256 of the native/ecs.cpp that scripts/build-wasm.sh built this from. */
export const ecsSource = "$(sha256sum < "$core/native/ecs.cpp" | cut -d" " -f1)";
/** native/ecs.cpp as WebAssembly, in base64. */
export const ecsWasm: string =
  "$(base64 -w0 "$wasm")";
END
wc -c < "$wasm"
