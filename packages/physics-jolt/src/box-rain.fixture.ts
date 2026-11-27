import {
  commands,
  definePlugin,
  defineSystem,
  type Plugin,
  parallelQuery,
  read,
  Startup,
  Transform,
  TransformPlugin,
  Update,
  write,
} from "@icicle-engine/core";
import { Collider, ExternalForce, RigidBody } from "@icicle-engine/physics";
import { JoltPhysicsPlugin } from "./index.ts";

/** 300 boxes, over two Chunks, rain onto a ground slab. */
const rain = defineSystem({
  id: "boxrain.rain",
  on: Startup,
  params: { cmd: commands() },
  run({ cmd }) {
    cmd.spawn(
      [Transform, { translation: [0, -0.5, 0] }],
      [RigidBody, { kind: "static" }],
      [Collider, { halfExtents: [40, 0.5, 40] }],
    );
    for (let i = 0; i < 300; i++) {
      cmd.spawn(
        [Transform, { translation: [(i % 30) * 1.2 - 18, 2 + Math.floor(i / 30) * 1.2, i % 7] }],
        [RigidBody, { kind: "dynamic" }],
        [Collider],
        [ExternalForce],
      );
    }
  },
});

// Sliced: each Chunk of boxes may get its wind on another thread.
const wind = defineSystem({
  id: "boxrain.wind",
  on: Update,
  params: { q: parallelQuery([write(ExternalForce), read(Transform)]) },
  run({ q }) {
    q.forEach((f, t) => {
      f.force = [(t.translation[1] as number) > 3 ? 4 : -0, 0, 0];
    });
  },
});

export const BoxRainPlugin: Plugin = definePlugin({
  name: "boxrain",
  requires: [TransformPlugin, JoltPhysicsPlugin],
  register: [rain, wind],
});
