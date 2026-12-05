#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TEXT_DIR="$ROOT/Native/Text"
OUT_WASM="${OUT_WASM:-$ROOT/Native/Wasm/icicle-text.wasm}"

FT_TAG="VER-2-15-0"
FT_COMMIT="37515cf56ba3349656049edbed89ffc6f6466f2d"
HB_TAG="15.1.0"
HB_COMMIT="3df40d9b98d6b32f0e4288d4ecfbb158ddb3a372"

# Reuse cached pinned sources from this tree or, in a git worktree, from the common repo checkout.
resolve_src_cache() {
  if [[ -n "${ICICLE_TEXT_SRC_CACHE:-}" ]]; then
    echo "$ICICLE_TEXT_SRC_CACHE"
    return
  fi
  local local_cache="$ROOT/.icicle/scratch/build-wasm"
  if [[ -d "$local_cache/freetype/.git" && -d "$local_cache/harfbuzz/.git" ]]; then
    echo "$local_cache"
    return
  fi
  local common_git
  if common_git="$(git -C "$ROOT" rev-parse --git-common-dir 2>/dev/null)"; then
    local shared_cache
    shared_cache="$(cd "$ROOT" && cd "$common_git/.." && pwd)/IcicleEngine/.icicle/scratch/build-wasm"
    if [[ -d "$shared_cache/freetype/.git" && -d "$shared_cache/harfbuzz/.git" ]]; then
      echo "$shared_cache"
      return
    fi
  fi
  echo "$local_cache"
}

ensure_pinned_repo() {
  local dir="$1" url="$2" tag="$3" expected="$4"
  if [[ ! -d "$dir/.git" ]]; then
    mkdir -p "$(dirname "$dir")"
    git clone -q --depth 1 --branch "$tag" "$url" "$dir"
  fi
  local actual
  actual="$(git -C "$dir" rev-parse HEAD)"
  if [[ "$actual" != "$expected" ]]; then
    echo "error: $dir is at '$actual', expected pinned commit '$expected'" >&2
    exit 1
  fi
  if [[ -n "$(git -C "$dir" status --porcelain)" ]]; then
    echo "error: $dir has a dirty working tree; clean or remove the cached repository" >&2
    exit 1
  fi
}

setup_emscripten() {
  if [[ -n "${EMCC:-}" ]]; then
    EMXX="${EMXX:-${EMCC%emcc}em++}"
  else
    local dotnet_root="${DOTNET_ROOT:-$HOME/.dotnet}"
    local sdk_dir
    sdk_dir="$(ls -d "$dotnet_root"/packs/Microsoft.NET.Runtime.Emscripten.*.Sdk.*/*/tools 2>/dev/null | sort -V | tail -n 1 || true)"
    if [[ -n "$sdk_dir" && -x "$sdk_dir/emscripten/emcc" ]]; then
      local pack_ver
      pack_ver="$(basename "$(dirname "$(dirname "$sdk_dir")")")"
      pack_ver="${pack_ver#Microsoft.NET.Runtime.Emscripten.}"
      pack_ver="${pack_ver%%.Sdk.*}"
      local node_bin cache_dir
      node_bin="$(ls "$dotnet_root"/packs/Microsoft.NET.Runtime.Emscripten."$pack_ver".Node.*/*/tools/bin/node 2>/dev/null | sort -V | tail -n 1 || true)"
      cache_dir="$(ls -d "$dotnet_root"/packs/Microsoft.NET.Runtime.Emscripten."$pack_ver".Cache.*/*/tools/emscripten/cache 2>/dev/null | sort -V | tail -n 1 || true)"
      export DOTNET_EMSCRIPTEN_LLVM_ROOT="${DOTNET_EMSCRIPTEN_LLVM_ROOT:-$sdk_dir/bin}"
      export DOTNET_EMSCRIPTEN_BINARYEN_ROOT="${DOTNET_EMSCRIPTEN_BINARYEN_ROOT:-$sdk_dir}"
      if [[ -n "$node_bin" ]]; then
        export DOTNET_EMSCRIPTEN_NODE_JS="${DOTNET_EMSCRIPTEN_NODE_JS:-$node_bin}"
      fi
      if [[ -n "$cache_dir" && -z "${EM_CACHE:-}" ]]; then
        export EM_CACHE="$cache_dir"
        export FROZEN_CACHE="${FROZEN_CACHE:-1}"
      fi
      EMCC="$sdk_dir/emscripten/emcc"
      EMXX="$sdk_dir/emscripten/em++"
      WASM_OPT="${WASM_OPT:-$sdk_dir/bin/wasm-opt}"
    elif command -v emcc >/dev/null 2>&1; then
      EMCC="$(command -v emcc)"
      EMXX="$(command -v em++)"
    else
      echo "error: emcc not found (install .NET wasm-tools workload or set EMCC)" >&2
      exit 1
    fi
  fi
  if [[ -z "${WASM_OPT:-}" ]] && command -v wasm-opt >/dev/null 2>&1; then
    WASM_OPT="$(command -v wasm-opt)"
  fi
}

SRC_CACHE="$(resolve_src_cache)"
FT_DIR="$SRC_CACHE/freetype"
HB_DIR="$SRC_CACHE/harfbuzz"

ensure_pinned_repo "$FT_DIR" "https://gitlab.freedesktop.org/freetype/freetype.git" "$FT_TAG" "$FT_COMMIT"
ensure_pinned_repo "$HB_DIR" "https://github.com/harfbuzz/harfbuzz.git" "$HB_TAG" "$HB_COMMIT"

setup_emscripten

BUILD_DIR="$ROOT/.icicle/scratch/build-wasm/obj"
rm -rf "$BUILD_DIR"
mkdir -p "$BUILD_DIR" "$(dirname "$OUT_WASM")"

COMMON_FLAGS=(
  -Oz
  -DNDEBUG
  -DFT2_BUILD_LIBRARY
  '-DFT_CONFIG_OPTIONS_H=<icicle_ftoption.h>'
  '-DFT_CONFIG_MODULES_H=<icicle_ftmodule.h>'
  -DHB_NO_MT
  -fvisibility=hidden
  -I"$TEXT_DIR/ConfigWasm"
  -I"$TEXT_DIR/Config"
  -I"$FT_DIR/include"
  -I"$HB_DIR/src"
)

FT_SOURCES=(
  "$FT_DIR/src/base/ftsystem.c"
  "$FT_DIR/src/base/ftinit.c"
  "$FT_DIR/src/base/ftdebug.c"
  "$FT_DIR/src/base/ftbase.c"
  "$FT_DIR/src/base/ftmm.c"
  "$FT_DIR/src/truetype/truetype.c"
  "$FT_DIR/src/sfnt/sfnt.c"
  "$FT_DIR/src/cff/cff.c"
  "$FT_DIR/src/psaux/psaux.c"
  "$FT_DIR/src/pshinter/pshinter.c"
  "$FT_DIR/src/psnames/psnames.c"
  "$FT_DIR/src/autofit/autofit.c"
  "$FT_DIR/src/smooth/smooth.c"
)

JOBS="$(nproc 2>/dev/null || echo 4)"
OBJS=()
PIDS=()

wait_slot() {
  while (( ${#PIDS[@]} >= JOBS )); do
    wait "${PIDS[0]}"
    PIDS=("${PIDS[@]:1}")
  done
}

compile_c() {
  local src="$1" obj="$2"
  OBJS+=("$obj")
  wait_slot
  "$EMCC" -std=c11 "${COMMON_FLAGS[@]}" -c "$src" -o "$obj" &
  PIDS+=($!)
}

for src in "${FT_SOURCES[@]}"; do
  compile_c "$src" "$BUILD_DIR/$(basename "${src%.c}").o"
done
compile_c "$TEXT_DIR/IcicleText.c" "$BUILD_DIR/IcicleText.o"

HB_OBJ="$BUILD_DIR/harfbuzz.o"
OBJS+=("$HB_OBJ")
wait_slot
"$EMXX" -std=c++17 "${COMMON_FLAGS[@]}" -fno-exceptions -fno-rtti -c "$HB_DIR/src/harfbuzz.cc" -o "$HB_OBJ" &
PIDS+=($!)

for pid in "${PIDS[@]}"; do
  wait "$pid"
done

EXPORTS=(
  _itx_alloc
  _itx_free
  _itx_version
  _itx_face_load
  _itx_face_unload
  _itx_instance
  _itx_shape
  _itx_shape_into
  _itx_shape_buffer
  _itx_glyph_for
  _itx_script
  _itx_analyze_codepoints
  _itx_metrics
  _itx_raster
)
EXPORT_LIST="$(IFS=,; echo "${EXPORTS[*]}")"

TMP_WASM="$BUILD_DIR/icicle-text.raw.wasm"
"$EMXX" -Oz -fno-exceptions -fno-rtti \
  -sSTANDALONE_WASM=1 \
  --no-entry \
  -sALLOW_MEMORY_GROWTH=1 \
  -sINITIAL_MEMORY=2097152 \
  -sSTACK_SIZE=262144 \
  -sERROR_ON_UNDEFINED_SYMBOLS=1 \
  -sEXPORTED_FUNCTIONS="$EXPORT_LIST" \
  "${OBJS[@]}" \
  -o "$TMP_WASM"

OPT_WASM="$BUILD_DIR/icicle-text.opt.wasm"
if [[ -n "${WASM_OPT:-}" && -x "$WASM_OPT" ]]; then
  "$WASM_OPT" -Oz --strip-debug --strip-producers \
    --enable-mutable-globals \
    --enable-nontrapping-float-to-int \
    --enable-bulk-memory \
    --enable-bulk-memory-opt \
    --enable-sign-ext \
    --enable-multivalue \
    "$TMP_WASM" -o "$OPT_WASM"
  mv -f "$OPT_WASM" "$OUT_WASM"
else
  mv -f "$TMP_WASM" "$OUT_WASM"
fi

chmod 644 "$OUT_WASM"
echo "Built $OUT_WASM ($(wc -c < "$OUT_WASM") bytes)"
