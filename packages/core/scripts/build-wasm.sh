#!/usr/bin/env bash
# Rebuilds packages/core/src/ecs-wasm.ts from native/ecs.cpp. WASI_SDK is wasi-sdk 34's directory.
set -euo pipefail
core="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
out="$(mktemp)"
"$WASI_SDK/bin/clang++" --target=wasm32-unknown-unknown -O3 -msimd128 -mnontrapping-fptoint -mbulk-memory -matomics -std=c++20 \
  -fno-exceptions -fno-rtti -ffp-contract=off -nostdlib -ffreestanding -Wall -Wextra "$core/native/ecs.cpp" -o "$out" \
  -Wl,--no-entry,--import-memory,--shared-memory,--max-memory=1073741824,--strip-all,--export=__stack_pointer \
  -Wl,--export-dynamic
{
  echo '/** native/ecs.cpp as WebAssembly, in base64; built by scripts/build-wasm.sh. */'
  echo "export const ecsWasm: string ="
  echo "  \"$(base64 -w0 "$out")\";"
} > "$core/src/ecs-wasm.ts"
wc -c < "$out"
