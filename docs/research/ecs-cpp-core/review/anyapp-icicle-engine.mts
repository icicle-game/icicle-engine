import * as k from "/home/loki/Workspace/icicle-game/icicle-engine/packages/core/src/index.ts";
import { nodeHost } from "/home/loki/Workspace/icicle-game/icicle-engine/packages/host-node/src/index.ts";
import { C, N } from "./anyplug-icicle-engine.ts";
for (const o of [{ executor: "single" }, { executor: "parallel", host: nodeHost(), workers: 2 }, { executor: "parallel", host: nodeHost(), workers: 4 }] as any[]) {
  const p = await k.importPlugin({ module: new URL("./anyplug-icicle-engine.ts", import.meta.url).href, export: "AnyPlugin" });
  const app = k.createApp({ plugins: [p], ...o }); await app.start();
  for (let i = 0; i < 256; i++) app.world.spawn([C]);
  for (let i = 0; i < 20; i++) app.step(1 / 60);
  let n = 0; app.world.query(k.query([k.read(N)])).forEach(() => n++);
  console.log("icicle-engine", o.executor, o.workers, "slices that saw any()==false after writing:", n, k.worldHash(app.world).hash);
  await app.dispose();
}
