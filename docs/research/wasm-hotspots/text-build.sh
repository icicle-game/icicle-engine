#!/bin/bash
set -e
text_dir=/home/loki/Workspace/icicle-game/icicle-engine/.claude/worktrees/agent-afb4e01bd4beb3dd2/packages/text
work=/home/loki/.cache/icicle-shots/toolchains/text-wasm/build-wasm
sdk=$work/wasi-sdk-34.0-x86_64-linux
opt=$1; out=$2
ft=$work/freetype; hb=$work/harfbuzz/src
common=(--target=wasm32-wasip1 "--sysroot=$sdk/share/wasi-sysroot" $opt -DNDEBUG)
ft_flags=("-DFT_CONFIG_OPTIONS_H=<icicle_ftoption.h>" "-DFT_CONFIG_MODULES_H=<icicle_ftmodule.h>" -I "$text_dir/native/config" -I "$ft/include")
objs=/home/loki/.cache/icicle-wasm/wasm/objs; rm -rf $objs; mkdir -p $objs
for src in base/ftsystem.c base/ftinit.c base/ftdebug.c base/ftbase.c base/ftmm.c truetype/truetype.c sfnt/sfnt.c cff/cff.c psaux/psaux.c pshinter/pshinter.c psnames/psnames.c autofit/autofit.c smooth/smooth.c; do
  "$sdk/bin/clang" "${common[@]}" "${ft_flags[@]}" -DFT2_BUILD_LIBRARY -c "$ft/src/$src" -o "$objs/$(basename "$src" .c).o"
done
"$sdk/bin/clang++" "${common[@]}" -DHB_NO_MT -fno-exceptions -fno-rtti -c "$hb/harfbuzz.cc" -o "$objs/harfbuzz.o"
"$sdk/bin/clang" "${common[@]}" "${ft_flags[@]}" -I "$hb" -c "$text_dir/native/icicle_text.c" -o "$objs/icicle_text.o"
"$sdk/bin/clang++" "${common[@]}" -mexec-model=reactor -fno-exceptions -fno-rtti -Wl,--strip-all "$objs"/*.o -o "$out"
ls -la $out; gzip -9c $out | wc -c
