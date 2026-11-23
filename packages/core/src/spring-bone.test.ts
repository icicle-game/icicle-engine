// biome-ignore-all lint/style/noNonNullAssertion: fixtures index arrays within their lengths.

import { expect, test } from "vitest";
import { type App, createApp } from "./app.ts";
import type { Entity } from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { worldHash } from "./scene.ts";
import { PostUpdate } from "./schedule.ts";
import { SpringChain, SpringCollider, SpringJoint } from "./spring-bone.ts";
import { GlobalTransform, globalMatrix, Transform } from "./transform.ts";
import { VrmPlugin } from "./vrm.ts";

async function started(): Promise<App> {
  const app = createApp({ plugins: [VrmPlugin], mode: "play" });
  await app.start();
  return app;
}

type JointParams = Record<string, number>;
function spawnJoint(app: App, parent: Entity, at: number[], params: object): Entity {
  return app.world.spawn(
    [Transform, { translation: at as [number, number, number] }],
    [SpringJoint, params],
    [ChildOf, { parent }],
  );
}

/**
 * A model root with a head 1 m up and a chain of `joints` Joints from it, each 0.5 m long along +X;
 * the last Joint's next is a plain tip Entity.
 */
function hair(
  app: App,
  {
    joints = 1,
    joint = {},
    chain = {},
  }: { joints?: number; joint?: JointParams; chain?: object } = {},
) {
  const { world } = app;
  const model = world.spawn([Transform]);
  const head = world.spawn([Transform, { translation: [0, 1, 0] }], [ChildOf, { parent: model }]);
  const chainJoints: Entity[] = [];
  let parent = head;
  for (let i = 0; i < joints; i++) {
    parent = spawnJoint(app, parent, i === 0 ? [0, 0, 0] : [0.5, 0, 0], {
      gravityPower: 1,
      dragForce: 0.5,
      ...joint,
    });
    chainJoints.push(parent);
  }
  const tip = world.spawn([Transform, { translation: [0.5, 0, 0] }], [ChildOf, { parent }]);
  [...chainJoints, tip].forEach((j, i) => {
    const prev = chainJoints[i - 1];
    if (prev !== undefined) {
      world.insert(prev, SpringJoint, { ...world.get(prev, SpringJoint)!, next: j });
    }
  });
  const spring = world.spawn([
    SpringChain,
    { root: chainJoints[0]!, model, colliderGroups: 1, ...chain },
  ]);
  return { model, head, joints: chainJoints, tip, spring };
}

const position = (app: App, e: Entity) => {
  const m = app.world.get(e, GlobalTransform)!.matrix;
  return [m[3]!, m[7]!, m[11]!];
};
const steps = (app: App, n: number, dt = 1 / 60) => {
  for (let i = 0; i < n; i++) app.step(dt);
};
const close = (actual: readonly number[], expected: readonly number[], digits = 3) =>
  expected.forEach((v, i) => {
    expect(actual[i]).toBeCloseTo(v, digits);
  });

test("a chain under gravity with no stiffness swings down from level and settles hanging straight down", async () => {
  const app = await started();
  const { joints, tip } = hair(app, { joints: 2 });
  app.step(1 / 60);
  // One Step in, it has barely left level.
  expect(position(app, tip)[0]).toBeGreaterThan(0.9);

  steps(app, 600);
  close(position(app, joints[1]!), [0, 0.5, 0]);
  close(position(app, tip), [0, 0, 0]);
  const settled = position(app, tip);
  steps(app, 60);
  close(position(app, tip), settled, 5);
});

test("stiffness pulls a chain back toward its rest direction against gravity", async () => {
  const app = await started();
  const { tip } = hair(app, { joint: { stiffness: 2 } });
  steps(app, 600);
  const [x, y] = position(app, tip);
  expect(x).toBeGreaterThan(0.3);
  expect(y).toBeLessThan(1);
});

// The collider sits where the tail would hang, 0.5 m below the head; a capsule runs through it along Z.
test.each([
  ["sphere", "its model", 1, true],
  ["capsule", "its model", 1, true],
  ["sphere", "its model", 2, false],
  ["sphere", "another model", 1, false],
] as const)(
  "a %s collider of %s in groups %i pushes the tail out: %s",
  async (shape, owner, groups, pushed) => {
    const app = await started();
    const { model, tip } = hair(app, { joint: { hitRadius: 0.05 } });
    const other = app.world.spawn([Transform]);
    const holder = app.world.spawn(
      [Transform, { translation: [0, 0.5, 0] }],
      [ChildOf, { parent: model }],
    );
    app.world.insert(holder, SpringCollider, {
      model: owner === "its model" ? model : other,
      groups,
      shape,
      radius: 0.2,
      ...(shape === "capsule" && { offset: [0, 0, -1], tail: [0, 0, 1] }),
    });
    steps(app, 600);
    const [x, y, z] = position(app, tip);
    expect(z).toBeCloseTo(0, 5);
    const gap = Math.hypot(x!, y! - 0.5);
    if (pushed) expect(gap).toBeGreaterThan(0.24);
    else expect(gap).toBeLessThan(0.01);
  },
);

test.each([
  [true, 0],
  [false, -0.1],
])(
  "with the model as center (%s), moving the model carries the hanging tail along (x offset under %f)",
  async (centered, below) => {
    const app = await started();
    const h = hair(app, {});
    if (centered) {
      const chain = app.world.get(h.spring, SpringChain)!;
      app.world.insert(h.spring, SpringChain, { ...chain, space: "center", center: h.model });
    }
    steps(app, 600);
    app.world.insert(h.model, Transform, { translation: [3, 0, 0] });
    app.step(1 / 60);
    const [x] = position(app, h.tip);
    if (centered) expect(x! - 3).toBeCloseTo(0, 3);
    else expect(x! - 3).toBeLessThan(below);
  },
);

test("Steps of the same dts reach the same World Hash, a Step of 1/20 s moves like three of 1/60 s, and a Step of 0 moves nothing", async () => {
  const run = async (dts: number[]) => {
    const app = await started();
    const { tip, joints } = hair(app, { joints: 2, joint: { stiffness: 0.5 } });
    for (const dt of dts) app.step(dt);
    return { app, tip, joints, hash: worldHash(app.world).hash };
  };
  const pose = ({ app, joints }: { app: App; joints: Entity[] }) =>
    joints.map((j) => [app.world.get(j, SpringJoint), app.world.get(j, Transform)]);
  const dts = [1 / 60, 1 / 30, 0.01, 1 / 144, 0.05, 1 / 60];
  const [a, b] = [await run(dts), await run(dts)];
  expect(a.hash).toBe(b.hash);
  expect(a.hash).not.toBe((await run([])).hash);

  const [one, three] = [await run([1 / 20]), await run([1 / 60, 1 / 60, 1 / 60])];
  close(position(one.app, one.tip), position(three.app, three.tip), 4);

  // Mid-swing, so a Step that moved anything would change the Joints.
  const before = pose(a);
  a.app.step(0);
  expect(pose(a)).toEqual(before);
});

test("a chain with a Joint of an earlier chain, or under one, is disabled and logged once, and the earlier chain still swings", async () => {
  const app = await started();
  const { world } = app;
  const { joints, tip, spring } = hair(app, { joints: 2 });
  const shared = world.spawn([SpringChain, { root: joints[1]!, colliderGroups: 1 }]);
  const ribbon = spawnJoint(app, tip, [0, 0, 0], { gravityPower: 1 });
  const ribbonTip = world.spawn(
    [Transform, { translation: [0, 0, 0.5] }],
    [ChildOf, { parent: ribbon }],
  );
  world.insert(ribbon, SpringJoint, { ...world.get(ribbon, SpringJoint)!, next: ribbonTip });
  const nested = world.spawn([SpringChain, { root: ribbon, colliderGroups: 1 }]);
  steps(app, 3);

  expect([spring, shared, nested].map((c) => world.get(c, SpringChain)!.status)).toEqual([
    "active",
    "duplicate",
    "nested",
  ]);
  expect(app.log.read({ level: "warn" }).records.map((r) => [r.source, r.msg, r.data])).toEqual([
    [
      "icicle.vrm.springBone.prepare",
      `Spring chain ${shared} shares Joint ${joints[1]} with chain ${spring}; it is disabled.`,
      { chain: shared, joint: joints[1]!, other: spring },
    ],
    [
      "icicle.vrm.springBone.prepare",
      `Spring chain ${nested} starts under Joint ${joints[1]} of chain ${spring}; it is disabled.`,
      { chain: nested, joint: joints[1]!, other: spring },
    ],
  ]);
  expect(position(app, tip)[1]).toBeLessThan(1);
  // The nested chain rides along unsimulated.
  expect(world.get(ribbon, Transform)!.rotation).toEqual([0, 0, 0, 1]);
});

test("a chain stops and warns at a tail outside the Joint's subtree, then resumes after reparenting", async () => {
  const app = await started();
  const { world } = app;
  const {
    head,
    joints: [, joint],
    tip,
    spring,
  } = hair(app, { joints: 2 });
  world.insert(tip, ChildOf, { parent: head });
  steps(app, 3);

  expect(
    app.log.read({ level: "warn", source: "icicle.vrm.springBone.prepare" }).records,
  ).toMatchObject([{ data: { chain: spring, joint, target: tip } }]);
  expect(world.get(spring, SpringChain)!.status).toBe("invalid");
  expect(position(app, joint!)[1]).toBeLessThan(1);
  expect(position(app, tip)).toEqual([0.5, 1, 0]);

  world.insert(tip, ChildOf, { parent: joint! });
  steps(app, 3);
  expect(world.get(spring, SpringChain)!.status).toBe("active");
  expect(world.get(joint!, Transform)!.rotation).not.toEqual([0, 0, 0, 1]);
});

test("an accessory under a chain Joint follows the Joint in the same Step", async () => {
  const app = await started();
  const { head, joints } = hair(app, { joints: 2 });
  const bow = app.world.spawn(
    [Transform, { translation: [0.1, 0.2, 0] }],
    [ChildOf, { parent: joints[1]! }],
  );
  steps(app, 10);
  // From the Transforms Spring Bone just wrote, not from last Step's propagation.
  const expected = [joints[0]!, joints[1]!, bow].reduce(
    (m, e) => globalMatrix(app.world.get(e, Transform)!, m),
    app.world.get(head, GlobalTransform)!.matrix as readonly number[],
  );
  close(app.world.get(bow, GlobalTransform)!.matrix, expected, 5);
  expect(position(app, bow)[1]).toBeLessThan(1);
});

test("Spring Bone runs in icicle.pose after Look At, sliced by chain", async () => {
  const app = await started();
  const post = app.scheduleReport().schedules.find((s) => s.id === PostUpdate)!;
  const at = (id: string) => post.systems.findIndex((s) => s.id === id);
  expect(at("icicle.vrm.lookAt")).toBeLessThan(at("icicle.vrm.springBone.prepare"));
  expect(at("icicle.vrm.springBone.prepare")).toBeLessThan(at("icicle.vrm.springBone"));
  expect(post.systems[at("icicle.vrm.springBone")]).toMatchObject({ parallel: "chains" });
});
