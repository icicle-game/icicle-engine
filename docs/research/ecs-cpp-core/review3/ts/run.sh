#!/bin/bash
export TMPDIR=/home/loki/.cache/icicle-tmp
cd /home/loki/.cache/icicle-ecs/review3/ts
N=/home/loki/Workspace/icicle-game/icicle-ecs-core; B=/home/loki/.cache/icicle-ecs/base
f=$1; shift
ROOT=$B timeout 120 node --import $B/packages/host-node/src/engine-hooks.ts $f $B x "$@" > $f.base.out 2>&1
ROOT=$N timeout 120 node --import $N/packages/host-node/src/engine-hooks.ts $f $N x "$@" > $f.new.out 2>&1
diff $f.base.out $f.new.out && echo "same ($(wc -l < $f.new.out) lines)"
