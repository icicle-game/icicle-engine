#!/usr/bin/env bun
import { mkdtempSync, readdirSync, rmSync } from "node:fs";
import { availableParallelism, tmpdir } from "node:os";
import { basename, join, relative, resolve } from "node:path";

const args = process.argv.slice(2);
let runUnit = true;
let runGpu = true;
const filters: string[] = [];

for (const arg of args) {
  if (arg === "--unit") {
    runUnit = true;
    runGpu = false;
  } else if (arg === "--gpu") {
    runUnit = false;
    runGpu = true;
  } else {
    filters.push(arg);
  }
}

const repoRoot = resolve(import.meta.dir, "..");
const tempVariable = process.platform === "win32" ? "TEMP" : "TMPDIR";

function collectTests(dir: string, suffix: ".unit" | ".gpu"): string[] {
  const out: string[] = [];
  const walk = (d: string) => {
    for (const entry of readdirSync(d, { withFileTypes: true })) {
      if (
        entry.name === "node_modules" ||
        entry.name === ".git" ||
        entry.name === "build" ||
        entry.name === ".tsbuild" ||
        entry.name === "dist"
      ) {
        continue;
      }
      const full = join(d, entry.name);
      if (entry.isDirectory()) {
        walk(full);
      } else if (entry.name.endsWith(".test.ts")) {
        if (entry.name.endsWith(".browser.test.ts")) continue;
        const isGpu = entry.name.endsWith(".gpu.test.ts");
        if (suffix === ".gpu" && isGpu) out.push(full);
        if (suffix === ".unit" && !isGpu) out.push(full);
      }
    }
  };
  walk(dir);
  out.sort();
  if (filters.length === 0) return out;
  return out.filter((f) => filters.some((pat) => f.includes(pat)));
}

interface FileResult {
  file: string;
  ok: boolean;
  code: number;
  ms: number;
  output: string;
}

async function runFile(
  file: string,
  preload: string,
  root: string,
  timeoutMs: number,
): Promise<FileResult> {
  const fileTmp = mkdtempSync(join(root, `icicle-${basename(file)}-`));
  const t0 = performance.now();
  try {
    const proc = Bun.spawn(["bun", "test", "--preload", preload, file], {
      cwd: repoRoot,
      stdout: "pipe",
      stderr: "pipe",
      env: {
        ...process.env,
        [tempVariable]: fileTmp,
        ICICLE_CHECK_BOUNDARIES: "1",
      },
    });
    let timedOut = false;
    const timer = setTimeout(() => {
      timedOut = true;
      proc.kill("SIGKILL");
    }, timeoutMs);
    const [out, err, code] = await Promise.all([
      new Response(proc.stdout).text(),
      new Response(proc.stderr).text(),
      proc.exited,
    ]);
    clearTimeout(timer);
    const ms = performance.now() - t0;
    const output = (out + err).trim();
    return {
      file,
      ok: !timedOut && code === 0,
      code: timedOut ? 124 : code,
      ms,
      output: timedOut ? `TIMED OUT after ${timeoutMs}ms\n${output}` : output,
    };
  } finally {
    rmSync(fileTmp, { recursive: true, force: true, maxRetries: 10 });
  }
}

async function runSuite(
  label: string,
  files: string[],
  preload: string,
  concurrency: number,
  timeoutMs: number,
): Promise<number> {
  if (files.length === 0) return 0;
  const root = mkdtempSync(join(tmpdir(), `icicle-tests-${label}-`));
  const t0 = performance.now();
  let nextIdx = 0;
  const results: FileResult[] = [];
  try {
    const workers = Array.from({ length: Math.min(concurrency, files.length) }, async () => {
      while (true) {
        const i = nextIdx++;
        const file = files[i];
        if (!file) return;
        const res = await runFile(file, preload, root, timeoutMs);
        results.push(res);
        const rel = relative(repoRoot, file);
        if (!res.ok) {
          console.error(
            `FAIL [${label}] ${rel} (code=${res.code}, ${Math.round(res.ms)}ms)\n${res.output}\n`,
          );
        }
      }
    });
    await Promise.all(workers);
    const passed = results.filter((r) => r.ok).length;
    const failed = results.length - passed;
    const elapsed = ((performance.now() - t0) / 1000).toFixed(2);
    console.log(
      `[${label}] ${passed}/${results.length} files passed, ${failed} failed (${elapsed}s)`,
    );

    const left = readdirSync(root).filter((name) => name.startsWith("icicle-"));
    if (left.length > 0) {
      console.error(`The ${label} test run left temporary directories behind: ${left.join(", ")}`);
      return 1;
    }
    return failed === 0 ? 0 : 1;
  } finally {
    rmSync(root, { recursive: true, force: true, maxRetries: 10 });
  }
}

// Per-file preload no longer needs to create its own outer temp dir when run via scripts/test-bun.ts,
// though bun-unit-preload.ts keeps its own temp dir when `bun test <file>` is run directly.
let exitCode = 0;
const cpuCount = availableParallelism();
if (runUnit) {
  const unitFiles = [
    ...collectTests(join(repoRoot, "packages"), ".unit"),
    ...collectTests(join(repoRoot, "test"), ".unit"),
  ];
  exitCode = await runSuite(
    "unit",
    unitFiles,
    resolve(repoRoot, "test/setup/bun-unit-preload.ts"),
    Math.min(12, Math.max(4, cpuCount)),
    90_000,
  );
}
if (exitCode === 0 && runGpu) {
  const gpuFiles = [
    ...collectTests(join(repoRoot, "packages"), ".gpu"),
    ...collectTests(join(repoRoot, "test"), ".gpu"),
  ];
  exitCode = await runSuite(
    "gpu-node",
    gpuFiles,
    resolve(repoRoot, "test/setup/bun-gpu-preload.ts"),
    process.env.ICICLE_GPU === "hardware" ? 1 : Math.min(4, Math.max(2, cpuCount >> 2)),
    120_000,
  );
}
process.exit(exitCode);
