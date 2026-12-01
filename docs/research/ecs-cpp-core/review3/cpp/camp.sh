for i in $(seq 0 9); do a=$((1000+i*60)); echo "plain $(bash run.sh s.mts $a $((a+59)) p)"; done
for i in $(seq 0 5); do a=$((5000+i*30)); echo "big $(BIG=1 MAX=800 bash run.sh s.mts $a $((a+29)) g)"; done
for i in $(seq 0 3); do a=$((7000+i*20)); echo "large $(NT=6 MAX=12000 STEPS=25 bash run.sh s.mts $a $((a+19)) l)"; done
for i in $(seq 0 3); do a=$((8000+i*40)); echo "tags $(NT=120 MAX=3000 bash run.sh s.mts $a $((a+39)) t)"; done
for i in $(seq 0 3); do a=$((9000+i*40)); echo "wrap $(WRAP=1 NT=4 bash run.sh s.mts $a $((a+39)) w)"; done
for i in $(seq 0 3); do a=$((950000+i*60)); echo "fz $(bash run.sh fz.mts $a $((a+59)) z)"; done
