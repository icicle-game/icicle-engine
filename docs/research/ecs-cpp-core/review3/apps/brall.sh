cd ~/.cache/icicle-ecs/review3/apps
for n in crowd swarm physics-pile showcase; do for s in new base; do for iso in 0 1; do p=$(awk -v s=$s -v n=$n -v i=$iso '$1==s&&$2==n&&$3==i{print $4}' ports.txt)
echo "## $s $n iso=$iso"; flock ~/.cache/icicle-shots/gpu.lock timeout 60 node br.mjs chromium http://127.0.0.1:$p/ 12 br-$s-$n-$iso; done; done; done
