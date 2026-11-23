/**
 * An App Worker whose only Task Pool Worker is terminated before a Step that needs it; it posts
 * each pause of its Driver to the page.
 */
import { createApp, drive, type Host, importPlugin, type TaskWorker } from "@icicle-engine/core";
import { browserHost } from "../../packages/host-browser/src/host.ts";
import { FaultKind, TaskFault } from "../../packages/host-node/src/fixtures/faults.ts";

const host = browserHost(globalThis);
const spawn = host.spawnTaskWorker?.bind(host) as NonNullable<Host["spawnTaskWorker"]>;
const spawned: TaskWorker[] = [];
host.spawnTaskWorker = (lifeline) => {
  const worker = spawn(lifeline);
  spawned.push(worker);
  return worker;
};
const faults = await importPlugin({
  module: new URL("../../packages/host-node/src/fixtures/faults.ts", import.meta.url).href,
  export: "FaultsPlugin",
});
const app = createApp({ plugins: [faults], host, workers: 1 });
await app.start();
spawned[0]?.terminate();
app.world.spawn([TaskFault, { kind: FaultKind.nothing }]);
drive(app, requestAnimationFrame, {
  onPausedChange: (paused, lastError) => postMessage({ paused, lastError }),
});
