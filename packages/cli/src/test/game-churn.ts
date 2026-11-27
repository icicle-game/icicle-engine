import {
  commands,
  defineComponent,
  definePlugin,
  defineSystem,
  type Entity,
  entity,
  type Plugin,
  query,
  read,
  Update,
  u32,
} from "@icicle-engine/core";

const Count = defineComponent("game.Count", { n: u32 });
const Link = defineComponent("game.Link", { to: entity });

const churn = defineSystem({
  id: "game.churn",
  on: Update,
  params: { q: query([read(Count)]), cmd: commands() },
  run({ q, cmd }) {
    const all: [number, Entity][] = [];
    q.forEach((c, e) => {
      all.push([c.n, e]);
    });
    all.sort((a, b) => a[0] - b[0]);
    const [oldest, newest] = [all[0], all[all.length - 1]];
    const n = (newest?.[0] ?? 0) + 1;
    cmd.spawn([Count, { n }], ...(newest ? [[Link, { to: newest[1] }] as const] : []));
    if (oldest && n % 3 === 0) cmd.despawn(oldest[1]);
  },
});

/**
 * A Game for CLI tests: every Step spawns an Entity linked to the newest one, and every third
 * Step despawns the oldest, so Entity numbers get holes and are reused.
 */
const game: Plugin = definePlugin({
  name: "game",
  register: [Count, Link, churn],
});
export default game;
