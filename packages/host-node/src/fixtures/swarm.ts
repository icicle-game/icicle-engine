import {
  ChildOf,
  type ComponentOf,
  commands,
  defineComponent,
  defineMessage,
  definePlugin,
  defineSystem,
  type Entity,
  entity,
  FixedUpdate,
  f32,
  type Plugin,
  parallelQuery,
  Rng,
  random,
  read,
  readMessages,
  res,
  resMut,
  Startup,
  Time,
  Transform,
  TransformPlugin,
  Update,
  write,
  writeMessages,
} from "@icicle-engine/core";

/** A swarm of Transforms, many Chunks of them, moved and grown by sliced Systems. */
const Velocity = defineComponent("swarm.Velocity", { x: f32, y: f32 });
const Crossed = defineMessage("swarm.Crossed", { entity, at: f32 });
/** How many times the Entity crossed x = 10. */
export const Crossings: ComponentOf<{ count: number }> = defineComponent("swarm.Crossings", {
  count: f32,
});

const seed = defineSystem({
  id: "swarm.seed",
  on: Startup,
  params: { rng: resMut(Rng), cmd: commands() },
  run({ rng, cmd }) {
    for (let i = 0; i < 1500; i++) {
      const parent = cmd.spawn(
        [Transform, { translation: [random(rng) * 10, random(rng) * 10, 0] }],
        [Velocity, { x: random(rng) - 0.5, y: random(rng) - 0.5 }],
        [Crossings],
      );
      if (i % 3 === 0) cmd.spawn([Transform, { translation: [0, 1, 0] }], [ChildOf, { parent }]);
    }
  },
});

// Sliced: every Chunk runs on its own, possibly on another thread.
const move = defineSystem({
  id: "swarm.move",
  on: FixedUpdate,
  params: {
    q: parallelQuery([write(Transform), read(Velocity)], { changed: [Velocity] }),
    time: res(Time),
    crossed: writeMessages(Crossed),
  },
  run({ q, time, crossed }) {
    q.forEach((t, v, e) => {
      const x = (t.translation[0] as number) + v.x * time.dt * 60;
      if (x > 10 !== (t.translation[0] as number) > 10) crossed.write({ entity: e, at: x });
      t.translation = [x, (t.translation[1] as number) + v.y * time.dt * 60, 0];
    });
  },
});

const steer = defineSystem({
  id: "swarm.steer",
  on: FixedUpdate,
  params: { q: parallelQuery([write(Velocity), read(Transform)]), cmd: commands() },
  run({ q, cmd }) {
    q.forEach((v, t, e) => {
      if (Math.abs(t.translation[0] as number) > 12) {
        v.x = -v.x;
        // Leaves a marker where it turned, at -0 depth.
        const [x, y] = t.translation as unknown as [number, number];
        const marker = cmd.spawn([Transform, { translation: [x, y, -0] }]);
        cmd.insert(marker, ChildOf, { parent: e as Entity });
      }
    });
  },
});

// Sliced: every Chunk reads all the Messages, counting those of its own Entities.
const count = defineSystem({
  id: "swarm.count",
  on: Update,
  params: { crossed: readMessages(Crossed), q: parallelQuery([write(Crossings)]) },
  run({ crossed, q }) {
    const by = new Map<Entity, number>();
    for (const { entity: e } of crossed) by.set(e, (by.get(e) ?? 0) + 1);
    q.forEach((c, e) => {
      c.count += by.get(e) ?? 0;
    });
  },
});

export const SwarmPlugin: Plugin = definePlugin({
  name: "swarm",
  requires: [TransformPlugin],
  register: [Velocity, Crossings, Crossed, seed, move, steer, count],
});
