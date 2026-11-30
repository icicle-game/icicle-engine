// biome-ignore-all lint/style/noNonNullAssertion: fixtures index arrays within their lengths.

import { expect, test } from "vitest";
import {
  AnimationPlayer,
  AnimationTarget,
  encodeAnimationClip,
  MorphWeights,
  targetId,
} from "./animation.ts";
import { type App, type AppMode, createApp } from "./app.ts";
import { AssetSourceKind, memoryAssetSource } from "./asset.ts";
import { type Entity, jsonSchema, type Tuple } from "./component.ts";
import { ChildOf } from "./hierarchy.ts";
import { InspectionPlugin, serveInspection } from "./inspection.ts";
import { type AnyPlugin, definePlugin } from "./plugin.ts";
import { createInspectionClient } from "./protocol-client.ts";
import { worldHash } from "./scene.ts";
import { SpringChain, SpringCollider } from "./spring-bone.ts";
import { GlobalTransform, Transform } from "./transform.ts";
import { Expressions, LookAt, type Vrm, VrmModel, VrmPlugin, vrm } from "./vrm.ts";

/** The `#vrm` JSON the glTF Importer writes: the VRMC_ extensions, and each node's Scene Id. */
const vrmJson = (VRMC_vrm: object, nodes = ["Face"], extra: object = {}) =>
  JSON.stringify({ VRMC_vrm: { specVersion: "1.0", ...VRMC_vrm }, ...extra, nodes });

async function started(
  files: Record<string, string | Uint8Array>,
  plugins: AnyPlugin[] = [],
  mode: AppMode = "play",
): Promise<App> {
  const game = definePlugin({
    name: "game",
    build: (app) => app.add(AssetSourceKind, memoryAssetSource("game.files", files)),
  });
  const app = createApp({ plugins: [VrmPlugin, game, ...plugins], mode });
  await app.start();
  return app;
}

/** A VRM root on `file` with a Face Mesh Entity under it. */
async function face(app: App, file: string, weights: number[] = []) {
  const root = app.world.spawn([VrmModel, { vrm: app.assets.load(`icicle.vrm:${file}`) }]);
  const mesh = app.world.spawn(
    [AnimationTarget, { id: targetId("Face") }],
    [
      MorphWeights,
      { weights: Object.assign(new Array(128).fill(0), weights) as Tuple<number, 128> },
    ],
    [ChildOf, { parent: root }],
  );
  await app.assets.settled();
  return { root, mesh };
}

const morphs = (app: App, mesh: Entity, n: number) =>
  app.world.get(mesh, MorphWeights)?.weights.slice(0, n);

const bind = (index: number, weight = 1) => ({ morphTargetBinds: [{ node: 0, index, weight }] });

test.each([
  // [happy's override, happy isBinary, blink isBinary, happy, blink, blink's Morph]
  ["none", false, false, 0.6, 1, 1],
  ["block", false, false, 0, 1, 1],
  ["block", false, false, 0.6, 1, 0],
  ["block", false, false, 0.01, 0.7, 0],
  ["blend", false, false, 0.6, 1, 0.4],
  ["blend", false, false, 0.6, 0.5, 0.2],
  ["blend", false, false, 1, 1, 0],
  ["block", true, false, 0.5, 1, 1],
  ["block", true, false, 0.6, 1, 0],
  ["blend", true, false, 0.5, 0.8, 0.8],
  ["blend", true, false, 0.6, 0.8, 0],
  ["blend", false, true, 0.2, 1, 0],
  ["blend", false, true, 0, 0.6, 1],
  ["none", false, true, 0, 0.5, 0],
  ["none", false, false, 0, 1.5, 1],
] as const)(
  "happy with overrideBlink %s (isBinary %s) over blink (isBinary %s): happy %f and blink %f close the eyes by %f",
  async (override, happyBinary, blinkBinary, happy, blink, closed) => {
    const app = await started({
      "face.vrm": vrmJson({
        expressions: {
          preset: {
            happy: { ...bind(0), overrideBlink: override, isBinary: happyBinary },
            blink: { ...bind(1), isBinary: blinkBinary },
          },
        },
      }),
    });
    const { root, mesh } = await face(app, "face.vrm");
    vrm.setExpression(app.world, root, "happy", happy);
    vrm.setExpression(app.world, root, "blink", blink);
    app.step(0);

    expect(morphs(app, mesh, 2)?.[1]).toBeCloseTo(closed, 6);
  },
);

test("an override of an Expression's own kind does nothing, and overrides that blend add up to at most a full block", async () => {
  const app = await started({
    "face.vrm": vrmJson({
      expressions: {
        preset: {
          happy: { overrideMouth: "blend" },
          sad: { overrideMouth: "blend" },
          aa: { ...bind(0), overrideMouth: "block" },
          blink: { ...bind(1), overrideBlink: "block" },
        },
      },
    }),
  });
  const { root, mesh } = await face(app, "face.vrm");
  vrm.setExpression(app.world, root, "aa", 1);
  vrm.setExpression(app.world, root, "blink", 1);
  app.step(0);
  expect(morphs(app, mesh, 2)).toEqual([1, 1]);

  vrm.setExpression(app.world, root, "happy", 0.25);
  app.step(0);
  expect(morphs(app, mesh, 1)?.[0]).toBeCloseTo(0.75, 6);

  vrm.setExpression(app.world, root, "sad", 0.9);
  app.step(0);
  expect(morphs(app, mesh, 1)).toEqual([0]);
});

test("Expressions set only the Morph Targets they bind, to the sum of each bind's weight times its Expression's", async () => {
  const app = await started({
    "face.vrm": vrmJson({
      expressions: {
        preset: {
          aa: { morphTargetBinds: [{ node: 0, index: 0, weight: 0.8 }] },
          oh: {
            morphTargetBinds: [
              { node: 0, index: 0, weight: 0.5 },
              { node: 0, index: 3, weight: 1 },
            ],
          },
        },
        custom: { wink: { morphTargetBinds: [{ node: 0, index: 1, weight: 1 }] } },
      },
    }),
  });
  const { root, mesh } = await face(app, "face.vrm", [0.9, 0.9, 0.7, 0.9]);
  vrm.setExpression(app.world, root, "aa", 0.5);
  vrm.setExpression(app.world, root, "oh", 0.4);
  app.step(0);

  const [aa, wink, unbound, oh] = morphs(app, mesh, 4) as number[];
  expect(aa).toBeCloseTo(0.5 * 0.8 + 0.4 * 0.5, 6);
  expect([wink, unbound]).toEqual([0, Math.fround(0.7)]);
  expect(oh).toBeCloseTo(0.4, 6);
  expect(app.world.get(root, Expressions)?.weights[18]).toBe(0);
});

test("Expressions are evaluated after Clips, so a Clip keeps the Morph Targets no Expression binds", async () => {
  const app = await started({
    "face.vrm": vrmJson({ expressions: { preset: { aa: bind(0) } } }),
    "talk.clip": encodeAnimationClip({
      channels: [
        { target: targetId("Face"), path: "morphWeights", times: [0], values: [0.3, 0.6] },
      ],
    }),
  });
  const { root, mesh } = await face(app, "face.vrm");
  const clip = app.assets.load("icicle.animationClip:talk.clip");
  await app.assets.settled();
  app.world.insert(root, AnimationPlayer, { clip: [clip, 0, 0, 0], weight: [1, 0, 0, 0] });
  vrm.setExpression(app.world, root, "aa", 0.5);
  app.step(0);

  expect(morphs(app, mesh, 2)).toEqual([0.5, Math.fround(0.6)]);
});

const deg = (d: number) => (d * Math.PI) / 180;
/** The point `distance` away from `origin` at `yaw` and `pitch` degrees, in a space turned 180° about Y. */
const turnedAround = (origin: number[], yaw: number, pitch: number, distance = 2) => {
  const [x, y, z] = [
    Math.sin(deg(yaw)) * Math.cos(deg(pitch)),
    -Math.sin(deg(pitch)),
    Math.cos(deg(yaw)) * Math.cos(deg(pitch)),
  ];
  return [origin[0]! - x * distance, origin[1]! + y * distance, origin[2]! - z * distance];
};

/** A VRM whose Head is 1.5 m up and has two eyes, each with a Lid 1 m in front of it. */
async function headWithEyes(app: App, file: string) {
  const root = app.world.spawn(
    [VrmModel, { vrm: app.assets.load(`icicle.vrm:${file}`) }],
    [Transform, { rotation: [0, 1, 0, 0] }],
  );
  const node = (name: string, parent: Entity, translation = [0, 0, 0]) =>
    app.world.spawn(
      [Transform, { translation: translation as [number, number, number] }],
      [AnimationTarget, { id: targetId(name) }],
      [ChildOf, { parent }],
    );
  const head = node("Head", root, [0, 1.5, 0]);
  const leftEye = node("Head/LeftEye", head, [0.03, 0.06, 0]);
  const rightEye = node("Head/RightEye", head, [-0.03, 0.06, 0]);
  const lid = node("Head/LeftEye/Lid", leftEye, [0, 0, 1]);
  await app.assets.settled();
  return { root, head, leftEye, rightEye, lid };
}

const humanoid = {
  humanBones: { head: { node: 1 }, leftEye: { node: 2 }, rightEye: { node: 3 } },
};
const eyeNodes = ["Face", "Head", "Head/LeftEye", "Head/RightEye"];

test.each([
  // [yaw, pitch, lookUp, lookDown, lookLeft, lookRight]
  [30, -20, 0.2, 0, 0.5, 0],
  [-90, 45, 0, 0.7, 0, 1],
])(
  "an expression Look At at yaw %f° and pitch %f° writes lookUp %f, lookDown %f, lookLeft %f and lookRight %f through the range maps",
  async (yaw, pitch, up, down, left, right) => {
    const app = await started({
      "face.vrm": vrmJson(
        {
          humanoid,
          lookAt: {
            type: "expression",
            offsetFromHeadBone: [0, 0.06, 0],
            rangeMapHorizontalInner: { inputMaxValue: 10, outputScale: 0.1 },
            rangeMapHorizontalOuter: { inputMaxValue: 60, outputScale: 1 },
            rangeMapVerticalDown: { inputMaxValue: 0, outputScale: 0.7 },
            rangeMapVerticalUp: { inputMaxValue: 90, outputScale: 0.9 },
          },
        },
        eyeNodes,
      ),
    });
    const { root } = await headWithEyes(app, "face.vrm");
    const point = turnedAround([0, 1.56, 0], yaw, pitch) as [number, number, number];
    app.world.insert(root, LookAt, { mode: "point", point });
    app.step(0);

    const weights = app.world.get(root, Expressions)?.weights.slice(13, 17) as number[];
    [up, down, left, right].forEach((w, i) => {
      expect(weights[i]).toBeCloseTo(w, 5);
    });
  },
);

test("a bone Look At turns each eye Joint by its own range maps, and the eyes' subtrees follow in the same Step", async () => {
  const app = await started({
    "face.vrm": vrmJson(
      {
        humanoid,
        lookAt: {
          type: "bone",
          offsetFromHeadBone: [0, 0.06, 0],
          rangeMapHorizontalInner: { inputMaxValue: 90, outputScale: 9 },
          rangeMapHorizontalOuter: { inputMaxValue: 90, outputScale: 15 },
          rangeMapVerticalDown: { inputMaxValue: 90, outputScale: 18 },
          rangeMapVerticalUp: { inputMaxValue: 90, outputScale: 30 },
        },
      },
      eyeNodes,
    ),
  });
  const { root, leftEye, rightEye, lid } = await headWithEyes(app, "face.vrm");
  const target = app.world.spawn([
    Transform,
    { translation: turnedAround([0, 1.56, 0], 30, 10) as [number, number, number] },
  ]);
  app.world.insert(root, LookAt, { mode: "entity", target });
  app.step(0);

  /** The eye's +Z in model space; the model is turned 180° about Y. */
  const forward = (e: Entity) => {
    const m = app.world.get(e, GlobalTransform)?.matrix as number[];
    return [-m[2]!, m[6]!, -m[10]!];
  };
  /** Model-space +Z turned by `yaw` about Y after `pitch` about X, as the VRM 1.0 eye rotation is. */
  const turned = (yaw: number, pitch: number) => [
    Math.sin(deg(yaw)) * Math.cos(deg(pitch)),
    -Math.sin(deg(pitch)),
    Math.cos(deg(yaw)) * Math.cos(deg(pitch)),
  ];
  const close = (actual: number[], expected: number[]) =>
    expected.forEach((v, i) => {
      expect(actual[i]).toBeCloseTo(v, 5);
    });
  // Looking left: outward for the left eye, inward for the right; looking down for both.
  close(forward(leftEye), turned(5, 2));
  close(forward(rightEye), turned(3, 2));
  const eye = app.world.get(leftEye, GlobalTransform)?.matrix as number[];
  const lidAt = app.world.get(lid, GlobalTransform)?.matrix as number[];
  close(
    [lidAt[3]! - eye[3]!, lidAt[7]! - eye[7]!, lidAt[11]! - eye[11]!],
    [-forward(leftEye)[0]!, forward(leftEye)[1]!, -forward(leftEye)[2]!],
  );
  expect(app.world.get(root, Expressions)?.weights.slice(13, 17)).toEqual([0, 0, 0, 0]);
});

test("each Expression weight is from 0 to 1, edited with a slider", () => {
  expect(jsonSchema(Expressions).properties).toMatchObject({
    weights: {
      items: { minimum: 0, maximum: 1, "x-icicle": { slider: { min: 0, max: 1 } } },
      "x-icicle": { animatable: true },
    },
  });
});

test("an agent writes Expression weights and the Look At target with world.apply, reads the result with world.query, and asset.info lists the Expressions", async () => {
  const app = await started(
    {
      "face.vrm": vrmJson(
        {
          humanoid,
          lookAt: { type: "bone", rangeMapHorizontalOuter: { inputMaxValue: 90, outputScale: 90 } },
          expressions: { preset: { blink: bind(1) }, custom: { wink: bind(2) } },
        },
        eyeNodes,
      ),
    },
    [InspectionPlugin],
  );
  const client = createInspectionClient(serveInspection(app));
  const { root, leftEye } = await headWithEyes(app, "face.vrm");
  const mesh = app.world.spawn(
    [AnimationTarget, { id: targetId("Face") }],
    [MorphWeights],
    [ChildOf, { parent: root }],
  );
  const weights = new Array(128).fill(0);
  weights[10] = 1;
  weights[18] = 0.5;
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "camera",
        components: { "icicle.Transform": { translation: [-10, 1.5, 0] } },
      },
      {
        op: "insert",
        entity: root,
        components: {
          "icicle.vrm.Expressions": { weights },
          "icicle.vrm.LookAt": { mode: "entity", target: "camera" },
        },
      },
    ],
  });
  app.step(0);

  const { entities } = await client.call("world.query", {
    with: ["icicle.MorphWeights"],
    select: ["icicle.MorphWeights"],
  });
  const morph = entities.find((e) => e.entity === mesh)?.components["icicle.MorphWeights"] as {
    weights: number[];
  };
  expect(morph.weights.slice(0, 3)).toEqual([0, 1, 0.5]);
  // The camera is 90° to the model's left, as the model is turned around.
  const { entities: eyes } = await client.call("world.query", {
    with: ["icicle.AnimationTarget"],
    select: ["icicle.Transform"],
  });
  const eye = eyes.find((e) => e.entity === leftEye)?.components["icicle.Transform"] as {
    rotation: number[];
  };
  [0, Math.SQRT1_2, 0, Math.SQRT1_2].forEach((v, i) => {
    expect(eye.rotation[i]).toBeCloseTo(v, 5);
  });
  expect(await client.call("asset.info", { ref: "icicle.vrm:face.vrm" })).toMatchObject({
    state: "ready",
    details: {
      expressions: expect.arrayContaining(["happy", "blink", "neutral", "wink"]),
      humanoid: { head: targetId("Head"), leftEye: targetId("Head/LeftEye") },
      lookAt: { type: "bone" },
    },
  });
  const { details } = await client.call("asset.info", { ref: "icicle.vrm:face.vrm" });
  expect((details as { expressions: string[] }).expressions.indexOf("wink")).toBe(18);
});

test("a custom Expression may be named like a property every object inherits", async () => {
  const expressions = { custom: { constructor: { ...bind(2), isBinary: true } } };
  const app = await started({ "face.vrm": vrmJson({ expressions }) });
  const h = app.assets.load("icicle.vrm:face.vrm");
  await app.assets.settled();
  app.step(0);
  expect((app.assets.get(h) as Vrm).expressions.at(-1)).toMatchObject({
    name: "constructor",
    isBinary: true,
    morphTargetBinds: [{ index: 2 }],
  });
});

test("the Spring Bone definitions name nodes by Target Id, and unknown nodes by null", async () => {
  const app = await started({
    "hair.vrm": vrmJson({}, ["Head", "Head/Hair", "Head/Hair/Tip"], {
      VRMC_springBone: {
        specVersion: "1.0",
        colliders: [{ node: 0, shape: { sphere: { radius: 0.1 } } }],
        colliderGroups: [{ colliders: [0] }],
        springs: [
          {
            joints: [{ node: 1, stiffness: 0.5 }, { node: 2 }, { node: 9 }],
            colliderGroups: [0],
            center: 0,
          },
        ],
      },
    }),
  });
  const h = app.assets.load("icicle.vrm:hair.vrm");
  await app.assets.settled();
  app.step(0);

  expect(app.assets.get(h)).toMatchObject({
    springBone: {
      colliders: [{ node: targetId("Head"), shape: { sphere: { radius: 0.1 } } }],
      colliderGroups: [{ colliders: [0] }],
      springs: [
        {
          joints: [
            { node: targetId("Head/Hair"), stiffness: 0.5 },
            { node: targetId("Head/Hair/Tip") },
            { node: null },
          ],
          colliderGroups: [0],
          center: targetId("Head"),
        },
      ],
    },
  });
});

test("collider groups past the 32nd are warned about and left out of the Spring Bone masks", async () => {
  const colliderGroups = Array.from({ length: 35 }, () => ({ colliders: [] as number[] }));
  colliderGroups[1]!.colliders.push(0);
  colliderGroups[34]!.colliders.push(0);
  const app = await started({
    "hair.vrm": vrmJson({}, ["Head", "Head/Hair"], {
      VRMC_springBone: {
        specVersion: "1.0",
        colliders: [{ node: 0, shape: { sphere: { radius: 0.1 } } }],
        colliderGroups,
        springs: [{ joints: [{ node: 0 }, { node: 1 }], colliderGroups: [1, 34] }],
      },
    }),
  });
  const h = app.assets.load("icicle.vrm:hair.vrm");
  const root = app.world.spawn([VrmModel, { vrm: h }]);
  const head = app.world.spawn(
    [AnimationTarget, { id: targetId("Head") }],
    [Transform],
    [ChildOf, { parent: root }],
  );
  app.world.spawn(
    [AnimationTarget, { id: targetId("Head/Hair") }],
    [Transform, { translation: [0, 0, 0.1] }],
    [ChildOf, { parent: head }],
  );
  await app.assets.settled();
  app.step(0);

  expect(app.assets.info(h).warnings).toEqual([
    "35 Spring Bone collider groups; springs collide with the first 32 only.",
  ]);
  expect(app.world.get(head, SpringChain)?.colliderGroups).toBe(0b10);
  const groups = app.world.children(head).map((e) => app.world.get(e, SpringCollider)?.groups);
  expect(groups).toContain(0b10);
});

test("a VRM whose springs share a Joint gets its later chain disabled, logged once over many Steps", async () => {
  const app = await started({
    "hair.vrm": vrmJson({}, ["Head", "Head/Hair", "Head/Hair/Tip"], {
      VRMC_springBone: {
        specVersion: "1.0",
        springs: [
          { joints: [{ node: 0 }, { node: 1 }, { node: 2 }] },
          { joints: [{ node: 1 }, { node: 2 }] },
        ],
      },
    }),
  });
  const root = app.world.spawn([VrmModel, { vrm: app.assets.load("icicle.vrm:hair.vrm") }]);
  const nodes: Entity[] = [];
  for (const path of ["Head", "Head/Hair", "Head/Hair/Tip"]) {
    const node = app.world.spawn(
      [AnimationTarget, { id: targetId(path) }],
      [Transform, { translation: [0, 0, 0.1] }],
      [ChildOf, { parent: nodes.at(-1) ?? root }],
    );
    nodes.push(node);
  }
  const [head, hair] = nodes;
  await app.assets.settled();
  for (let i = 0; i < 10; i++) app.step(1 / 60);

  expect([head, hair].map((e) => app.world.get(e!, SpringChain)?.status)).toEqual([
    "active",
    "duplicate",
  ]);
  expect(app.log.read({ level: "warn" }).records).toHaveLength(1);
});

test("Material color and texture transform binds name their Material by reference; binds of unknown ones are left out with a warning", async () => {
  const happy = {
    materialColorBinds: [
      { material: 1, type: "color", targetValue: [1, 0.5, 0.5, 1] },
      { material: 0, type: "rimColor", targetValue: [1, 0, 0, 0] },
      { material: 7, type: "color", targetValue: [0, 0, 0, 1] },
      { material: 0, type: "glow", targetValue: [0, 0, 0, 1] },
    ],
    textureTransformBinds: [
      { material: 0, offset: [0.5, 0] },
      { material: 1, scale: [2, 3], offset: [0.25, -1] },
      { material: 9, scale: [2, 2] },
    ],
  };
  const app = await started({
    "face.vrm": vrmJson({ expressions: { preset: { happy } } }, ["Face"], {
      materials: [
        "icicle.material:face.vrm#material/Eyes",
        "icicle.material:face.vrm#material/Skin",
      ],
    }),
  });
  const h = app.assets.load("icicle.vrm:face.vrm");
  await app.assets.settled();
  app.step(0);

  expect((app.assets.get(h) as Vrm).expressions[0]?.materialColorBinds).toEqual([
    {
      material: "icicle.material:face.vrm#material/Skin",
      type: "color",
      targetValue: [1, 0.5, 0.5, 1],
    },
    {
      material: "icicle.material:face.vrm#material/Eyes",
      type: "rimColor",
      targetValue: [1, 0, 0, 0],
    },
  ]);
  // Left-out scale and offset take VRM 1.0's defaults, which leave the texture as it is.
  expect((app.assets.get(h) as Vrm).expressions[0]?.textureTransformBinds).toEqual([
    { material: "icicle.material:face.vrm#material/Eyes", scale: [1, 1], offset: [0.5, 0] },
    { material: "icicle.material:face.vrm#material/Skin", scale: [2, 3], offset: [0.25, -1] },
  ]);
  expect(app.assets.info(h).warnings).toEqual([
    'Expression "happy" binds a color of material 7, which is not imported; ignored.',
    'Expression "happy" binds a "glow" of material 0, which VRM 1.0 does not define; ignored.',
    'Expression "happy" binds a texture transform of material 9, which is not imported; ignored.',
  ]);
});

test("in Edit Mode, Steps leave Expressions and Look At unevaluated, so the World Hash holds", async () => {
  const app = await started(
    {
      "face.vrm": vrmJson(
        { humanoid, lookAt: { type: "expression" }, expressions: { preset: { blink: bind(1) } } },
        eyeNodes,
      ),
    },
    [],
    "edit",
  );
  const { root, mesh } = await face(app, "face.vrm", [0, 0.3]);
  app.world.spawn(
    [AnimationTarget, { id: targetId("Head") }],
    [Transform],
    [ChildOf, { parent: root }],
  );
  app.world.insert(root, LookAt, { mode: "point", point: [5, 0, 5] });
  vrm.setExpression(app.world, root, "blink", 1);
  app.step(0);
  const before = worldHash(app.world).hash;

  for (let i = 0; i < 100; i++) app.step(1 / 60);
  expect(worldHash(app.world).hash).toBe(before);
  expect(morphs(app, mesh, 2)).toEqual([0, Math.fround(0.3)]);
  expect(app.world.get(root, Expressions)?.weights.slice(13, 17)).toEqual([0, 0, 0, 0]);
});
