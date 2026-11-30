#!/bin/bash
# Prototypes' build: wasi-sdk 34, -O3 -msimd128, no exceptions, reactor with no start files' main.
set -e
cd "$(dirname "$0")"
SDK=${SDK:-$HOME/.cache/icicle-shots/toolchains/text-wasm/build-wasm/wasi-sdk-34.0-x86_64-linux}
MO=$HOME/.cache/icicle-wasm/src/meshoptimizer/src
F="--target=wasm32-wasip1 --sysroot=$SDK/share/wasi-sysroot -O3 -msimd128 -mbulk-memory -DNDEBUG -fno-exceptions -fno-rtti -std=c++20 -mexec-model=reactor -Wl,--strip-all"
CXX="$SDK/bin/clang++"
$CXX $F sdf.cpp -o sdf.wasm
if [ -f geometry.cpp ]; then
  $CXX $F -I$MO sdf.cpp geometry.cpp $MO/clusterizer.cpp $MO/meshletutils.cpp $MO/simplifier.cpp $MO/indexgenerator.cpp -o geometry.wasm
fi
LD=$HOME/.cache/icicle-wasm/src/libdeflate
for c in deflate_decompress zlib_decompress adler32 utils; do
  $SDK/bin/clang --target=wasm32-wasip1 --sysroot=$SDK/share/wasi-sysroot -O3 -DNDEBUG -msimd128 -mbulk-memory -I$LD -c $LD/lib/$c.c -o $HOME/.cache/icicle-wasm/wasm/ld-$c.o
done
$CXX $F -I$HOME/.cache/icicle-wasm/src image.cpp $HOME/.cache/icicle-wasm/wasm/ld-deflate_decompress.o $HOME/.cache/icicle-wasm/wasm/ld-zlib_decompress.o $HOME/.cache/icicle-wasm/wasm/ld-adler32.o $HOME/.cache/icicle-wasm/wasm/ld-utils.o -o image.wasm
if [ -f frame.cpp ]; then $CXX $F frame.cpp -o frame.wasm; fi
ls -la *.wasm
for w in *.wasm; do echo "$w gz $(gzip -9c $w | wc -c)"; done
