import {
  ComponentKind,
  commands,
  component,
  definePlugin,
  type Entity,
  entity,
  type Plugin,
  query,
  read,
  system,
  Update,
  u32,
} from "@icicle-engine/core";

const Count = component("game.Count", 1, { n: u32 });
const Link = component("game.Link", 1, { to: entity });

/**
 * A Game for CLI tests: every Step spawns an Entity linked to the newest one, and every third
 * Step despawns the oldest, so Entity numbers get holes and are reused.
 */
const game: Plugin = definePlugin({
  name: "game",
  build(app) {
    app.add(ComponentKind, Count).add(ComponentKind, Link);
    app.addSystems(Update, [
      system("game.churn", { q: query([read(Count)]), cmd: commands() }, ({ q, cmd }) => {
        const all: [number, Entity][] = [];
        q.forEach((c, e) => {
          all.push([c.n, e]);
        });
        all.sort((a, b) => a[0] - b[0]);
        const [oldest, newest] = [all[0], all[all.length - 1]];
        const n = (newest?.[0] ?? 0) + 1;
        cmd.spawn([Count, { n }], ...(newest ? [[Link, { to: newest[1] }] as const] : []));
        if (oldest && n % 3 === 0) cmd.despawn(oldest[1]);
      }),
    ]);
  },
});
export default game;
