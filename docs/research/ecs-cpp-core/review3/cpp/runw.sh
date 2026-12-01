# run.sh script from to tag [env]
export TMPDIR=/home/loki/.cache/icicle-tmp
N=/home/loki/Workspace/icicle-game/icicle-ecs-core; B=/home/loki/.cache/icicle-ecs/base
timeout 900 node --import $B/packages/host-node/src/engine-hooks.ts $1 $B $2 $3 > b$4.txt 2>e$4.txt &
timeout 900 node --import $N/packages/host-node/src/engine-hooks.ts $1 $N $2 $3 > n$4.txt 2>e$4.txt &
wait
wc -l b$4.txt | tr "\n" " "; cmp b$4.txt n$4.txt && echo same
