import { Worker } from "node:worker_threads";
import { createApp, type Host, importPlugin, worldHash } from "@icicle-engine/core";
import { expect, test } from "vitest";

/** A Host with shared memory and threads whose Task Pool Workers run on worker_threads. */
const threaded: Host = {
  sharedMemory: true,
  threads: true,
  canBlock: true,
  coreBudget: 8,
  spawnTaskWorker() {
    const worker = new Worker(new URL("./task-worker.fixture.ts", import.meta.url));
    return {
      postMessage: (message) => worker.postMessage(message),
      onMessage: (listener) => worker.on("message", listener),
      terminate: () => void worker.terminate(),
    };
  },
};

async function rainHash(executor: "single" | "parallel", workers?: number): Promise<string> {
  const root = await importPlugin({
    module: new URL("./box-rain.fixture.ts", import.meta.url).href,
    export: "BoxRainPlugin",
  });
  const app = createApp({ plugins: [root], host: threaded, executor, ...(workers && { workers }) });
  await app.start();
  for (let i = 0; i < 60; i++) app.step(1 / 60);
  const { hash } = worldHash(app.world);
  await app.dispose();
  return hash;
}

// Three Jolt runs, each loading the Wasm build and starting Workers: about 5 s of CPU, which takes
// up to 40 s at load 80.
test("boxes raining under sliced wind reach the same World Hash on 1 thread and on Task Pools of 1 and 3 Workers", {
  timeout: 60_000,
}, async () => {
  const single = await rainHash("single");
  expect(await rainHash("parallel", 1)).toBe(single);
  expect(await rainHash("parallel", 3)).toBe(single);
});
