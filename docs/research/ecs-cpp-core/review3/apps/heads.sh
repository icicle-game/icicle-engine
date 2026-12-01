export TMPDIR=/home/loki/.cache/icicle-tmp
A=/home/loki/.cache/icicle-ecs/review3/apps
one(){ side=$1; n=$2; th=$3; R=/home/loki/Workspace/icicle-game/icicle-ecs-core; [ $side = base ] && R=/home/loki/.cache/icicle-ecs/base
 o=$A/runs/$n-t$th-$side; mkdir -p $o; cd $R
 f="--executor single"; [ $th -gt 1 ] && f="--threads $th"
 s=""; [ -f $R/examples/$n/checks.run ] && s="--script $R/examples/$n/checks.run"
 /usr/bin/time -f "%e s %M KB" -o $o/time flock ~/.cache/icicle-shots/gpu.lock timeout 240 node packages/cli/src/bin.ts run $R/examples/$n $f $s --frames 180 --hash-every 20 --adapter hardware --shot 60:a --shot 179:b --out $o --log $o/log --report $o/report.json --save $o/end.scene > $o/stdout 2>&1; echo "$side $n t$th rc $? $(cat $o/time|tail -1)" >> $A/runs/heads.txt; }
rm -f $A/runs/heads.txt
for n in crowd orrery swarm physics-pile particles showcase virtual-geometry ui-upscale realtime-gi; do for th in 1 4; do one new $n $th; one base $n $th; done; done
echo done >> $A/runs/heads.txt
