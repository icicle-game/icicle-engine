bash ~/.cache/icicle-ecs/verify3.sh
G=~/Workspace/icicle-game; cd ~/.cache/icicle-ecs
for tr in 0 1; do echo fuzz $tr $(TRACK=$tr node fuzz2.mts $G/icicle-wasm-ecs 100 | md5sum) nowasm $(TRACK=$tr node --import ./nowasm.mjs fuzz2.mts $G/icicle-wasm-ecs 100 | md5sum); done
for W in m t; do echo tf $W $(W=$W node v2/tf.mts $G/icicle-wasm-ecs 200 | md5sum) ts $(TS=1 W=$W node v2/tf.mts $G/icicle-wasm-ecs 200 | md5sum); done
for l in tree:10000 cmd:300:4 cmds:300:4 some:300:4:2 arch:300:4; do echo "== $l"; for r in icicle-engine icicle-wasm-ecs; do for w in 0 3 8; do BENCH=$l node --import $G/$r/packages/host-node/src/engine-hooks.ts v2/hash.mts $G/$r $w 60 2>&1| tail -1; done; done | sort | uniq -c; done
python3 v2/run5.py > v2/full6.txt 2>&1; echo run5 $?
