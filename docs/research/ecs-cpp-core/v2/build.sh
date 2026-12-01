cd ~/.cache/icicle-ecs/v2; E=~/Workspace/icicle-game/icicle-wasm-ecs/packages/core/native/ecs.cpp
clang++ -std=c++20 -O3 -march=native -ffp-contract=off -w -DECS="\"$E\"" $X bench.cpp -o ${O:-bench} -lpthread
