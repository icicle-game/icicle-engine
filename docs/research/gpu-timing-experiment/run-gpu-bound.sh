#!/bin/bash
cd "$(dirname "$0")" || exit 1
R="$(cd ../../.. && pwd)"
E=$R/node_modules/.pnpm/electron@45.4.1/node_modules/electron/dist/electron
HW="--enable-features=Vulkan --use-angle=vulkan --disable-gpu-rasterization"
SW="--enable-features=Vulkan --use-angle=swiftshader --use-vulkan=swiftshader"
HEADLESS="--ozone-platform=headless --ozone-override-screen-size=1280,800"
crun() { timeout 150 node chromium-run.mjs "$R" "$@" 2>/dev/null || echo "{\"label\":\"$1\",\"failed\":true}"; }
erun() { timeout 150 node electron-run.mjs "$E" "$@" || echo "{\"label\":\"$1\",\"failed\":true}"; }
crun "chromium hw test flags" --enable-unsafe-webgpu $HW
erun "electron hw editor default (no unsafe)" --no-sandbox --use-angle=vulkan --disable-gpu-rasterization $HEADLESS
crun "chromium swiftshader test flags" --enable-unsafe-webgpu $SW
