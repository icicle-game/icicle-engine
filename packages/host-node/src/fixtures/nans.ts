import {
  type ComponentOf,
  commands,
  defineComponent,
  defineMessage,
  definePlugin,
  defineSystem,
  f32,
  type Plugin,
  parallelQuery,
  query,
  read,
  readMessages,
  Update,
  vec2f,
  write,
  writeMessages,
} from "@icicle-engine/core";

export const Quotient: ComponentOf<{ a: number; b: number; told: number }> = defineComponent(
  "nans.Quotient",
  { a: f32, b: f32, told: f32 },
);
const Spawned = defineComponent("nans.Spawned", { x: f32, v: vec2f });
const Told = defineMessage("nans.Told", { x: f32 });

const divide = defineSystem({
  id: "nans.divide",
  on: Update,
  params: { q: parallelQuery([read(Quotient)]), cmd: commands(), out: writeMessages(Told) },
  run: ({ q, cmd, out }) =>
    q.forEach(({ a, b }, e) => {
      const x = a / b;
      cmd.spawn([Spawned, { x, v: [x, Math.hypot(x, 1)] }]);
      if (e % 2 === 0) cmd.insert(e, Spawned, { x: -x, v: [Math.sqrt(-1 - b), x] });
      out.write({ x });
    }),
});
const told = defineSystem({
  id: "nans.told",
  on: Update,
  params: { q: query([write(Quotient)]), told: readMessages(Told) },
  run({ q, told }) {
    const xs = [...told].map((m) => m.x);
    q.forEach((quotient) => {
      quotient.told = xs.pop() ?? 0;
    });
  },
});

/** Slices divide `Quotient`s, zero by zero if they are so, into Commands and Messages. */
export const NansPlugin: Plugin = definePlugin({
  name: "nans",
  register: [Quotient, Spawned, Told, divide, told],
});
