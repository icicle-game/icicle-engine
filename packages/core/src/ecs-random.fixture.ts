import type { App } from "./app.ts";
import type { Commands } from "./commands.ts";
import {
  type AnyComponent,
  ComponentKind,
  defineComponent,
  defineObjectComponent,
  defineTag,
  type Entity,
  entity,
  f32,
  mat3x4f,
  u32,
  vec3f,
} from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { added, removed } from "./message.ts";
import { query, write } from "./query.ts";
import { createRegistryBuilder } from "./registry.ts";
import { SceneId } from "./scene-id.ts";
import { GlobalTransform, Transform } from "./transform.ts";
import type { ArchetypeData, ChunkData, WorldData } from "./world.ts";

/** Two FNV-1a hashes of the same words, as text. */
function digest() {
  let a = 0x811c9dc5;
  let b = 0x1000193;
  const add = (n: number) => {
    a = Math.imul(a ^ n, 0x1000193);
    b = Math.imul(b ^ (n + 1), 0x5bd1e995);
  };
  return {
    words(words: ArrayLike<number>) {
      for (let i = 0; i < words.length; i++) add(words[i] as number);
    },
    text(text: string) {
      for (let i = 0; i < text.length; i++) add(text.charCodeAt(i));
    },
    end: () => [a, b].map((n) => (n >>> 0).toString(16).padStart(8, "0")).join(""),
  };
}
function random(seed: number) {
  let s = (seed * 2654435761) % 4294967296;
  return (n: number) => {
    s = (s * 1664525 + 1013904223) % 4294967296;
    return Math.floor((s / 4294967296) * n);
  };
}

type Recorder = Pick<Commands, "spawn" | "insert" | "remove" | "despawn">;
/** What makes a World and Commands for it. */
export interface Makers {
  world(
    registry: ReturnType<ReturnType<typeof createRegistryBuilder>["build"]>,
    chunkRows: number,
  ): WorldData;
  commands(world: WorldData): Recorder & { replay(world: WorldData): void };
}

/** Changes a World at random, directly and by Commands, and digests all of it after every step. */
export function digestStructure(seed: number, track: boolean, make: Makers): string {
  const rnd = random(seed);
  const A = defineComponent(
    "f.A",
    { x: f32.default(3), e: entity, v: vec3f.default([1, 2, 3]) },
    { track },
  );
  const B = defineComponent("f.B", { n: u32 }, { requires: [A] });
  const D = defineComponent("f.D", { m: mat3x4f }, { requires: [B], track });
  const tags = [0, 1, 2].map((i) => defineTag(`f.Tag${i}`));
  const O = defineObjectComponent("f.O", { track });
  const all: AnyComponent[] = [A, B, D, ...tags, O, ChildOf, SceneId];
  const builder = createRegistryBuilder();
  for (const c of all) builder.add(c.id.split(".")[0] as string, ComponentKind, c);
  const world = make.world(builder.build(), 2 ** rnd(5));
  const h = digest();
  let log: unknown[] = [];
  if (track || seed % 3 === 0)
    world.observe = (kind, e, cs) => log.push([kind, e, cs.map((c) => c.id)]);
  let live: Entity[] = [];
  const pick = () => (live.length ? live[rnd(live.length)] : 0) as Entity;
  const value = (c: AnyComponent): unknown => {
    if (c === A)
      return rnd(4)
        ? { x: rnd(9), ...(rnd(2) && { e: pick() }), ...(rnd(2) && { v: [rnd(5), NaN, -0] }) }
        : undefined;
    if (c === B) return { n: rnd(100) };
    if (c === D) return { m: Array.from({ length: 12 }, () => rnd(3)) };
    if (c === O) return { o: rnd(9) };
    return c === SceneId ? `s${rnd(6)}` : undefined;
  };
  for (let step = 0; step < 400; step++) {
    world.tick = step + 1;
    const cmd = rnd(4) ? make.commands(world) : undefined;
    const to = (cmd ?? world) as unknown as {
      spawn(...inits: unknown[]): Entity;
      insert(e: Entity, c: unknown, value: unknown): void;
      remove(e: Entity, c: unknown): void;
      despawn(e: Entity): void;
    };
    const temporary: Entity[] = [];
    const attempt = (fn: () => void) => {
      try {
        fn();
      } catch (error) {
        log.push(String((error as Error).message));
      }
    };
    for (let k = rnd(12); k >= 0; k--) {
      attempt(() => {
        const e =
          cmd && temporary.length && rnd(4) === 0
            ? (temporary[rnd(temporary.length)] as Entity)
            : pick();
        const op = rnd(8);
        if (op < 3) {
          const inits = Array.from({ length: rnd(5) }, () => {
            const c = all[rnd(all.length - 2)] as AnyComponent;
            return [c, value(c)];
          });
          const made = to.spawn(...inits);
          if (cmd) temporary.push(made);
        } else if (op === 3) to.despawn(e);
        else if (op === 4) to.remove(e, all[rnd(all.length)]);
        else if (op === 5) {
          const parent = pick();
          if (parent !== e) to.insert(e, ChildOf, { parent });
        } else {
          const c = all.filter((x) => x !== ChildOf)[rnd(all.length - 1)] as AnyComponent;
          to.insert(e, c, value(c));
        }
        if (rnd(30) === 0 && !cmd) for (const x of live) if (world.alive(x)) world.despawn(x);
        if (rnd(9) === 0 && !cmd) world.reorder(pick());
      });
    }
    if (cmd) attempt(() => cmd.replay(world));
    live = world.archetypes.flatMap((a) =>
      a.chunks.flatMap((c) => [...c.entities.subarray(0, c.length)] as Entity[]),
    );
    const chunk = (c: ChunkData) => {
      const slots = [...c.slots.values()];
      return [
        c.length,
        [...c.ticks],
        slots.map((s) => {
          const column = c.columnAt(s);
          return column ? [...column.u32.subarray(0, column.stride * c.length)] : 0;
        }),
        slots.map((s) => c.held[s]?.slice(0, c.length) ?? 0),
      ];
    };
    h.text(
      JSON.stringify([
        log,
        live,
        world.roots(),
        live.map((e) => world.children(e)),
        world.archetypes.map((a: ArchetypeData) => [
          a.components.map((c) => c.id),
          a.chunks.map(chunk),
        ]),
        [...world.sceneIds.keys()].map((id) => [id, world.sceneIds.get(id)]),
        (track ? [A, D, O] : [])
          .flatMap((c) => [added(c as never), removed(c as never)])
          .map((m) => [...world.messages.read(m, ...world.messages.live(m))]),
      ]),
    );
    log = [];
  }
  return h.end();
}

/** Moves, reparents, orphans and despawns Entities at random, and digests every GlobalTransform and change tick after each Step. */
export function digestTransforms(seed: number, app: App): string {
  const rnd = random(seed);
  const odd = [0, -0, 1, -1, 0.1, 1e-30, 1e30, Infinity, NaN, 3.3];
  const num = () => (rnd(12) === 0 ? (odd[rnd(odd.length)] as number) : (rnd(2001) - 1000) / 37);
  const value = () =>
    ({
      ...(rnd(3) && { translation: [num(), num(), num()] }),
      ...(rnd(2) && { rotation: [num(), num(), num(), num()] }),
      ...(rnd(2) && { scale: [num(), num(), num()] }),
    }) as Partial<Transform>;
  const { world: w } = app;
  const live: Entity[] = [];
  const pick = () => live[rnd(live.length)] as Entity;
  // A circle or an Entity that is gone is refused.
  const attempt = (fn: () => void) => {
    try {
      fn();
    } catch {}
  };
  for (let i = 0, n = 40 + rnd(700); i < n; i++) {
    live.push(rnd(12) ? w.spawn([Transform, value()]) : w.spawn());
    if (rnd(3) && live.length > 1) {
      const child = live.at(-1) as Entity;
      const before = live.at(-2) as Entity;
      attempt(() => w.insert(child, ChildOf, { parent: rnd(2) ? pick() : before }));
    }
  }
  const h = digest();
  for (let step = 0; step < 40; step++) {
    for (let k = rnd(6); k > 0; k--) {
      const e = pick();
      if (!w.alive(e)) continue;
      const op = rnd(9);
      attempt(() => {
        if (op < 4) w.insert(e, Transform, value());
        else if (op === 4) w.insert(e, ChildOf, { parent: pick() });
        else if (op === 5) w.remove(e, ChildOf);
        else if (op === 6) w.remove(e, Transform);
        else if (op === 7 && !rnd(4)) w.despawn(e);
        else
          w.query(query([write(Transform)])).forEach((t, x) => {
            if (x % 7 === step % 7) t.translation = [num(), num(), num()];
          });
      });
    }
    app.step(1 / 60);
    for (const a of w.archetypes) {
      for (const c of a.chunks as readonly ChunkData[]) {
        const column = c.column(GlobalTransform);
        if (column) {
          const words = column.u32.slice(0, c.length * column.stride);
          // A NaN's bits are the machine's choice.
          new Float32Array(words.buffer).forEach((f, i) => {
            if (Number.isNaN(f)) words[i] = 0x7fc00000;
          });
          h.words(words);
        }
        h.words(c.entities.subarray(0, c.length));
        h.words(c.ticks);
      }
    }
  }
  return h.end();
}
