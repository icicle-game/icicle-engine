#!/bin/bash
export TMPDIR=/home/loki/.cache/icicle-tmp
cd /home/loki/.cache/icicle-ecs/review/ts
R=/home/loki/Workspace/icicle-game
f=$1; shift
node --import $R/icicle-engine/packages/host-node/src/engine-hooks.ts $f $R/icicle-engine x "$@" > $f.main.out 2>&1
node --import $R/icicle-wasm-ecs/packages/host-node/src/engine-hooks.ts $f $R/icicle-wasm-ecs wasm "$@" > $f.wasm.out 2>&1
node --import $R/icicle-wasm-ecs/packages/host-node/src/engine-hooks.ts $f $R/icicle-wasm-ecs nowasm "$@" > $f.ts.out 2>&1
echo "== main vs ts"; diff $f.main.out $f.ts.out && echo same
echo "== main vs wasm"; diff $f.main.out $f.wasm.out && echo same
