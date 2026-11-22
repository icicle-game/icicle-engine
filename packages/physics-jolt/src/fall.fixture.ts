// biome-ignore lint/correctness/noNodejsModules: this module runs only in tests, as a Node worker thread.
import { parentPort } from "node:worker_threads";
import { createApp, type Host, Transform, TransformPlugin } from "@icicle-engine/core";
import { Collider, RigidBody } from "@icicle-engine/physics";
import { type JoltPhysics, JoltPhysicsPlugin, JoltWorld } from "./index.ts";

/** Drops one tumbling box for 60 steps; gives the build that ran and where the box ended up. */
export async function fall(host: Host): Promise<{ build: string; pose: unknown }> {
  const app = createApp({ host, plugins: [TransformPlugin, JoltPhysicsPlugin] });
  await app.start();
  const box = app.world.spawn(
    [Transform, { translation: [0, 2, 0], rotation: [0.2, 0, 0.3, Math.sqrt(0.87)] }],
    [RigidBody, { kind: "dynamic" }],
    [Collider],
  );
  app.world.spawn([Transform], [RigidBody], [Collider, { halfExtents: [5, 0.1, 5] }]);
  for (let i = 0; i < 60; i++) app.step(1 / 60);
  const { build } = app.world.resource(JoltWorld) as JoltPhysics;
  const pose = app.world.get(box, Transform);
  await app.dispose();
  return { build, pose };
}

// Run as a worker thread, it falls with the Host it was given and posts the result.
parentPort?.once("message", async (host: Host) => parentPort?.postMessage(await fall(host)));
