process.env.ROOT = process.argv[2];
import { k } from "./lib.mts";
const { nodeHost } = await import(`${process.argv[2]}/packages/host-node/src/index.ts`);
const { Big } = await import("./bigplug.ts");
for (const ex of ["single", "parallel"]) {
const p = await k.importPlugin({ module: new URL("./bigplug.ts", import.meta.url).href, export: "BigP" });
const app = k.createApp({ plugins: [p], ...(ex === "single" ? {} : { executor: "parallel", host: nodeHost(), workers: 1 }) }); await app.start(); app.world.spawn();
try { app.step(1 / 60); console.log(ex, app.world.get(0, Big).n); } catch (e) { console.log(ex, (e as Error).message); }
await app.dispose(); }
