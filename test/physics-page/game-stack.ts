import {
  commands,
  definePlugin,
  defineSystem,
  type Plugin,
  SceneId,
  Startup,
  Transform,
  TransformPlugin,
  transform2d,
} from "@icicle-engine/core";
import { Collider2D, RigidBody2D } from "@icicle-engine/physics";
import { JoltPhysicsPlugin } from "@icicle-engine/physics-jolt";

/** Three unit 2D boxes dropped one above another onto a 2D ground whose top is y = 0. */
const drop = defineSystem({
  id: "stack.drop",
  on: Startup,
  params: { cmd: commands() },
  run({ cmd }) {
    cmd.spawn(
      [SceneId, "ground"],
      [Transform, transform2d(0, -0.5)],
      [RigidBody2D, { kind: "static" }],
      [Collider2D, { shape: "box", halfExtents: [20, 0.5] }],
    );
    for (let i = 0; i < 3; i++) {
      cmd.spawn(
        [SceneId, `box-${i}`],
        [Transform, transform2d(0, 0.6 + i * 1.1)],
        [RigidBody2D, { kind: "dynamic" }],
        [Collider2D, { shape: "box" }],
      );
    }
  },
});

const game: Plugin = definePlugin({
  name: "stack",
  // Two Jolt worker threads even on a two-core machine, whose budget leaves none.
  requires: [TransformPlugin, [JoltPhysicsPlugin, { workerThreads: 2 }]],
  register: [drop],
});
export default game;
