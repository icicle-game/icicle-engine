import {
  ComponentKind,
  commands,
  component,
  definePlugin,
  f32,
  type Plugin,
  query,
  Rng,
  random,
  res,
  resMut,
  SceneId,
  Startup,
  system,
  Time,
  Update,
  write,
} from "@icicle-engine/core";

const Walker = component("game.Walker", 1, { x: f32 });

/**
 * A Game for CLI tests: the Entity `walker` moves by a random amount every Step. Config `diverge`
 * makes Step number `diverge` draw from another random source instead of the App's Rng.
 */
const game: Plugin<{ diverge: number }> = definePlugin({
  name: "game",
  defaults: { diverge: 0 },
  build(app, { diverge }) {
    app
      .add(ComponentKind, Walker)
      .addSystems(Startup, [
        system("game.place", { cmd: commands() }, ({ cmd }) => {
          cmd.spawn([SceneId, "walker"], [Walker, { x: 0 }]);
        }),
      ])
      .addSystems(Update, [
        system(
          "game.walk",
          { q: query([write(Walker)]), rng: resMut(Rng), time: res(Time) },
          ({ q, rng, time }) => {
            // Time.frame counts the Steps before this one.
            const source = time.frame + 1 === diverge ? { state: 7 } : rng;
            q.forEach((w) => {
              w.x += random(source);
            });
          },
        ),
      ]);
  },
});
export default game;
