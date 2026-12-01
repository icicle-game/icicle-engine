W=/home/loki/Workspace/icicle-game; export TMPDIR=/home/loki/.cache/icicle-tmp; cd /home/loki/.cache/icicle-ecs/review2
for r in icicle-engine icicle-wasm-ecs; do sed "s#@@#$W/$r#" wplug.src > wplug-$r.ts; sed "s#@@#$W/$r#; s#@N#$r#g" wapp.src > wapp-$r.mts; done
for r in icicle-engine icicle-wasm-ecs; do timeout 100 node --import $W/$r/packages/host-node/src/engine-hooks.ts wapp-$r.mts 2>&1 | tail -8; done; NOWASM=1 timeout 100 node --import $W/icicle-wasm-ecs/packages/host-node/src/engine-hooks.ts wapp-icicle-wasm-ecs.mts 2>&1 | tail -5
