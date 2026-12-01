import {
  type ComponentOf,
  commands,
  defineComponent,
  definePlugin,
  defineSystem,
  f32,
  type Plugin,
  query,
  read,
  Update,
} from "@icicle-engine/core";

export const Grain: ComponentOf<{ x: number; y: number }> = defineComponent("heap.Grain", {
  x: f32,
  y: f32,
});

/** Replaces every Grain in each Step, in one task: far more Commands than a Worker's result buffer starts with. */
export const HeapPlugin: Plugin = definePlugin({
  name: "heap",
  register: [
    Grain,
    defineSystem({
      id: "heap.pour",
      on: Update,
      params: { grains: query([read(Grain)]), cmd: commands() },
      run({ grains, cmd }) {
        grains.forEach((_, e) => {
          cmd.despawn(e);
        });
        for (let i = 0; i < 100_000; i++) cmd.spawn([Grain, { x: i + 0.123456789, y: -i / 3 }]);
      },
    }),
    // Another System Run, so the Executor gives the first to a Worker.
    defineSystem({ id: "heap.wait", on: Update, pinned: true, params: {}, run() {} }),
  ],
});
