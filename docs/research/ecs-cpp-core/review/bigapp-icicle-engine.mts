import * as k from "/home/loki/Workspace/icicle-game/icicle-engine/packages/core/src/index.ts";
import { nodeHost } from "/home/loki/Workspace/icicle-game/icicle-engine/packages/host-node/src/index.ts";
import { C, P } from "./bigplug-icicle-engine.ts";
const W = Number(process.argv[2] ?? 1);
const p = await k.importPlugin({ module: new URL("./bigplug-icicle-engine.ts", import.meta.url).href, export: "BigPlugin" });
const app = k.createApp({ plugins: [p], executor: "parallel", host: nodeHost(), workers: W }); await app.start();
app.world.spawn();
const mem = (l: string) => console.log("icicle-engine", l, "rss", (process.memoryUsage().rss / 2 ** 20) | 0, "ab", (process.memoryUsage().arrayBuffers / 2 ** 20) | 0);
mem("start");
for (const [n, len] of [[100, 0], [1000000, 0], [0, 200000], [100, 0], [0, 4 * 2 ** 20 + 99], [6000000, 0], [100, 0], [9000000, 0], [100, 0]]) {
  app.world.insertResource(P, { n, len });
  const t = performance.now();
  try { app.step(1 / 60); } catch (e) { console.log("icicle-engine ERR", n, len, (e as Error).message.slice(0, 160), (e as Error).message.length); }
  globalThis.gc?.();
  mem(`${n}/${len} ${(performance.now() - t) | 0}ms ${JSON.stringify(app.world.alive(0) && app.world.get(0, C))}`);
}
await app.dispose();
