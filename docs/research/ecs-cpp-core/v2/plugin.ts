import {
  ChildOf,
  commands,
  defineComponent,
  definePlugin,
  defineSystem,
  defineTag,
  f32,
  Last,
  parallelQuery,
  query,
  read,
  Startup,
  Transform,
  TransformPlugin,
  Update,
  write,
} from "@icicle-engine/core";

// BENCH=kind:n:rows, e.g. arch:300:1, flat:100000, tree:100000, cmd:300:4
const tags = Array.from({ length: 12 }, (_, i) => defineTag(`bench.T${i}`));
const Heavy = defineComponent("bench.Heavy", { x: f32 });
const Vel = defineComponent("bench.Vel", { x: f32, y: f32, z: f32 });
// Read once: the environment is slow to read.
const EVERY = Number(process.env.BENCH?.split(":")[3]);
const bits = (n: number) => tags.filter((_, i) => n & (1 << i)).map((t) => [t]);

const make = (kind: string, n: number, rows: number) => {
  const spawnAll = (cmd: any) => {
    if (kind === "heavy" || kind === "heavymix") {
      for (let i = 0; i < 8; i++) cmd.spawn([Transform], [Vel, { x: 1, y: 1, z: 0 }], [Heavy, { x: 1 }]);
      for (let i = 0; i < n; i++)
        cmd.spawn([Transform, { translation: [i, 0, 0] }], [Vel, { x: 1, y: 1, z: 0 }], ...(kind === "heavymix" ? [[Heavy, { x: 0 }]] : []));
      return;
    }
    if (kind === "wide") {
      for (let i = 0; i < 20; i++) {
        const parent = cmd.spawn([Transform], [Vel, { x: i % 7, y: 1, z: 0 }]);
        for (let j = 1; j < n / 20; j++) cmd.insert(cmd.spawn([Transform, { translation: [j % 10, 1, 0] }]), ChildOf, { parent });
      }
      return;
    }
    if (kind.startsWith("tree")) {
      for (let i = 0; i < n / 10; i++) {
        let parent = cmd.spawn([Transform], [Vel, { x: i % 7, y: 1, z: 0 }]);
        for (let k = 1; k < 10; k++) {
          const e = cmd.spawn([Transform, { translation: [k, 1, 0] }]);
          cmd.insert(e, ChildOf, { parent });
          parent = e;
        }
      }
      return;
    }
    const [archetypes, per] = kind.startsWith("flat") ? [1, n] : [n, rows];
    for (let a = 0; a < archetypes; a++)
      for (let r = 0; r < per; r++)
        cmd.spawn([Transform, { translation: [r, a, 0] }], [Vel, { x: a % 7, y: 1, z: 0 }], ...bits(a));
  };
  const seed = defineSystem({ id: "bench.seed", on: Startup, pinned: true, params: { cmd: commands() }, run: ({ cmd }) => spawnAll(cmd) });
  const move = defineSystem({
    id: "bench.move",
    on: Update,
    params: { q: parallelQuery([write(Transform), read(Vel)]) },
    run: ({ q }) =>
      q.forEachChunk((chunk: any, from: number, to: number) => {
        const t = chunk.column(Transform);
        const v = chunk.column(Vel);
        for (let i = from; i < to; i++) {
          const a = i * t.stride;
          const b = i * v.stride;
          t.f32[a] += v.f32[b] * 0.016;
          t.f32[a + 1] += v.f32[b + 1] * 0.016;
        }
      }),
  });
  const churn = defineSystem({
    id: "bench.churn",
    on: Update,
    params: { q: query([read(Vel)]), cmd: commands() },
    run({ q, cmd }) {
      q.forEach((_: unknown, e: any) => cmd.despawn(e));
      spawnAll(cmd);
    },
  });
  // The same from Slices, half of the rows replacing themselves.
  const churnSliced = defineSystem({
    id: "bench.churnSliced",
    on: Last,
    params: { q: parallelQuery([read(Vel)]), cmd: commands() },
    run: ({ q, cmd }) =>
      q.forEach(({ x }: any, e: any) => {
        cmd.despawn(e);
        cmd.spawn([Transform], [Vel, { x, y: 1, z: 0 }], ...(bits(e % 300) as any));
      }),
  });
  // Every row gains or loses a Tag.
  const toggle = defineSystem({
    id: "bench.toggle",
    on: Last,
    params: { q: parallelQuery([read(Vel)]), on: query([], { with: [tags[11] as any] }), cmd: commands() },
    run: ({ q, on, cmd }) =>
      q.forEach((_: unknown, e: any) => {
        if (on.has(e)) cmd.remove(e, tags[11] as any);
        else cmd.insert(e, tags[11] as any);
      }),
  });
  // A tenth of the rows is replaced.
  const some = defineSystem({
    id: "bench.some",
    on: Last,
    params: { q: parallelQuery([read(Vel)]), cmd: commands() },
    run: ({ q, cmd }) =>
      q.forEach(({ x }: any, e: any) => {
        if ((e % 4294967296) % EVERY > 0) return;
        cmd.despawn(e);
        cmd.spawn([Transform], [Vel, { x, y: 1, z: 0 }], ...(bits(x * 40) as any));
      }),
  });
  const heavy = defineSystem({
    id: "bench.heavy",
    on: Update,
    params: { q: parallelQuery([write(Heavy)], { slicePartitions: 256 }) },
    run: ({ q }) =>
      q.forEachChunk((chunk: any, from: number, to: number) => {
        const h = chunk.column(Heavy);
        for (let i = from; i < to; i++) {
          let x = h.f32[i * h.stride];
          if (x === 0) continue;
          for (let k = 0; k < 600000; k++) x = x * 0.999999 + 0.0000011;
          h.f32[i * h.stride] = x;
        }
      }),
  });
  return [Vel, Heavy, ...tags, seed, ...(kind.endsWith("still") ? [] : [move]), ...(kind.startsWith("heavy") ? [heavy] : []), ...(kind === "cmd" ? [churn] : kind === "cmds" ? [churnSliced] : kind === "tog" ? [toggle] : kind === "some" ? [some] : [])];
};
const [kind, n, rows] = (process.env.BENCH as string).split(":");
export const BenchPlugin = definePlugin({
  name: "bench",
  requires: [TransformPlugin],
  register: make(kind as string, Number(n), Number(rows ?? 1)),
});
