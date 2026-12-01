import {
  array,
  asset,
  type ComponentOf,
  commands,
  defineComponent,
  defineObjectResource,
  definePlugin,
  defineResource,
  defineSystem,
  enumOf,
  First,
  f32,
  type HostInput,
  type ObjectResource,
  type Optional,
  type Plugin,
  PostUpdate,
  parallelQuery,
  type Query,
  query,
  type ResourceOf,
  read,
  res,
  resMut,
  screen,
  Time,
  Transform,
  type Tuple,
  Update,
  u32,
  vec2f,
  write,
} from "@icicle-engine/core";
import { ImportersPlugin } from "@icicle-engine/importers";
import { RenderPlugins, RenderViews, Sprite } from "@icicle-engine/render";

/** How many creatures there are, what they look like and the waters they keep to. */
export interface School {
  count: number;
  texture: number;
  /** Half the width and height they keep to, in meters. */
  reach: Tuple<number, 2>;
}
export const School: ComponentOf<School> = defineComponent("swarm.School", {
  count: u32.default(10_000).bounds({ min: 0, max: 50_000 }),
  texture: asset("icicle.texture"),
  reach: vec2f.default([17, 9.2]),
});

export interface Creature {
  velocity: Tuple<number, 2>;
  /** 0 is far and small, 1 near and large. */
  depth: number;
  /** Frames of its swimming stroke so far. */
  stroke: number;
  /** 1 as it takes fright, fading to 0. */
  fright: number;
  species: number;
  index: number;
}
export const Creature: ComponentOf<Creature> = defineComponent("swarm.Creature", {
  velocity: vec2f,
  depth: f32,
  stroke: f32,
  fright: f32,
  species: u32,
  index: u32,
});

/** Marks the Entity that shows where the school gathers. */
export const Lure: ComponentOf<Record<never, never>> = defineComponent("swarm.Lure", {});

/** What the player wants, in world meters; `none` lets the lure wander by itself. */
export interface Pointer {
  state: "none" | "gather" | "scatter";
  at: Tuple<number, 2>;
}
export const Pointer: ResourceOf<Pointer> = defineResource("swarm.Pointer", {
  state: enumOf("none", "gather", "scatter"),
  at: vec2f,
});

/** Where the school goes to, or flees from, this Step. */
export interface Call {
  state: "gather" | "scatter";
  at: Tuple<number, 2>;
}
export const Call: ResourceOf<Call> = defineResource("swarm.Call", {
  state: enumOf("gather", "scatter"),
  at: vec2f,
});

const CELL = 0.8;
const COLUMNS = 48;
const ROWS = 28;
/** Of each grid cell: how many creatures, and the sum of their velocities. */
const CELL_WORDS = 3;

/**
 * A row of the grid around the origin on which creatures sense one another. The rows are Entities
 * spawned in order, so the cells of all of them follow one another in the column of their Chunk.
 */
export interface Currents {
  cells: number[];
}
export const Currents: ComponentOf<Currents> = defineComponent("swarm.Currents", {
  cells: array(f32, (COLUMNS * CELL_WORDS) as number),
});

/** The words of every cell, row by row; none before the rows are there. */
function cellsOf(rows: Query): Optional<Float32Array> {
  let cells: Optional<Float32Array>;
  rows.forEachChunk((chunk) => {
    cells ??= chunk.column(Currents)?.f32;
  });
  return cells;
}

/** The App Thread's side of the game: the Host Input, the Views it points into, and how long Steps take. */
interface Console {
  readonly input: Optional<HostInput>;
  views(): Optional<RenderViews>;
  now(): Optional<number>;
  /** When the Step running began; undefined between Steps. */
  began: Optional<number>;
  last: Optional<number>;
  frameMs: number;
  stepMs: number;
}
const Console: ObjectResource<Console> = defineObjectResource<Console>("swarm.Console", {
  state: false,
});

const COUNTS = [1_000, 2_500, 5_000, 10_000, 20_000, 30_000, 50_000];
/** Follows a measured time without jumping about. */
const smooth = (shown: number, ms: number) => (shown === 0 ? ms : shown + (ms - shown) * 0.05);

const input = defineSystem({
  id: "swarm.input",
  on: First,
  edit: "skip",
  params: { console: res(Console), pointer: resMut(Pointer), schools: query([write(School)]) },
  run({ console, pointer, schools }) {
    const now = console.now();
    if (now !== undefined) {
      if (console.last !== undefined) {
        console.frameMs = smooth(console.frameMs, now - console.last);
      }
      console.last = console.began = now;
    }
    for (const event of console.input?.drain() ?? []) {
      if (event.kind === "key" && event.phase === "down") {
        const way = { ArrowUp: 1, ArrowDown: -1 }[event.code];
        if (way === undefined) continue;
        schools.forEach((school) => {
          const next =
            way > 0
              ? COUNTS.find((n) => n > school.count)
              : COUNTS.findLast((n) => n < school.count);
          school.count = next ?? school.count;
        });
      } else if (event.kind === "focus" && !event.focused) {
        pointer.state = "none";
      } else if (event.kind === "pointer") {
        const view = console.views()?.views.find((v) => v.window === event.window);
        if (!view) continue;
        const [x, y, width, height] = view.viewport;
        const { projection: p, transform: t } = view;
        pointer.state = event.buttons ? "scatter" : "gather";
        pointer.at = [
          (((event.x - x) / width) * 2 - 1) / (p[0] as number) + (t[3] as number),
          (1 - ((event.y - y) / height) * 2) / (p[5] as number) + (t[7] as number),
        ];
      }
    }
  },
});

/** The `salt`th of any number of random numbers in [0, 1) that creature `index` always has. */
function trait(index: number, salt: number): number {
  let t = Math.imul(index + 1, 0x9e3779b1) ^ Math.imul(salt + 1, 0x85ebca6b);
  t = Math.imul(t ^ (t >>> 15), 0x2c1b3c6d);
  t = Math.imul(t ^ (t >>> 12), 0x297a2d39);
  return ((t ^ (t >>> 15)) >>> 0) / 2 ** 32;
}

const populate = defineSystem({
  id: "swarm.populate",
  on: Update,
  // It may spawn more than a Task Pool Worker can hand back.
  pinned: true,
  params: {
    schools: query([read(School)]),
    creatures: query([read(Creature)]),
    rows: query([read(Currents)]),
    cmd: commands(),
  },
  run({ schools, creatures, rows, cmd }) {
    if (!rows.any()) for (let i = 0; i < ROWS; i++) cmd.spawn([Currents]);
    schools.forEach(({ count, texture, reach }) => {
      let alive = 0;
      creatures.forEachChunk((_, from, to) => {
        alive += to - from;
      });
      if (alive > count) {
        creatures.forEach(({ index }, e) => {
          if (index >= count) cmd.despawn(e);
        });
      }
      for (let i = alive; i < count; i++) {
        const depth = trait(i, 2);
        const pick = trait(i, 3);
        const angle = trait(i, 4) * Math.PI * 2;
        const around = trait(i, 0) * Math.PI * 2;
        const out = 0.9 * Math.sqrt(trait(i, 1));
        const size = 0.24 + 0.2 * depth + 0.75 * depth ** 8;
        cmd.spawn(
          [
            Transform,
            {
              translation: [
                Math.cos(around) * out * reach[0],
                Math.sin(around) * out * reach[1],
                depth,
              ],
            },
          ],
          [Sprite, { texture, size: [size, size] }],
          [
            Creature,
            {
              velocity: [Math.cos(angle), Math.sin(angle)],
              depth,
              stroke: trait(i, 5) * 4,
              species: pick < 0.5 ? 0 : pick < 0.72 ? 3 : pick < 0.88 ? 1 : 2,
              index: i,
            },
          ],
        );
      }
    });
  },
});

const call = defineSystem({
  id: "swarm.call",
  on: Update,
  params: {
    pointer: res(Pointer),
    time: res(Time),
    call: resMut(Call),
    lures: query([read(Lure), write(Transform), write(Sprite)]),
  },
  run({ pointer, time, call, lures }) {
    const t = time.elapsed;
    if (pointer.state === "none") {
      // Wanders, and startles the school now and then.
      call.state = t % 9 > 8.5 ? "scatter" : "gather";
      call.at = [9 * Math.sin(t * 0.21), 3.4 * Math.sin(t * 0.34 + 1)];
    } else {
      call.state = pointer.state;
      call.at = pointer.at;
    }
    const scatters = call.state === "scatter";
    const [x, y] = call.at;
    lures.forEach((_, transform, sprite) => {
      const size = (scatters ? 4.6 : 2.6) * (1 + 0.06 * Math.sin(t * 5));
      transform.translation = [x, y, 0.8];
      sprite.size = [size, size];
      sprite.color = scatters ? [1, 0.3, 0.16, 0.95] : [1, 0.86, 0.55, 0.9];
    });
  },
});

const sense = defineSystem({
  id: "swarm.sense",
  on: Update,
  after: [populate],
  params: {
    creatures: query([read(Creature), read(Transform)]),
    rows: query([write(Currents)]),
  },
  run({ creatures, rows }) {
    const cells = cellsOf(rows);
    if (!cells) return;
    cells.fill(0);
    const c = creatures.row(Creature);
    const t = creatures.row(Transform);
    creatures.forEachChunk((chunk, from, to) => {
      for (let i = from; i < to; i++) {
        c.load(chunk, i);
        t.load(chunk, i);
        const vx = c.f32[c.at.velocity] as number;
        const vy = c.f32[c.at.velocity + 1] as number;
        // Shared among the four cells around it, so that the grid itself does not show.
        const x = column(t.f32[t.at.translation] as number);
        const y = row(t.f32[t.at.translation + 1] as number);
        const [cx, cy] = [Math.floor(x), Math.floor(y)];
        for (let k = 0; k < 4; k++) {
          const [kx, ky] = [k & 1, k >> 1];
          const share = (kx ? x - cx : 1 - x + cx) * (ky ? y - cy : 1 - y + cy);
          const at = ((cy + ky) * COLUMNS + cx + kx) * CELL_WORDS;
          (cells[at] as number) += share;
          (cells[at + 1] as number) += share * vx;
          (cells[at + 2] as number) += share * vy;
        }
      }
    });
  },
});

const column = (x: number): number =>
  Math.min(COLUMNS - 1.001, Math.max(0, x / CELL + COLUMNS / 2 - 0.5));
const row = (y: number): number => Math.min(ROWS - 1.001, Math.max(0, y / CELL + ROWS / 2 - 0.5));

/** Each species' color in full light. */
const TINTS: readonly (readonly [number, number, number])[] = [
  [0.22, 0.95, 0.86],
  [0.62, 0.5, 1],
  [1, 0.72, 0.3],
  [1, 0.4, 0.46],
];
const FRIGHTENED = [1, 0.86, 0.62] as const;
const DEEP = [0.03, 0.17, 0.3] as const;

const swim = defineSystem({
  id: "swarm.swim",
  on: Update,
  after: [sense, call],
  params: {
    creatures: parallelQuery([write(Creature), write(Transform), write(Sprite)], {
      slicePartitions: 4,
    }),
    schools: query([read(School)]),
    rows: query([read(Currents)]),
    call: res(Call),
    time: res(Time),
  },
  run({ creatures, schools, rows, call, time }) {
    const cells = cellsOf(rows);
    if (!cells) return;
    const dt = Math.min(time.dt, 1 / 30);
    const now = time.elapsed;
    const [lureX, lureY] = call.at;
    const scatters = call.state === "scatter";
    let [reachX, reachY, count] = [17, 9.2, 1];
    schools.forEach((school) => {
      [reachX, reachY] = school.reach;
      count = Math.max(school.count, 1);
    });
    /** Creatures a cell holds where the school is as dense as it likes to be. */
    const crowd = (count / ((4 * reachX * reachY) / CELL ** 2)) * 3.4;
    const c = creatures.row(Creature);
    const t = creatures.row(Transform);
    const s = creatures.row(Sprite);
    creatures.forEachChunk((chunk, from, to) => {
      for (let i = from; i < to; i++) {
        c.load(chunk, i);
        t.load(chunk, i);
        s.load(chunk, i);
        let vx = c.f32[c.at.velocity] as number;
        let vy = c.f32[c.at.velocity + 1] as number;
        let px = t.f32[t.at.translation] as number;
        let py = t.f32[t.at.translation + 1] as number;
        const depth = c.f32[c.at.depth] as number;
        const species = c.u32[c.at.species] as number;
        const index = c.u32[c.at.index] as number;
        /** How far it goes before others turn back, and how easily it takes fright. */
        const nerve = (index * 0.618034) % 1;

        // The others around it, between the four cells nearest to it.
        const x = column(px);
        const y = row(py);
        const cx = Math.floor(x);
        const cy = Math.floor(y);
        const fx = x - cx;
        const fy = y - cy;
        const a = (cy * COLUMNS + cx) * CELL_WORDS;
        const b = a + COLUMNS * CELL_WORDS;
        const [n00, n10] = [cells[a] as number, cells[a + CELL_WORDS] as number];
        const [n01, n11] = [cells[b] as number, cells[b + CELL_WORDS] as number];
        const w00 = (1 - fx) * (1 - fy);
        const w10 = fx * (1 - fy);
        const w01 = (1 - fx) * fy;
        const w11 = fx * fy;
        const near = n00 * w00 + n10 * w10 + n01 * w01 + n11 * w11;
        const slopeX = ((n10 - n00) * (1 - fy) + (n11 - n01) * fy) / crowd;
        const slopeY = ((n01 - n00) * (1 - fx) + (n11 - n10) * fx) / crowd;
        let ax = 0;
        let ay = 0;
        // Leaves where it is crowded, joins the others where it is not.
        const press = near > crowd ? -9 : 2.2;
        ax += press * slopeX;
        ay += press * slopeY;
        if (near > 0.5) {
          let [flowX, flowY] = [0, 0];
          for (let k = 0; k < 4; k++) {
            const at = (k < 2 ? a : b) + (k & 1) * CELL_WORDS;
            const w = k === 0 ? w00 : k === 1 ? w10 : k === 2 ? w01 : w11;
            flowX += w * (cells[at + 1] as number);
            flowY += w * (cells[at + 2] as number);
          }
          const calm = 2.4 * (1 - 0.8 * (c.f32[c.at.fright] as number));
          ax += (flowX / near - vx) * calm;
          ay += (flowY / near - vy) * calm;
        }

        // Circles the lure, or flees it.
        const dx = lureX - px;
        const dy = lureY - py;
        const distance = Math.hypot(dx, dy) + 1e-3;
        const [ux, uy] = [dx / distance, dy / distance];
        let fright = (c.f32[c.at.fright] as number) * (1 - 1.1 * dt);
        if (scatters) {
          const force = Math.exp(-((distance / 6.5) ** 2)) * (0.35 + nerve);
          ax -= ux * force * 60;
          ay -= uy * force * 60;
          fright = Math.max(fright, Math.min(1, force * 1.6));
        } else {
          const pull = 8 * Math.min(1, distance / 2.5) * (1 - 0.7 * fright);
          const turn = 5 * Math.exp(-((distance / 5) ** 2));
          ax += ux * pull - uy * turn;
          ay += uy * pull + ux * turn;
        }

        // Never quite straight, each in its own way.
        const way = index * 2.399963 + now * (0.5 + 1.1 * depth);
        ax += 2 * Math.cos(way + Math.sin(now * 1.7 + index));
        ay += 2 * Math.sin(way);
        // Turns back where its waters end, each at a distance of its own.
        const out = Math.hypot(px / reachX, py / reachY) - 1.02 + 0.3 * nerve;
        if (out > 0) {
          ax -= (px / reachX) * out * 60;
          ay -= (py / reachY) * out * 60;
        }

        vx += ax * dt;
        vy += ay * dt;
        const speed = Math.hypot(vx, vy) + 1e-6;
        // The near ones swim faster, so depth shows as they move.
        const fastest = (2.6 + 2.8 * depth) * (1 + 1.5 * fright);
        const kept = Math.min(Math.max(speed, 0.6), fastest);
        vx *= kept / speed;
        vy *= kept / speed;
        px += vx * dt;
        py += vy * dt;

        const stroke = ((c.f32[c.at.stroke] as number) + (3 + 2.6 * kept) * dt) % 4;
        c.f32[c.at.velocity] = vx;
        c.f32[c.at.velocity + 1] = vy;
        c.f32[c.at.fright] = fright;
        c.f32[c.at.stroke] = stroke;
        c.store(chunk, i);

        // Half the angle of its heading, without the angle.
        const cos = vx / kept;
        t.f32[t.at.translation] = px;
        t.f32[t.at.translation + 1] = py;
        t.f32[t.at.rotation + 2] = Math.sqrt(Math.max(0, (1 - cos) / 2)) * (vy < 0 ? -1 : 1);
        t.f32[t.at.rotation + 3] = Math.sqrt(Math.max(0, (1 + cos) / 2));
        t.store(chunk, i);

        const tint = TINTS[species] as readonly [number, number, number];
        const light = 0.22 + 0.78 * depth;
        // Lit by the lure and by the water above.
        const glow = 0.75 + 0.5 * Math.exp(-((distance / 4) ** 2)) + 0.025 * py;
        for (let k = 0; k < 3; k++) {
          const own = (tint[k] as number) * (1 - fright) + (FRIGHTENED[k] as number) * fright;
          const deep = DEEP[k] as number;
          s.f32[s.at.color + k] = Math.max(0, (deep + (own - deep) * light) * glow);
        }
        s.f32[s.at.color + 3] = 0.55 + 0.45 * depth;
        s.f32[s.at.rect] = Math.floor(stroke) / 4;
        s.f32[s.at.rect + 1] = species / 4;
        s.f32[s.at.rect + 2] = 1 / 4;
        s.f32[s.at.rect + 3] = 1 / 4;
        s.store(chunk, i);
      }
    });
  },
});

const hud = defineSystem({
  id: "swarm.hud",
  on: PostUpdate,
  edit: "skip",
  params: { console: res(Console), schools: query([read(School)]), screen: screen() },
  run({ console, schools, screen }) {
    const { frameMs, stepMs } = console;
    schools.forEach(({ count }) => {
      const times =
        frameMs > 0 ? ` | frame ${frameMs.toFixed(1)} ms | step ${stepMs.toFixed(1)} ms` : "";
      screen.print(`${count} creatures${times}`, { key: "swarm.count", duration: 0 });
      screen.print("Move: gather | Press: scatter | Up/Down: how many", {
        key: "swarm.keys",
        duration: 0,
        color: [0.6, 0.8, 0.85],
      });
    });
  },
});

/**
 * The swarm: ten thousand Sprites that school like fish. They sense one another through a grid of
 * densities and velocities, gather around the pointer, and scatter from it while it is pressed.
 */
const game: Plugin = definePlugin({
  name: "swarm",
  requires: [RenderPlugins, ImportersPlugin],
  register: [
    School,
    Creature,
    Lure,
    Pointer,
    Call,
    Currents,
    Console,
    input,
    populate,
    call,
    sense,
    swim,
    hud,
  ],
  start({ world, host, onStep }) {
    const console: Console = {
      input: host.input,
      views: () => world.resource(RenderViews),
      now: () => host.now?.(),
      began: undefined,
      last: undefined,
      frameMs: 0,
      stepMs: 0,
    };
    world.insertResource(Console, console);
    onStep(() => {
      // A Redraw runs no Systems, so none of it is a Step's time.
      if (console.began === undefined) return;
      console.stepMs = smooth(console.stepMs, (host.now?.() ?? console.began) - console.began);
      console.began = undefined;
    });
  },
});
export default game;
