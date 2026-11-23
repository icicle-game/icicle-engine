import {
  ChildOf,
  commands,
  definePlugin,
  type Plugin,
  SpringChain,
  SpringCollider,
  SpringJoint,
  Startup,
  system,
  Transform,
  VrmPlugin,
} from "@icicle-engine/core";

/** Models over many Chunks of Spring Bone chains, swinging into colliders, half of them in center space. */
const seed = system("springs.seed", { cmd: commands() }, ({ cmd }) => {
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
    const b = cmd.spawn([Transform, { translation: [0.3, 0, 0.1] }]);
    cmd.insert(b, ChildOf, { parent: a });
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
});

export const SpringsPlugin: Plugin = definePlugin({
  name: "springs",
  requires: [VrmPlugin],
  build(app) {
    app.addSystems(Startup, [seed]);
  },
});
