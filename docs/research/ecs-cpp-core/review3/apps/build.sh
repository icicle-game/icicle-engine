export TMPDIR=/home/loki/.cache/icicle-tmp
A=/home/loki/.cache/icicle-ecs/review3/apps
for side in new base; do
 R=/home/loki/Workspace/icicle-game/icicle-ecs-core; [ $side = base ] && R=/home/loki/.cache/icicle-ecs/base
 for d in $R/examples/*/; do n=$(basename $d); cd $d
  timeout 300 node_modules/.bin/vite build --outDir $A/$side/$n --emptyOutDir > $A/runs/build-$side-$n.log 2>&1; rc=$?
  if grep -q bake package.json; then timeout 400 node $R/packages/cli/src/bin.ts bake $d --out $A/$side/$n > $A/runs/bake-$side-$n.log 2>&1; rc="$rc bake $?"; fi
  echo "$side $n rc $rc" >> $A/runs/build-summary.txt
 done
done
