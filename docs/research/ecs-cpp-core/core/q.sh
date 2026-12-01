# q.sh <loads...>: engine on the branch, 0 and 8 workers
W=${W:-~/Workspace/icicle-game/icicle-wasm-ecs}; export TMPDIR=~/.cache/icicle-tmp; mkdir -p $W/.icicle/scratch; cp ~/.cache/icicle-ecs/v2/plugin.ts $W/.icicle/scratch/bench-flecs-plugin.ts
for l in "$@"; do printf "%-14s" $l; for w in ${WK:-0 8}; do printf " w$w %s" "$(for i in 1 2 3; do BENCH=$l timeout 60 node --import $W/packages/host-node/src/engine-hooks.ts ~/.cache/icicle-flecs/icicle/bench.mts $W $w 2>&1 | tail -1; done | sort -n | sed -n 2p)"; done; echo; done
