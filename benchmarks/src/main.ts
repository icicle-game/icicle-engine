import type { BenchMode, EngineId, EngineRunner } from "./engines/types.ts";

export interface BenchResult {
  engine: EngineId;
  mode: BenchMode;
  count: number;
  triangles: number;
  pipelineNote: string;
  adapterInfo: Record<string, string>;
  initMs: number;
  framesMeasured: number;
  totalMeasureMs: number;
  fps: number;
  frameMsAvg: number;
  frameMsP50: number;
  frameMsP95: number;
  frameMsP99: number;
  cpuMsAvg: number;
  cpuMsP95: number;
  heapMB: number | null;
  error?: string;
}

declare global {
  interface Window {
    __benchResult?: BenchResult;
    __benchDone?: boolean;
  }
}

function percentile(sorted: readonly number[], p: number): number {
  if (sorted.length === 0) return 0;
  const idx = Math.min(sorted.length - 1, Math.floor((sorted.length - 1) * p));
  return sorted[idx] ?? 0;
}

function nextFrame(): Promise<number> {
  return new Promise((resolve) => requestAnimationFrame(resolve));
}

async function getAdapterInfo(): Promise<Record<string, string>> {
  try {
    const adapter = await navigator.gpu?.requestAdapter();
    if (!adapter) return { status: "no-adapter" };
    const info = adapter.info;
    return {
      vendor: info.vendor || "unknown",
      architecture: info.architecture || "unknown",
      device: info.device || "unknown",
      description: info.description || "unknown",
      isFallbackAdapter: String(
        (adapter as unknown as { isFallbackAdapter?: boolean }).isFallbackAdapter ?? false,
      ),
    };
  } catch (e) {
    return { error: String(e) };
  }
}

async function loadRunner(engineId: EngineId): Promise<EngineRunner> {
  if (engineId === "icicle") {
    const { createIcicleRunner } = await import("./engines/icicle.ts");
    return createIcicleRunner();
  }
  if (engineId === "three") {
    const { createThreeRunner } = await import("./engines/three.ts");
    return createThreeRunner();
  }
  if (engineId === "babylon-lite") {
    const { createBabylonLiteRunner } = await import("./engines/babylon-lite.ts");
    return createBabylonLiteRunner();
  }
  throw new Error(`Unknown engine: ${engineId}`);
}

async function run(): Promise<void> {
  const params = new URLSearchParams(location.search);
  const engineId = (params.get("engine") ?? "icicle") as EngineId;
  const mode = (params.get("mode") ?? "dynamic") as BenchMode;
  const count = Number(params.get("count") ?? "1000");
  const warmupFrames = Number(params.get("warmup") ?? "20");
  const maxFrames = Number(params.get("frames") ?? "120");
  const maxMeasureMs = Number(params.get("maxMs") ?? "3500");
  const minFrames = Number(params.get("minFrames") ?? "15");

  const canvas = document.getElementById("c") as HTMLCanvasElement;
  const adapterInfo = await getAdapterInfo();

  let pipelineNote = "";
  try {
    const runner = await loadRunner(engineId);
    pipelineNote = runner.pipelineNote;

    const tInit0 = performance.now();
    await runner.init(canvas, mode, count);
    const initMs = performance.now() - tInit0;

    let elapsed = 0;
    const dt = 1 / 60;

    for (let i = 0; i < warmupFrames; i++) {
      await nextFrame();
      elapsed += dt;
      runner.step(dt, elapsed);
    }
    if (runner.device) await runner.device.queue.onSubmittedWorkDone();

    const frameTimes: number[] = [];
    const cpuTimes: number[] = [];
    await nextFrame();
    const tMeasureStart = performance.now();
    let prev = tMeasureStart;

    while (frameTimes.length < maxFrames) {
      await nextFrame();
      const tFrameStart = performance.now();
      elapsed += dt;
      runner.step(dt, elapsed);
      const tCpuEnd = performance.now();

      frameTimes.push(tFrameStart - prev);
      cpuTimes.push(tCpuEnd - tFrameStart);
      prev = tFrameStart;

      if (frameTimes.length >= minFrames && tCpuEnd - tMeasureStart >= maxMeasureMs) {
        break;
      }
    }
    if (runner.device) await runner.device.queue.onSubmittedWorkDone();
    const totalMeasureMs = performance.now() - tMeasureStart;

    const sortedFrame = [...frameTimes].sort((a, b) => a - b);
    const sortedCpu = [...cpuTimes].sort((a, b) => a - b);
    const avg = (arr: number[]) => arr.reduce((a, b) => a + b, 0) / Math.max(1, arr.length);

    const perfMem = (performance as unknown as { memory?: { usedJSHeapSize: number } }).memory;
    const heapMB = perfMem ? +(perfMem.usedJSHeapSize / (1024 * 1024)).toFixed(2) : null;

    const trisPerObj = mode.startsWith("hetero-") ? 320 : 768;
    window.__benchResult = {
      engine: engineId,
      mode,
      count,
      triangles: count * trisPerObj,
      pipelineNote,
      adapterInfo,
      initMs: +initMs.toFixed(2),
      framesMeasured: frameTimes.length,
      totalMeasureMs: +totalMeasureMs.toFixed(2),
      fps: +(frameTimes.length / (totalMeasureMs / 1000)).toFixed(2),
      frameMsAvg: +avg(frameTimes).toFixed(3),
      frameMsP50: +percentile(sortedFrame, 0.5).toFixed(3),
      frameMsP95: +percentile(sortedFrame, 0.95).toFixed(3),
      frameMsP99: +percentile(sortedFrame, 0.99).toFixed(3),
      cpuMsAvg: +avg(cpuTimes).toFixed(3),
      cpuMsP95: +percentile(sortedCpu, 0.95).toFixed(3),
      heapMB,
    };
  } catch (e) {
    const trisPerObj = mode.startsWith("hetero-") ? 320 : 768;
    window.__benchResult = {
      engine: engineId,
      mode,
      count,
      triangles: count * trisPerObj,
      pipelineNote,
      adapterInfo,
      initMs: 0,
      framesMeasured: 0,
      totalMeasureMs: 0,
      fps: 0,
      frameMsAvg: 0,
      frameMsP50: 0,
      frameMsP95: 0,
      frameMsP99: 0,
      cpuMsAvg: 0,
      cpuMsP95: 0,
      heapMB: null,
      error: e instanceof Error ? `${e.message}\n${e.stack ?? ""}` : String(e),
    };
  } finally {
    window.__benchDone = true;
  }
}

void run();
