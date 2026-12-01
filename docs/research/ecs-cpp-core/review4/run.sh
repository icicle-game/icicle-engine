export TMPDIR=/home/loki/.cache/icicle-tmp
N=/home/loki/Workspace/icicle-game/icicle-ecs-core; B=/home/loki/.cache/icicle-ecs/base
f=$1; shift
timeout --foreground 100 node $f $B "$@" > $f.base.out 2>&1 & 
timeout --foreground 100 node $f $N "$@" > $f.new.out 2>&1
wait
diff $f.base.out $f.new.out >$f.diff && echo "same ($(wc -l < $f.new.out))" || { echo DIFF; wc -l $f.diff; head -c 1500 $f.diff; }
