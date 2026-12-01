import {
  AnimationClipKind,
  AnimationPlayer,
  array,
  asset,
  ChildOf,
  type Component,
  type ComponentOf,
  type ComponentValue,
  commands,
  defineComponent,
  defineObjectResource,
  definePlugin,
  defineSystem,
  enumOf,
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
  SceneAssetKind,
  SceneInstance,
  SkinnedMesh,
  screen,
  Time,
  Transform,
  type Tuple,
  Update,
  u32,
  vec2f,
  vec3f,
  write,
} from "@icicle-engine/core";
import { ImportersPlugin } from "@icicle-engine/importers";
import {
  MaterialOverrides,
  RenderPlugin,
  RenderPlugins,
  SceneLighting,
} from "@icicle-engine/render";

const clip = asset(AnimationClipKind.id);
const material = asset("icicle.material");

/** How many characters fill the plaza, what each is and the Animation Clips it moves by. */
export const Crowd: Component<{
  readonly count: Field<number>;
  readonly character: Field<number>;
  readonly walk: Field<number>;
  readonly run: Field<number>;
  readonly dance: Field<number>;
}> = defineComponent("crowd.Crowd", {
  count: u32.default(80),
  character: asset(SceneAssetKind.id),
  walk: clip,
  run: clip,
  dance: clip,
});

/** What the characters wear: the model's own Materials, and what each may be swapped for. */
export const Wardrobe: Component<{
  readonly from: Field<number[]>;
  readonly skins: Field<number[]>;
  readonly tops: Field<number[]>;
  readonly bottoms: Field<number[]>;
  readonly hair: Field<number[]>;
}> = defineComponent("crowd.Wardrobe", {
  /** Skin, top, bottom and hair, as the model has them. */
  from: array(material, 4),
  skins: array(material, 5),
  tops: array(material, 8),
  bottoms: array(material, 4),
  hair: array(material, 5),
});

/** A character and what it is up to, its place and goal on the ground in meters. */
export const Agent: Component<{
  readonly index: Field<number>;
  /** The state of its own random numbers, so what it does depends on no other character's count. */
  readonly seed: Field<number>;
  readonly act: Field<"stroll" | "run" | "enter" | "dance">;
  readonly at: Field<Tuple<number, 2>>;
  readonly goal: Field<Tuple<number, 2>>;
  readonly heading: Field<number>;
  readonly speed: Field<number>;
  readonly left: Field<number>;
  readonly phase: Field<number>;
  readonly dancing: Field<number>;
}> = defineComponent("crowd.Agent", {
  index: u32,
  seed: u32,
  act: enumOf("stroll", "run", "enter", "dance"),
  at: vec2f,
  goal: vec2f,
  heading: f32,
  speed: f32,
  /** Seconds until it does something else. */
  left: f32,
  /** How far through its stride it is, in [0, 1). */
  phase: f32,
  /** How much of its pose is the dance. */
  dancing: f32,
});
type Agent = ComponentValue<typeof Agent>;

/** Something round that characters walk around. */
export const Obstacle: ComponentOf<{ readonly radius: number }> = defineComponent(
  "crowd.Obstacle",
  { radius: f32.default(1) },
);

/** Swings the Camera about `target`, looking at it. */
export const Orbit: Component<{
  readonly target: Field<Tuple<number, 3>>;
  readonly distance: Field<number>;
  readonly height: Field<number>;
  /** How far to each side it swings, in radians, and how many seconds there and back take. */
  readonly swing: Field<number>;
  readonly seconds: Field<number>;
}> = defineComponent("crowd.Orbit", {
  target: vec3f,
  distance: f32.default(17),
  height: f32.default(8),
  swing: f32.default(0.35),
  seconds: f32.default(40),
});

/** What the Host gives the game, and how long its frames take: machine state. */
interface Stage {
  readonly input: Optional<HostInput>;
  readonly now: () => number;
  /** When the last two Steps began, how long a Step runs, and what of it the screen shows. */
  began: number;
  frame: number;
  step: number;
  shownAt: number;
  shown: string;
}
const Stage: ObjectResource<Stage> = defineObjectResource<Stage>("crowd.Stage", { state: false });

const FEWEST = 10;
const MOST = 300;
const JOINTS = 60;
/** Seconds each Clip lasts, and how fast the gaits travel in meters a second. */
const WALK = { seconds: 1.05, speed: 1.33 };
const RUN = { seconds: 0.7, speed: 3.7 };
const DANCE = { seconds: 4 };
/** Where strollers keep to, in meters from the middle. */
const INNER = 8.3;
const OUTER = 16.5;
const ROOM = 1.2;
const TOUCH = 0.5;
const GOLDEN = 2.399963;

const clamp = (x: number) => Math.min(Math.max(x, 0), 1);
const toward = (x: number, to: number, by: number) => x + Math.min(Math.max(to - x, -by), by);

/** The agent's next number in [0, 1). */
function random(a: Pick<Agent, "seed">): number {
  a.seed = (a.seed + 0x6d2b79f5) >>> 0;
  let t = a.seed;
  t = Math.imul(t ^ (t >>> 15), t | 1);
  t ^= t + Math.imul(t ^ (t >>> 7), t | 61);
  return ((t ^ (t >>> 14)) >>> 0) / 2 ** 32;
}

const polar = (r: number, angle: number): [number, number] => [
  r * Math.sin(angle),
  r * Math.cos(angle),
];

/** Each character's own place on the dance floor, all of them evenly apart. */
const placeOf = (index: number) => polar(0.78 * Math.sqrt(index + 0.6), index * GOLDEN);

const times = (stage: Stage) => {
  const now = stage.now();
  stage.frame += (now - stage.began - stage.frame) * 0.1;
  stage.began = now;
};

/** Up and Down, or + and -, change how many characters there are. */
const keys = defineSystem({
  id: "crowd.keys",
  on: First,
  edit: "skip",
  params: { crowds: query([write(Crowd)]), stage: resMut(Stage) },
  run({ crowds, stage }) {
    times(stage);
    let change = 0;
    for (const e of stage.input?.drain() ?? []) {
      if (e.kind !== "key" || e.phase !== "down") continue;
      if (["ArrowUp", "Equal", "NumpadAdd"].includes(e.code)) change += 10;
      if (["ArrowDown", "Minus", "NumpadSubtract"].includes(e.code)) change -= 10;
    }
    if (change === 0) return;
    crowds.forEach((crowd) => {
      crowd.count = Math.min(Math.max(crowd.count + change, FEWEST), MOST);
    });
  },
});

/** Starts a character at its place: one of three dances there, the others stroll around the floor. */
function newcomer(index: number): Agent {
  const a = {
    ...{ index, seed: Math.imul(index + 1, 0x9e3779b1) >>> 0, act: "stroll", speed: 0 },
    ...{ at: placeOf(index), goal: [0, 0], heading: 0, left: 0, phase: 0, dancing: 0 },
  } as Agent;
  a.phase = random(a);
  if (index % 3 === 0) {
    a.act = "dance";
    a.dancing = 1;
    a.heading = 0.9 * (random(a) - 0.5);
    a.left = 3 + 14 * random(a);
  } else {
    const r = INNER + (OUTER - INNER) * ((index * 0.618034) % 1);
    a.at = polar(r, index * GOLDEN);
    choose(a);
    a.speed = a.act === "run" ? RUN.speed : WALK.speed;
    a.heading = Math.atan2(a.goal[0] - a.at[0], a.goal[1] - a.at[1]);
  }
  return a;
}

/** What a character does next. */
function choose(a: Agent): void {
  const pick = a.act === "dance" ? 0.4 * random(a) : random(a);
  const angle = Math.atan2(a.at[0], a.at[1]);
  const side = random(a) < 0.5 ? -1 : 1;
  a.left = 25;
  if (pick > 0.66) {
    a.act = "enter";
    a.goal = placeOf(a.index);
  } else if (pick > 0.42) {
    a.act = "run";
    a.goal = polar(OUTER - 2.5 * random(a), angle + side * (0.7 + 0.5 * random(a)));
  } else {
    a.act = "stroll";
    const r = INNER + (OUTER - INNER) * random(a);
    a.goal = polar(r, angle + side * (0.35 + 0.65 * random(a)));
  }
}

const populate = defineSystem({
  id: "crowd.populate",
  on: First,
  after: [keys],
  edit: "skip",
  params: {
    crowds: query([read(Crowd)]),
    agents: query([read(Agent)]),
    commands: commands(),
  },
  run({ crowds, agents, commands }) {
    crowds.forEach(({ count, character }) => {
      const there = new Set<number>();
      agents.forEach(({ index }, e) => {
        if (index < count) there.add(index);
        else commands.despawn(e);
      });
      for (let index = 0; index < count; index++) {
        if (there.has(index)) continue;
        commands.spawn(
          [Agent, newcomer(index)],
          [Transform, {}],
          [SceneInstance, { scene: character }],
          [AnimationPlayer, {}],
        );
      }
    });
  },
});

/** A copy of an agent's fields, as reading one through a Query decodes it anew. */
const copied = (a: Agent): Agent => ({
  ...{ index: a.index, seed: a.seed, act: a.act, at: [...a.at], goal: [...a.goal] },
  ...{ heading: a.heading, speed: a.speed, left: a.left, phase: a.phase, dancing: a.dancing },
});

/** How `a` is pushed by standing `gap` from something it keeps `room` from, sidestepping to its right. */
function avoid(a: Agent, push: [number, number], dx: number, dz: number, room: number): void {
  const gap = Math.hypot(dx, dz) || 1e-3;
  if (gap > room) return;
  const k = ((room - gap) / room) * (1.5 + a.speed);
  const [nx, nz] = [dx / gap, dz / gap];
  const ahead = -(nx * Math.sin(a.heading) + nz * Math.cos(a.heading));
  const aside = 0.9 * Math.max(ahead, 0);
  push[0] += k * (nx + aside * nz);
  push[1] += k * (nz - aside * nx);
}

/** Walks every character toward its goal, around the others and the obstacles. */
const wander = defineSystem({
  id: "crowd.wander",
  on: Update,
  params: {
    agents: query([write(Agent)]),
    obstacles: query([read(Obstacle), read(Transform)]),
    time: res(Time),
  },
  run({ agents, obstacles, time: { dt } }) {
    const all: Agent[] = [];
    agents.forEach((a) => void all.push(copied(a)));
    const blocks: [x: number, z: number, radius: number][] = [];
    obstacles.forEach(({ radius }, { translation: [x, , z] }) => {
      blocks.push([x, z, radius]);
    });
    const before = all.map((a) => a.at);
    for (const [i, a] of all.entries()) {
      a.left -= dt;
      const [dx, dz] = [a.goal[0] - a.at[0], a.goal[1] - a.at[1]];
      const far = Math.hypot(dx, dz) || 1e-3;
      if (a.act === "enter" && far < 0.4) {
        a.act = "dance";
        a.left = 8 + 12 * random(a);
        a.heading = Math.atan2(Math.sin(a.heading), Math.cos(a.heading));
      } else if (a.left <= 0 || (a.act !== "dance" && far < 0.6)) choose(a);
      a.dancing = toward(a.dancing, a.act === "dance" ? 1 : 0, dt / 0.6);
      if (a.act === "dance") {
        a.speed = toward(a.speed, 0, 4 * dt);
        // Dancers face the near side, each a little its own way.
        a.heading = toward(a.heading, 0.9 * (((a.index * 0.618034) % 1) - 0.5), 2 * dt);
        continue;
      }
      const push: [number, number] = [0, 0];
      const [x, z] = a.at;
      // shortcut: every pair is looked at; a grid is worth it past a thousand characters.
      for (const [j, p] of before.entries()) {
        if (j !== i) avoid(a, push, x - p[0], z - p[1], ROOM);
      }
      for (const [bx, bz, r] of blocks) avoid(a, push, x - bx, z - bz, r + 0.9);
      const pace =
        (a.act === "run" ? RUN.speed : WALK.speed) * (0.88 + 0.24 * ((a.index * 0.39) % 1));
      const want = pace * clamp(0.35 + far);
      const vx = (dx / far) * want + push[0];
      const vz = (dz / far) * want + push[1];
      const turn = Math.atan2(vx, vz) - a.heading;
      const short = Math.atan2(Math.sin(turn), Math.cos(turn));
      a.heading += toward(0, short, 3.5 * dt);
      // It slows to turn, and goes where it faces.
      const speed = Math.min(Math.hypot(vx, vz), pace) * clamp(1.2 - Math.abs(short) / 1.6);
      a.speed = toward(a.speed, speed, 3 * dt);
      a.at = [x + Math.sin(a.heading) * a.speed * dt, z + Math.cos(a.heading) * a.speed * dt];
      const run = clamp((a.speed - WALK.speed) / (RUN.speed - WALK.speed));
      const walking = a.speed / WALK.speed / WALK.seconds;
      const running = a.speed / RUN.speed / RUN.seconds;
      a.phase += (walking + (running - walking) * run) * dt;
      a.phase -= Math.floor(a.phase);
    }
    // Two that touch part; one that dances is moved only by another that does.
    for (const [i, a] of all.entries()) {
      for (const b of all.slice(i + 1)) {
        const [dx, dz] = [b.at[0] - a.at[0], b.at[1] - a.at[1]];
        const gap = Math.hypot(dx, dz) || 1e-3;
        if (gap >= TOUCH) continue;
        const [still, other] = [a.act === "dance", b.act === "dance"];
        const share = still === other ? 0.5 : still ? 0 : 1;
        const k = (TOUCH - gap) / gap;
        a.at = [a.at[0] - dx * k * share, a.at[1] - dz * k * share];
        b.at = [b.at[0] + dx * k * (1 - share), b.at[1] + dz * k * (1 - share)];
      }
    }
    let i = 0;
    agents.forEach((a) => void Object.assign(a, all[i++]));
  },
});

/** Poses every character: its place, and its Clips blended by its speed and how much it dances. */
const animate = defineSystem({
  id: "crowd.animate",
  on: Update,
  after: [wander],
  params: {
    agents: parallelQuery([read(Agent), write(Transform), write(AnimationPlayer)]),
    crowds: query([read(Crowd)]),
    time: res(Time),
  },
  run({ agents, crowds, time: { elapsed } }) {
    crowds.forEach(({ walk, run, dance }) => {
      agents.forEach((a, t, player) => {
        t.translation = [a.at[0], 0, a.at[1]];
        t.rotation = [0, Math.sin(a.heading / 2), 0, Math.cos(a.heading / 2)];
        const size = 0.94 + 0.12 * ((a.index * 0.7549) % 1);
        t.scale = [size, size, size];
        const running = clamp(
          (a.speed - WALK.speed * 1.15) / (RUN.speed * 0.8 - WALK.speed * 1.15),
        );
        const gait = 1 - a.dancing;
        // All dance to one beat, a bar apart.
        const beat = elapsed + (a.index % 4);
        player.clip = [walk, run, dance, 0];
        player.time = [
          a.phase * WALK.seconds,
          a.phase * RUN.seconds,
          beat - Math.floor(beat / DANCE.seconds) * DANCE.seconds,
          0,
        ];
        player.speed = [0, 0, 0, 0];
        player.weight = [gait * (1 - running), gait * running, a.dancing, 0];
      });
    });
  },
});

/** Dresses each character once its Scene has spawned. */
const dress = defineSystem({
  id: "crowd.dress",
  on: Update,
  params: {
    bare: query([read(SkinnedMesh)], { without: [MaterialOverrides] }),
    parents: query([read(ChildOf)]),
    agents: query([read(Agent)]),
    wardrobes: query([read(Wardrobe)]),
    commands: commands(),
  },
  run({ bare, parents, agents, wardrobes, commands }) {
    if (!bare.any()) return;
    wardrobes.forEach(({ from, skins, tops, bottoms, hair }) => {
      bare.forEach((_, e) => {
        let wearer: Optional<number> = e;
        while (wearer !== undefined && !agents.has(wearer)) {
          wearer = parents.get(wearer)?.[0].parent;
        }
        const index = wearer === undefined ? undefined : agents.get(wearer)?.[0].index;
        if (index === undefined) return;
        const a = { seed: Math.imul(index + 7, 0x85ebca6b) >>> 0 };
        const pick = (list: readonly number[]) => list[Math.floor(random(a) * list.length)] ?? 0;
        // No two in a row wear the same top.
        const top = tops[index % tops.length] ?? 0;
        const to = [pick(skins), top, pick(bottoms), pick(hair)];
        commands.insert(e, MaterialOverrides, {
          from: [...from, 0, 0, 0, 0],
          to: [...to, 0, 0, 0, 0],
        });
      });
    });
  },
});

const orbit = defineSystem({
  id: "crowd.orbit",
  on: Update,
  params: { cameras: query([read(Orbit), write(Transform)]), time: res(Time) },
  run({ cameras, time }) {
    cameras.forEach(({ target, distance, height, swing, seconds }, t) => {
      const angle = swing * Math.sin((time.elapsed / seconds) * 2 * Math.PI);
      const [x, z] = polar(distance, angle);
      t.translation = [target[0] + x, target[1] + height, target[2] + z];
      const tilt = -Math.atan2(height, distance) / 2;
      const [sy, cy, sx, cx] = [
        Math.sin(angle / 2),
        Math.cos(angle / 2),
        Math.sin(tilt),
        Math.cos(tilt),
      ];
      t.rotation = [cy * sx, sy * cx, -sy * sx, cy * cx];
    });
  },
});

/** Shows how many characters there are and how long they take over the picture. */
const overlay = defineSystem({
  id: "crowd.overlay",
  on: Update,
  params: {
    crowds: query([read(Crowd)]),
    stage: resMut(Stage),
    screen: screen(),
    time: res(Time),
  },
  run({ crowds, stage, screen, time }) {
    const { frame, step } = stage;
    // Four times a second, so the numbers can be read.
    if (stage.shown === "" || time.elapsed >= stage.shownAt + 0.25) {
      stage.shownAt = time.elapsed;
      const fps = frame > 0 ? Math.round(1000 / frame) : 0;
      stage.shown = `Frame ${frame.toFixed(1)} ms (${fps} fps), step ${step.toFixed(1)} ms`;
    }
    const show = (key: string, text: string) =>
      screen.print(text, { key: `crowd.${key}`, duration: 0 });
    crowds.forEach(({ count }) => {
      const joints = `${count * JOINTS}`.replace(/\B(?=(\d{3})+$)/g, ",");
      show("count", `${count} characters, ${joints} joints`);
    });
    show("times", stage.shown);
    show("keys", "Up and Down add and remove 10");
  },
});

/** A plaza full of people who stroll, run and dance, each blending from one to the other. */
const game: Plugin = definePlugin({
  name: "crowd",
  requires: [[RenderPlugin, { width: 640, height: 360 }], RenderPlugins, ImportersPlugin],
  register: [
    ...[Crowd, Wardrobe, Agent, Obstacle, Orbit, Stage],
    ...[keys, populate, wander, animate, dress, orbit, overlay],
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
      sunDirection: [0.62, 0.62, 0.48],
      sunColor: [3.3, 2.65, 1.95],
      sky: [0.36, 0.4, 0.52],
      ground: [0.2, 0.16, 0.13],
    });
  },
});
export default game;
