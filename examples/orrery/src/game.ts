import {
  array,
  asset,
  ChildOf,
  type Commands,
  type Component,
  type ComponentOf,
  type ComponentValue,
  commands,
  defineComponent,
  defineObjectResource,
  definePlugin,
  defineSystem,
  defineTag,
  type Entity,
  type Field,
  First,
  f32,
  type HostInput,
  type ObjectResource,
  type Optional,
  type Plugin,
  parallelQuery,
  query,
  read,
  res,
  resMut,
  screen,
  type Tag,
  Time,
  Transform,
  Update,
  u32,
  write,
} from "@icicle-engine/core";
import { ImportersPlugin } from "@icicle-engine/importers";
import { MeshRenderer, RenderPlugin, RenderPlugins, SceneLighting } from "@icicle-engine/render";

/** How many planets the orrery carries, and how far it reaches as it grows and shrinks to them. */
export const Orrery: ComponentOf<{ readonly planets: number; readonly reach: number }> =
  defineComponent("orrery.Orrery", { planets: u32.default(8), reach: f32 });

const mesh = asset("icicle.mesh");
const material = asset("icicle.material");

/** What the orrery is put together from. */
export const Parts: Component<
  Readonly<
    Record<
      | "rod"
      | "collar"
      | "rail"
      | "band"
      | "gear"
      | "pinion"
      | "moon"
      | "star"
      | "brass"
      | "steel"
      | "pearl"
      | "gold"
      | "glow"
      | "dust",
      Field<number>
    > &
      Record<"planets" | "rocks", Field<number[]>> & { stones: Field<number[]> }
  >
> = defineComponent("orrery.Parts", {
  rod: mesh,
  collar: mesh,
  rail: mesh,
  band: mesh,
  gear: mesh,
  pinion: mesh,
  moon: mesh,
  star: mesh,
  planets: array(mesh, 4),
  rocks: array(mesh, 2),
  brass: material,
  steel: material,
  pearl: material,
  gold: material,
  glow: material,
  dust: material,
  /** What each belt's rocks are made of, in turn. */
  stones: array(material, 4),
});
type Parts = ComponentValue<typeof Parts>;

/** Turns its Entity about its own Y axis, itself tilted about X: radians, and radians per second. */
export const Turn: ComponentOf<{
  readonly tilt: number;
  readonly phase: number;
  readonly speed: number;
}> = defineComponent("orrery.Turn", { tilt: f32, phase: f32, speed: f32 });

/** The root of one planet's machinery, which everything it carries hangs from. */
export const Branch: ComponentOf<{ readonly planet: number }> = defineComponent("orrery.Branch", {
  planet: u32,
});

/** As wide as the orrery reaches, such as the table it stands on. */
export const Spread: Tag = defineTag("orrery.Spread");

/** Carries a Camera around the orrery, as far off as it takes to see all of it. */
export const Orbit: ComponentOf<{
  readonly seconds: number;
  readonly elevation: number;
  readonly margin: number;
}> = defineComponent("orrery.Orbit", {
  /** How long once around takes. */
  seconds: f32.default(150),
  /** Radians above the table. */
  elevation: f32.default(0.5),
  /** The distance, in reaches. */
  margin: f32.default(1.85),
});

/** What the Host gives the game, and how long its frames take: machine state. */
interface Stage {
  readonly input: Optional<HostInput>;
  readonly now: () => number;
  /** When the last Step began, and how long frames and Steps take. */
  began: number;
  frame: number;
  step: number;
  shownAt: number;
  shown: string;
}
const Stage: ObjectResource<Stage> = defineObjectResource<Stage>("orrery.Stage", { state: false });

const MOST = 14;
/** The stars' own branch, past every planet. */
const SKY = 1000;
const TAU = 2 * Math.PI;
const GOLDEN = 2.399963;
/** How high above the table the planets go around. */
const HEIGHT = 1.8;

const orbitOf = (planet: number) => 3.1 + 1.6 * planet;
const speedOf = (planet: number) => 0.9 * (orbitOf(planet) / 3) ** -1.3;
const reachOf = (planets: number) => orbitOf(planets - 1) + 2;

/** A repeatable stream of numbers in [0, 1). */
function randoms(seed: number): () => number {
  let s = Math.imul(seed + 1, 0x9e3779b1) >>> 0;
  return () => {
    s = (s + 0x6d2b79f5) >>> 0;
    let t = s;
    t = Math.imul(t ^ (t >>> 15), t | 1);
    t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
    return ((t ^ (t >>> 14)) >>> 0) / 2 ** 32;
  };
}

/** Up and Down, or + and -, change how many planets there are. */
const keys = defineSystem({
  id: "orrery.keys",
  on: First,
  edit: "skip",
  params: { orreries: query([write(Orrery)]), stage: resMut(Stage) },
  run({ orreries, stage }) {
    const now = stage.now();
    stage.frame += (now - stage.began - stage.frame) * 0.1;
    stage.began = now;
    let change = 0;
    for (const e of stage.input?.drain() ?? []) {
      if (e.kind !== "key" || e.phase !== "down") continue;
      if (["ArrowUp", "Equal", "NumpadAdd"].includes(e.code)) change++;
      if (["ArrowDown", "Minus", "NumpadSubtract"].includes(e.code)) change--;
    }
    if (change === 0) return;
    orreries.forEach((o) => {
      o.planets = Math.min(Math.max(o.planets + change, 1), MOST);
    });
  },
});

type Vec3 = readonly [number, number, number];
interface Placed {
  readonly at?: Vec3;
  readonly scale?: number | Vec3;
}
type Motion = Partial<ComponentValue<typeof Turn>>;

/** Spawns what hangs from `parent`. */
function hanger(commands: Commands) {
  const transform = ({ at = [0, 0, 0], scale = 1 }: Placed): Partial<Transform> => ({
    translation: [...at],
    scale: typeof scale === "number" ? [scale, scale, scale] : [...scale],
  });
  return {
    /** A turning axis. */
    axis: (parent: Entity, placed: Placed, motion: Motion): Entity =>
      commands.spawn([Transform, transform(placed)], [ChildOf, { parent }], [Turn, motion]),
    /** A part that keeps still on its axis. */
    part: (parent: Entity, placed: Placed, mesh = 0, material = 0): Entity =>
      commands.spawn(
        [Transform, transform(placed)],
        [ChildOf, { parent }],
        [MeshRenderer, { mesh, material }],
      ),
    /** A part that turns. */
    wheel: (parent: Entity, placed: Placed, motion: Motion, mesh = 0, material = 0): Entity =>
      commands.spawn(
        [Transform, transform(placed)],
        [ChildOf, { parent }],
        [Turn, motion],
        [MeshRenderer, { mesh, material }],
      ),
  };
}

/** A planet on its arm, with moons and their own moonlets, its gears, and a belt of whirling rocks. */
function growBranch(commands: Commands, root: Entity, p: Parts, planet: number): void {
  const { axis, part, wheel } = hanger(commands);
  const random = randoms(planet);
  const orbit = orbitOf(planet);
  const speed = speedOf(planet);
  // The longest arms are lowest, so no post stands in the way of another arm.
  const height = 1.42 - 0.075 * planet;
  part(root, { at: [0, 0.012, 0], scale: orbit }, p.rail, p.brass);

  // The arm, held to the column by a collar and driven by a gear on it.
  const arm = axis(root, { at: [0, height, 0] }, { speed, phase: planet * GOLDEN });
  const wide = 0.44 + 0.04 * planet;
  part(arm, { scale: [0.2, 0.035, 0.2] }, p.collar, p.steel);
  part(arm, { at: [0, 0.02, 0], scale: [wide, 0.35, wide] }, p.gear, p.brass);
  part(arm, { scale: [orbit + 0.12, 0.08, 0.08] }, p.rod, p.brass);
  part(arm, { scale: [-1.1, 0.07, 0.07] }, p.rod, p.brass);
  part(arm, { at: [-1.1, 0, 0], scale: 0.16 }, p.moon, p.steel);
  part(arm, { at: [orbit, 0, 0], scale: [0.085, 0.09, 0.085] }, p.collar, p.steel);
  part(arm, { at: [orbit, 0, 0], scale: 0.09 }, p.moon, p.brass);

  // The pinion that meshes with it, on a shaft of its own.
  const around = planet * GOLDEN + 1;
  const off = wide * (4 / 3);
  const shaft: Vec3 = [off * Math.cos(around), height + 0.02, -off * Math.sin(around)];
  const pinion = wheel(
    root,
    { at: shaft, scale: [wide / 3, 0.35, wide / 3] },
    { speed: -3 * speed },
    p.pinion,
    p.steel,
  );
  // Upright: the rod lies along X.
  const post = axis(pinion, { scale: [1, 1 / 0.35, 1] }, {});
  commands.spawn(
    [Transform, { rotation: [0, 0, -Math.SQRT1_2, Math.SQRT1_2], scale: [height, 0.12, 0.12] }],
    [ChildOf, { parent: post }],
    [MeshRenderer, { mesh: p.rod, material: p.steel }],
  );

  // The planet, above its arm's end.
  const stem = HEIGHT - height;
  commands.spawn(
    [
      Transform,
      {
        translation: [orbit, 0, 0],
        rotation: [0, 0, Math.SQRT1_2, Math.SQRT1_2],
        scale: [stem, 0.06, 0.06],
      },
    ],
    [ChildOf, { parent: arm }],
    [MeshRenderer, { mesh: p.rod, material: p.brass }],
  );
  const size = [0.4, 0.5, 0.56, 0.46, 0.86, 0.72, 0.64, 0.58][planet % 8] ?? 0.5;
  const carrier = axis(
    arm,
    { at: [orbit, stem, 0] },
    { tilt: 0.1 + 0.3 * random(), speed: -speed },
  );
  const kind = [3, 0, 2, 3, 0, 1, 2, 1][planet % 8] ?? 0;
  wheel(carrier, { scale: size }, { speed: 0.5 + random() }, p.planets[kind], 0);
  if (planet % 8 === 4 || planet % 8 === 6) {
    // Rings, and the grains in them.
    for (const [i, [r, count]] of [
      [1.45, 40],
      [1.7, 52],
    ].entries()) {
      const hoop = axis(carrier, {}, { speed: 0.5 - 0.15 * i });
      const radius = size * (r as number);
      part(hoop, { scale: [radius, 0.6, radius] }, p.band, i ? p.pearl : p.gold);
      for (let g = 0; g < (count as number); g++) {
        const a = (g / (count as number)) * TAU;
        const out = radius * (1.02 + 0.05 * random());
        const grain: Vec3 = [out * Math.cos(a), 0.02, -out * Math.sin(a)];
        const turn = { phase: a, speed: 1 + random() };
        wheel(hoop, { at: grain, scale: 0.022 }, turn, p.rocks[g % 2], p.dust);
      }
    }
  }
  const moons = 2 + ((planet * 5) % 4);
  for (let m = 0; m < moons; m++) {
    const out = size + 0.24 + 0.2 * m;
    const tilt = 0.5 * (random() - 0.5);
    const swing = axis(carrier, {}, { tilt, phase: random() * TAU, speed: 1.6 / (1 + 0.6 * m) });
    part(swing, { scale: [out, 0.028, 0.028] }, p.rod, p.brass);
    const at = axis(swing, { at: [out, 0, 0] }, { tilt: 0.3, speed: 1.2 });
    const body = 0.085 + 0.045 * random();
    wheel(at, { scale: body }, { speed: 0.7 }, p.moon, m % 2 ? p.pearl : p.steel);
    for (let n = 0; n < 6; n++) {
      const hand = axis(at, {}, { phase: (n / 6) * TAU, speed: 0.9 });
      const near: Vec3 = [body + 0.07, 0, 0];
      wheel(hand, { at: near, scale: 0.03 }, { speed: 3 }, p.star, p.gold);
    }
  }

  // The belt: whirls of rock that drift around between this orbit and the next.
  const belt = axis(root, { at: [0, 0.3, 0] }, { phase: planet, speed: 0.35 * speed });
  const stone = p.stones[planet % p.stones.length];
  const whirls = 9 + planet;
  for (let w = 0; w < whirls; w++) {
    const a = ((w + 0.25 * random()) / whirls) * TAU;
    const out = orbit + 0.8;
    const at: Vec3 = [out * Math.cos(a), 0.1 * random(), -out * Math.sin(a)];
    const way = w % 2 ? -1 : 1;
    const whirl = axis(
      belt,
      { at },
      { tilt: 0.5 * (random() - 0.5), speed: way * (0.5 + 0.4 * random()) },
    );
    for (let h = 0; h < 10; h++) {
      // A spiral of hands, each rolling rocks about its end.
      const far = 0.1 + 0.056 * h;
      const hand = axis(whirl, {}, { phase: h * Math.PI - way * h * 0.3, speed: way * 0.1 });
      const roll = axis(hand, { at: [far, 0, 0] }, { tilt: 0.9, speed: 1.4 + random() });
      for (let k = 0; k < 8; k++) {
        const b = (k / 8) * TAU + random();
        const r = 0.04 + 0.05 * random();
        const rock: Vec3 = [r * Math.cos(b), 0.06 * (random() - 0.5), -r * Math.sin(b)];
        const big = (0.024 + 0.026 * random()) * (1.3 - 0.06 * h);
        const tumble = { tilt: random() * TAU, phase: random() * TAU, speed: 2 * random() };
        wheel(roll, { at: rock, scale: big }, tumble, p.rocks[k % 2], stone);
      }
    }
  }
}

/** The stars, on shells that turn slowly one inside another. */
function growSky(commands: Commands, root: Entity, p: Parts): void {
  const { axis, part } = hanger(commands);
  const random = randoms(SKY);
  let shell = root;
  for (let i = 0; i < 6; i++) {
    shell = axis(shell, {}, { tilt: 0.1 * i, speed: 0.004 });
    for (let s = 0; s < 120; s++) {
      const y = 2 * random() - 1;
      const a = random() * TAU;
      const r = 90 * Math.sqrt(1 - y * y);
      const bright = random() ** 4;
      const at: Vec3 = [r * Math.cos(a), 90 * y, r * Math.sin(a)];
      part(shell, { at, scale: 0.16 + 0.22 * bright }, p.star, s % 5 ? p.pearl : p.glow);
    }
  }
}

const grow = defineSystem({
  id: "orrery.grow",
  on: First,
  after: [keys],
  edit: "skip",
  // It may spawn more than a Task Pool Worker can hand back.
  pinned: true,
  params: {
    orreries: query([read(Orrery)]),
    parts: query([read(Parts)]),
    branches: query([read(Branch)]),
    commands: commands(),
  },
  run({ orreries, parts, branches, commands }) {
    orreries.forEach(({ planets }, e) => {
      const there = new Set<number>();
      branches.forEach(({ planet }, branch) => {
        if (planet < planets || planet === SKY) there.add(planet);
        else commands.despawn(branch);
      });
      const row = parts.get(e)?.[0];
      const p: Parts = {
        ...{ rod: 0, collar: 0, rail: 0, band: 0, gear: 0, pinion: 0, moon: 0, star: 0 },
        ...{ brass: 0, steel: 0, pearl: 0, gold: 0, glow: 0, dust: 0 },
        ...{ planets: [], rocks: [], stones: [] },
      };
      if (row) for (const key of Object.keys(p) as (keyof Parts)[]) (p[key] as unknown) = row[key];
      const branch = (planet: number) =>
        commands.spawn([Branch, { planet }], [Transform, {}], [ChildOf, { parent: e }]);
      if (!there.has(SKY)) growSky(commands, branch(SKY), p);
      for (let planet = 0; planet < planets; planet++) {
        if (!there.has(planet)) growBranch(commands, branch(planet), p, planet);
      }
    });
  },
});

/** Turns every node to where it is at this time. */
const turn = defineSystem({
  id: "orrery.turn",
  on: Update,
  params: {
    nodes: parallelQuery([read(Turn), write(Transform)], { slicePartitions: 8 }),
    time: res(Time),
  },
  run({ nodes, time: { elapsed } }) {
    nodes.forEach(({ tilt, phase, speed }, t) => {
      const half = (phase + speed * elapsed) / 2;
      const [s, c] = [Math.sin(half), Math.cos(half)];
      const [sx, cx] = [Math.sin(tilt / 2), Math.cos(tilt / 2)];
      t.rotation = [sx * c, cx * s, sx * s, cx * c];
    });
  },
});

/** Eases the table and the Camera to how far the orrery reaches. */
const frame = defineSystem({
  id: "orrery.frame",
  on: Update,
  params: {
    orreries: query([write(Orrery)]),
    tables: query([write(Transform)], { with: [Spread], without: [Orbit] }),
    cameras: query([read(Orbit), write(Transform)]),
    time: res(Time),
  },
  run({ orreries, tables, cameras, time: { dt, elapsed } }) {
    orreries.forEach((o) => {
      const to = reachOf(o.planets);
      o.reach = o.reach === 0 ? to : to + (o.reach - to) * Math.exp(-2.5 * dt);
      tables.forEach((t) => {
        t.scale = [o.reach, o.reach, o.reach];
      });
      const wide = Math.max(o.reach, 9);
      cameras.forEach(({ seconds, elevation, margin }, t) => {
        const turn = 0.4 + (elapsed / seconds) * TAU;
        const distance = wide * margin;
        const flat = distance * Math.cos(elevation);
        t.translation = [
          flat * Math.sin(turn),
          distance * Math.sin(elevation) - 0.11 * wide,
          flat * Math.cos(turn),
        ];
        const [sy, cy] = [Math.sin(turn / 2), Math.cos(turn / 2)];
        const [sx, cx] = [Math.sin(-elevation / 2), Math.cos(-elevation / 2)];
        t.rotation = [cy * sx, sy * cx, -sy * sx, cy * cx];
      });
    });
  },
});

/** Shows how many planets and nodes there are and how long they take over the picture. */
const overlay = defineSystem({
  id: "orrery.overlay",
  on: Update,
  params: {
    orreries: query([read(Orrery)]),
    nodes: query([read(Turn)]),
    stage: resMut(Stage),
    screen: screen(),
    time: res(Time),
  },
  run({ orreries, nodes, stage, screen, time }) {
    const { frame, step } = stage;
    // Four times a second, so the numbers can be read.
    if (stage.shown === "" || time.elapsed >= stage.shownAt + 0.25) {
      stage.shownAt = time.elapsed;
      const fps = frame > 0 ? Math.round(1000 / frame) : 0;
      stage.shown = `Frame ${frame.toFixed(1)} ms (${fps} fps), step ${step.toFixed(1)} ms`;
    }
    const show = (key: string, text: string) =>
      screen.print(text, { key: `orrery.${key}`, duration: 0 });
    let count = 0;
    nodes.forEachChunk((_, from, to) => {
      count += to - from;
    });
    const turning = `${count}`.replace(/\B(?=(\d{3})+$)/g, ",");
    orreries.forEach(({ planets }) => {
      show("count", `${planets} ${planets === 1 ? "planet" : "planets"}, ${turning} nodes`);
    });
    show("times", stage.shown);
    show("keys", "Up and Down add and remove a planet");
  },
});

/** A brass orrery: planets, moons, moonlets and rocks on axes that turn on axes that turn. */
const game: Plugin = definePlugin({
  name: "orrery",
  requires: [[RenderPlugin, { width: 640, height: 360 }], RenderPlugins, ImportersPlugin],
  register: [
    ...[Orrery, Parts, Turn, Branch, Spread, Orbit, Stage],
    ...[keys, grow, turn, frame, overlay],
  ],
  start({ world, host, onStep }) {
    const now = () => host.now?.() ?? 0;
    const stage: Stage = {
      ...{ input: host.input, now, began: now(), frame: 0, step: 0, shownAt: 0, shown: "" },
    };
    world.insertResource(Stage, stage);
    onStep(() => {
      stage.step += (now() - stage.began - stage.step) * 0.1;
    });
    world.insertResource(SceneLighting, {
      sunDirection: [0.55, 0.75, 0.4],
      sunColor: [3.6, 3.2, 2.7],
      sky: [0.3, 0.36, 0.55],
      ground: [0.16, 0.11, 0.07],
    });
  },
});
export default game;
