import * as k from "/home/loki/Workspace/icicle-game/icicle-engine/packages/core/src/index.ts";
import { nodeHost } from "/home/loki/Workspace/icicle-game/icicle-engine/packages/host-node/src/index.ts";
import { driveChurn } from "/home/loki/Workspace/icicle-game/icicle-engine/packages/host-node/src/fixtures/churn.ts";
const module = "file:///home/loki/Workspace/icicle-game/icicle-engine/packages/host-node/src/fixtures/churn.ts";
for (const seed of [11, 12, 13, 14, 15, 16]) for (const o of ("icicle-engine" === "icicle-ecs" ? [{ executor: "single" }, { host: nodeHost(), executor: "parallel", workers: 2 }, { host: nodeHost(), executor: "parallel", workers: 5 }] : [{ executor: "single" }]) as any[]) {
  const app = k.createApp({ plugins: [await k.importPlugin({ module, export: "ChurnPlugin" })], ...o }); await app.start();
  const out = driveChurn(app, seed, 60); await app.dispose();
  console.log(seed, (await import("node:crypto")).createHash("sha1").update(out.join("\n")).digest("hex"));
}
