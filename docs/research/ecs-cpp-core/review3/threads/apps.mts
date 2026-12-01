import { readFileSync } from "node:fs";
const [root, mode, n] = [process.argv[2], process.argv[3], +process.argv[4]];
const k: any = await import(`${root}/packages/core/src/index.ts`);
const { nodeHost } = await import(`${root}/packages/host-node/src/node-host.ts`);
const st = () => readFileSync("/proc/self/status", "utf8").match(/Vm(Size|RSS):\s+\d+/g)!.join(" ") + " maps " + readFileSync("/proc/self/maps","utf8").split("\n").length;
const P = mode.startsWith("par") ? await k.importPlugin({ module: new URL("./letters-plug.ts?r="+encodeURIComponent(root), import.meta.url).href, export: "P" }) : k.TransformPlugin;
const keep: any[] = [];
const t0 = performance.now();
console.log("start", st());
for (let i = 0; i < n; i++) {
  try {
    const a = k.createApp({ plugins: [P], ...(mode.startsWith("par") ? { host: nodeHost(), executor: "parallel", workers: 2 } : { executor: "single" }) });
    await a.start();
    for (let j = 0; j < 10; j++) a.world.spawn([k.Transform]);
    a.step(1 / 60); a.step(1/60);
    await a.dispose();
    if (mode.endsWith("keep")) keep.push(a);
  } catch (e) { console.log("FAILED at", i, String(e), st()); process.exit(1); }
  if (process.argv[5] === "gc" && (globalThis as any).gc) (globalThis as any).gc();
  if ((i + 1) % Math.max(1, Math.floor(n / 8)) === 0) console.log(i + 1, st(), ((performance.now() - t0) / (i + 1)).toFixed(2), "ms each");
}
process.exit(0);
