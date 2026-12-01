W=/home/loki/Workspace/icicle-game; cd ~/.cache/icicle-ecs/review/cpp
a=$1; b=$2; o=${3:-x}
node --import $W/icicle-engine/packages/host-node/src/engine-hooks.ts fz.mts $W/icicle-engine $a $b > m$o.txt 2>&1 &
node --import $W/icicle-wasm-ecs/packages/host-node/src/engine-hooks.ts fz.mts $W/icicle-wasm-ecs $a $b > w$o.txt 2>&1 &
TS=1 node --import $W/icicle-wasm-ecs/packages/host-node/src/engine-hooks.ts fz.mts $W/icicle-wasm-ecs $a $b > t$o.txt 2>&1 &
wait
wc -l m$o.txt; diff m$o.txt w$o.txt | head -10; echo --; diff m$o.txt t$o.txt | head -6
