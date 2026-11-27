import {
  ChildOf,
  commands,
  definePlugin,
  defineSystem,
  type Plugin,
  SpringChain,
  SpringCollider,
  SpringJoint,
  Startup,
  Transform,
  VrmPlugin,
} from "@icicle-engine/core";

/** Models over many Chunks of Spring Bone chains, including chains that skip an intermediate Entity. */
const seed = defineSystem({
  id: "springs.seed",
  on: Startup,
  params: { cmd: commands() },
  run({ cmd }) {
    for (let i = 0; i < 800; i++) {
      const model = cmd.spawn([Transform, { translation: [i, 0, 0] }]);
      const head = cmd.spawn([Transform, { translation: [0, 1, 0] }]);
      cmd.insert(head, ChildOf, { parent: model });
      const ball = cmd.spawn(
        [Transform, { translation: [0.2, 0.6, (i % 5) * 0.05] }],
        [SpringCollider, { model, groups: 1, shape: "sphere", radius: 0.15 }],
      );
      cmd.insert(ball, ChildOf, { parent: model });
      const a = cmd.spawn([Transform]);
      cmd.insert(a, ChildOf, { parent: head });
      const parent =
        i % 4 < 2
          ? cmd.spawn(
              [
                Transform,
                { translation: [0.05, 0.1, 0], rotation: [0, Math.SQRT1_2, 0, Math.SQRT1_2] },
              ],
              [ChildOf, { parent: a }],
            )
          : a;
      const b = cmd.spawn([Transform, { translation: [0.3, 0, 0.1] }]);
      cmd.insert(b, ChildOf, { parent });
      const tip = cmd.spawn([Transform, { translation: [0.3, 0, 0] }]);
      cmd.insert(tip, ChildOf, { parent: b });
      const joint = { stiffness: (i % 7) / 7, gravityPower: 1, dragForce: 0.4, hitRadius: 0.02 };
      cmd.insert(a, SpringJoint, { ...joint, next: b });
      cmd.insert(b, SpringJoint, { ...joint, next: tip });
      cmd.spawn([
        SpringChain,
        { root: a, model, colliderGroups: 1, space: i % 2 ? "center" : "world", center: model },
      ]);
    }
  },
});

export const SpringsPlugin: Plugin = definePlugin({
  name: "springs",
  requires: [VrmPlugin],
  register: [seed],
});
