# WebGPU 3D Engine Benchmarks

Standalone WebGPU benchmark suite comparing **Icicle Engine** against **Three.js (`WebGPURenderer`)** and **Babylon Lite (`@babylonjs/lite`)** under identical viewport (`1280×720`, DPR 1, 1× MSAA, no shadows) and scene layouts.

Kept outside `pnpm-workspace.yaml` so competitor dependencies (`three`, `@babylonjs/lite`) do not affect the engine monorepo lockfile or CI installs.

## Setup

Install the benchmark-only dependencies once (Playwright is reused from the repo root):

```bash
cd benchmarks
pnpm install
```

## Running

```bash
# Quick smoke test (200 objects)
pnpm bench:smoke
pnpm bench:hetero:smoke

# Full shared-mesh suite (dynamic / static / 3-level hierarchy, 200 ~ 10,000 objects)
pnpm bench && pnpm report

# Full heterogeneous suite (unique deformed mesh + unique material + 6 alternating pipelines, 200 ~ 4,000 objects)
pnpm bench:hetero && pnpm report:hetero
```

Outputs (JSON datasets, screenshots, and standalone HTML reports) are written to `benchmarks/output/` (gitignored).

Use `WEBGPU_ADAPTER=swiftshader` to run on CPU Vulkan fallback instead of the hardware GPU.
