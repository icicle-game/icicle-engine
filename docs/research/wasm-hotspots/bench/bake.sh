#!/bin/bash
# Cold-cache bake of every example, 5 runs each, on a copy.
R=/home/loki/Workspace/icicle-game/icicle-engine/.claude/worktrees/agent-afb4e01bd4beb3dd2
W=/home/loki/.cache/icicle-wasm/ex
for e in hello particles realtime-gi showcase ui-upscale virtual-geometry; do
  ts=""
  for i in 1 2 3 4 5; do
    rm -rf $W; cp -r $R/examples/$e $W; rm -rf $W/node_modules $W/.icicle $W/dist
    s=$(date +%s%N)
    node $R/packages/cli/src/bin.ts bake $W >$W.log 2>&1 || tail -1 $W.log
    ts="$ts $(( ($(date +%s%N)-s)/1000000 ))"
  done
  echo "bake $e:$ts"
done
s=$(date +%s%N); node $R/packages/cli/src/bin.ts --help >/dev/null; echo "cli --help $(( ($(date +%s%N)-s)/1000000 ))"
