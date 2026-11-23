import {
  type Component,
  ComponentKind,
  component,
  definePlugin,
  type Field,
  f32,
  type Plugin,
  query,
  type Resource,
  ResourceKind,
  read,
  resMut,
  resource,
  system,
  Update,
  write,
} from "@icicle-engine/core";

const Fans = 8;
/** Arithmetic per row and run: the eight Systems take about as long on 3 Workers as `fan.spin`. */
const WORK = 5;

type Blade = Component<{ v: Field<number> }>;
const blades: Blade[] = Array.from({ length: Fans }, (_, k) =>
  component(`fan.Blade${k}`, 1, { v: f32 }),
);
/** Written at spawn only, so `fan.watch` sees it changed only when a tick says so. */
export const Seed: Component<{ v: Field<number> }> = component("fan.Seed", 1, { v: f32 });
/** How many runs of `fan.watch` saw the Entity's Seed changed. */
export const Watched: Component<{ n: Field<number> }> = component("fan.Watched", 1, { n: f32 });
/** What the Pinned `fan.spin` computed. */
export const Spin: Resource<{ v: Field<number> }> = resource("fan.Spin", 1, { v: f32 });

/** Entities the fan spawns: 16 Chunks. */
export const FAN_ENTITIES: number = 16 * 256;

const blade = (k: number) =>
  system(
    `fan.blade${k}`,
    { q: query([write(blades[k] as Blade)]) },
    ({ q }) =>
      q.forEach((b, e) => {
        let x = b.v;
        for (let i = 0; i < WORK; i++) x = Math.sin(x + e * 1e-3 + k);
        b.v = x;
      }),
    { parallel: "q" },
  );

const watch = system(
  "fan.watch",
  { q: query([write(Watched), read(Seed)], { changed: [Seed] }) },
  ({ q }) =>
    q.forEach((w) => {
      w.n += 1;
    }),
  { parallel: "q" },
);

/** About 1 ms on the App Thread. */
const spin = system(
  "fan.spin",
  { out: resMut(Spin) },
  ({ out }) => {
    let x = out.v;
    for (let i = 0; i < 40_000; i++) x = Math.sin(x + i);
    out.v = x;
  },
  { pinned: true },
);

/**
 * Eight sliced Systems over 16 Chunks, each writing its own Component, then `fan.watch` and the
 * Pinned `fan.spin`: none conflicts with another, so all may run at once.
 */
export const FanPlugin: Plugin = definePlugin({
  name: "fan",
  build: (app) => {
    for (const b of blades) app.add(ComponentKind, b);
    app
      .add(ComponentKind, Seed)
      .add(ComponentKind, Watched)
      .add(ResourceKind, Spin)
      .addSystems(Update, [...blades.map((_, k) => blade(k)), watch, spin]);
  },
  start: ({ world }) => {
    for (let i = 0; i < FAN_ENTITIES; i++) {
      world.spawn(...blades.map((b, k) => [b, { v: (i + k) * 1e-3 }] as const), [Seed], [Watched]);
    }
  },
});
