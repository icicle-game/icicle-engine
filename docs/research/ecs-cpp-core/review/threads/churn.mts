import { createHash } from "node:crypto";
import { createApp, importPlugin } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/index.ts";
import { nodeHost } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/host-node/src/node-host.ts";
import { driveChurn } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/host-node/src/fixtures/churn.ts";
const m = (f: string, e: string) => ({ module: "file:///home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/host-node/src/fixtures/" + f + ".ts", export: e });
for (const [opt, n] of [[{ executor: "single" }, "single"], [{ host: nodeHost(), executor: "parallel", workers: 1 }, "par1"], [{ host: nodeHost(), executor: "parallel", workers: 3 }, "par3"]] as any) {
  const app = createApp({ plugins: [await importPlugin(m("churn", "ChurnPlugin"))], ...opt });
  await app.start();
  const seen = driveChurn(app, 1, 64);
  console.log(process.env.NW ?? "wasm", n, createHash("sha1").update(JSON.stringify(seen)).digest("hex").slice(0, 12), seen.length, "kernels", !!(app.world as any).kernels);
  await app.dispose();
}
process.exit(0);
