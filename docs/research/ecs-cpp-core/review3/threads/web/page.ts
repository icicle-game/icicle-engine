import { serve } from "./tests.ts";
(window as any).onPage = serve;
const w = new Worker(new URL("./app-worker.ts", import.meta.url), { type: "module" });
const wait = new Map<number, (x: any) => void>(); let id = 0;
w.onmessage = ({ data }) => { if (data.id < 0) (window as any).ready = true; else wait.get(data.id)!(data.r); };
w.onerror = (e) => { (window as any).werr = e.message + e.filename + e.lineno; };
(window as any).onWorker = (name: string, arg: any) => new Promise((r) => { wait.set(++id, r); w.postMessage({ id, name, arg }); });
(window as any).onMounts = async (_: string, [n, par, gap]: any) => { for (let i = 0; i < n; i++) { const w2 = new Worker(new URL("./app-worker.ts", import.meta.url), { type: "module" }); const r: any = await new Promise((res) => { w2.onerror = (e) => res("ERR " + e.message); w2.onmessage = ({ data }) => { if (data.id < 0) w2.postMessage({ id: 1, name: par ? "idleStart" : "keep", arg: par ? 2 : 1 }); else res(data.r); }; }); const held = (await navigator.locks.query()).held!.length; w2.terminate(); let t0 = performance.now(); while ((await navigator.locks.query()).held!.length && performance.now() - t0 < 3000) await new Promise((r) => setTimeout(r, 10)); const left = (await navigator.locks.query()).held!.length; if (String(r).includes("THREW") || String(r).includes("FAILED") || String(r).includes("ERR")) return `at ${i}: ${r}`; if (left) return `at ${i}: ${left} of ${held} Workers alive after terminate`; await new Promise((r) => setTimeout(r, gap)); } return "ok " + n; };
