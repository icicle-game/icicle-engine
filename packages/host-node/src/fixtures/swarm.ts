import {
  ChildOf,
  type Component,
  ComponentKind,
  commands,
  component,
  definePlugin,
  type Entity,
  entity,
  type Field,
  FixedUpdate,
  f32,
  MessageKind,
  message,
  type Plugin,
  query,
  Rng,
  random,
  read,
  readMessages,
  res,
  resMut,
  Startup,
  system,
  Time,
  Transform,
  TransformPlugin,
  Update,
  write,
  writeMessages,
} from "@icicle-engine/core";

/** A swarm of Transforms, many Chunks of them, moved and grown by sliced Systems. */
const Velocity = component("swarm.Velocity", 1, { x: f32, y: f32 });
const Crossed = message("swarm.Crossed", { entity, at: f32 });
/** How many times the Entity crossed x = 10. */
export const Crossings: Component<{ readonly count: Field<number> }> = component(
  "swarm.Crossings",
  1,
  { count: f32 },
);

const seed = system("swarm.seed", { rng: resMut(Rng), cmd: commands() }, ({ rng, cmd }) => {
  for (let i = 0; i < 1500; i++) {
    const parent = cmd.spawn(
      [Transform, { translation: [random(rng) * 10, random(rng) * 10, 0] }],
      [Velocity, { x: random(rng) - 0.5, y: random(rng) - 0.5 }],
      [Crossings],
    );
    if (i % 3 === 0) cmd.spawn([Transform, { translation: [0, 1, 0] }], [ChildOf, { parent }]);
  }
});

// Sliced: every Chunk runs on its own, possibly on another thread.
const move = system(
  "swarm.move",
  {
    q: query([write(Transform), read(Velocity)], { changed: [Velocity] }),
    time: res(Time),
    crossed: writeMessages(Crossed),
  },
  ({ q, time, crossed }) => {
    q.forEach((t, v, e) => {
      const x = (t.translation[0] as number) + v.x * time.dt * 60;
      if (x > 10 !== (t.translation[0] as number) > 10) crossed.write({ entity: e, at: x });
      t.translation = [x, (t.translation[1] as number) + v.y * time.dt * 60, 0];
    });
  },
  { parallel: "q" },
);

const steer = system(
  "swarm.steer",
  { q: query([write(Velocity), read(Transform)]), cmd: commands() },
  ({ q, cmd }) => {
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
  { parallel: "q" },
);

// Sliced: every Chunk reads all the Messages, counting those of its own Entities.
const count = system(
  "swarm.count",
  { crossed: readMessages(Crossed), q: query([write(Crossings)]) },
  ({ crossed, q }) => {
    const by = new Map<Entity, number>();
    for (const { entity: e } of crossed) by.set(e, (by.get(e) ?? 0) + 1);
    q.forEach((c, e) => {
      c.count += by.get(e) ?? 0;
    });
  },
  { parallel: "q" },
);

export const SwarmPlugin: Plugin = definePlugin({
  name: "swarm",
  requires: [TransformPlugin],
  build(app) {
    app
      .add(ComponentKind, Velocity)
      .add(ComponentKind, Crossings)
      .add(MessageKind, Crossed)
      .addSystems(Startup, [seed])
      .addSystems(FixedUpdate, [move, steer])
      .addSystems(Update, [count]);
  },
});
