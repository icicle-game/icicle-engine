import {
  commands,
  defineComponent,
  definePlugin,
  defineSystem,
  f32,
  type Plugin,
  query,
  Rng,
  random,
  res,
  resMut,
  SceneId,
  Startup,
  Time,
  Update,
  write,
} from "@icicle-engine/core";

const Walker = defineComponent("game.Walker", { x: f32 });

const place = defineSystem({
  id: "game.place",
  on: Startup,
  params: { cmd: commands() },
  run({ cmd }) {
    cmd.spawn([SceneId, "walker"], [Walker, { x: 0 }]);
  },
});

/**
 * A Game for CLI tests: the Entity `walker` moves by a random amount every Step. Config `diverge`
 * makes Step number `diverge` draw from another random source instead of the App's Rng.
 */
const game: Plugin<{ diverge: number }> = definePlugin({
  name: "game",
  defaults: { diverge: 0 },
  register: ({ diverge }) => [
    Walker,
    place,
    defineSystem({
      id: "game.walk",
      on: Update,
      params: { q: query([write(Walker)]), rng: resMut(Rng), time: res(Time) },
      run({ q, rng, time }) {
        // Time.frame counts the Steps before this one.
        const source = time.frame + 1 === diverge ? { state: 7 } : rng;
        q.forEach((w) => {
          w.x += random(source);
        });
      },
    }),
  ],
});
export default game;
