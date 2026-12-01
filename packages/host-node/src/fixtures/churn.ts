import { createHash } from "node:crypto";
import {
  type App,
  added,
  ChildOf,
  type ComponentOf,
  commands,
  defineComponent,
  defineMessage,
  definePlugin,
  defineResource,
  defineSystem,
  defineTag,
  type Entity,
  entity,
  FixedUpdate,
  f32,
  hierarchy,
  loadScene,
  type Plugin,
  PostUpdate,
  parallelQuery,
  query,
  type ResourceOf,
  read,
  readMessages,
  removed,
  res,
  resMut,
  saveScene,
  type Tag,
  Update,
  u32,
  vec3f,
  world,
  worldHash,
  write,
  writeMessages,
} from "@icicle-engine/core";

const Cell: ComponentOf<{ id: number; heard: number; weight: number; kin: number }> =
  defineComponent("churn.Cell", { id: u32, heard: u32, weight: f32, kin: u32 }, { track: true });
const Drift = defineComponent("churn.Drift", { v: vec3f, hot: u32 });
const tags: Tag[] = [0, 1, 2, 3, 4, 5].map((n) => defineTag(`churn.T${n}`));
const Said = defineMessage("churn.Said", { from: entity, n: u32, w: f32 });
/** What the driver sets before a Step: its random number, the percentage of cells that stay, 0 to change nothing, and what throws. */
const Plan: ResourceOf<{ step: number; limit: number; trip: number }> = defineResource(
  "churn.Plan",
  { step: u32, limit: u32, trip: u32 },
);
const Tally: ResourceOf<{ sum: number; chunks: number; changed: number }> = defineResource(
  "churn.Tally",
  { sum: u32, chunks: u32, changed: u32 },
);

const mix = (...ns: number[]): number => {
  let h = 2166136261;
  for (const n of ns) {
    h = Math.imul(h ^ n, 16777619);
    h = Math.imul(h ^ (h >>> 15), 0x2c1b3c6d);
  }
  return (h ^ (h >>> 13)) >>> 0;
};
const tagsOf = (bits: number) =>
  tags.filter((_, i) => bits & (1 << i)).map((t) => [t]) as unknown as [readonly [Tag]];
const tagAt = (n: number) => tags[n % tags.length] as Tag;

const grow = defineSystem({
  id: "churn.grow",
  on: Update,
  params: {
    q: parallelQuery([read(Cell)], { slicePartitions: 4 }),
    plan: res(Plan),
    cmd: commands(),
  },
  run({ q, plan, cmd }) {
    if (plan.limit === 0) return;
    q.forEach(({ id }, e) => {
      const r = mix(plan.step, id);
      const t = tagAt(r >>> 8);
      const p = r % 100;
      if (p < 6) {
        const made = cmd.spawn(
          [Cell, { id: r }],
          [Drift, { v: [(r % 7) / 3, 0.1, -1] }],
          ...tagsOf(r >>> 12),
        );
        if (r % 3 === 0) cmd.insert(made, ChildOf, { parent: e });
      } else if (p < 12) cmd.insert(e, t);
      else if (p < 16) cmd.remove(e, t);
      else if (p < 18) cmd.remove(e, Drift);
      else if (p < 20) cmd.insert(e, Drift, { v: [0, id % 5, 0.25] });
      else if (p > plan.limit) cmd.despawn(e);
    });
  },
});
/** Says nothing in most Steps, and more than a few Segments hold in some. */
const say = defineSystem({
  id: "churn.say",
  on: Update,
  after: [grow],
  params: { q: parallelQuery([read(Cell)]), plan: res(Plan), out: writeMessages(Said) },
  run: ({ q, plan, out }) =>
    q.forEach(({ id }, from) => {
      const r = mix(plan.step, id, 3);
      const n = r % 9 > 0 ? 0 : plan.step % 5 === 0 ? 5 : plan.step % 5 === 1 ? 1 : 0;
      for (let i = 0; i < n; i++) out.write({ from, n: i, w: id / 1024 });
    }),
});
const sayHere = defineSystem({
  id: "churn.sayHere",
  on: Update,
  after: [say],
  pinned: true,
  params: { plan: res(Plan), out: writeMessages(Said) },
  run({ plan, out }) {
    const n = plan.step % 4 === 2 ? 1100 : plan.step % 2;
    for (let i = 0; i < n; i++) out.write({ n: i, w: 0.5 });
  },
});
const hear = defineSystem({
  id: "churn.hear",
  on: Update,
  after: [sayHere],
  params: { q: parallelQuery([write(Cell)], { slicePartitions: 2 }), said: readMessages(Said) },
  run({ q, said }) {
    let sum = 0;
    let weight = 0;
    const from = new Set<Entity>();
    for (const m of said) {
      sum = (sum + m.n + 1) >>> 0;
      weight += m.w;
      from.add(m.from);
    }
    if (sum === 0) return;
    q.forEach((c, e) => {
      c.heard = (c.heard + sum + (from.has(e) ? 1 : 0)) >>> 0;
      c.weight = weight;
    });
  },
});
const kin = defineSystem({
  id: "churn.kin",
  on: Update,
  after: [hear],
  params: {
    q: parallelQuery([write(Drift)], { with: [Cell] }),
    cells: query([read(Cell)]),
    hot: query([], { changed: [Cell] }),
    h: hierarchy(),
  },
  run({ q, cells, hot, h }) {
    const any = Number(hot.any());
    q.forEach((d, e) => {
      let n = any;
      h.forEachChild(e, (c) => {
        n = (n * 31 + (cells.get(c)?.[0].id ?? 1)) >>> 0;
      });
      d.hot = n;
      d.v = [(d.v[1] ?? 0) * 0.5, (d.v[2] ?? 0) + 0.125, n % 3];
    });
  },
});
const changed = defineSystem({
  id: "churn.changed",
  on: Update,
  after: [kin],
  params: { q: parallelQuery([write(Cell), read(Drift)], { changed: [Drift] }) },
  run: ({ q }) =>
    q.forEach((c, d) => {
      c.kin = (c.kin * 17 + d.hot) >>> 0;
    }),
});
/** Changes the World itself, between sliced Systems. */
const exclusive = defineSystem({
  id: "churn.exclusive",
  on: Update,
  after: [changed],
  params: { w: world(), q: query([read(Cell)]), plan: res(Plan) },
  run({ w, q, plan }) {
    const doomed: Entity[] = [];
    q.forEach(({ id }, e) => {
      if (plan.limit > 0 && mix(plan.step, id, 9) % 211 === 0) doomed.push(e);
    });
    for (const e of doomed) if (w.alive(e)) w.despawn(e);
    if (plan.step % 3 === 0) {
      for (let i = 0; i < 20; i++) {
        const bits = mix(plan.step, i, 4);
        w.spawn([Cell, { id: bits }], ...tagsOf(bits));
      }
    }
    if (plan.trip === 3) throw new Error("tripped halfway");
  },
});
const late = defineSystem({
  id: "churn.late",
  on: Update,
  after: [exclusive],
  params: { q: parallelQuery([write(Cell)], { without: [tagAt(0)], slicePartitions: 3 }) },
  run: ({ q }) =>
    q.forEach((c, e) => {
      c.weight = c.weight * 0.5 + (e % 8);
    }),
});
const tally = defineSystem({
  id: "churn.tally",
  on: Update,
  after: [late],
  params: {
    q: query([read(Cell)]),
    moved: query([], { changed: [Drift] }),
    sum: resMut(Tally),
    said: readMessages(Said),
  },
  run({ q, moved, sum, said }) {
    for (const _ of q.chunks()) sum.chunks++;
    for (const _ of moved.chunks()) sum.changed++;
    q.forEach((c) => {
      sum.sum = mix(sum.sum, c.id, c.heard);
    });
    for (const m of said) sum.sum = (sum.sum + m.n) >>> 0;
  },
});
// These two conflict with every other System, so no other runs as they throw.
const writesAll = [write(Cell), write(Drift)] as const;
const trip = defineSystem({
  id: "churn.trip",
  on: Update,
  after: [tally],
  params: {
    q: parallelQuery(writesAll),
    said: writeMessages(Said),
    plan: res(Plan),
  },
  run({ plan }) {
    if (plan.trip === 1) throw new Error("tripped on a Slice");
  },
});
const tripHere = defineSystem({
  id: "churn.tripHere",
  on: Update,
  after: [trip],
  pinned: true,
  params: {
    q: query(writesAll),
    said: writeMessages(Said),
    plan: res(Plan),
  },
  run({ plan }) {
    if (plan.trip === 2) throw new Error("tripped on the App Thread");
  },
});
const fixed = defineSystem({
  id: "churn.fixed",
  on: FixedUpdate,
  params: { q: parallelQuery([write(Drift)]), plan: res(Plan), cmd: commands() },
  run({ q, plan, cmd }) {
    q.forEach((d, e) => {
      d.v = [d.v[0] + 0.5, d.v[1], d.v[2]];
      if (plan.limit > 0 && (plan.step + e) % 97 === 0) {
        cmd.spawn([Cell, { id: mix(plan.step, d.hot) }]);
      }
    });
  },
});
/** Runs in a Redraw too, and changes the structure there. */
const lives = defineSystem({
  id: "churn.lives",
  on: PostUpdate,
  params: {
    born: readMessages(added(Cell)),
    died: readMessages(removed(Cell)),
    sum: resMut(Tally),
    q: query([read(Cell)]),
    plan: res(Plan),
    cmd: commands(),
  },
  run({ born, died, sum, q, plan, cmd }) {
    for (const { entity } of born) sum.sum = mix(sum.sum, entity % 2 ** 32);
    for (const { entity } of died) sum.sum = mix(sum.sum, entity % 2 ** 32, 1);
    let first = plan.limit > 0;
    q.forEach(({ id }, e) => {
      if (first) cmd.insert(e, tagAt(mix(plan.step, id)));
      first = false;
    });
  },
});
const settled = defineSystem({
  id: "churn.settled",
  on: PostUpdate,
  after: [lives],
  params: { q: parallelQuery([write(Cell)]), sum: res(Tally) },
  run: ({ q, sum }) =>
    q.forEach((c) => {
      c.heard = (c.heard ^ sum.chunks) >>> 0;
    }),
});

/** Changes the World's structure in every way there is, with sliced Systems before and after each. */
export const ChurnPlugin: Plugin = definePlugin({
  name: "churn",
  register: [
    ...[Cell, Drift, ...tags, Said, Plan, Tally],
    ...[grow, say, sayHere, hear, kin, changed, exclusive, late, tally, trip, tripHere],
    ...[fixed, lives, settled],
  ],
});

/** The bits of every column, Entity and change tick of the World, and its tick. */
function bitsOf(app: App): string {
  const sha = createHash("sha256");
  for (const a of app.world.archetypes) {
    sha.update(a.components.map((c) => c.id).join());
    for (const chunk of a.chunks) {
      sha.update(new Uint8Array(chunk.entities.slice(0, chunk.length).buffer));
      sha.update((chunk as unknown as { ticks: Uint32Array }).ticks.join());
      for (const c of a.components) {
        const column = c.object ? undefined : chunk.column(c);
        if (column) sha.update(column.u32.slice(0, chunk.length * column.stride).join());
      }
    }
  }
  return `${sha.digest("hex").slice(0, 16)}@${app.world.tick}`;
}

/** Drives an App of the churn, changing its World between Steps too; gives each Step's bits and error, and every fourth's World Hash. */
export function driveChurn(app: App, seed: number, steps: number): string[] {
  const w = app.world;
  const cells = () => {
    const found: Entity[] = [];
    w.query(query([read(Cell)])).forEach((_, e) => void found.push(e));
    return found;
  };
  return Array.from({ length: steps }, (_, i) => {
    const r = mix(seed, i, 77);
    const count = cells().length;
    for (let k = 0; count < 400 && k < 600; k++) {
      const bits = mix(seed, i, k);
      w.spawn([Cell, { id: bits }], [Drift], ...tagsOf(bits % 5 === 0 ? bits >>> 3 : 1));
    }
    if (r % 6 === 0) for (const e of cells().slice(0, r % 50)) if (w.alive(e)) w.despawn(e);
    if (r % 7 === 0) w.insert(cells()[0] as Entity, Drift, { v: [1, 2, 3] });
    if (i % 17 === 9) loadScene(w, saveScene(w).scene, "replace");
    if (i % 29 === 20) for (const e of w.roots()) w.despawn(e);
    const limit = count > 2500 ? 70 : r % 3 === 0 ? 0 : 97;
    w.insertResource(Plan, {
      step: r,
      limit,
      trip: i > 3 && r % 8 === 1 ? 1 + ((r >>> 4) % 3) : 0,
    });
    let error = "";
    try {
      app.step([0, 1 / 60, 1 / 60, 0.05][r % 4] as number);
    } catch (e) {
      // Without the Worker that it was on.
      error = (e as Error).message.replace(/^.*: /, "");
    }
    if (r % 5 === 2) app.redraw();
    // The World Hash takes as long as the Step, and bits that are the same give the same one.
    return `${i % 4 === 3 ? worldHash(w).hash : ""} ${bitsOf(app)} ${error}`;
  });
}
