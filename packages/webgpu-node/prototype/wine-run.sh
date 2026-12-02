#!/bin/bash
# Runs a prototype script under Wine: run.sh <script> [args]
cd "$(dirname "$0")"
export DAWNNODE_BACKEND=${DAWNNODE_BACKEND:-vulkan}
export WINEPREFIX=$HOME/.cache/icicle-wine/prefix WINEDEBUG=-all DISPLAY=${DISPLAY:-:0} ADDON='Z:\home\loki\.cache\icicle-wgpu\proto\wine-app\icicle-webgpu.node' DESKTOP_ADDON='Z:\home\loki\.cache\icicle-wgpu\proto\wine-app\icicle-desktop.node'
exec timeout 120 $HOME/.cache/icicle-wine/root/usr/lib/x86_64-linux-gnu/wine/wine node.exe "$@"
