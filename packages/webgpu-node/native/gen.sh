#!/bin/sh
# Regenerates gen/ from the IDL with Dawn's idlgen (Go). Only needed when the IDL or templates change.
# Usage: DAWN_DIR=<dawn checkout at 77f9a9aa> ./gen.sh
set -e
here=$(cd "$(dirname "$0")" && pwd)
out="$here/gen/src/dawn/node/interop"
mkdir -p "$out"
cd "$DAWN_DIR/tools/src/cmd/idlgen"
for t in h cpp; do
  go run main.go --template "$here/src/dawn/node/interop/WebGPU.$t.tmpl" --output "$out/WebGPU.$t" \
    "$here/idl/Browser.idl" "$here/idl/webgpu.idl" "$here/idl/Extensions.idl"
done
