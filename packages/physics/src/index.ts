import { definePlugin, FixedUpdate, type Plugin, SystemSetKind, system } from "@icicle-engine/core";

/** The System Set in fixedUpdate that writes to the Physics World, runs the Physics Step, then writes back. */
export const PhysicsSet = "icicle.physics";

// Empty slots the Backend replaces by id; replacing keeps their place in the Set and their order.
const slot = (name: string) => system(`icicle.physics.${name}`, {}, () => {});

/** The backend-neutral physics contract; an App also needs a Backend that provides `icicle.physics`. */
export const PhysicsPlugin: Plugin = definePlugin({
  name: "icicle.physics",
  requires: ["icicle.physics"],
  build(app) {
    app
      .add(SystemSetKind, { id: PhysicsSet })
      .addSystems(FixedUpdate, [slot("prepare")], { in: [PhysicsSet] })
      .addSystems(FixedUpdate, [slot("step")], {
        in: [PhysicsSet],
        after: ["icicle.physics.prepare"],
      })
      .addSystems(FixedUpdate, [slot("writeback")], {
        in: [PhysicsSet],
        after: ["icicle.physics.step"],
      });
  },
});
