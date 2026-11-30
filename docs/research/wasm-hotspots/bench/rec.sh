#!/bin/bash
# wt-rec: the recommendation: TypeScript fixes (DAG, glTF, animation, ...) with WASM for Mesh SDF and images only.
H=/home/loki/.cache/icicle-wasm
rm -rf $H/wt-rec; mkdir -p $H/wt-rec
cp -a $H/wt-ts/package.json $H/wt-ts/pnpm-workspace.yaml $H/wt-ts/tsconfig*.json $H/wt-rec/
cp -al $H/wt-ts/node_modules $H/wt-rec/
cp -a $H/wt-ts/packages $H/wt-rec/
P=packages/importers/src
for f in bake-sdf.ts geometry-wasm.ts image-importer.ts image-wasm.ts image.wasm; do cp $H/wt-wasm/$P/$f $H/wt-rec/$P/; done
cp $H/wasm/sdf.wasm $H/wt-rec/$P/geometry.wasm
cd $H/bench
D=$H/data
L=/home/loki/Workspace/luna-game-studio/luna-engine/examples/fps-and-replay/assets/relay/station.glb
M=/home/loki/Workspace/model-demo/hall/viewer/assets/hall.glb
for f in $D/blob-10k.glb $D/blob-100k.glb $D/terrain-100k.glb $D/tangent-100k.glb $D/many-50x10k.glb $D/blob-500k.glb $D/blob-1m.glb $D/blob-2m.glb $L $M $D/t2048.png $D/t2048q.jpg; do
  ICICLE=$H/wt-rec node --max-old-space-size=16000 imp.mjs $f 5 $( [[ $f == *.png || $f == *.jpg ]] && echo 'usage="wrap"')
done
