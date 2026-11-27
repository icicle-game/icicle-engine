import {
  type ComponentOf,
  defineComponent,
  definePlugin,
  defineResource,
  defineSystem,
  f32,
  type Plugin,
  parallelQuery,
  type ResourceOf,
  read,
  resMut,
  Update,
  write,
} from "@icicle-engine/core";

const Fans = 8;
/** Arithmetic per row and run: the eight Systems take about as long on 3 Workers as `fan.spin`. */
const WORK = 5;

type Blade = ComponentOf<{ v: number }>;
const blades: Blade[] = Array.from({ length: Fans }, (_, k) =>
  defineComponent(`fan.Blade${k}`, { v: f32 }),
);
/** Written at spawn only, so `fan.watch` sees it changed only when a tick says so. */
export const Seed: ComponentOf<{ v: number }> = defineComponent("fan.Seed", { v: f32 });
/** How many runs of `fan.watch` saw the Entity's Seed changed. */
export const Watched: ComponentOf<{ n: number }> = defineComponent("fan.Watched", { n: f32 });
/** What the Pinned `fan.spin` computed. */
export const Spin: ResourceOf<{ v: number }> = defineResource("fan.Spin", { v: f32 });

/** Entities the fan spawns: 16 Chunks. */
export const FAN_ENTITIES: number = 16 * 256;

const blade = (k: number) =>
  defineSystem({
    id: `fan.blade${k}`,
    on: Update,
    params: { q: parallelQuery([write(blades[k] as Blade)]) },
    run: ({ q }) =>
      q.forEach((b, e) => {
        let x = b.v;
        for (let i = 0; i < WORK; i++) x = Math.sin(x + e * 1e-3 + k);
        b.v = x;
      }),
  });

const watch = defineSystem({
  id: "fan.watch",
  on: Update,
  params: { q: parallelQuery([write(Watched), read(Seed)], { changed: [Seed] }) },
  run: ({ q }) =>
    q.forEach((w) => {
      w.n += 1;
    }),
});

/** About 1 ms on the App Thread. */
const spin = defineSystem({
  id: "fan.spin",
  on: Update,
  params: { out: resMut(Spin) },
  pinned: true,
  run({ out }) {
    let x = out.v;
    for (let i = 0; i < 40_000; i++) x = Math.sin(x + i);
    out.v = x;
  },
});

/**
 * Eight sliced Systems over 16 Chunks, each writing its own Component, then `fan.watch` and the
 * Pinned `fan.spin`: none conflicts with another, so all may run at once.
 */
export const FanPlugin: Plugin = definePlugin({
  name: "fan",
  register: [blades, Seed, Watched, Spin, blades.map((_, k) => blade(k)), watch, spin],
  start: ({ world }) => {
    for (let i = 0; i < FAN_ENTITIES; i++) {
      world.spawn(...blades.map((b, k) => [b, { v: (i + k) * 1e-3 }] as const), [Seed], [Watched]);
    }
  },
});
