export TMPDIR="$HOME/.cache/icicle-tmp"; mkdir -p "$TMPDIR"; cd ~/Workspace/icicle-game/icicle-ecs; L=~/.cache/icicle-ecs
pnpm check --reporter=concise > $L/v-check.log 2>&1; echo check $?
pnpm typecheck > $L/v-type.log 2>&1; echo type $?
pnpm test > $L/v-test.log 2>&1; echo test $?
flock ~/.cache/icicle-shots/gpu.lock env ICICLE_GPU=hardware pnpm vitest run --project gpu-node > $L/v-hw.log 2>&1; echo hw $?
flock ~/.cache/icicle-shots/gpu.lock pnpm test:browser > $L/v-br.log 2>&1; echo br $?
for d in examples/*/; do grep -q '"build"' $d/package.json && (pnpm -C $d build > $L/v-ex-$(basename $d).log 2>&1; echo $d $?); done
git status -s | head
