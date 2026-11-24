#!/bin/bash
# dawn.node (the gpu-node test layer's WebGPU): llvmpipe and the hardware adapter, with and without quantization.
cd "$(dirname "$0")" || exit 1
R="$(cd ../../.. && pwd)"
H="$R/packages/host-node"
run() { timeout 120 node node-run.mjs "$H" "$@" 2>/dev/null | tail -1; }
run adapter=llvmpipe
run adapter=llvmpipe enable-dawn-features=allow_unsafe_apis
run adapter=llvmpipe disable-dawn-features=timestamp_quantization
run
run disable-dawn-features=timestamp_quantization
