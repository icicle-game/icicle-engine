const R =
  process.env.ICICLE ??
  "/home/loki/Workspace/icicle-game/icicle-engine/.claude/worktrees/agent-afb4e01bd4beb3dd2";
const core = await import(`${R}/packages/core/src/index.ts`);
const {
  definePlugin,
  defineSystem,
  defineComponent,
  Startup,
  Update,
  commands,
  Transform,
  TransformPlugin,
  ChildOf,
  f32,
  parallelQuery,
  query,
  read,
  write,
  res,
  Time,
} = core;
const N = () => Number(process.env.RT_N ?? process.argv[3] ?? 10000);

const Spin = defineComponent("rt.Spin", { phase: f32 });
/** Moves every Spin Entity through its columns, so the load's own cost stays small. */
const spin = defineSystem({
  id: "rt.spin",
  on: Update,
  params: { q: parallelQuery([write(Transform), read(Spin)]), time: res(Time) },
  run({ q, time }) {
    const t = time.elapsed ?? 0;
    q.forEachChunk((chunk, from, to) => {
      const tc = chunk.column(Transform);
      const sc = chunk.column(Spin);
      const ta = tc.at.translation;
      const ra = tc.at.rotation;
      for (let i = from; i < to; i++) {
        const p = sc.f32[i * sc.stride] + t;
        const b = i * tc.stride;
        tc.f32[b + ta + 1] = Math.sin(p);
        tc.f32[b + ra + 2] = Math.sin(p / 2);
      }
    });
  },
});

const seedFlat = defineSystem({
  id: "rt.seedFlat",
  on: Startup,
  params: { cmd: core.world() },
  run({ cmd }) {
    for (let i = 0; i < N(); i++)
      cmd.spawn([Transform, { translation: [i % 100, 0, (i / 100) | 0] }], [Spin, { phase: i }]);
  },
});
/** Flat roots, all moving. */
export const flatPlugin = definePlugin({
  name: "rt.flat",
  requires: [TransformPlugin],
  register: [Spin, spin, seedFlat],
});

const seedTree = defineSystem({
  id: "rt.seedTree",
  on: Startup,
  params: { cmd: core.world() },
  run({ cmd }) {
    // A moving root, 3 children, each with 2 children: 10 nodes.
    for (let i = 0; i < N() / 10; i++) {
      const root = cmd.spawn([Transform, { translation: [i % 100, 0, (i / 100) | 0] }], [Spin, { phase: i }]);
      for (let k = 0; k < 3; k++) {
        const c = cmd.spawn([Transform, { translation: [k, 1, 0] }], [ChildOf, { parent: root }]);
        for (let j = 0; j < 2; j++)
          cmd.spawn([Transform, { translation: [0, 1, j] }], [ChildOf, { parent: c }]);
      }
    }
  },
});
/** 10-node trees whose roots all move. */
export const treePlugin = definePlugin({
  name: "rt.tree",
  requires: [TransformPlugin],
  register: [Spin, spin, seedTree],
});

/** N characters of 60 joints, two blended clips of T+R+S, 30 keys; each also a 128-morph face. */
const JOINTS = 60;
const targets = Array.from({ length: JOINTS }, (_, i) => core.targetId(`J${i}`));
const face = core.targetId("Face");
function clip(seed) {
  const times = Array.from({ length: 30 }, (_, k) => k / 29);
  const channels = [];
  for (let j = 0; j < JOINTS; j++) {
    channels.push({
      target: targets[j],
      path: "rotation",
      times,
      values: times.flatMap((t) => {
        const a = 0.5 * Math.sin(6.28 * t + j + seed);
        return [Math.sin(a / 2), 0, 0, Math.cos(a / 2)];
      }),
    });
    channels.push({
      target: targets[j],
      path: "translation",
      times,
      values: times.flatMap((t) => [0, 0.1 + 0.01 * Math.sin(t + seed), 0]),
    });
  }
  if (process.env.MORPH)
    channels.push({ target: face, path: "morphWeights", times, values: times.flatMap((t) => Array.from({ length: 52 }, (_, i) => Math.abs(Math.sin(t * 5 + i)))) });
  channels.sort((a, b) => a.target - b.target);
  return core.encodeAnimationClip({ channels });
}
const seedChars = defineSystem({
  id: "rt.seedChars",
  on: Startup,
  params: { assets: res(core.AssetsResource), cmd: core.world() },
  run({ assets, cmd }) {
    const clips = ["a", "b"].map((f) => assets.load(`icicle.animationClip:${f}.clip`));
    for (let i = 0; i < N(); i++) {
      const player = cmd.spawn([Transform, { translation: [i, 0, 0] }], [
        core.AnimationPlayer,
        { clip: [clips[0], clips[1], 0, 0], time: [i * 0.013, i * 0.007, 0, 0], weight: [0.6, 0.4, 0, 0] },
      ]);
      const skeleton = cmd.spawn([core.Skeleton]);
      const js = [];
      for (let j = 0; j < JOINTS; j++) {
        const parent = j === 0 ? player : js[(j - 1) >> 1];
        js.push(
          cmd.spawn(
            [Transform],
            [core.AnimationTarget, { id: targets[j] }],
            [core.Joint, { skeleton, index: j }],
            [ChildOf, { parent }],
          ),
        );
      }
      if (process.env.MORPH)
        cmd.spawn([Transform], [core.AnimationTarget, { id: face }], [core.MorphWeights], [ChildOf, { parent: js[0] }]);
    }
  },
});
export const charsPlugin = definePlugin({
  name: "rt.chars",
  requires: [core.AnimationPlugin, TransformPlugin],
  register: () => [core.memoryAssetSource("rt.clips", { "a.clip": clip(0), "b.clip": clip(1) }), seedChars],
});

/** N VRM-like models: 30 spring chains of 5 joints, 10 colliders each, the model moving. */
const seedSprings = defineSystem({
  id: "rt.seedSprings",
  on: Startup,
  params: { cmd: core.world() },
  run({ cmd }) {
    for (let i = 0; i < N(); i++) {
      const model = cmd.spawn([Transform, { translation: [i, 0, 0] }], [Spin, { phase: i }]);
      for (let c = 0; c < 10; c++)
        cmd.spawn([Transform, { translation: [0, c * 0.1, 0] }], [ChildOf, { parent: model }], [
          core.SpringCollider,
          { model, groups: 1, shape: c % 2 ? "capsule" : "sphere", tail: [0, 0.1, 0], radius: 0.05 },
        ]);
      for (let c = 0; c < 30; c++) {
        let parent = model;
        const ids = [];
        for (let j = 0; j < 6; j++) {
          const e = cmd.spawn(
            [Transform, { translation: j === 0 ? [Math.cos(c), 1.5, Math.sin(c)] : [0, -0.1, 0] }],
            [ChildOf, { parent }],
          );
          ids.push(e);
          parent = e;
        }
        for (let j = 0; j < 5; j++)
          cmd.insert(ids[j], core.SpringJoint, { next: ids[j + 1], stiffness: 1, gravityPower: 0.1, dragForce: 0.4, hitRadius: 0.02 });
        cmd.spawn([core.SpringChain, { root: ids[0], model, colliderGroups: 1 }]);
      }
    }
  },
});
export const springsPlugin = definePlugin({
  name: "rt.springs",
  requires: [core.VrmPlugin, TransformPlugin],
  register: [Spin, spin, seedSprings],
});

const render = /sprites|meshes/.test(process.argv[2] ?? "")
  ? await import(`${R}/packages/render/src/index.ts`)
  : undefined;
export const spritesPlugin =
  render &&
  definePlugin({
    name: "rt.sprites",
    requires: [render.SpritePlugin],
    register: [
      Spin,
      ...(process.env.STILL ? [] : [spin]),
      defineSystem({
        id: "rt.seedSprites",
        on: Startup,
        params: { cmd: core.world() },
        run({ cmd }) {
          for (let i = 0; i < N(); i++)
            cmd.spawn([Transform, { translation: [i % 100, 0, (i / 100) | 0] }], [Spin, { phase: i }], [
              render.Sprite,
              { size: [1, 1] },
            ]);
        },
      }),
    ],
  });

const physics = /physics/.test(process.argv[2] ?? "")
  ? { ...(await import(`${R}/packages/physics/src/index.ts`)), ...(await import(`${R}/packages/physics-jolt/src/index.ts`)) }
  : undefined;
export const physicsPlugin =
  physics &&
  definePlugin({
    name: "rt.physics",
    requires: [physics.JoltPhysicsPlugin, TransformPlugin],
    register: [
      defineSystem({
        id: "rt.seedPhysics",
        on: Startup,
        params: { cmd: core.world() },
        run({ cmd }) {
          cmd.spawn([Transform], [physics.RigidBody, { kind: "static" }], [physics.Collider, { shape: "box", halfExtents: [100, 1, 100] }]);
          for (let i = 0; i < N(); i++)
            cmd.spawn(
              [Transform, { translation: [(i % 30) * 1.2, 3 + ((i / 900) | 0) * 1.2, (((i / 30) | 0) % 30) * 1.2] }],
              [physics.RigidBody, { kind: "dynamic" }],
              [physics.Collider, { shape: "box", halfExtents: [0.5, 0.5, 0.5] }],
            );
        },
      }),
    ],
  });
