#!/usr/bin/env bash
# Rebuilds packages/importers/wasm/icicle-import.wasm from native/ and libdeflate at pinned versions
# with wasi-sdk, and test/icicle-import-counted.wasm, which counts its work for the tests. Run by hand
# when one of them changes; needs curl, tar and sha256sum. Downloads go to the repo's ignored .icicle/.
#
# With `sanitize`, builds native/sanitize.cpp with the system's clang under AddressSanitizer and
# UndefinedBehaviorSanitizer instead: run it on a directory of images to decode each and seeded
# mutations of each, and to bake seeded Meshes.
set -euo pipefail

importers_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
work="$importers_dir/../../.icicle/scratch/build-import"
sdk_version=34
sdk_sha256=b761e3a0721dbae9c09a0059e5fdb2bf917d1b4a8a7b430fb3b5aafb0984b2c4
libdeflate_version=1.25
libdeflate_sha256=fed5cd22f00f30cc4c2e5329f94e2b8a901df9fa45ee255cb70e2b0b42344477
mkdir -p "$work"

fetch() { # <file> <sha256> <url>; keeps a file that is there
  [ -f "$work/$1" ] || curl -fsSL -o "$work/$1" "$3"
  echo "$2  $work/$1" | sha256sum -c --quiet
  tar -xzf "$work/$1" -C "$work"
}
fetch libdeflate.tar.gz "$libdeflate_sha256" \
  "https://github.com/ebiggers/libdeflate/releases/download/v$libdeflate_version/libdeflate-$libdeflate_version.tar.gz"
libdeflate="$work/libdeflate-$libdeflate_version"
sources=(import jpeg mips png sdf)
objs="$work/objs"
rm -rf "$objs"
mkdir -p "$objs"

build() { # <clang> <flags>...
  local clang=$1
  shift
  for src in deflate_decompress utils x86/cpu_features; do
    "$clang" "$@" -I "$libdeflate" -c "$libdeflate/lib/$src.c" -o "$objs/ld-$(basename "$src").o"
  done
  for src in "${sources[@]}"; do
    "$clang++" "$@" -std=c++20 -fno-exceptions -fno-rtti -Wall -Wextra -Werror -I "$libdeflate" \
      -c "$importers_dir/native/$src.cpp" -o "$objs/$src.o"
  done
}

if [ "${1:-}" = sanitize ]; then
  flags=(-g -O2 -ffp-contract=off -DICICLE_CHECKED -fsanitize=address,undefined
    -fno-sanitize-recover=all)
  sources+=(sanitize)
  build clang "${flags[@]}"
  clang++ "${flags[@]}" "$objs"/*.o -o "$work/sanitize"
  echo "$work/sanitize"
  exit
fi

sdk="$work/wasi-sdk-$sdk_version.0-x86_64-linux"
[ -x "$sdk/bin/clang" ] || fetch wasi-sdk.tar.gz "$sdk_sha256" \
  "https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-$sdk_version/wasi-sdk-$sdk_version.0-x86_64-linux.tar.gz"
flags=(--target=wasm32-wasip1 "--sysroot=$sdk/share/wasi-sysroot" -O3 -msimd128 -mbulk-memory
  -DNDEBUG -ffp-contract=off "-ffile-prefix-map=$work=." "-ffile-prefix-map=$importers_dir=.")
link() { # <file> <flags>...
  local file=$1
  shift
  build "$sdk/bin/clang" "${flags[@]}" "$@"
  # No start files: nothing runs before the first call. A stack overflow traps.
  "$sdk/bin/clang++" "${flags[@]}" -nostartfiles -Wl,--no-entry -Wl,--stack-first \
    -Wl,-z,stack-size=1048576 -Wl,--strip-all "$objs"/*.o -o "$importers_dir/$file"
  sha256sum "$importers_dir/$file"
}
mkdir -p "$importers_dir/wasm"
link wasm/icicle-import.wasm
link test/icicle-import-counted.wasm -DICICLE_COUNTED
