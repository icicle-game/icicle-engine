// biome-ignore-all lint/style/noNonNullAssertion: fixtures index arrays within their lengths.
// biome-ignore-all lint/suspicious/noExplicitAny: fixtures patch raw glTF JSON.

import { Document, Format, type TypedArray, WebIO } from "@gltf-transform/core";
import {
  createApp,
  createInspectionClient,
  definePlugin,
  InspectionPlugin,
  importAsset,
  memoryAssetSource,
  type Optional,
  serveInspection,
  targetId,
} from "@icicle-engine/core";
import {
  type BakedMesh,
  decodeBakedMesh,
  decodeBakedTexture,
  decodeMeshPage,
  MeshRendererPlugin,
  RenderAssetsPlugin,
  ToonPlugin,
} from "@icicle-engine/render";
import { encode as encodePng } from "fast-png";
import { describe, expect, test } from "vitest";
import { gltfImporter } from "./gltf-importer.ts";
import { ImportersPlugin } from "./importers-plugin.ts";
import { gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper } from "./material-mappers.ts";

const mappers = [gltfPbrMapper, gltfUnlitMapper, vrmMToonMapper];
const utf8 = (s: string) => new TextEncoder().encode(s);
const text = (bytes: Optional<Uint8Array>) => new TextDecoder().decode(bytes);
const json = (bytes: Optional<Uint8Array>) => JSON.parse(text(bytes));
const png = (gray: number) =>
  encodePng({ width: 2, height: 2, data: new Uint8Array(16).fill(gray), channels: 4 });

/** A GLB of the document, its JSON patched first, as a VRM's extensions must be. */
async function glb(doc: Document, patch: (json: any) => void = () => {}): Promise<Uint8Array> {
  const { json, resources } = await new WebIO().writeJSON(doc, { format: Format.GLB });
  patch(json);
  const pad = (b: Uint8Array, fill: number) => {
    const out = new Uint8Array(Math.ceil(b.length / 4) * 4).fill(fill);
    out.set(b);
    return out;
  };
  const head = pad(utf8(JSON.stringify(json)), 0x20);
  const bin = pad(Object.values(resources)[0] ?? new Uint8Array(), 0);
  const out = new Uint8Array(20 + head.length + (bin.length > 0 ? 8 + bin.length : 0));
  const view = new DataView(out.buffer);
  view.setUint32(0, 0x46546c67, true);
  view.setUint32(4, 2, true);
  view.setUint32(8, out.length, true);
  view.setUint32(12, head.length, true);
  view.setUint32(16, 0x4e4f534a, true);
  out.set(head, 20);
  if (bin.length > 0) {
    view.setUint32(20 + head.length, bin.length, true);
    view.setUint32(24 + head.length, 0x004e4942, true);
    out.set(bin, 28 + head.length);
  }
  return out;
}

const run = (files: Record<string, Uint8Array | string>, path: string) =>
  importAsset(gltfImporter, path, memoryAssetSource("t", files).read, mappers);

function accessor(
  doc: Document,
  type: "SCALAR" | "VEC2" | "VEC3" | "VEC4" | "MAT4",
  array: TypedArray,
) {
  return doc
    .createAccessor()
    .setType(type)
    .setArray(array)
    .setBuffer(doc.getRoot().listBuffers()[0]!);
}

/** Two skinned triangles under one rig; the first palette reverses the scene's joint order. */
function skinnedRig() {
  const doc = new Document();
  doc.createBuffer();
  const root = doc.createNode("Rig");
  const hips = doc.createNode("Hips");
  const spine = doc.createNode("Spine");
  root.addChild(hips.addChild(spine));
  const bodySkin = doc.createSkin().addJoint(spine).addJoint(hips);
  const coatSkin = doc.createSkin().addJoint(hips);
  const makeMesh = (name: string, joint: number) =>
    doc.createMesh(name).addPrimitive(
      doc
        .createPrimitive()
        .setAttribute(
          "POSITION",
          accessor(doc, "VEC3", new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0])),
        )
        .setAttribute(
          "JOINTS_0",
          accessor(doc, "VEC4", Uint16Array.from([joint, 0, 0, 0, joint, 0, 0, 0, joint, 0, 0, 0])),
        )
        .setAttribute(
          "WEIGHTS_0",
          accessor(doc, "VEC4", Float32Array.from([1, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0])),
        ),
    );
  const body = doc.createNode("Body").setMesh(makeMesh("Body", 1)).setSkin(bodySkin);
  const coat = doc.createNode("Coat").setMesh(makeMesh("Coat", 0)).setSkin(coatSkin);
  root.addChild(body).addChild(coat);
  doc.createScene().addChild(root);
  return { doc, hips, spine, body, coat };
}

test("two imported skinned Meshes share a Skeleton whose Joints have Scene Ids", async () => {
  const files = { "rig.glb": await glb(skinnedRig().doc) };
  const first = await run(files, "rig.glb");
  const second = await run(files, "rig.glb");
  expect(second.assets).toEqual(first.assets);
  const body = decodeBakedMesh(first.assets["mesh/Body"]!);
  const coat = decodeBakedMesh(first.assets["mesh/Coat"]!);
  const identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
  expect(body.skin).toMatchObject({
    skeletonIndices: Uint32Array.of(1, 0),
    inverseBindMatrices: Float32Array.of(...identity, ...identity),
  });
  expect(coat.skin).toMatchObject({
    skeletonIndices: Uint32Array.of(0),
    inverseBindMatrices: Float32Array.of(...identity),
  });

  const game = definePlugin({
    name: "test.rig",
    requires: [ImportersPlugin, InspectionPlugin, MeshRendererPlugin],
    register: [memoryAssetSource("test.files", files)],
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "hero",
        components: { "icicle.SceneInstance": { scene: "icicle.scene:rig.glb#scene" } },
      },
    ],
  });
  await app.assets.settled();
  app.step(0);
  const { entities: skeletons } = await client.call("world.query", { with: ["icicle.Skeleton"] });
  expect(skeletons).toHaveLength(1);
  const skeleton = skeletons[0]!.entity;
  const { entities: joints } = await client.call("world.query", { with: ["icicle.Joint"] });
  expect(joints).toMatchObject([
    { sceneId: "hero/Rig/Hips", components: { "icicle.Joint": { skeleton, index: 0 } } },
    { sceneId: "hero/Rig/Hips/Spine", components: { "icicle.Joint": { skeleton, index: 1 } } },
  ]);
  const { entities: skins } = await client.call("world.query", { with: ["icicle.SkinnedMesh"] });
  expect(skins).toMatchObject([
    { sceneId: "hero/Rig/Body", components: { "icicle.SkinnedMesh": { skeleton } } },
    { sceneId: "hero/Rig/Coat", components: { "icicle.SkinnedMesh": { skeleton } } },
  ]);
});

test("two instances of the same glTF Mesh get the palette of their own Skin", async () => {
  const { doc, body, coat, spine } = skinnedRig();
  coat.setMesh(body.getMesh()).getSkin()!.addJoint(spine);
  const inverseBind = Float32Array.of(
    1,
    0,
    0,
    0,
    0,
    1,
    0,
    0,
    0,
    0,
    1,
    0,
    2,
    3,
    4,
    1,
    1,
    0,
    0,
    0,
    0,
    1,
    0,
    0,
    0,
    0,
    1,
    0,
    5,
    6,
    7,
    1,
  );
  coat.getSkin()!.setInverseBindMatrices(accessor(doc, "MAT4", inverseBind));
  const files = { "rig.glb": await glb(doc) };
  const result = await run(files, "rig.glb");
  expect((await run(files, "rig.glb")).assets).toEqual(result.assets);
  const entities = json(result.assets.scene).entities;
  const meshOf = (id: string) => {
    const entity = entities.find((e: { id: string }) => e.id === id);
    const subAsset = entity.components["icicle.MeshRenderer"].mesh.split("#")[1];
    return decodeBakedMesh(result.assets[subAsset]!);
  };
  expect(meshOf("Rig/Body").skin?.skeletonIndices).toEqual(Uint32Array.of(1, 0));
  expect(meshOf("Rig/Coat").skin).toMatchObject({
    skeletonIndices: Uint32Array.of(0, 1),
    inverseBindMatrices: inverseBind,
  });
});

test("asset.file and asset.info expose an imported Clip with each Channel's Target Id and Scene path", async () => {
  const { doc, hips } = skinnedRig();
  const times = accessor(doc, "SCALAR", Float32Array.of(0, 2));
  const sampler = doc
    .createAnimationSampler()
    .setInput(times)
    .setOutput(accessor(doc, "VEC3", Float32Array.of(0, 0, 0, 2, 0, 0)));
  const rotations = accessor(doc, "VEC4", Int16Array.of(0, 0, 0, 32767)).setNormalized(true);
  const rotate = doc
    .createAnimationSampler()
    .setInterpolation("STEP")
    .setInput(accessor(doc, "SCALAR", Float32Array.of(0)))
    .setOutput(rotations);
  doc
    .createAnimation("Walk")
    .addSampler(sampler)
    .addSampler(rotate)
    .addChannel(
      doc
        .createAnimationChannel()
        .setTargetNode(hips)
        .setTargetPath("translation")
        .setSampler(sampler),
    )
    .addChannel(
      doc.createAnimationChannel().setTargetNode(hips).setTargetPath("rotation").setSampler(rotate),
    );
  const files = { "rig.glb": await glb(doc) };
  const imported = await run(files, "rig.glb");
  expect((await run(files, "rig.glb")).assets).toEqual(imported.assets);
  const hipsId = 1158857620;
  expect(json(imported.assets.scene).entities).toContainEqual(
    expect.objectContaining({
      id: "Rig/Hips",
      components: expect.objectContaining({
        "icicle.AnimationTarget": { player: null, id: hipsId },
      }),
    }),
  );

  const game = definePlugin({
    name: "test.clip",
    requires: [ImportersPlugin, InspectionPlugin, MeshRendererPlugin],
    register: [memoryAssetSource("test.files", files)],
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const path = "rig.glb#animation/Walk";
  const ref = `icicle.animationClip:${path}`;
  const handle = app.assets.load(ref);
  await app.assets.settled();
  app.step(0);
  const client = createInspectionClient(serveInspection(app));
  expect((await client.call("asset.file", { path: "rig.glb" })).assets).toContainEqual({
    ref,
    path,
    kind: "icicle.animationClip",
    state: "ready",
  });
  expect(await client.call("asset.info", { ref })).toMatchObject({
    state: "ready",
    details: {
      duration: 2,
      targetPaths: { [hipsId]: "Rig/Hips" },
      channels: [
        {
          target: hipsId,
          path: "rotation",
          interpolation: "step",
          keys: 1,
          targetPath: "Rig/Hips",
        },
        {
          target: hipsId,
          path: "translation",
          interpolation: "linear",
          keys: 2,
          targetPath: "Rig/Hips",
        },
      ],
    },
  });
  expect(app.assets.get(handle)).toMatchObject({
    channels: [
      { values: Float32Array.of(0, 0, 0, 1) },
      { values: Float32Array.of(0, 0, 0, 2, 0, 0) },
    ],
  });
});

test("colliding Target Ids reject the import with both Scene paths", async () => {
  const doc = new Document();
  const rig = doc
    .createNode("Rig")
    .addChild(doc.createNode("Bone4ef578be"))
    .addChild(doc.createNode("Bonefcfdd281"));
  doc.createScene().addChild(rig);
  await expect(run({ "collision.glb": await glb(doc) }, "collision.glb")).rejects.toThrow(
    /Target Id.*"Rig\/Bone4ef578be".*"Rig\/Bonefcfdd281"/,
  );
});

test("the strongest four influences survive across joint sets, with weights totaling 65535", async () => {
  const { doc, hips, body } = skinnedRig();
  const primitive = body.getMesh()!.listPrimitives()[0]!;
  const skin = body.getSkin()!;
  for (let i = 0; i < 6; i++) {
    const joint = doc.createNode(`ExtraJoint${i}`);
    hips.addChild(joint);
    skin.addJoint(joint);
  }
  const repeat = (values: number[]) => [...values, ...values, ...values];
  primitive
    .setAttribute("JOINTS_0", accessor(doc, "VEC4", Uint16Array.from(repeat([0, 1, 2, 3]))))
    .setAttribute("JOINTS_1", accessor(doc, "VEC4", Uint16Array.from(repeat([4, 5, 6, 7]))))
    .setAttribute(
      "WEIGHTS_0",
      accessor(doc, "VEC4", Float32Array.from(repeat([0.125, 0.0625, 0.125, 0.125]))),
    )
    .setAttribute(
      "WEIGHTS_1",
      accessor(doc, "VEC4", Float32Array.from(repeat([0.25, 0.125, 0.0625, 0.125]))),
    );
  const result = await run({ "rig.glb": await glb(doc) }, "rig.glb");
  const mesh = decodeBakedMesh(result.assets["mesh/Body"]!);
  expect(mesh.joints).toEqual(Uint16Array.from(repeat([4, 0, 2, 3])));
  expect(mesh.weights).toEqual(Uint16Array.from(repeat([26214, 13107, 13107, 13107])));
  expect(result.warnings).toEqual([
    "mesh/Body: more than 4 joint influences on a vertex; kept the strongest 4 and normalized their weights.",
  ]);
});

/** A triangle with independent sparse deltas on its first and third vertices. */
function animatedMorph(targetCount: number, interpolation: "LINEAR" | "CUBICSPLINE") {
  const doc = new Document();
  doc.createBuffer();
  const mesh = doc.createMesh("Face");
  const primitive = doc
    .createPrimitive()
    .setAttribute("POSITION", accessor(doc, "VEC3", Float32Array.of(0, 0, 0, 1, 0, 0, 0, 1, 0)))
    .setAttribute("NORMAL", accessor(doc, "VEC3", Float32Array.of(0, 0, 1, 0, 0, 1, 0, 0, 1)));
  const lift = accessor(doc, "VEC3", Float32Array.of(0, 0, 1, 0, 0, 0, 0, 0, 0)).setSparse(true);
  const tilt = accessor(doc, "VEC3", Float32Array.of(0, 0, 0, 0, 0, 0, 0.5, 0, 0)).setSparse(true);
  const zero = accessor(doc, "VEC3", new Float32Array(9));
  primitive.addTarget(doc.createPrimitiveTarget("Lift").setAttribute("POSITION", lift));
  primitive.addTarget(doc.createPrimitiveTarget("Tilt").setAttribute("NORMAL", tilt));
  for (let i = 2; i < targetCount; i++) {
    primitive.addTarget(doc.createPrimitiveTarget(`Target${i}`).setAttribute("POSITION", zero));
  }
  mesh
    .addPrimitive(primitive)
    .setWeights(Array.from({ length: targetCount }, (_, i) => (i === 0 ? 0.25 : 0)));
  const face = doc
    .createNode("Face")
    .setMesh(mesh)
    .setWeights(Array.from({ length: targetCount }, (_, i) => (i === 1 ? 0.5 : 0)));
  doc.createScene().addChild(face);
  const samples = Array.from({ length: interpolation === "CUBICSPLINE" ? 6 : 2 }, (_, sample) =>
    Array.from({ length: targetCount }, (_, t) => sample + t / 128),
  );
  const sampler = doc
    .createAnimationSampler()
    .setInterpolation(interpolation)
    .setInput(accessor(doc, "SCALAR", Float32Array.of(0, 1)))
    .setOutput(accessor(doc, "SCALAR", Float32Array.from(samples.flat())));
  doc
    .createAnimation("Face")
    .addSampler(sampler)
    .addChannel(
      doc.createAnimationChannel().setTargetNode(face).setTargetPath("weights").setSampler(sampler),
    );
  return { doc, samples };
}

test("an animated mesh stores sparse deltas by vertex and spawns with its node's Morph weights", async () => {
  const { doc } = animatedMorph(2, "LINEAR");
  const files = { "face.glb": await glb(doc) };
  const first = await run(files, "face.glb");
  expect((await run(files, "face.glb")).assets).toEqual(first.assets);
  expect(decodeBakedMesh(first.assets["mesh/Face"]!)).toMatchObject({
    morphTargets: [
      { name: "Lift", weight: 0.25 },
      { name: "Tilt", weight: 0 },
    ],
    morphDeltas: {
      offsets: Uint32Array.of(0, 1, 1, 2),
      targets: Uint8Array.of(0, 1),
      positions: Float32Array.of(0, 0, 1, 0, 0, 0),
      normals: Float32Array.of(0, 0, 0, 0.5, 0, 0),
    },
  });
  expect(json(first.assets.scene).entities[0].components["icicle.MorphWeights"]).toEqual({
    weights: [0, 0.5, ...new Array(126).fill(0)],
  });
  const game = definePlugin({
    name: "test.morph",
    requires: [ImportersPlugin, InspectionPlugin, MeshRendererPlugin],
    register: [memoryAssetSource("test.files", files)],
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const meshRef = "icicle.mesh:face.glb#mesh/Face";
  const clipRef = "icicle.animationClip:face.glb#animation/Face";
  app.assets.load(meshRef);
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "model",
        components: {
          "icicle.SceneInstance": { scene: "icicle.scene:face.glb#scene" },
          "icicle.AnimationPlayer": {
            clip: [clipRef, null, null, null],
            time: [0.5, 0, 0, 0],
            weight: [1, 0, 0, 0],
          },
        },
      },
    ],
  });
  await app.assets.settled();
  app.step(0);
  const { entities } = await client.call("world.query", { with: ["icicle.MorphWeights"] });
  expect(entities).toMatchObject([
    {
      sceneId: "model/Face",
      components: {
        "icicle.MorphWeights": { weights: [0.5, 0.5078125, ...new Array(126).fill(0)] },
      },
    },
  ]);
  expect(await client.call("asset.info", { ref: meshRef })).toMatchObject({
    details: {
      morphTargets: [
        { name: "Lift", weight: 0.25 },
        { name: "Tilt", weight: 0 },
      ],
    },
  });
});

test("discarded Morph Targets are removed from each cubic spline sample as well as the Mesh", async () => {
  const { doc, samples } = animatedMorph(129, "CUBICSPLINE");
  const files = { "face.glb": await glb(doc) };
  const result = await run(files, "face.glb");
  expect(result.warnings).toContain("mesh/Face: 129 Morph Targets; kept the first 128.");
  expect(decodeBakedMesh(result.assets["mesh/Face"]!).morphTargets).toHaveLength(128);
  const game = definePlugin({
    name: "test.morphLimit",
    requires: [ImportersPlugin, MeshRendererPlugin],
    register: [memoryAssetSource("test.files", files)],
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const handle = app.assets.load("icicle.animationClip:face.glb#animation/Face");
  await app.assets.settled();
  app.step(0);
  expect(app.assets.get(handle)).toMatchObject({
    channels: [
      {
        path: "morphWeights",
        interpolation: "cubicSpline",
        stride: 128,
        values: Float32Array.from(samples.flatMap((sample) => sample.slice(0, 128))),
      },
    ],
  });
});

/** Each Section's triangles, as Mesh vertex indices read back through its Clusters. */
function sectionTriangles(mesh: BakedMesh): number[][][] {
  return mesh.sections.map((s) => {
    const out: number[][] = [];
    for (let c = s.firstCluster; c < s.firstCluster + s.clusterCount; c++) {
      const [vertexOffset, triangleOffset, , triangleCount] = mesh.clusters.subarray(
        c * 4,
        c * 4 + 4,
      );
      for (let t = 0; t < triangleCount!; t++) {
        const corner = (k: number) =>
          mesh.clusterVertices[
            vertexOffset! + mesh.clusterTriangles[triangleOffset! + t * 3 + k]!
          ]!;
        out.push([corner(0), corner(1), corner(2)]);
      }
    }
    return out.sort((a, b) => a[0]! - b[0]!);
  });
}

/** A quad and a triangle without normals in one Mesh, under a translated root node. */
function quadAndTriangle(): Document {
  const doc = new Document();
  doc.createBuffer();
  const bricks = doc.createTexture("Bricks").setImage(png(200)).setMimeType("image/png");
  const red = doc
    .createMaterial("Red")
    .setBaseColorFactor([1, 0, 0, 1])
    .setBaseColorTexture(bricks)
    .setDoubleSided(true);
  const glow = doc
    .createMaterial("Glow")
    .setEmissiveFactor([1, 1, 0])
    .setAlphaMode("MASK")
    .setAlphaCutoff(0.25);
  const quad = doc
    .createPrimitive()
    .setMaterial(red)
    .setAttribute(
      "POSITION",
      accessor(doc, "VEC3", new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0])),
    )
    .setAttribute(
      "NORMAL",
      accessor(doc, "VEC3", new Float32Array([0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1])),
    )
    .setAttribute("TEXCOORD_0", accessor(doc, "VEC2", new Float32Array([0, 1, 1, 1, 0, 0, 1, 0])))
    .setIndices(accessor(doc, "SCALAR", new Uint16Array([0, 1, 2, 2, 1, 3])));
  const triangle = doc
    .createPrimitive()
    .setMaterial(glow)
    .setAttribute("POSITION", accessor(doc, "VEC3", new Float32Array([0, 0, 1, 0, 0, 2, 0, 1, 1])))
    .setAttribute(
      "COLOR_0",
      accessor(doc, "VEC4", new Float32Array([1, 0, 0, 1, 0, 1, 0, 1, 0, 0, 1, 0.5])),
    );
  const mesh = doc.createMesh("Panel").addPrimitive(quad).addPrimitive(triangle);
  const body = doc.createNode("Body").setMesh(mesh).setRotation([0, Math.SQRT1_2, 0, Math.SQRT1_2]);
  const root = doc.createNode("Root").setTranslation([0, 1.5, 0]).addChild(body);
  doc.createScene("Scene").addChild(root);
  return doc;
}

test("a GLB imports to a Mesh with a Section per primitive, its Materials, Textures and #scene", async () => {
  const result = await run({ "props/panel.glb": await glb(quadAndTriangle()) }, "props/panel.glb");
  expect(Object.keys(result.assets).sort()).toEqual([
    "material/Glow",
    "material/Red",
    "mesh/Panel",
    "scene",
    "texture/0",
  ]);
  expect(result.warnings).toEqual([]);

  const mesh = decodeBakedMesh(result.assets["mesh/Panel"]!);
  expect(mesh.sections.map((s) => s.material)).toEqual([
    "icicle.material:props/panel.glb#material/Red",
    "icicle.material:props/panel.glb#material/Glow",
  ]);
  // The triangle's vertices follow the quad's in the shared streams.
  expect(sectionTriangles(mesh)).toEqual([
    [
      [0, 1, 2],
      [2, 1, 3],
    ],
    [[4, 5, 6]],
  ]);
  expect(Array.from(mesh.positions)).toEqual([
    0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0, 0, 0, 1, 0, 0, 2, 0, 1, 1,
  ]);
  expect(Array.from(mesh.bounds)).toEqual([0, 0, 0, 1, 1, 2]);
  // Normal xyz and tangent xyzw; the triangle had no normals, so it gets its flat one (-x).
  expect(Array.from(mesh.normals.subarray(0, 7))).toEqual([0, 0, 1, 0, 0, 0, 0]);
  expect(Array.from(mesh.normals.subarray(28, 35))).toEqual([-1, 0, 0, 0, 0, 0, 0]);
  // UV as two f32, then unorm8x4 vertex color: white where the primitive has none.
  const uv = new Float32Array(mesh.attributes.buffer);
  expect([uv[3], uv[4], mesh.attributes[5]]).toEqual([1, 1, 0xffffffff]);
  expect(mesh.attributes[20]).toBe(0x80ff0000);
  expect(mesh.outlineNormals).toBeUndefined();

  expect(json(result.assets["material/Red"])).toEqual({
    shadingModel: "icicle.pbr@1",
    params: {
      baseColorFactor: [1, 0, 0, 1],
      baseColorTexture: "icicle.texture:props/panel.glb#texture/0",
    },
    renderState: { alphaMode: "opaque", alphaCutoff: 0.5, doubleSided: true },
  });
  expect(json(result.assets["material/Glow"])).toEqual({
    shadingModel: "icicle.pbr@1",
    params: { emissiveFactor: [1, 1, 0] },
    renderState: { alphaMode: "mask", alphaCutoff: 0.25, doubleSided: false },
  });
  const texture = decodeBakedTexture(result.assets["texture/0"]!);
  expect(texture).toMatchObject({
    colorSpace: "srgb",
    usage: "wrap",
    sampler: "linear-repeat",
    width: 256,
  });

  expect(text(result.assets.scene)).toBe(`{
  "format": "icicle.scene@1",
  "components": {
    "icicle.AnimationTarget": 1,
    "icicle.ChildOf": 1,
    "icicle.MeshRenderer": 1,
    "icicle.Transform": 1
  },
  "entities": [
    {
      "id": "Root",
      "components": {
        "icicle.AnimationTarget": {
          "player": null,
          "id": 2703841893
        },
        "icicle.Transform": {
          "translation": [
            0,
            1.5,
            0
          ]
        }
      }
    },
    {
      "id": "Root/Body",
      "components": {
        "icicle.ChildOf": {
          "parent": "Root"
        },
        "icicle.MeshRenderer": {
          "mesh": "icicle.mesh:props/panel.glb#mesh/Panel"
        },
        "icicle.AnimationTarget": {
          "player": null,
          "id": 858441586
        },
        "icicle.Transform": {
          "rotation": [
            0,
            0.70710677,
            0,
            0.70710677
          ]
        }
      }
    }
  ]
}
`);
});

/** A skinned triangle with a Morph Target and an MToon material, as a VRM 1.0 file has them. */
async function vrmFile(
  mtoon: Record<string, unknown> = {},
  vrmc: Record<string, unknown> = {},
): Promise<Uint8Array> {
  const doc = new Document();
  doc.createBuffer();
  const base = doc.createTexture("Base").setImage(png(220)).setMimeType("image/png");
  const normal = doc.createTexture("Normal").setImage(png(128)).setMimeType("image/png");
  doc.createTexture("Shade").setImage(png(90)).setMimeType("image/png");
  const face = doc
    .createMaterial("Face")
    .setBaseColorFactor([1, 0.9, 0.8, 1])
    .setBaseColorTexture(base)
    .setNormalTexture(normal)
    .setNormalScale(0.5);
  const blink = doc
    .createPrimitiveTarget("Blink")
    .setAttribute(
      "POSITION",
      accessor(doc, "VEC3", new Float32Array([0, -0.1, 0, 0, -0.1, 0, 0, 0, 0])),
    );
  const triangle = doc
    .createPrimitive()
    .setMaterial(face)
    .setAttribute("POSITION", accessor(doc, "VEC3", new Float32Array([0, 1, 0, 1, 1, 0, 0, 2, 0])))
    .setAttribute("NORMAL", accessor(doc, "VEC3", new Float32Array([0, 0, 1, 0, 0, 1, 0, 0, 1])))
    .setAttribute(
      "JOINTS_0",
      accessor(doc, "VEC4", new Uint16Array([0, 1, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0])),
    )
    .setAttribute(
      "WEIGHTS_0",
      accessor(doc, "VEC4", new Float32Array([0.5, 0.5, 0, 0, 0.5, 0.5, 0, 0, 1, 0, 0, 0])),
    )
    .addTarget(blink);
  const mesh = doc.createMesh("Face").addPrimitive(triangle).setWeights([0.25]);
  const armature = doc.createNode("Armature");
  const hips = doc.createNode("Hips").setTranslation([0, 1, 0]);
  const spine = doc.createNode("Spine");
  const identity = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
  const skin = doc
    .createSkin()
    .addJoint(hips)
    .addJoint(spine)
    .setInverseBindMatrices(
      accessor(doc, "MAT4" as "VEC4", new Float32Array([...identity, ...identity])),
    );
  const body = doc.createNode("Body").setMesh(mesh).setSkin(skin);
  hips.addChild(spine);
  armature.addChild(hips).addChild(body);
  doc.createScene().addChild(armature);
  return glb(doc, (json) => {
    const shade = json.images.findIndex((i: any) => i.name === "Shade");
    json.textures.push({ source: shade });
    json.extensionsUsed = [
      "KHR_materials_unlit",
      "VRMC_materials_mtoon",
      "VRMC_vrm",
      "VRMC_springBone",
    ];
    json.materials[0].extensions = {
      KHR_materials_unlit: {},
      VRMC_materials_mtoon: {
        specVersion: "1.0",
        shadeColorFactor: [0.5, 0.4, 0.4],
        shadeMultiplyTexture: { index: json.textures.length - 1 },
        shadingShiftFactor: -0.1,
        shadingShiftTexture: { index: 0, scale: 0.3 },
        shadingToonyFactor: 0.95,
        giEqualizationFactor: 0.8,
        outlineWidthMode: "screenCoordinates",
        outlineWidthFactor: 0.01,
        outlineColorFactor: [0, 0, 0],
        outlineLightingMixFactor: 1,
        ...mtoon,
      },
    };
    json.extensions = {
      VRMC_vrm: {
        specVersion: "1.0",
        humanoid: { humanBones: { hips: { node: 1 }, spine: { node: 2 } } },
        ...vrmc,
      },
      VRMC_springBone: { specVersion: "1.0", springs: [] },
    };
  });
}

test("a VRM's MToon material maps to icicle.toon field for field, with each texture in its color space", async () => {
  const result = await run({ "hero.vrm": await vrmFile() }, "hero.vrm");
  expect(result.warnings).toEqual([]);
  expect(Object.keys(result.assets).sort()).toEqual([
    "material/Face",
    "mesh/Face",
    "scene",
    "texture/0",
    "texture/0/linear",
    "texture/1",
    "texture/2",
    "vrm",
  ]);
  const texture = (name: string) => `icicle.texture:hero.vrm#${name}`;
  expect(json(result.assets["material/Face"])).toEqual({
    shadingModel: "icicle.toon@1",
    params: {
      baseColorFactor: [1, 0.9, 0.8, 1],
      baseColorTexture: texture("texture/0"),
      normalTexture: texture("texture/1"),
      normalTextureScale: 0.5,
      shadeColorFactor: [0.5, 0.4, 0.4],
      shadeMultiplyTexture: texture("texture/2"),
      shadingShiftFactor: -0.1,
      shadingShiftTexture: texture("texture/0/linear"),
      shadingShiftTextureScale: 0.3,
      shadingToonyFactor: 0.95,
      giEqualizationFactor: 0.8,
      outlineWidthMode: "screenCoordinates",
      outlineWidthFactor: 0.01,
      outlineColorFactor: [0, 0, 0],
      outlineLightingMixFactor: 1,
    },
    renderState: { alphaMode: "opaque", alphaCutoff: 0.5, doubleSided: false },
  });
  const colorSpace = (name: string) => decodeBakedTexture(result.assets[name]!).colorSpace;
  expect(["texture/0", "texture/0/linear", "texture/1", "texture/2"].map(colorSpace)).toEqual([
    "srgb",
    "linear",
    "linear",
    "srgb",
  ]);
});

test("with the toon Plugin, a VRM's Material loads checked against icicle.toon", async () => {
  const files = {
    "hero.vrm": await vrmFile(),
    "bad.vrm": await vrmFile({ shadingToonyFactor: 1.5 }),
  };
  const game = definePlugin({
    name: "game",
    requires: [ImportersPlugin, RenderAssetsPlugin, ToonPlugin],
    register: [memoryAssetSource("game.files", files)],
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const hero = app.assets.load("icicle.material:hero.vrm#material/Face");
  const bad = app.assets.load("icicle.material:bad.vrm#material/Face");
  await app.assets.settled();
  app.step(0);

  expect(app.assets.get(hero)).toMatchObject({
    shadingModel: "icicle.toon",
    params: { shadeColorFactor: [0.5, 0.4, 0.4], shadingToonyFactor: 0.95, receiveShadowFactor: 1 },
  });
  expect(app.assets.info(hero).warnings).toEqual([
    "icicle.toon@2 does not evaluate params.normalTexture, params.normalTextureScale, params.shadingShiftTexture, params.shadingShiftTextureScale yet; they are kept but change nothing.",
  ]);
  expect(app.assets.info(bad)).toMatchObject({
    state: "failed",
    error: expect.stringContaining("params.shadingToonyFactor: must be at most 1"),
  });
});

test("Import Settings `materials` remap a Material by name: its Sections refer to the given Material, the rest keep their own", async () => {
  const files = {
    "props/panel.glb": await glb(quadAndTriangle()),
    "props/panel.glb.import":
      '[materials]\nRed = "icicle.material:materials/red.material"\nGlow = ""\n',
  };
  const result = await run(files, "props/panel.glb");
  expect(decodeBakedMesh(result.assets["mesh/Panel"]!).sections.map((s) => s.material)).toEqual([
    "icicle.material:materials/red.material",
    "icicle.material:props/panel.glb#material/Glow",
  ]);
  // The remapped Material is still imported, so what refers to it keeps working.
  expect(result.assets["material/Red"]).toBeDefined();
  expect(gltfImporter.version).toBe(14);
  expect(gltfImporter.remap?.("material/Red", "icicle.material:m.material")).toEqual({
    materials: { Red: "icicle.material:m.material" },
  });
  expect(gltfImporter.remap?.("scene", "icicle.scene:s.scene")).toBeUndefined();
  // The Editor shows the setting as a table of Material references.
  expect(gltfImporter.settings.json).toMatchObject({
    properties: {
      materials: {
        type: "object",
        additionalProperties: { type: "string", pattern: "^(icicle\\.material:|$)" },
      },
    },
  });

  const bad = { ...files, "props/panel.glb.import": "[materials]\nRed = 3\n" };
  await expect(run(bad, "props/panel.glb")).rejects.toThrow(
    'are invalid: materials.Red must be an "icicle.material" reference or ""',
  );
});

test("of Assets with one name the first keeps it and later ones get a suffix no other has", async () => {
  const doc = quadAndTriangle();
  for (const name of ["Red.1", "Red", ""]) doc.createMaterial(name);
  const result = await run({ "panel.glb": await glb(doc) }, "panel.glb");
  const materials = Object.keys(result.assets).filter((n) => n.startsWith("material/"));
  expect(materials.sort()).toEqual([
    "material/4",
    "material/Glow",
    "material/Red",
    "material/Red.1",
    "material/Red.2",
  ]);
});

test("a VRM carries its skin and Morph Target streams, Outline Normals and its raw VRM JSON with node Scene Ids and Material references", async () => {
  const result = await run({ "hero.vrm": await vrmFile() }, "hero.vrm");
  const mesh = decodeBakedMesh(result.assets["mesh/Face"]!);
  expect(Array.from(mesh.joints!)).toEqual([0, 1, 0, 0, 0, 1, 0, 0, 1, 0, 0, 0]);
  expect(Array.from(mesh.weights!)).toEqual([
    32768, 32767, 0, 0, 32768, 32767, 0, 0, 65535, 0, 0, 0,
  ]);
  expect(mesh.skin?.joints).toEqual(["Armature/Hips", "Armature/Hips/Spine"]);
  expect(mesh.skin?.inverseBindMatrices).toHaveLength(32);
  expect(mesh.morphTargets).toEqual([{ name: "Blink", weight: 0.25 }]);
  expect(mesh.morphDeltas).toMatchObject({
    offsets: Uint32Array.of(0, 1, 2, 2),
    targets: Uint8Array.of(0, 0),
    positions: Float32Array.of(0, -0.1, 0, 0, -0.1, 0),
  });
  expect(mesh.outlineNormals).toHaveLength(3);

  expect(json(result.assets.vrm)).toEqual({
    VRMC_vrm: {
      specVersion: "1.0",
      humanoid: { humanBones: { hips: { node: 1 }, spine: { node: 2 } } },
    },
    VRMC_springBone: { specVersion: "1.0", springs: [] },
    nodes: ["Armature", "Armature/Hips", "Armature/Hips/Spine", "Armature/Body"],
    materials: ["icicle.material:hero.vrm#material/Face"],
  });

  const files = {
    "hero.vrm": await vrmFile(),
    "hero.vrm.import": "outlineNormals = false\n",
  };
  const off = await run(files, "hero.vrm");
  expect(decodeBakedMesh(off.assets["mesh/Face"]!).outlineNormals).toBeUndefined();

  const remapped = await run(
    {
      "hero.vrm": await vrmFile(),
      "hero.vrm.import": '[materials]\nFace = "icicle.material:face.material"\n',
    },
    "hero.vrm",
  );
  // Material binds act on the Material the Mesh draws with.
  expect(json(remapped.assets.vrm).materials).toEqual(["icicle.material:face.material"]);
});

test("on a Scene Instance of a VRM, an agent's Expression weight drives the Morph Target its #vrm binds by node", async () => {
  const blink = { morphTargetBinds: [{ node: 3, index: 0, weight: 0.8 }] };
  const files = { "hero.vrm": await vrmFile({}, { expressions: { preset: { blink } } }) };
  const game = definePlugin({
    name: "test.vrm",
    requires: [ImportersPlugin, InspectionPlugin, MeshRendererPlugin],
    register: [memoryAssetSource("test.files", files)],
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const weights = new Array(128).fill(0);
  weights[10] = 1;
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "hero",
        components: {
          "icicle.SceneInstance": { scene: "icicle.scene:hero.vrm#scene" },
          "icicle.vrm.Model": { vrm: "icicle.vrm:hero.vrm#vrm" },
          "icicle.vrm.Expressions": { weights },
        },
      },
    ],
  });
  await app.assets.settled();
  app.step(0);

  const { entities } = await client.call("world.query", { with: ["icicle.MorphWeights"] });
  expect(entities).toMatchObject([
    {
      sceneId: "hero/Armature/Body",
      components: {
        "icicle.MorphWeights": { weights: [0.8, ...new Array(127).fill(0)] },
      },
    },
  ]);
  expect(await client.call("asset.info", { ref: "icicle.vrm:hero.vrm#vrm" })).toMatchObject({
    details: {
      humanoid: { hips: targetId("Armature/Hips"), spine: targetId("Armature/Hips/Spine") },
    },
  });
});

async function lookAtApp(type: "bone" | "expression") {
  const doc = new Document();
  doc.createBuffer();
  const h = Math.SQRT1_2;
  const rig = doc.createNode("Rig").setRotation([0, h, 0, h]);
  const head = doc.createNode("Head").setTranslation([0, 2, 0]).setRotation([h, 0, 0, h]);
  const leftEye = doc.createNode("LeftEye").setRotation([h, 0, 0, h]);
  const rightEye = doc.createNode("RightEye").setRotation([0, 0, -h, h]);
  const socket = doc.createNode("Socket").setRotation([0, 0, h, h]);
  head.addChild(leftEye).addChild(socket.addChild(rightEye));
  doc.createScene().addChild(rig.addChild(head));
  const turn = doc
    .createAnimationSampler()
    .setInput(accessor(doc, "SCALAR", Float32Array.of(0, 1)))
    .setOutput(accessor(doc, "VEC4", Float32Array.of(h, 0, 0, h, 0, 0, h, h)));
  doc
    .createAnimation("TurnHead")
    .addSampler(turn)
    .addChannel(
      doc.createAnimationChannel().setTargetNode(head).setTargetPath("rotation").setSampler(turn),
    );
  const bytes = await glb(doc, (json) => {
    json.extensionsUsed = ["VRMC_vrm"];
    json.extensions = {
      VRMC_vrm: {
        specVersion: "1.0",
        humanoid: {
          humanBones: { head: { node: 1 }, leftEye: { node: 2 }, rightEye: { node: 3 } },
        },
        lookAt: {
          type,
          offsetFromHeadBone: [1, 2, 3],
          rangeMapHorizontalInner: { inputMaxValue: 90, outputScale: type === "bone" ? 90 : 0.1 },
          rangeMapHorizontalOuter: { inputMaxValue: 90, outputScale: type === "bone" ? 180 : 0.8 },
          rangeMapVerticalDown: { inputMaxValue: 90, outputScale: type === "bone" ? 180 : 0.6 },
          rangeMapVerticalUp: { inputMaxValue: 90, outputScale: type === "bone" ? 90 : 0.4 },
        },
      },
    };
  });
  const game = definePlugin({
    name: "test.lookAt",
    requires: [ImportersPlugin, InspectionPlugin, MeshRendererPlugin],
    register: [memoryAssetSource("test.files", { "hero.vrm": bytes })],
  });
  const app = createApp({ plugins: [game] });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "hero",
        components: {
          "icicle.SceneInstance": { scene: "icicle.scene:hero.vrm#scene" },
          "icicle.vrm.Model": { vrm: "icicle.vrm:hero.vrm#vrm" },
          "icicle.Transform": {
            translation: [10, 4, -3],
            rotation: [0, 1, 0, 0],
            scale: [2, 3, 4],
          },
          "icicle.AnimationPlayer": {
            clip: ["icicle.animationClip:hero.vrm#animation/TurnHead", null, null, null],
            mode: ["once", "loop", "loop", "loop"],
            weight: [1, 0, 0, 0],
          },
        },
      },
    ],
  });
  await app.assets.settled();
  async function lookAt(point: number[], dt = 0) {
    await client.call("world.apply", {
      ops: [
        {
          op: "insert",
          entity: "hero",
          components: { "icicle.vrm.LookAt": { mode: "point", point } },
        },
      ],
    });
    app.step(dt);
  }
  return { client, lookAt };
}

// The head-local offset gives world origin [6, 1, 1]. The scaled instance faces -Z.
const lookAtPoints = {
  leftDown: [4, 1 - 3 * Math.SQRT2, -3], // 45° left and down
  rightUp: [8, 1 + 3 * Math.SQRT2, -3], // 45° right and up
  neutral: [6, 1, -3],
  // After the head turns, the origin is [4, 13, -11] and Look At forward is -Y.
  turnedLeftDown: [4 - 2 * Math.SQRT2, 10, -15],
};

test("an imported expression Look At faces model forward with rotated rest Joints", async () => {
  const { client, lookAt } = await lookAtApp("expression");
  for (const [point, expected, dt] of [
    [lookAtPoints.leftDown, [0, 0.3, 0.4, 0]],
    [lookAtPoints.rightUp, [0.2, 0, 0, 0.4]],
    [lookAtPoints.neutral, [0, 0, 0, 0]],
    [lookAtPoints.turnedLeftDown, [0, 0.3, 0.4, 0], 1],
  ] as const) {
    await lookAt(point, dt);
    const { entities } = await client.call("world.query", { with: ["icicle.vrm.Expressions"] });
    const { weights } = entities[0]!.components["icicle.vrm.Expressions"] as { weights: number[] };
    expect(weights.slice(13, 17)).toEqual(expected.map((v) => expect.closeTo(v, 5)));
  }
});

test("an imported bone Look At turns each eye in its parent's rest axes and restores its rest rotation at zero", async () => {
  const { client, lookAt } = await lookAtApp("bone");
  const sin45 = Math.SQRT1_2;
  // In the left parent's axes, yaw is about -Z and pitch about Y. The right socket puts pitch on X.
  const leftDown = [
    [sin45, 0, -sin45, 0],
    [0.65328148, 0.27059805, -0.65328148, 0.27059805],
  ] as const;
  for (const [point, left, right, dt] of [
    [lookAtPoints.leftDown, ...leftDown],
    [lookAtPoints.rightUp, [sin45, 0, 0.5, 0.5], [0, -0.38268343, 0, 0.92387953]],
    [lookAtPoints.neutral, [sin45, 0, 0, sin45], [0, 0, -sin45, sin45]],
    [lookAtPoints.turnedLeftDown, ...leftDown, 1],
  ] as const) {
    await lookAt(point, dt);
    const { entities } = await client.call("world.query", { with: ["icicle.Transform"] });
    for (const [path, expected] of [
      ["hero/Rig/Head/LeftEye", left],
      ["hero/Rig/Head/Socket/RightEye", right],
    ] as const) {
      const { rotation } = entities.find((e) => e.sceneId === path)!.components[
        "icicle.Transform"
      ] as { rotation: number[] };
      const sign = expected.reduce((dot, v, i) => dot + v * rotation[i]!, 0) < 0 ? -1 : 1;
      expect(rotation).toEqual(expected.map((v) => expect.closeTo(v * sign, 5)));
    }
  }
});

test("TEXCOORD_1 imports as the Mesh's second UV set, which a material's texture reads by texCoord", async () => {
  const doc = quadAndTriangle();
  const [quad] = doc.getRoot().listMeshes()[0]!.listPrimitives();
  quad!.setAttribute(
    "TEXCOORD_1",
    accessor(doc, "VEC2", new Float32Array([0.5, 0, 0.5, 0.25, 0.75, 0, 0.75, 0.25])),
  );
  const file = await glb(doc, (json) => {
    json.materials[0].pbrMetallicRoughness.baseColorTexture.texCoord = 1;
  });
  const result = await run({ "panel.glb": file }, "panel.glb");
  expect(result.warnings).toEqual([]);
  // The triangle has no TEXCOORD_1, so its vertices read zero.
  expect(Array.from(decodeBakedMesh(result.assets["mesh/Panel"]!).uv1!)).toEqual([
    0.5, 0, 0.5, 0.25, 0.75, 0, 0.75, 0.25, 0, 0, 0, 0, 0, 0,
  ]);
  expect(json(result.assets["material/Red"]).params).toEqual({
    baseColorFactor: [1, 0, 0, 1],
    baseColorTexture: "icicle.texture:panel.glb#texture/0",
    baseColorTextureTexCoord: 1,
  });
  // Without TEXCOORD_1 anywhere, the Mesh has no second UV set.
  const plain = await run({ "panel.glb": await glb(quadAndTriangle()) }, "panel.glb");
  expect(decodeBakedMesh(plain.assets["mesh/Panel"]!).uv1).toBeUndefined();
});

const normalMapped = (doc: Document) =>
  doc
    .createMaterial("Bumpy")
    .setNormalTexture(doc.createTexture("Bumps").setImage(png(128)).setMimeType("image/png"));

test("a normal-mapped quad whose second triangle mirrors its UVs splits the vertices the two share", async () => {
  const doc = new Document();
  doc.createBuffer();
  // The normal texture reads the second UV set. In it the first triangle maps u to +x and v to
  // -y; the second maps u to -y and v to +x.
  const material = normalMapped(doc);
  material.getNormalTextureInfo()!.setTexCoord(1);
  const quad = doc
    .createPrimitive()
    .setMaterial(material)
    .setAttribute(
      "POSITION",
      accessor(doc, "VEC3", new Float32Array([0, 0, 0, 1, 0, 0, 0, 1, 0, 1, 1, 0])),
    )
    .setAttribute(
      "NORMAL",
      accessor(doc, "VEC3", new Float32Array([0, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1])),
    )
    .setAttribute("TEXCOORD_0", accessor(doc, "VEC2", new Float32Array(8)))
    .setAttribute("TEXCOORD_1", accessor(doc, "VEC2", new Float32Array([0, 1, 1, 1, 0, 0, 0, 1])))
    .setIndices(accessor(doc, "SCALAR", new Uint16Array([0, 1, 2, 2, 1, 3])));
  doc
    .createScene()
    .addChild(doc.createNode("Quad").setMesh(doc.createMesh("Quad").addPrimitive(quad)));

  const result = await run({ "quad.glb": await glb(doc) }, "quad.glb");
  const mesh = decodeBakedMesh(result.assets["mesh/Quad"]!);
  const tangentOf = (v: number) =>
    Array.from(mesh.normals.subarray(7 * v + 3, 7 * v + 7), (x) => Math.round(x * 1e4) / 1e4 || 0);
  // The bitangent, cross(normal, tangent) * w, points along -v in glTF.
  expect(sectionTriangles(mesh)[0]!.map((t) => t.map(tangentOf))).toEqual([
    [
      [1, 0, 0, 1],
      [1, 0, 0, 1],
      [1, 0, 0, 1],
    ],
    [
      [0, -1, 0, -1],
      [0, -1, 0, -1],
      [0, -1, 0, -1],
    ],
  ]);
  expect(mesh.positions.length / 3).toBe(6);
});

describe("a normal-mapped Mesh of which some corners have no tangent", () => {
  interface Corners {
    readonly positions: readonly number[];
    readonly uvs: readonly number[];
    readonly normals?: readonly number[];
  }
  const good: Corners = { positions: [0, 0, 0, 1, 0, 0, 0, 1, 0], uvs: [0, 0, 1, 0, 0, 1] };
  const tilted = [0.6, 0, 0.8];

  async function bumpy(corners: Corners, withNormals = true) {
    const doc = new Document();
    doc.createBuffer();
    const count = corners.positions.length / 3;
    const normals = corners.normals ?? Array.from({ length: count }, () => tilted).flat();
    const floats = (type: "VEC2" | "VEC3", array: readonly number[]) =>
      accessor(doc, type, new Float32Array(array));
    const of = (positions: readonly number[]) => {
      const p = doc
        .createPrimitive()
        .setMaterial(normalMapped(doc))
        .setAttribute("POSITION", floats("VEC3", positions))
        .setAttribute("TEXCOORD_0", floats("VEC2", corners.uvs))
        .setIndices(
          accessor(
            doc,
            "SCALAR",
            Uint16Array.from({ length: count }, (_, i) => i),
          ),
        );
      return withNormals ? p.setAttribute("NORMAL", floats("VEC3", normals)) : p;
    };
    const line = doc.createPrimitive().setMode(1).setAttribute("POSITION", floats("VEC3", []));
    const mesh = doc.createMesh("Rock").addPrimitive(line).addPrimitive(of(corners.positions));
    doc.createScene().addChild(doc.createNode("Rock").setMesh(mesh));
    const { assets } = await run({ "rock.glb": await glb(doc) }, "rock.glb");
    const { normals: rows } = decodeBakedMesh(assets["mesh/Rock"]!);
    return Array.from({ length: rows.length / 7 }, (_, v) => rows.subarray(v * 7, v * 7 + 7));
  }
  const dot = (a: ArrayLike<number>, b: ArrayLike<number>) =>
    a[0]! * b[0]! + a[1]! * b[1]! + a[2]! * b[2]!;
  function expectTangents(rows: readonly Float32Array[]) {
    expect(rows.length).toBeGreaterThan(0);
    for (const row of rows) {
      const tangent = row.subarray(3, 6);
      expect(dot(tangent, tangent)).toBeCloseTo(1, 5);
      expect(dot(tangent, row)).toBeCloseTo(0, 5);
      expect(Math.abs(row[6]!)).toBe(1);
    }
  }
  const twice = (c: Corners, more: Corners): Corners => ({
    positions: [...c.positions, ...more.positions],
    uvs: [...c.uvs, ...more.uvs],
  });
  const point: Corners = { ...good, positions: Array.from({ length: 9 }, () => 2) };
  const edge: Corners = { ...good, positions: [0, 0, 0, 0, 0, 0, 1, 2, 3] };
  const line: Corners = { ...good, positions: [0, 0, 0, 1, 1, 1, 2, 2, 2] };
  const flatUvs: Corners = { ...good, uvs: [0.5, 0.5, 0.5, 0.5, 0.5, 0.5] };

  test.each<[string, Corners]>([
    ["all corners of which are one point", point],
    ["whose triangle has two corners", edge],
    ["whose triangle is a line", line],
    ["whose triangles have no area, one a line", twice(twice(point, edge), line)],
    ["whose uvs are one point", flatUvs],
    ["whose uvs are a line", { ...good, uvs: [0, 0.5, 0.5, 0.5, 1, 0.5] }],
    ["whose uvs are not finite", { ...good, uvs: [0, 0, Number.NaN, 0, 0, Infinity] }],
    ["as large as numbers go", { ...good, positions: good.positions.map((v) => (v - 0.5) * 6e38) }],
    ["as small as numbers go", { ...good, positions: good.positions.map((v) => v * 1e-44) }],
    ["some of whose triangles have no area", twice(twice(good, point), edge)],
  ])("imports when it is one %s", async (_, corners) => {
    const rows = await bumpy(corners);
    expectTangents(rows);
    expect(await bumpy(corners)).toEqual(rows);
  });

  test("imports without normals when its triangles have no area", async () => {
    for (const row of await bumpy(twice(point, edge), false)) {
      expect([...row]).toEqual([0, 0, 0, 1, 0, 0, 1]);
    }
  });

  test("imports with a tangent of 1 where its normal is not a number", async () => {
    const rows = await bumpy({ ...good, normals: [...tilted, Number.NaN, 0, 0, ...tilted] });
    for (const row of rows) expect(row.subarray(3).every(Number.isFinite)).toBe(true);
    expectTangents(rows.filter((row) => !Number.isNaN(row[0]!)));
  });

  test("keeps the tangents of its other triangles", async () => {
    const alone = await bumpy(good);
    const bad = twice(good, { ...flatUvs, uvs: [Number.NaN, 0, 1, 0, 0, 1] });
    const apart = { ...bad, positions: bad.positions.map((v, i) => (i < 9 ? v : v + 5)) };
    expect((await bumpy(apart)).slice(0, 3)).toEqual(alone);
  });

  test.each([Number.NaN, Infinity, -Infinity])(
    "fails, and says where, when a position is %s; the next imports as before",
    async (value) => {
      const before = await bumpy(good);
      const positions = good.positions.map((v, i) => (i === 4 ? value : v));
      await expect(bumpy({ ...good, positions })).rejects.toThrow(
        "mesh/Rock: primitive 1: the position of its vertex 1 is not a finite number.",
      );
      await expect(bumpy({ ...good, positions: positions.map(() => value) })).rejects.toThrow(
        "the position of its vertex 0 is not a finite number.",
      );
      expect(await bumpy(good)).toEqual(before);
    },
  );
});

/** A head with a strand of hair sticking out forward, two colliders on the head, and its springs. */
async function hairFile(springBone: object, withHelper = false): Promise<Uint8Array> {
  const doc = new Document();
  const head = doc.createNode("Head").setTranslation([0, 1.5, 0]);
  const hair = doc.createNode("Hair").setTranslation([0, 0, 0.1]);
  const tip = doc.createNode("Tip").setTranslation([0, 0, 0.2]);
  head.addChild(hair);
  if (withHelper) {
    const helper = doc
      .createNode("Helper")
      .setTranslation([0.05, 0, 0])
      .setRotation([0, Math.SQRT1_2, 0, Math.SQRT1_2]);
    const spacer = doc.createNode("Spacer").setTranslation([0, 0, 0.05]);
    const end = doc.createNode("End").setTranslation([0, 0, 0.1]);
    hair.addChild(helper.addChild(spacer.addChild(tip)));
    tip.addChild(end.addChild(doc.createNode("Bow").setTranslation([0, 0, 0.1])));
  } else hair.addChild(tip);
  doc.createScene().addChild(head);
  return glb(doc, (json) => {
    json.extensionsUsed = ["VRMC_vrm", "VRMC_springBone"];
    json.extensions = {
      VRMC_vrm: { specVersion: "1.0", humanoid: { humanBones: { head: { node: 0 } } } },
      VRMC_springBone: { specVersion: "1.0", ...springBone },
    };
  });
}

const hairSprings = {
  colliders: [
    { node: 0, shape: { sphere: { offset: [0, 0.3, 0], radius: 0.05 } } },
    { node: 0, shape: { capsule: { offset: [0, 0, -0.1], radius: 0.02, tail: [0, 0, -0.3] } } },
  ],
  colliderGroups: [{ colliders: [0] }, { colliders: [0, 1] }],
  springs: [
    {
      joints: [{ node: 1, gravityPower: 2, hitRadius: 0.01 }, { node: 2 }],
      colliderGroups: [1],
      center: 0,
    },
  ],
};

async function hairApp(files: Record<string, Uint8Array>, mode: "edit" | "play" = "play") {
  const game = definePlugin({
    name: "test.hair",
    requires: [ImportersPlugin, InspectionPlugin, MeshRendererPlugin],
    register: [memoryAssetSource("test.files", files)],
  });
  const app = createApp({ plugins: [game], mode });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  await client.call("world.apply", {
    ops: [
      {
        op: "spawn",
        sceneId: "hero",
        components: {
          "icicle.SceneInstance": { scene: "icicle.scene:hero.vrm#scene" },
          "icicle.vrm.Model": { vrm: "icicle.vrm:hero.vrm#vrm" },
        },
      },
    ],
  });
  await app.assets.settled();
  return { app, client };
}

test("on a Scene Instance of a VRM, its springs become Spring Bone chains, Joints and colliders an agent can query", async () => {
  const { app, client } = await hairApp({ "hero.vrm": await hairFile(hairSprings) });
  // Later Steps add nothing more.
  for (let i = 0; i < 3; i++) app.step(0);

  const found = async (component: string) =>
    (await client.call("world.query", { with: [component] })).entities;
  const all = [
    ...(await found("icicle.SceneInstance")),
    ...(await found("icicle.AnimationTarget")),
  ];
  const idOf = (sceneId: string) => all.find((e: any) => e.sceneId === sceneId)?.entity;
  expect(await found("icicle.vrm.SpringChain")).toMatchObject([
    {
      sceneId: "hero/Head/Hair",
      components: {
        "icicle.vrm.SpringChain": {
          root: idOf("hero/Head/Hair"),
          model: idOf("hero"),
          space: "center",
          center: idOf("hero/Head"),
          colliderGroups: 0b10,
          status: "active",
        },
      },
    },
  ]);
  expect(await found("icicle.vrm.SpringJoint")).toMatchObject([
    {
      sceneId: "hero/Head/Hair",
      components: {
        "icicle.vrm.SpringJoint": {
          next: idOf("hero/Head/Hair/Tip"),
          stiffness: 1,
          gravityPower: 2,
          gravityDir: [0, -1, 0],
          dragForce: 0.5,
          hitRadius: 0.01,
        },
      },
    },
  ]);
  const colliders = await found("icicle.vrm.SpringCollider");
  expect(colliders.map((c: any) => c.components["icicle.vrm.SpringCollider"])).toEqual([
    {
      model: idOf("hero"),
      groups: 0b11,
      shape: "sphere",
      offset: [0, 0.3, 0],
      tail: [0, 0, 0],
      radius: 0.05,
    },
    {
      model: idOf("hero"),
      groups: 0b10,
      shape: "capsule",
      offset: [0, 0, -0.1],
      tail: [0, 0, -0.3],
      radius: 0.02,
    },
  ]);
});

/** The world-space position of a hair node, as an agent reads it. */
async function hairPosition(client: ReturnType<typeof createInspectionClient>, path = "Tip") {
  const { entities } = await client.call("world.query", { with: ["icicle.GlobalTransform"] });
  const node: any = entities.find((e: any) => e.sceneId === `hero/Head/Hair/${path}`);
  const m = node.components["icicle.GlobalTransform"].matrix;
  return [m[3], m[7], m[11]];
}

test("in Play Mode, Steps let an imported VRM's hair hang down", async () => {
  const { app, client } = await hairApp({ "hero.vrm": await hairFile(hairSprings) });
  app.step(0);
  expect(await hairPosition(client)).toEqual([0, 1.5, expect.closeTo(0.3, 6)]);

  for (let i = 0; i < 240; i++) app.step(1 / 60);
  // At rest the pull back toward +Z (stiffness 1) and gravity (2) balance along the strand.
  const [, y, z] = await hairPosition(client);
  expect(y).toBeCloseTo(1.5 - (0.2 * 2) / Math.sqrt(5), 3);
  expect(z).toBeCloseTo(0.1 + 0.2 / Math.sqrt(5), 3);
});

test("an imported VRM swings a descendant Spring Bone tail and its accessory in the same Step", async () => {
  const file = await hairFile(
    {
      springs: [
        {
          joints: [
            { node: 1, gravityPower: 18, stiffness: 0 },
            { node: 2, gravityPower: 6, stiffness: 0 },
            { node: 5 },
          ],
        },
      ],
    },
    true,
  );
  const { app, client } = await hairApp({ "hero.vrm": file });
  const tip = "Helper/Spacer/Tip";
  app.step(0);
  expect(await hairPosition(client, tip)).toEqual([
    expect.closeTo(0.3, 6),
    1.5,
    expect.closeTo(0.1, 6),
  ]);

  app.step(1 / 60);
  // The first segment swings halfway from horizontal toward gravity, and the second starts from there.
  const diagonal = 0.3 / Math.SQRT2;
  const angle = (3 * Math.PI) / 8;
  for (const [path, distance] of [
    [tip, 0],
    [`${tip}/End`, 0.1],
    [`${tip}/End/Bow`, 0.2],
  ] as const) {
    expect(await hairPosition(client, path)).toEqual([
      expect.closeTo(diagonal + distance * Math.cos(angle), 6),
      expect.closeTo(1.5 - diagonal - distance * Math.sin(angle), 6),
      expect.closeTo(0.1, 6),
    ]);
  }
});

test("in Edit Mode, an imported VRM gets no Spring Bone Components and its hair holds still", async () => {
  const { app, client } = await hairApp({ "hero.vrm": await hairFile(hairSprings) }, "edit");
  for (let i = 0; i < 60; i++) app.step(1 / 60);

  for (const c of ["icicle.vrm.SpringChain", "icicle.vrm.SpringJoint", "icicle.vrm.SpringCollider"])
    expect((await client.call("world.query", { with: [c] })).entities).toEqual([]);
  expect(await hairPosition(client)).toEqual([0, 1.5, expect.closeTo(0.3, 6)]);
});

test("texCoord past 1, KHR_texture_transform, blending and non-triangle primitives import with warnings", async () => {
  const file = await glb(quadAndTriangle(), (json) => {
    const red = json.materials[0];
    red.alphaMode = "BLEND";
    red.pbrMetallicRoughness.baseColorTexture.texCoord = 2;
    red.normalTexture = { index: 0, extensions: { KHR_texture_transform: { scale: [2, 2] } } };
    json.meshes[0].primitives[1].mode = 1;
  });
  const result = await run({ "panel.glb": file }, "panel.glb");
  expect(result.warnings).toEqual([
    "material/Red: a texture reads texCoord 2; only texCoord 0 and 1 are read.",
    "material/Red: KHR_texture_transform is not supported; ignored.",
    "material/Red: alphaMode BLEND is not supported; drawn as opaque.",
    "mesh/Panel: a primitive is not triangles; not imported.",
  ]);
  expect(json(result.assets["material/Red"]).renderState.alphaMode).toBe("opaque");
  expect(decodeBakedMesh(result.assets["mesh/Panel"]!).sections).toHaveLength(1);
});

test("an alphaMode named like a property every object inherits imports as opaque with a warning", async () => {
  const file = await glb(quadAndTriangle(), (json) => {
    json.materials[0].alphaMode = "constructor";
  });
  const result = await run({ "panel.glb": file }, "panel.glb");
  expect(result.warnings).toEqual([
    "material/Red: alphaMode constructor is not supported; drawn as opaque.",
  ]);
  expect(json(result.assets["material/Red"]).renderState.alphaMode).toBe("opaque");
});

test("two Material Mappers declaring a material's extension fail the import, naming both", async () => {
  const file = await glb(quadAndTriangle(), (json) => {
    json.materials[1].extensions = { KHR_materials_unlit: {} };
  });
  const rival = { ...gltfUnlitMapper, id: "game.unlit" };
  const read = memoryAssetSource("t", { "panel.glb": file }).read;
  await expect(importAsset(gltfImporter, "panel.glb", read, [...mappers, rival])).rejects.toThrow(
    'Material Mappers "icicle.gltf.unlit" and "game.unlit" both take KHR_materials_unlit materials; disable or replace one.',
  );
  // The materials no Mapper claims conflict the same way.
  const fallback = { ...gltfPbrMapper, id: "game.pbr" };
  await expect(
    importAsset(gltfImporter, "panel.glb", read, [...mappers, fallback]),
  ).rejects.toThrow(
    'Material Mappers "icicle.gltf.pbr" and "game.pbr" both take materials without a claimed extension; disable or replace one.',
  );
});

test("glTF JSON reads its external buffers and images through the Asset Source", async () => {
  const { json: gltf, resources } = await new WebIO().writeJSON(quadAndTriangle(), {
    basename: "panel",
  });
  const files: Record<string, Uint8Array | string> = { "props/panel.gltf": JSON.stringify(gltf) };
  for (const [uri, bytes] of Object.entries(resources)) files[`props/${uri}`] = bytes;
  const result = await run(files, "props/panel.gltf");
  expect(result.reads).toEqual(["props/panel.gltf", "props/panel.bin", "props/baseColor.png"]);
  expect(Object.keys(result.assets)).toContain("texture/0");
});

test("high-poly static glTF meshes emit streaming page chunks while skinned meshes stay single-page", async () => {
  const doc = new Document();
  doc.createBuffer();
  const side = 48;
  const verts = (side + 1) * (side + 1);
  const positions = new Float32Array(verts * 3);
  const normals = new Float32Array(verts * 3);
  for (let y = 0; y <= side; y++) {
    for (let x = 0; x <= side; x++) {
      const i = y * (side + 1) + x;
      positions[i * 3] = x / side;
      positions[i * 3 + 1] = y / side;
      positions[i * 3 + 2] = Math.sin(x * 0.2) * Math.cos(y * 0.2) * 0.1;
      normals[i * 3 + 2] = 1;
    }
  }
  const indices = new Uint32Array(side * side * 6);
  let k = 0;
  for (let y = 0; y < side; y++) {
    for (let x = 0; x < side; x++) {
      const a = y * (side + 1) + x;
      const b = a + 1;
      const c = a + (side + 1);
      const d = c + 1;
      indices[k++] = a;
      indices[k++] = b;
      indices[k++] = d;
      indices[k++] = a;
      indices[k++] = d;
      indices[k++] = c;
    }
  }
  const joints = new Uint16Array(verts * 4);
  const weights = new Float32Array(verts * 4);
  for (let i = 0; i < verts; i++) weights[i * 4] = 1;

  const staticMesh = doc.createMesh("Statue").addPrimitive(
    doc
      .createPrimitive()
      .setAttribute("POSITION", accessor(doc, "VEC3", positions))
      .setAttribute("NORMAL", accessor(doc, "VEC3", normals))
      .setIndices(accessor(doc, "SCALAR", indices)),
  );
  const skinnedMesh = doc.createMesh("Rigged").addPrimitive(
    doc
      .createPrimitive()
      .setAttribute("POSITION", accessor(doc, "VEC3", positions))
      .setAttribute("NORMAL", accessor(doc, "VEC3", normals))
      .setAttribute("JOINTS_0", accessor(doc, "VEC4", joints))
      .setAttribute("WEIGHTS_0", accessor(doc, "VEC4", weights))
      .setIndices(accessor(doc, "SCALAR", indices)),
  );
  const root = doc.createNode("Root");
  const bone = doc.createNode("Bone");
  const skin = doc.createSkin().addJoint(bone);
  root.addChild(bone);
  doc
    .createScene("Main")
    .addChild(root)
    .addChild(doc.createNode("StatueNode").setMesh(staticMesh))
    .addChild(doc.createNode("RiggedNode").setMesh(skinnedMesh).setSkin(skin));

  const result = await run({ "statues.glb": await glb(doc) }, "statues.glb");
  const statue = decodeBakedMesh(result.assets["mesh/Statue"]!);
  const rigged = decodeBakedMesh(result.assets["mesh/Rigged"]!);

  expect(statue.streaming).toBeDefined();
  expect(statue.streaming!.pages.length).toBeGreaterThan(1);
  expect(rigged.streaming).toBeUndefined();
  expect(result.chunks).toBeDefined();
  for (const page of statue.streaming!.pages) {
    if (page.chunkId.length === 0) continue;
    expect(result.assets[page.chunkId]).toBeUndefined();
    const bytes = result.chunks![page.chunkId];
    expect(bytes).toBeDefined();
    expect(decodeMeshPage(bytes!).positions.length).toBe(page.vertexCount * 3);
  }
  expect(Object.keys(result.chunks!).every((id) => id.startsWith("mesh/Statue/"))).toBe(true);
});
