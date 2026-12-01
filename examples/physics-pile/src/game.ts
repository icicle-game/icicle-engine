import {
  array,
  asset,
  type ComponentOf,
  commands,
  defineComponent,
  defineMessage,
  defineObjectResource,
  definePlugin,
  defineResource,
  defineSystem,
  type Entity,
  First,
  type HostInput,
  type MessageOf,
  type ObjectResource,
  type Optional,
  type Plugin,
  PostUpdate,
  query,
  type ResourceOf,
  read,
  readMessages,
  res,
  resMut,
  screen,
  Transform,
  type Tuple,
  Update,
  u32,
  vec3f,
  write,
  writeMessages,
} from "@icicle-engine/core";
import { ImportersPlugin } from "@icicle-engine/importers";
import { Collider, RigidBody, Velocity } from "@icicle-engine/physics";
import { JoltPhysicsPlugin } from "@icicle-engine/physics-jolt";
import { MeshRenderer, RenderPlugins, RenderViews, SceneLighting } from "@icicle-engine/render";

const COLORS = 6;

/** How many blocks stand on the table, and what they and the balls look like. */
export interface Pile {
  count: number;
  cube: number;
  plank: number;
  ball: number;
  ballMaterial: number;
  materials: number[];
}
export const Pile: ComponentOf<Pile> = defineComponent("pile.Pile", {
  count: u32.default(1000).bounds({ min: 0, max: 2000 }),
  cube: asset("icicle.mesh"),
  plank: asset("icicle.mesh"),
  ball: asset("icicle.mesh"),
  ballMaterial: asset("icicle.material"),
  materials: array(asset("icicle.material"), COLORS as number),
});

/** Marks a block of the pile. */
export const Block: ComponentOf<Record<never, never>> = defineComponent("pile.Block", {});

/** A launched ball; the one with the lowest number is the oldest. */
export interface Ball {
  serial: number;
}
export const Ball: ComponentOf<Ball> = defineComponent("pile.Ball", { serial: u32 });

/** Asks for a ball launched from a point in a direction. */
export interface Launch {
  from: Tuple<number, 3>;
  direction: Tuple<number, 3>;
}
export const Launch: MessageOf<Launch> = defineMessage("pile.Launch", {
  from: vec3f,
  direction: vec3f,
});

/** Asks for the pile as it was at first. */
export const Reset: MessageOf<Record<never, never>> = defineMessage("pile.Reset", {});

/** How many blocks the pile was built with, and how many balls were launched since. */
export interface Built {
  count: number;
  launched: number;
}
export const Built: ResourceOf<Built> = defineResource("pile.Built", {
  count: u32,
  launched: u32,
});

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
const Console: ObjectResource<Console> = defineObjectResource<Console>("pile.Console", {
  state: false,
});

const COUNTS = [100, 250, 500, 1000, 1500, 2000];
/** Follows a measured time without jumping about. */
const smooth = (shown: number, ms: number) => (shown === 0 ? ms : shown + (ms - shown) * 0.05);

const input = defineSystem({
  id: "pile.input",
  on: First,
  edit: "skip",
  params: {
    console: res(Console),
    piles: query([write(Pile)]),
    launch: writeMessages(Launch),
    reset: writeMessages(Reset),
  },
  run({ console, piles, launch, reset }) {
    const now = console.now();
    if (now !== undefined) {
      if (console.last !== undefined) {
        console.frameMs = smooth(console.frameMs, now - console.last);
      }
      console.last = console.began = now;
    }
    for (const event of console.input?.drain() ?? []) {
      if (event.kind === "key" && event.phase === "down" && !event.repeat) {
        if (event.code === "KeyR") reset.write({});
        const way = { ArrowUp: 1, ArrowDown: -1 }[event.code];
        if (way === undefined) continue;
        piles.forEach((pile) => {
          const next =
            way > 0 ? COUNTS.find((n) => n > pile.count) : COUNTS.findLast((n) => n < pile.count);
          pile.count = next ?? pile.count;
        });
      } else if (event.kind === "pointer" && event.phase === "down" && event.button === 0) {
        const view = console.views()?.views.find((v) => v.window === event.window);
        if (!view) continue;
        const [x, y, width, height] = view.viewport;
        const { projection: p, transform: t } = view;
        const right = (((event.x - x) / width) * 2 - 1) / (p[0] as number);
        const up = (1 - ((event.y - y) / height) * 2) / (p[5] as number);
        const along = (row: number) =>
          (t[row] as number) * right + (t[row + 1] as number) * up - (t[row + 2] as number);
        launch.write({
          from: [t[3] as number, t[7] as number, t[11] as number],
          direction: [along(0), along(4), along(8)],
        });
      }
    }
  },
});

interface Placed {
  readonly kind: "cube" | "plank";
  readonly at: Tuple<number, 3>;
  /** Radians about Y. */
  readonly turn: number;
  readonly color: number;
}

const CUBE = 0.5;
const PLANK = [1.5, 0.3, 0.5] as const;
/** Keeps neighbors from touching before they have settled. */
const GAP = 0.004;

/** A tower of planks, three to a layer, each layer across the one below. */
function* stack(layers: number): Generator<Placed> {
  for (let layer = 0; layer < layers; layer++) {
    for (let i = -1; i <= 1; i++) {
      const aside = i * (PLANK[2] + GAP);
      const y = (layer + 0.5) * PLANK[1];
      const across = layer % 2 === 1;
      yield {
        kind: "plank",
        at: across ? [aside, y, 0] : [0, y, aside],
        turn: across ? Math.PI / 2 : 0,
        color: Math.floor(layer / 3),
      };
    }
  }
}

/** A stepped pyramid of cubes. */
function* pyramid(side: number): Generator<Placed> {
  for (let layer = 0; layer < side; layer++) {
    const n = side - layer;
    for (let k = 0; k < n * n; k++) {
      const x = ((k % n) - (n - 1) / 2) * (CUBE + GAP);
      const z = (Math.floor(k / n) - (n - 1) / 2) * (CUBE + GAP);
      yield { kind: "cube", at: [x, (layer + 0.5) * CUBE, z], turn: 0, color: layer };
    }
  }
}

/** A round turret of cubes, each layer turned by half a cube. */
function* turret(around: number, layers: number): Generator<Placed> {
  const radius = (around * CUBE * 1.12) / (Math.PI * 2);
  for (let layer = 0; layer < layers; layer++) {
    for (let i = 0; i < around; i++) {
      const angle = ((i + (layer % 2) / 2) / around) * Math.PI * 2;
      yield {
        kind: "cube",
        at: [Math.cos(angle) * radius, (layer + 0.5) * CUBE, Math.sin(angle) * radius],
        turn: -angle,
        color: Math.floor(layer / 2),
      };
    }
  }
}

/** A gable wall of cubes, each course half a cube aside from the one below. */
function* wall(width: number): Generator<Placed> {
  for (let course = 0; course < width; course++) {
    const n = width - course;
    for (let i = 0; i < n; i++) {
      const x = (i - (n - 1) / 2) * (CUBE + GAP);
      yield { kind: "cube", at: [x, (course + 0.5) * CUBE, 0], turn: 0, color: course };
    }
  }
}

/** Where the `i`th structure stands, from the middle of the table outward. */
function plot(i: number): readonly [x: number, z: number] {
  let [first, ring] = [1, 1];
  if (i === 0) return [0, 0];
  for (; i >= first + ring * 6; ring++) first += ring * 6;
  // Every fifth place in turn goes all around a ring before it is full.
  const place = ((i - first) * 5) % (ring * 6);
  const angle = (place / (ring * 6)) * Math.PI * 2 + ring * 0.5;
  return [Math.cos(angle) * ring * 4.2, Math.sin(angle) * ring * 4.2];
}

/** The first `count` blocks of the pile, the same every time. */
function* layout(count: number): Generator<Placed> {
  for (let i = 0, left = count; left > 0; i++) {
    const [x, z] = plot(i);
    const kind = i % 4;
    const blocks =
      i === 0
        ? turret(18, 14)
        : kind === 1
          ? stack(15)
          : kind === 2
            ? pyramid(6)
            : kind === 3
              ? turret(10, 9)
              : wall(10);
    // Walls face the middle.
    const turn = i === 0 || kind !== 0 ? 0 : Math.atan2(x, z);
    const [c, s] = [Math.cos(turn), Math.sin(turn)];
    for (const block of blocks) {
      if (left-- <= 0) return;
      const [bx, by, bz] = block.at;
      yield {
        ...block,
        at: [x + bx * c + bz * s, by, z + bz * c - bx * s],
        turn: block.turn + turn,
        color: block.color + i,
      };
    }
  }
}

const build = defineSystem({
  id: "pile.build",
  on: Update,
  params: {
    resets: readMessages(Reset),
    built: resMut(Built),
    piles: query([read(Pile)]),
    blocks: query([], { with: [Block] }),
    balls: query([], { with: [Ball] }),
    cmd: commands(),
  },
  run({ resets, built, piles, blocks, balls, cmd }) {
    let reset = false;
    for (const _ of resets) reset = true;
    piles.forEach(({ count, cube, plank, materials }) => {
      if (count === built.count && !reset) return;
      built.count = count;
      built.launched = 0;
      blocks.forEach((e) => {
        cmd.despawn(e);
      });
      balls.forEach((e) => {
        cmd.despawn(e);
      });
      for (const { kind, at, turn, color } of layout(count)) {
        cmd.spawn(
          [
            Transform,
            { translation: at, rotation: [0, Math.sin(turn / 2), 0, Math.cos(turn / 2)] },
          ],
          [
            MeshRenderer,
            { mesh: kind === "cube" ? cube : plank, material: materials[color % COLORS] as number },
          ],
          [RigidBody, { kind: "dynamic" }],
          [
            Collider,
            {
              halfExtents:
                kind === "cube"
                  ? [CUBE / 2, CUBE / 2, CUBE / 2]
                  : [PLANK[0] / 2, PLANK[1] / 2, PLANK[2] / 2],
              friction: 0.55,
              density: 500,
            },
          ],
          [Block],
        );
      }
    });
  },
});

const BALLS = 20;
const SPEED = 32;

const launch = defineSystem({
  id: "pile.launch",
  on: Update,
  after: [build],
  params: {
    launches: readMessages(Launch),
    built: resMut(Built),
    piles: query([read(Pile)]),
    balls: query([read(Ball)]),
    cmd: commands(),
  },
  run({ launches, built, piles, balls, cmd }) {
    const asked = [...launches].slice(-BALLS).map(({ from, direction }) => ({ from, direction }));
    if (asked.length === 0) return;
    const flying: { readonly e: Entity; readonly serial: number }[] = [];
    balls.forEach(({ serial }, e) => {
      flying.push({ e, serial });
    });
    flying.sort((a, b) => a.serial - b.serial);
    for (const { e } of flying.slice(0, Math.max(0, flying.length + asked.length - BALLS))) {
      cmd.despawn(e);
    }
    piles.forEach(({ ball, ballMaterial }) => {
      for (const { from, direction } of asked) {
        const length = Math.hypot(...direction) || 1;
        const way = direction.map((d) => d / length) as Tuple<number, 3>;
        cmd.spawn(
          [Transform, { translation: from }],
          [MeshRenderer, { mesh: ball, material: ballMaterial }],
          [RigidBody, { kind: "dynamic" }],
          [Collider, { shape: "sphere", radius: 0.5, density: 2400, friction: 0.5 }],
          [Velocity, { linear: way.map((d) => d * SPEED) as Tuple<number, 3> }],
          [Ball, { serial: built.launched++ }],
        );
      }
    });
  },
});

const fall = defineSystem({
  id: "pile.fall",
  on: Update,
  params: { bodies: query([read(RigidBody), read(Transform)]), cmd: commands() },
  run({ bodies, cmd }) {
    bodies.forEach(({ kind }, t, e) => {
      // Long out of sight, below the table it fell from.
      if (kind === "dynamic" && t.translation[1] < -25) cmd.despawn(e);
    });
  },
});

const hud = defineSystem({
  id: "pile.hud",
  on: PostUpdate,
  edit: "skip",
  params: { console: res(Console), blocks: query([], { with: [Block] }), screen: screen() },
  run({ console, blocks, screen }) {
    const { frameMs, stepMs } = console;
    let count = 0;
    blocks.forEachChunk((_, from, to) => {
      count += to - from;
    });
    const times =
      frameMs > 0 ? ` | frame ${frameMs.toFixed(1)} ms | step ${stepMs.toFixed(1)} ms` : "";
    screen.print(`${count} blocks${times}`, { key: "pile.count", duration: 0 });
    screen.print("Click: launch a ball | R: reset | Up/Down: how many", {
      key: "pile.keys",
      duration: 0,
      color: [1, 0.86, 0.66],
    });
  },
});

/**
 * The physics pile: towers, turrets, pyramids and walls of rigid blocks to knock down with balls.
 * The same clicks at the same Steps always end in the same pile.
 */
const game: Plugin = definePlugin({
  name: "pile",
  requires: [RenderPlugins, ImportersPlugin, JoltPhysicsPlugin],
  register: [Pile, Block, Ball, Launch, Reset, Built, Console, input, build, launch, fall, hud],
  start({ world, host, onStep }) {
    world.insertResource(SceneLighting, {
      sunDirection: [0.5, 1, 0.55],
      sunColor: [3, 2.75, 2.4],
      sky: [0.5, 0.56, 0.66],
      ground: [0.3, 0.25, 0.2],
    });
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
