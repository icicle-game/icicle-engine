export TMPDIR="$HOME/.cache/icicle-tmp"; cd ~/Workspace/icicle-game/icicle-wasm-ecs; L=~/.cache/icicle-ecs
pnpm check --reporter=concise > $L/w-check.log 2>&1; echo check $?
pnpm typecheck > $L/w-type.log 2>&1; echo type $?
pnpm test > $L/w-test.log 2>&1; echo test $?
flock ~/.cache/icicle-shots/gpu.lock env ICICLE_GPU=hardware pnpm vitest run --project gpu-node > $L/w-hw.log 2>&1; echo hw $?
flock ~/.cache/icicle-shots/gpu.lock pnpm test:browser > $L/w-br.log 2>&1; echo br $?
