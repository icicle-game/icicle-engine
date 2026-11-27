import {
  commands,
  definePlugin,
  defineSystem,
  type Plugin,
  SceneId,
  Startup,
  Transform,
  TransformPlugin,
} from "@icicle-engine/core";
import { Collider, RigidBody } from "@icicle-engine/physics";
import { JoltPhysicsPlugin } from "@icicle-engine/physics-jolt";

/** A unit box dropped from 3 m onto a ground whose top is y = 0. */
const drop = defineSystem({
  id: "fall.drop",
  on: Startup,
  params: { cmd: commands() },
  run({ cmd }) {
    cmd.spawn(
      [SceneId, "ground"],
      [Transform, { translation: [0, -0.5, 0] }],
      [RigidBody],
      [Collider, { halfExtents: [5, 0.5, 5] }],
    );
    cmd.spawn(
      [SceneId, "box"],
      [Transform, { translation: [0, 3, 0] }],
      [RigidBody, { kind: "dynamic" }],
      [Collider],
    );
  },
});

const game: Plugin = definePlugin({
  name: "fall",
  // Two Jolt worker threads even on a two-core machine, whose budget leaves none.
  requires: [TransformPlugin, [JoltPhysicsPlugin, { workerThreads: 2 }]],
  register: [drop],
});
export default game;
