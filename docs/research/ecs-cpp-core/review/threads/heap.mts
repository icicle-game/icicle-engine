import { Worker, isMainThread, workerData, parentPort } from "node:worker_threads";
import { createWorld } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/world.ts";
import { createRegistryBuilder } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/registry.ts";
import { ComponentKind, defineComponent, u32 } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/component.ts";
import { ResourceKind, defineResource } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/resource.ts";
import { pageMemory, HEADER, H } from "/home/loki/Workspace/icicle-game/icicle-wasm-ecs/packages/core/src/kernels.ts";
const A = defineComponent("h.A", { a: u32 });
const S = defineResource("h.S", { a: u32 });
const b = createRegistryBuilder(); b.add("h", ComponentKind, A); b.add("h", ResourceKind, S); const registry = b.build();
if (!isMainThread) {
  // what rebuild() does for every Worker
  for (let i = 0; i < 400; i++) createWorld(registry, { memory: workerData.memory, attached: true, pageBytes: 4096 });
  parentPort!.postMessage("done");
} else {
  const memory = pageMemory()!;
  const world: any = createWorld(registry, { memory, pageBytes: 4096 });
  const workers = Array.from({ length: 3 }, () => new Worker(new URL(import.meta.url), { workerData: { memory } }));
  let left = workers.length; for (const w of workers) w.on("message", () => left--);
  // App Thread meanwhile hands out memory, as plugins spawning or assets loading do; each piece must be its own.
  const pieces: number[] = [];
  const spin = () => { for (let i = 0; i < 200; i++) pieces.push(world.threadMemory()); if (left > 0 && pieces.length < 40000) setImmediate(spin); else check(); };
  const check = () => { const s = [...pieces].sort((x, y) => x - y); let over = 0; for (let i = 1; i < s.length; i++) if (s[i]! - s[i-1]! < 65536) over++;
    console.log("App Thread pieces", pieces.length, "that overlap another App Thread piece:", over); process.exit(0); };
  spin();
}
