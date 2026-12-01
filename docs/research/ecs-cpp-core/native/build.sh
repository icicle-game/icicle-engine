cd ~/.cache/icicle-ecs/native
while IFS=: read n c f; do $c -std=c++20 -O3 $f -ffp-contract=off -fno-exceptions -fno-rtti -fPIC -shared -w -I. -I/home/loki/.nvm/versions/node/v24.20.0/include/node ecs-native.cpp -o $n.node && ls -la $n.node; done <<'X'
clang21-v1:clang++:
clang21-v3:clang++:-march=x86-64-v3
gcc-v3:g++:-march=x86-64-v3
X
