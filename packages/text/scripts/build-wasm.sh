#!/usr/bin/env bash
# Rebuilds packages/text/wasm/icicle-text.wasm from native/icicle_text.c, FreeType and HarfBuzz at
# pinned versions with wasi-sdk. Run by hand when one of them is upgraded; needs curl, git, tar and
# sha256sum. Downloads go to the repo's ignored .icicle/.
set -euo pipefail

text_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
work="$text_dir/../../.icicle/scratch/build-wasm"
sdk_version=34
sdk_sha256=b761e3a0721dbae9c09a0059e5fdb2bf917d1b4a8a7b430fb3b5aafb0984b2c4
freetype_tag=VER-2-15-0
freetype_commit=37515cf56ba3349656049edbed89ffc6f6466f2d
harfbuzz_tag=15.1.0
harfbuzz_commit=3df40d9b98d6b32f0e4288d4ecfbb158ddb3a372
mkdir -p "$work"

sdk="$work/wasi-sdk-$sdk_version.0-x86_64-linux"
if [ ! -x "$sdk/bin/clang" ]; then
  curl -fsSL -o "$work/wasi-sdk.tar.gz" \
    "https://github.com/WebAssembly/wasi-sdk/releases/download/wasi-sdk-$sdk_version/wasi-sdk-$sdk_version.0-x86_64-linux.tar.gz"
  echo "$sdk_sha256  $work/wasi-sdk.tar.gz" | sha256sum -c --quiet
  tar -xzf "$work/wasi-sdk.tar.gz" -C "$work"
fi

checkout() { # <dir name> <url> <tag> <commit>
  [ -d "$work/$1" ] || git clone -q --depth 1 --branch "$3" "$2" "$work/$1"
  local head
  head="$(git -C "$work/$1" rev-parse HEAD)"
  [ "$head" = "$4" ] || { echo "$1 is at $head, expected $4" >&2; exit 1; }
}
checkout freetype https://gitlab.freedesktop.org/freetype/freetype.git "$freetype_tag" "$freetype_commit"
checkout harfbuzz https://github.com/harfbuzz/harfbuzz.git "$harfbuzz_tag" "$harfbuzz_commit"

ft="$work/freetype"
hb="$work/harfbuzz/src"
common=(--target=wasm32-wasip1 "--sysroot=$sdk/share/wasi-sysroot" -Oz -DNDEBUG
  "-ffile-prefix-map=$work=." "-ffile-prefix-map=$text_dir=.")
ft_flags=("-DFT_CONFIG_OPTIONS_H=<icicle_ftoption.h>"
  "-DFT_CONFIG_MODULES_H=<icicle_ftmodule.h>" -I "$text_dir/native/config" -I "$ft/include")
objs="$work/objs"
rm -rf "$objs"
mkdir -p "$objs"

for src in base/ftsystem.c base/ftinit.c base/ftdebug.c base/ftbase.c base/ftmm.c \
  truetype/truetype.c sfnt/sfnt.c cff/cff.c psaux/psaux.c pshinter/pshinter.c \
  psnames/psnames.c autofit/autofit.c smooth/smooth.c; do
  "$sdk/bin/clang" "${common[@]}" "${ft_flags[@]}" -DFT2_BUILD_LIBRARY -c "$ft/src/$src" -o "$objs/$(basename "$src" .c).o"
done
"$sdk/bin/clang++" "${common[@]}" -DHB_NO_MT -fno-exceptions -fno-rtti \
  -c "$hb/harfbuzz.cc" -o "$objs/harfbuzz.o"
"$sdk/bin/clang" "${common[@]}" "${ft_flags[@]}" -I "$hb" \
  -c "$text_dir/native/icicle_text.c" -o "$objs/icicle_text.o"

mkdir -p "$text_dir/wasm"
"$sdk/bin/clang++" "${common[@]}" -mexec-model=reactor -fno-exceptions -fno-rtti \
  -Wl,--strip-all "$objs"/*.o -o "$text_dir/wasm/icicle-text.wasm"
sha256sum "$text_dir/wasm/icicle-text.wasm"
