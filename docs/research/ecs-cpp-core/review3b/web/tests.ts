import * as k from "@icicle-engine/core";
import { createWordCommands } from "@w/core/src/commands.ts";
import { pageMemory } from "@w/core/src/kernels.ts";
import { createWorld } from "@w/core/src/world.ts";
import { digestStructure, digestTransforms } from "@w/core/src/ecs-random.fixture.ts";
import { driveChurn } from "@w/host-node/src/fixtures/churn.ts";
import { browserHost } from "@w/host-browser/src/host.ts";
import { E } from "./expected.ts";
import { Big, Out } from "./grow.ts";
const make: any = { world: (r: any, chunkRows: number) => createWorld(r, { chunkRows, pageBytes: 4096, memory: pageMemory() }), commands: createWordCommands };
const url = (p: string) => new URL(p, location.origin).href;
declare const __P: string; const W = "/@fs" + __P;
const churn = () => k.importPlugin({ module: url(W + "host-node/src/fixtures/churn.ts"), export: "ChurnPlugin" });
const locks = async () => (await navigator.locks.query()).held!.filter((l) => l.name!.startsWith("icicle.task-worker")).length;
const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));
let kept: any;
export const tests: Record<string, (arg?: any) => Promise<any>> = {
  async info() { return { iso: crossOriginIsolated, sab: typeof SharedArrayBuffer, gpu: !!(navigator as any).gpu, sharedIsSab: Object.prototype.toString.call(pageMemory().buffer), hc: navigator.hardwareConcurrency }; },
  async digests() {
    const bad: string[] = [];
    for (const [track, exp] of [[false, E.untracked], [true, E.tracked]] as any) exp.forEach((x: string, i: number) => { const got = digestStructure(i + 1, track, make); if (got !== x) bad.push(`struct ${track} ${i + 1} ${got} != ${x}`); });
    for (let i = 0; i < E.transforms.length; i++) { const app = k.createApp({ plugins: [k.TransformPlugin], executor: "single" }); await app.start(); const got = digestTransforms(i + 1, app); await app.dispose(); if (got !== E.transforms[i]) bad.push(`tf ${i + 1} ${got} != ${E.transforms[i]}`); }
    return bad.length ? bad : "ok";
  },
  async single() { const app = k.createApp({ plugins: [await churn()], host: browserHost(globalThis as any) }); await app.start(); const out = driveChurn(app, 5, 40); const kind = app.registryReport().executor.kind; await app.dispose(); return [kind, out.at(-1), out.length]; },
  async par(seeds = [1, 2, 3]) {
    const res: any[] = [];
    for (const seed of seeds) {
      const runs: string[][] = [];
      for (const o of [{ executor: "single" }, { executor: "parallel", workers: 1 }, { executor: "parallel", workers: 3 }] as any[]) {
        const app = k.createApp({ plugins: [await churn()], host: browserHost(globalThis as any), ...o }); await app.start(); runs.push(driveChurn(app, seed, 64)); const h = await locks(); await app.dispose(); let t = 0; while (await locks() && t < 100) { await sleep(20); t++; }
        res.push(`locks ${h}->${await locks()} after ${t * 20}ms`);
      }
      const d = [1, 2].map((r) => runs[r]!.findIndex((x, i) => x !== runs[0]![i]));
      res.push(`seed ${seed} first diffs ${d} ${runs[0]!.at(-1)}`);
    }
    return res;
  },
  async grow() {
    const app = k.createApp({ plugins: [await k.importPlugin({ module: url("/grow.ts"), export: "P" })], host: browserHost(globalThis as any), executor: "parallel", workers: 3 }); await app.start();
    const mem = (app.world as any).kernels.memory; const b0 = mem.buffer.byteLength;
    for (let i = 0; i < 3000; i++) app.world.spawn([Big, { f511: 7 } as any], [Out, { grow: 1 }]);
    const steps = 20; for (let n = 0; n < steps; n++) app.step(1 / 60);
    let n = 0, total = 0; app.world.query(k.query([k.read(Out)])).forEach((o: any) => { n++; total += o.seen; });
    let want = 3000 * 7 * steps; for (let j = 1; j <= steps; j++) want += 6000 * 7 * (steps - j);
    const b1 = mem.buffer.byteLength; await app.dispose(); return { n, total, want, ok: total === want, mb: [b0 / 2 ** 20, b1 / 2 ** 20] };
  },
  async timers(busy: boolean) {
    const app = k.createApp({ plugins: [await k.importPlugin({ module: url("/grow.ts"), export: "P" })], host: browserHost(globalThis as any), executor: "parallel", workers: 2 }); await app.start();
    for (let i = 0; i < 3000; i++) app.world.spawn([Big, { f511: 7 } as any], [Out, { grow: 0 }]);
    const t0 = performance.now(); let n = 0;
    while (performance.now() - t0 < 3000) { app.step(1 / 60); n++; if (!busy) await sleep(16); else if (n % 50 === 0) await sleep(0); }
    let max = 0; app.world.query(k.query([k.read(Out)])).forEach((o: any) => { max = Math.max(max, o.timers); });
    await app.dispose(); return { steps: n, timers: max };
  },
  async idleStart(workers = 3) { kept = k.createApp({ plugins: [await k.importPlugin({ module: url("/grow.ts").replace("grow", "grow"), export: "P" })], host: browserHost(globalThis as any), executor: "parallel", workers }); await kept.start(); for (let i = 0; i < 3000; i++) kept.world.spawn([Big, { f511: 7 } as any], [Out, { grow: 0 }]); for (let i = 0; i < 20; i++) kept.step(1 / 60); return "ok"; },
  async idleEnd() { await kept.dispose(); let t = 0; while (await locks() && t < 100) { await sleep(20); t++; } return await locks(); },
  async disposeNow() { // right after a Step, Workers are in Atomics.wait or spinning
    const r: any[] = []; for (let i = 0; i < 10; i++) { await tests.idleStart!(3); const h = await locks(); await kept.dispose(); const t0 = performance.now(); while (await locks() && performance.now() - t0 < 5000) await sleep(5); r.push([h, await locks(), Math.round(performance.now() - t0)]); } return r; },
  async two() { const mk = async (w: number) => { const a = k.createApp({ plugins: [await churn()], host: browserHost(globalThis as any), executor: "parallel", workers: w }); await a.start(); return a; };
    const s = k.createApp({ plugins: [await churn()], host: browserHost(globalThis as any), executor: "single" }); await s.start(); const want = driveChurn(s, 9, 30), want2 = driveChurn(s, 10, 30);
    const a = await mk(2), b = await mk(2); const ga: string[] = driveChurn(a, 9, 30), gb = driveChurn(b, 9, 30), ga2 = driveChurn(a, 10, 30); await a.dispose(); const gb2 = driveChurn(b, 10, 30); await b.dispose(); const eq = (x: any, y: any) => JSON.stringify(x) === JSON.stringify(y);
    return [eq(ga, want), eq(gb, want), eq(ga2, want2), eq(gb2, want2)]; },
  async many([n, par, gapMs]: [number, boolean, number]) { const t0 = performance.now(); let i = 0; try { for (; i < n; i++) { const a = k.createApp({ plugins: par ? [await k.importPlugin({ module: url("/grow.ts"), export: "P" })] : [k.TransformPlugin], host: browserHost(globalThis as any), ...(par ? { executor: "parallel", workers: 2 } : { executor: "single" }) } as any); await a.start(); if (par) a.world.spawn([Out]); else a.world.spawn([k.Transform]); a.step(1 / 60); await a.dispose(); if (gapMs >= 0) await sleep(gapMs); } } catch (e) { return `FAILED at ${i}: ${e}`; } return `ok ${n} in ${Math.round(performance.now() - t0)}ms`; },
};
Object.assign(tests, {
  async keep(n: number) { const a: any[] = []; try { for (let i = 0; i < n; i++) { const x = k.createApp({ plugins: [k.TransformPlugin] }); await x.start(); a.push(x); } } catch (e) { return `FAILED at ${a.length}: ${e}`; } return a.length; },
  async bare([n, max, stop]: any) { let i = 0; const src = URL.createObjectURL(new Blob([`onmessage = ({data}) => { const u = new Int32Array(data.buffer); self.m = data; postMessage(u[0]); ${stop === "close" ? "close();" : stop === "drop" ? "self.m = undefined;" : ""} }`]));
    try { for (; i < n; i++) { const m = new WebAssembly.Memory({ initial: 256, maximum: max, shared: true }); const w = new Worker(src); await new Promise((r) => { w.onmessage = r; w.postMessage(m); }); w.terminate(); await sleep(30); } } catch (e) { return `FAILED at ${i}: ${e}`; } return `ok ${i}`; },
  async bareNoWorker([n, max]: any) { let i = 0; try { for (; i < n; i++) { new WebAssembly.Memory({ initial: 256, maximum: max, shared: true }); if (i % 5 === 0) await sleep(5); } } catch (e) { return `FAILED at ${i}: ${e}`; } return `ok ${i}`; },
});
Object.assign(tests, {
  async live([n, par]: any) { const refs: WeakRef<any>[] = []; const mk = async () => { const a = k.createApp({ plugins: par ? [await k.importPlugin({ module: url("/grow.ts"), export: "P" })] : [k.TransformPlugin], host: browserHost(globalThis as any), ...(par ? { executor: "parallel", workers: 2 } : {}) } as any); await a.start(); a.step(1 / 60); refs.push(new WeakRef((a.world as any).kernels?.memory ?? a.world)); await a.dispose(); };
    for (let i = 0; i < n; i++) await mk(); for (let i = 0; i < 8; i++) { await sleep(200); (globalThis as any).gc?.(); const junk = []; for (let j = 0; j < 200; j++) junk.push(new ArrayBuffer(1e6)); } return { made: n, alive: refs.filter((r) => r.deref()).length, gc: typeof (globalThis as any).gc }; },
});
Object.assign(tests, {
  async die(how: number) { const D = await import("./die.ts"); const unc: string[] = []; const app = k.createApp({ plugins: [await k.importPlugin({ module: url("/die.ts"), export: "P" })], host: browserHost(globalThis as any, undefined, undefined, (m) => unc.push(m)), executor: "parallel", workers: 2 }); await app.start(); for (let i = 0; i < 2000; i++) app.world.spawn([D.D]);
    const errs: string[] = []; for (let i = 0; i < 120; i++) { if (i === 20) app.world.insertResource(D.Cfg, { how }); try { app.step(1 / 60); } catch (e: any) { errs.push(e.message); } if (i % 2) await sleep(16); } await app.dispose(); await sleep(100); return { errs: errs.length, first: errs[0], last: errs.at(-1), unc: unc.slice(0, 3), n: unc.length }; },
});
export const serve = async (name: string, arg?: any) => { try { return await tests[name]!(arg); } catch (e: any) { return `THREW ${e?.message ?? e}\n${e?.stack}`; } };
