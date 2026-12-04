#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT="$ROOT/native/build"
mkdir -p "$OUT"

TARGET="${1:-all}"

copy_lib() {
  local src="$1"
  if [[ -f "$src" ]]; then
    cp -f "$src" "$OUT/"
  fi
}

build_cmake() {
  local name="$1"
  local src_dir="$ROOT/native/$name"
  local build_dir="$src_dir/build"
  if [[ ! -f "$src_dir/CMakeLists.txt" ]]; then
    echo "Skipping $name (no CMakeLists.txt yet)"
    return 0
  fi
  cmake -S "$src_dir" -B "$build_dir" -DCMAKE_BUILD_TYPE=Release
  cmake --build "$build_dir" --config Release -j"$(nproc 2>/dev/null || echo 4)"
  find "$build_dir" -maxdepth 2 \( -name 'libicicle_*.so' -o -name 'libwgpu_native.so' -o -name 'icicle_*.dll' -o -name 'wgpu_native.dll' -o -name 'libicicle_*.dylib' -o -name 'libwgpu_native.dylib' \) -exec cp -f {} "$OUT/" \;
}

case "$TARGET" in
  webgpu|desktop|text)
    build_cmake "$TARGET"
    ;;
  all)
    build_cmake webgpu
    build_cmake desktop
    build_cmake text
      ;;
  *)
    echo "Usage: $0 [all|webgpu|desktop|text]" >&2
    exit 2
    ;;
esac

ls -lh "$OUT"
