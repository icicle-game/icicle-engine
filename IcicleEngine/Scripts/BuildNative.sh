#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT="$ROOT/Native/Build"
mkdir -p "$OUT"

TARGET="${1:-all}"

build_cmake() {
  local name="$1"
  local lib="$2"
  local src_dir="$ROOT/Native/$name"
  local build_dir="$src_dir/Build"
  # The name the engine loader looks for, and the names this platform's toolchain may produce.
  local dest produced=()
  case "$(uname -s)" in
    MINGW*|MSYS*|CYGWIN*) dest="$lib.dll"; produced=("$lib.dll" "lib$lib.dll") ;;
    Darwin) dest="lib$lib.dylib"; produced=("$dest") ;;
    *) dest="lib$lib.so"; produced=("$dest") ;;
  esac
  # Drop previous copies so a build that produces nothing cannot leave a stale library in use.
  rm -f "$OUT/$dest"
  local f
  for f in "${produced[@]}"; do
    rm -f "$build_dir/$f" "$build_dir/Release/$f"
  done
  if [[ ! -f "$src_dir/CMakeLists.txt" ]]; then
    echo "error: $src_dir/CMakeLists.txt not found; cannot build $name" >&2
    exit 1
  fi
  cmake -S "$src_dir" -B "$build_dir" -DCMAKE_BUILD_TYPE=Release
  cmake --build "$build_dir" --config Release -j"$(nproc 2>/dev/null || echo 4)"
  local built=""
  for f in "${produced[@]}"; do
    [[ -z "$built" ]] && built="$(find "$build_dir" -maxdepth 2 -name "$f" -print -quit)"
  done
  if [[ -z "$built" ]]; then
    echo "error: building $name produced no $lib library in $build_dir" >&2
    exit 1
  fi
  cp -f "$built" "$OUT/$dest"
}

case "$TARGET" in
  webgpu|WebGpu)
    build_cmake WebGpu wgpu_native
    ;;
  desktop|Desktop)
    build_cmake Desktop icicle_desktop
    ;;
  text|Text)
    build_cmake Text icicle_text
    ;;
  jolt|Jolt)
    build_cmake Jolt icicle_jolt
    ;;
  text-wasm)
    "$ROOT/Scripts/BuildTextWasm.sh"
    exit 0
    ;;
  jolt-wasm)
    "$ROOT/Scripts/BuildJoltWasm.sh"
    exit 0
    ;;
  all)
    build_cmake WebGpu wgpu_native
    build_cmake Desktop icicle_desktop
    build_cmake Text icicle_text
    build_cmake Jolt icicle_jolt
    ;;
  *)
    echo "Usage: $0 [all|webgpu|desktop|text|jolt|text-wasm|jolt-wasm]" >&2
    exit 2
    ;;
esac

ls -lh "$OUT"
