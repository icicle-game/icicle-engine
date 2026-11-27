import { spawn } from "node:child_process";
import { mkdirSync, writeFileSync } from "node:fs";
import { createRequire } from "node:module";
import os from "node:os";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const BENCH_DIR = dirname(fileURLToPath(import.meta.url));
const REPO_ROOT = resolve(BENCH_DIR, "..");

// Reuse Playwright installed in icicle-engine workspace.
const require = createRequire(resolve(REPO_ROOT, "package.json"));
const { chromium } = require("playwright");

const PORT = 4179;
const BASE_URL = `http://127.0.0.1:${PORT}`;
const OUT_DIR = resolve(BENCH_DIR, "output");
const SHOT_DIR = resolve(OUT_DIR, "shots");
mkdirSync(SHOT_DIR, { recursive: true });

const smokeOnly = process.argv.includes("--smoke");

const hetero = process.argv.includes("--hetero");

const SUITE = smokeOnly
  ? hetero
    ? [
        { mode: "hetero-dynamic", counts: [200] },
        { mode: "hetero-hierarchy", counts: [200] },
      ]
    : [
        { mode: "dynamic", counts: [200] },
        { mode: "hierarchy", counts: [200] },
      ]
  : hetero
    ? [
        { mode: "hetero-dynamic", counts: [200, 1000, 2000, 4000] },
        { mode: "hetero-static", counts: [200, 1000, 2000, 4000] },
        { mode: "hetero-hierarchy", counts: [200, 1000, 2000, 4000] },
      ]
    : [
        { mode: "dynamic", counts: [200, 1000, 3000, 6000, 10000] },
        { mode: "static", counts: [200, 1000, 3000, 6000, 10000] },
        { mode: "hierarchy", counts: [200, 1000, 3000, 6000, 10000] },
      ];

const ENGINES = ["icicle", "three", "babylon-lite"];

function startVite() {
  return new Promise((resolvePromise, reject) => {
    const viteBin = resolve(BENCH_DIR, "node_modules/vite/bin/vite.js");
    const proc = spawn(
      process.execPath,
      [viteBin, "--port", String(PORT), "--strictPort", "--host", "127.0.0.1"],
      {
        cwd: BENCH_DIR,
        stdio: ["ignore", "pipe", "pipe"],
      },
    );
    let out = "";
    const onData = (chunk) => {
      out += chunk.toString();
      if (out.includes(`http://127.0.0.1:${PORT}`)) resolvePromise(proc);
    };
    proc.stdout.on("data", onData);
    proc.stderr.on("data", onData);
    proc.on("exit", (code) => reject(new Error(`Vite exited early (${code}): ${out}`)));
    setTimeout(() => reject(new Error(`Vite startup timeout: ${out}`)), 20_000);
  });
}

async function runCase(browser, { engine, mode, count, takeShot }) {
  const context = await browser.newContext({ viewport: { width: 1280, height: 720 } });
  const page = await context.newPage();
  const consoleErrors = [];
  page.on("console", (msg) => {
    if (msg.type() === "error") consoleErrors.push(msg.text());
  });
  page.on("pageerror", (err) => consoleErrors.push(err.message));

  const warmup = smokeOnly ? 10 : 20;
  const frames = smokeOnly ? 40 : 150;
  const url = `${BASE_URL}/?engine=${engine}&mode=${mode}&count=${count}&warmup=${warmup}&frames=${frames}&maxMs=3500&minFrames=15`;

  await page.goto(url, { waitUntil: "domcontentloaded", timeout: 30_000 });
  await page.waitForFunction(() => window.__benchDone === true, null, { timeout: 60_000 });

  const result = await page.evaluate(() => window.__benchResult);
  let shotFile = null;
  if (takeShot && !result.error) {
    shotFile = `shot_${engine}_${mode}_${count}.png`;
    await page.screenshot({ path: `${SHOT_DIR}/${shotFile}` });
  }

  await context.close();
  return { ...result, shotFile, consoleErrors };
}

async function main() {
  console.log(`Starting Vite server on ${BASE_URL}...`);
  const viteProc = await startVite();
  let browser;
  try {
    // Same real-GPU Vulkan WebGPU flags as icicle-engine's vitest.config.ts, plus uncapped FPS + precise heap.
    const args = [
      "--enable-unsafe-webgpu",
      "--enable-features=Vulkan",
      ...(process.env.WEBGPU_ADAPTER === "swiftshader"
        ? ["--use-angle=swiftshader", "--use-vulkan=swiftshader"]
        : ["--use-angle=vulkan", "--disable-gpu-rasterization"]),
      "--disable-frame-rate-limit",
      "--disable-gpu-vsync",
      "--enable-precise-memory-info",
    ];
    browser = await chromium.launch({ headless: true, args });

    const results = [];
    for (const group of SUITE) {
      for (const count of group.counts) {
        for (const engine of ENGINES) {
          const takeShot =
            (group.mode === "dynamic" ||
              group.mode === "hierarchy" ||
              group.mode === "hetero-dynamic" ||
              group.mode === "hetero-hierarchy") &&
            count === 200;
          process.stdout.write(
            `Running [${group.mode.padEnd(9)}] count=${String(count).padStart(5)} engine=${engine.padEnd(12)} ... `,
          );
          try {
            const r = await runCase(browser, { engine, mode: group.mode, count, takeShot });
            if (r.error) {
              console.log(`ERROR: ${r.error.split("\n")[0]}`);
            } else {
              console.log(
                `FPS=${String(r.fps).padStart(7)} | frame=${r.frameMsAvg.toFixed(2)}ms (p95=${r.frameMsP95.toFixed(2)}ms) | cpu=${r.cpuMsAvg.toFixed(2)}ms | init=${r.initMs.toFixed(0)}ms | heap=${r.heapMB ?? "-"}MB`,
              );
            }
            results.push(r);
          } catch (err) {
            console.log(`CRASH/TIMEOUT: ${err.message}`);
            results.push({
              engine,
              mode: group.mode,
              count,
              triangles: count * 768,
              error: err.message,
              fps: 0,
              frameMsAvg: 0,
              frameMsP50: 0,
              frameMsP95: 0,
              frameMsP99: 0,
              cpuMsAvg: 0,
              cpuMsP95: 0,
              initMs: 0,
              heapMB: null,
            });
          }
        }
      }
    }

    const meta = {
      timestamp: new Date().toISOString(),
      hostname: os.hostname(),
      platform: `${os.platform()} ${os.release()} (${os.arch()})`,
      cpu: `${os.cpus()[0]?.model ?? "unknown"} (${os.cpus().length} threads)`,
      totalMemGB: +(os.totalmem() / 1024 ** 3).toFixed(1),
      nodeVersion: process.version,
      viewport: "1280x720 (DPR 1, 1x MSAA)",
      geometry: hetero
        ? "Unique Procedural Mesh per object (10x16 = 187 verts, 320 tris) + Unique Material per object (6 alternating pipeline states)"
        : "UV Sphere 16x24 (425 verts, 768 tris/object, 8 PBR materials)",
      adapterInfo: results.find((r) => r.adapterInfo)?.adapterInfo ?? {},
      smokeOnly,
      hetero,
    };

    const outPath = `${OUT_DIR}/${smokeOnly ? "smoke-results.json" : hetero ? "results-hetero.json" : "results.json"}`;
    writeFileSync(outPath, JSON.stringify({ meta, results }, null, 2));
    console.log(`\nSaved ${results.length} results to ${outPath}`);
  } finally {
    await browser?.close();
    viteProc.kill();
  }
}

main().catch((e) => {
  console.error(e);
  process.exit(1);
});
