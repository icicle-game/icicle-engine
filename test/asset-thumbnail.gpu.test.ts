import { fileURLToPath } from "node:url";
import {
  AssetKindKind,
  AssetSourceKind,
  type AssetStore,
  AssetsResource,
  ComponentKind,
  createApp,
  createInspectionClient,
  definePlugin,
  type Host,
  InspectionMethodKind,
  InspectionPlugin,
  memoryAssetSource,
  type Plugin,
  type Scene,
  SceneAssetKind,
  serveInspection,
  Transform,
  tag,
  vec3f,
  worldHash,
} from "@icicle-engine/core";
import { decodePng, expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import {
  type BakedMesh,
  camera2d,
  camera3d,
  defineShadingModel,
  encodeBakedMesh,
  encodeBakedTexture,
  MeshRenderer,
  Path2dPlugin,
  RenderPlugins,
  ShadingModelKind,
  Sprite,
  ThumbnailerKind,
} from "@icicle-engine/render";
import { expect, test } from "vitest";
import { square } from "../packages/render/src/test/forward-plus-scene.ts";

const json = (value: unknown) => new TextEncoder().encode(JSON.stringify(value));
const red = [255, 0, 0, 255];
const blue = [0, 0, 255, 255];
const green = [0, 255, 0, 255];
const instance = (
  id: string,
  file: string,
  transform: Partial<Transform>,
  parent?: string,
): Scene["entities"][number] => ({
  id,
  components: {
    "icicle.SceneInstance": { scene: `icicle.scene:${file}` },
    "icicle.Transform": transform,
    ...(parent && { "icicle.ChildOf": { parent } }),
  },
});
const sceneFile = (...entities: Scene["entities"]) =>
  json({
    format: "icicle.scene@1",
    components: Object.fromEntries(
      entities.flatMap(({ components }) => Object.keys(components).map((id) => [id, 1])),
    ),
    entities,
  });

/** A 2×2 Baked Texture of one `color`. */
const solid = (color: number[]) =>
  encodeBakedTexture({
    colorSpace: "srgb",
    usage: "atlas",
    sampler: "nearest-clamp",
    sourceSize: [2, 2],
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    width: 2,
    height: 2,
    levels: [new Uint8Array([color, color, color, color].flat())],
  });
const files: Record<string, Uint8Array> = {
  "orange.mesh": encodeBakedMesh({
    ...square,
    sections: [
      { material: "icicle.material:orange.material.json", firstCluster: 0, clusterCount: 1 },
    ],
  } satisfies BakedMesh),
  "orange.material.json": json({
    shadingModel: "icicle.pbr@1",
    params: { baseColorFactor: [1, 0.4, 0, 1] },
  }),
  "grey.imaterial": json({
    shadingModel: "icicle.pbr@2",
    params: { baseColorFactor: [0.5, 0.5, 0.5, 1] },
  }),
  "teal.material.json": json({
    shadingModel: "icicle.pbr@1",
    params: { baseColorFactor: [0.1, 0.6, 0.6, 1] },
  }),
  "painted.material.json": json({
    shadingModel: "icicle.unlit@1",
    params: { baseColorTexture: "icicle.texture:paint.texture" },
  }),
  "paint.texture": solid(red),
  // The orange square lying flat as a 4 m teal floor, and standing upright as a 2 m board 1 m above it.
  "board.scene.json": json({
    format: "icicle.scene@1",
    components: { "icicle.ChildOf": 1, "icicle.MeshRenderer": 1, "icicle.Transform": 1 },
    entities: [
      {
        id: "Floor",
        components: {
          "icicle.MeshRenderer": {
            mesh: "icicle.mesh:orange.mesh",
            material: "icicle.material:teal.material.json",
          },
          "icicle.Transform": { rotation: [-Math.SQRT1_2, 0, 0, Math.SQRT1_2], scale: [2, 2, 2] },
        },
      },
      {
        id: "Board",
        components: {
          "icicle.ChildOf": { parent: "Floor" },
          "icicle.MeshRenderer": { mesh: "icicle.mesh:orange.mesh" },
          "icicle.Transform": {
            translation: [0, 0, 1],
            rotation: [Math.SQRT1_2, 0, 0, Math.SQRT1_2],
            scale: [0.5, 0.5, 0.5],
          },
        },
      },
    ],
  }),
  "mesh-branch.scene.json": sceneFile(
    instance(
      "Board",
      "board.scene.json",
      { translation: [0.6, 0, 0], scale: [0.65, 0.65, 0.65] },
      "Hinge",
    ),
    {
      id: "Hinge",
      components: {
        "icicle.Transform": { rotation: [0, Math.SQRT1_2, 0, Math.SQRT1_2] },
      },
    },
  ),
  "nested-mesh.scene.json": sceneFile(
    instance("Left", "mesh-branch.scene.json", { translation: [-2.4, 0, 0] }),
    instance("Right", "mesh-branch.scene.json", {
      translation: [2.4, 0.75, -0.5],
      scale: [0.7, 0.7, 0.7],
      rotation: [0, -Math.SQRT1_2, 0, Math.SQRT1_2],
    }),
  ),
  "mixed.scene.json": sceneFile(
    instance("Meshes", "board.scene.json", {}),
    instance("Sprites", "sprites.scene.json", { translation: [10, 0, 0] }),
  ),
  "cycle-a.scene.json": sceneFile(instance("B", "cycle-b.scene.json", {})),
  "cycle-b.scene.json": sceneFile(instance("A", "cycle-a.scene.json", {})),
  "empty.scene.json": json({
    format: "icicle.scene@1",
    components: { "icicle.Transform": 1 },
    entities: [{ id: "Marker", components: { "icicle.Transform": {} } }],
  }),
  "sprites.scene.json": json({
    format: "icicle.scene@1",
    components: { "icicle.Sprite": 1, "icicle.Transform": 1 },
    entities: [
      {
        id: "Sign",
        components: {
          "icicle.Sprite": {
            texture: "icicle.texture:halves.texture",
            anchor: [0, 0],
            flags: 1,
            color: [0.5, 1, 1, 1],
          },
        },
      },
      {
        id: "Glow",
        components: {
          "icicle.Transform": { translation: [0.04, 0, 3] },
          "icicle.Sprite": {
            size: [0.02, 0.02],
            anchor: [0, 0],
            material: "icicle.material:ramp.material.json",
          },
        },
      },
    ],
  }),
  "sprites-branch.scene.json": sceneFile(
    instance("Signpost", "sprites.scene.json", { translation: [0.02, 0, 0] }, "Hinge"),
    {
      id: "Hinge",
      components: {
        "icicle.Transform": {
          rotation: [0, 0, Math.SQRT1_2, Math.SQRT1_2],
          scale: [2, 1, 1],
        },
      },
    },
  ),
  "nested-sprites.scene.json": sceneFile(
    instance("Left", "sprites-branch.scene.json", {}),
    instance("Right", "sprites-branch.scene.json", {
      translation: [0.09, 0.04, -3],
      scale: [2, 0.5, 1],
    }),
  ),
  "stacked-sprites.scene.json": json({
    format: "icicle.scene@1",
    components: { "icicle.Sprite": 1, "icicle.Sorting": 1, "icicle.Transform": 1 },
    resourceVersions: { "icicle.SortingLayers": 1 },
    resources: {
      "icicle.SortingLayers": [
        { name: "ground", axis: [1, 0, 0] },
        { name: "foreground", axis: [0, 0, 1] },
      ],
    },
    entities: [
      {
        id: "Front",
        components: {
          "icicle.Transform": { translation: [0.65, 0, -1] },
          "icicle.Sorting": { layer: 1, order: 1 },
          "icicle.Sprite": { size: [0.5, 0.5], color: [0, 1, 0, 1] },
        },
      },
      {
        id: "Cover",
        components: {
          "icicle.Transform": { translation: [0.65, 0, 1] },
          "icicle.Sorting": { layer: 1 },
          "icicle.Sprite": { size: [0.5, 0.5], color: [1, 1, 1, 1] },
        },
      },
      {
        id: "Right",
        components: {
          "icicle.Transform": { translation: [0.25, 0, -1] },
          "icicle.Sprite": { size: [1.5, 1], color: [1, 0, 0, 1] },
        },
      },
      {
        id: "Left",
        components: {
          "icicle.Transform": { translation: [-0.25, 0, 1] },
          "icicle.Sprite": { size: [1.5, 1], color: [0, 0, 1, 1] },
        },
      },
      {
        id: "Unsized",
        components: {
          "icicle.Transform": { translation: [100, 0, 0] },
          "icicle.Sprite": {},
        },
      },
    ],
  }),
  "ramp.material.json": json({ shadingModel: "acme.ramp@1", params: { ink: [1, 0.5, 0] } }),
  // 4×2, its left half red and its right half blue.
  "halves.texture": encodeBakedTexture({
    colorSpace: "srgb",
    usage: "atlas",
    sampler: "nearest-clamp",
    sourceSize: [4, 2],
    pixelsPerUnit: 100,
    anchor: [0.5, 0.5],
    width: 4,
    height: 2,
    levels: [new Uint8Array([red, red, blue, blue, red, red, blue, blue].flat())],
  }),
};

/** Inks the Sprite's texel times its tint, fading from transparent on the left; only 2D draws it. */
const ramp = defineShadingModel({
  id: "acme.ramp",
  version: 1,
  shader: {
    library: {
      name: "acme",
      edition: "2026_pre",
      modules: {
        "./ramp.wesl": /* wgsl */ `
import acme_ramp_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
struct Surface { color: vec4f }
fn surface(p: Params, i: SurfaceInput) -> Surface {
  return Surface(vec4f(p.ink * i.color.rgb, i.color.a * i.uv0.x));
}
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return s.color; }
`,
      },
    },
    module: "acme::ramp",
  },
  schema: { ink: vec3f },
  participates: (pass) => pass === "icicle.transparent2d",
});

/** An App with a drawable World in front of its window Camera, and Assets ready for Thumbnails. */
async function start({
  path2dOnly = false,
  plugins = [],
}: {
  path2dOnly?: boolean;
  plugins?: readonly Plugin[];
} = {}) {
  const written = new Map<string | undefined, RgbaImage>();
  const host: Host = {
    sharedMemory: false,
    threads: false,
    canBlock: false,
    coreBudget: 1,
    gpu: navigator.gpu,
    async writeImage(path, image) {
      written.set(path, image);
    },
  };
  const Files = definePlugin({
    name: "acme.files",
    build: (app) =>
      void app
        .add(AssetSourceKind, memoryAssetSource("acme.files", files))
        .add(ShadingModelKind, ramp),
  });
  const app = createApp({
    plugins: [InspectionPlugin, path2dOnly ? Path2dPlugin : RenderPlugins, Files, ...plugins],
    host,
    mode: "edit",
    configure: { "icicle.render": { width: 64, height: 64 } },
  });
  await app.start();
  const client = createInspectionClient(serveInspection(app));
  const { world, assets } = app;
  const clearColor = [0.02, 0.02, 0.05, 1] as const;
  if (path2dOnly) {
    world.spawn(...camera2d({ clearColor: [...clearColor] }));
    world.spawn([Sprite, { color: [0, 0, 1, 1], size: [0.3, 0.3] }], [Transform, {}]);
  } else {
    world.spawn(...camera3d({ clearColor: [...clearColor] }), [
      Transform,
      { translation: [0, 0, 3] },
    ]);
    world.spawn([MeshRenderer, { mesh: assets.load("icicle.mesh:orange.mesh") }], [Transform, {}]);
    assets.load("icicle.scene:board.scene.json");
  }
  for (const ref of [
    "icicle.material:teal.material.json",
    "icicle.texture:halves.texture",
    "icicle.material:ramp.material.json",
  ]) {
    assets.load(ref);
  }
  for (let i = 0; i < 2; i++) {
    await assets.settled();
    app.step(1 / 60);
  }
  await client.call("render.ready");
  app.step(1 / 60);
  return { app, client, written };
}

const golden = (name: string) => fileURLToPath(new URL(`golden/${name}.png`, import.meta.url));
const pixel = ({ width, data }: RgbaImage, x: number, y: number) => [
  ...data.subarray(4 * (y * width + x), 4 * (y * width + x + 1)),
];

test("a Path2d-only App frames a Scene's textured and shaded Sprites in its Thumbnail", async () => {
  const { app, client, written } = await start({ path2dOnly: true });
  try {
    const ref = "icicle.scene:sprites.scene.json";
    await client.call("asset.load", { ref });
    await app.assets.settled();
    app.step(0);
    const hash = await client.call("world.hash");
    const frame = (await client.call("render.screenshot", {})).pixelHash;

    const { path } = await client.call("render.thumbnail", { ref, size: 64 });
    const image = written.get(path) as RgbaImage;
    expect(pixel(image, 10, 32)).toEqual(blue);
    expect(pixel(image, 30, 32)).toEqual([188, 0, 0, 255]);
    expect(pixel(image, 55, 32)).toEqual([212, 155, 0, 168]);
    expect(pixel(image, 32, 10)).toEqual([0, 0, 0, 0]);
    expect(
      (await expectGolden(image, golden("thumbnail-scene-2d"), { threshold: 0, ratio: 0 })).status,
    ).toBe("match");

    expect(await client.call("world.hash")).toEqual(hash);
    expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
    app.step(0);
    expect(await client.call("world.hash")).toEqual(hash);
    expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  } finally {
    await app.dispose();
  }
});

test("render.thumbnail places two levels of Sprite Scene Instances and follows a deep Texture reload", async () => {
  const { app, client, written } = await start({ path2dOnly: true });
  try {
    const ref = "icicle.scene:nested-sprites.scene.json";
    const texture = "icicle.texture:halves.texture";
    await client.call("asset.load", { ref });
    await app.assets.settled();
    app.step(0);
    const hash = await client.call("world.hash");
    const frame = (await client.call("render.screenshot", {})).pixelHash;
    const thumbnail = () => client.call("render.thumbnail", { ref, size: 64 });

    const before = await thumbnail();
    const image = written.get(before.path) as RgbaImage;
    expect(pixel(image, 9, 52)).toEqual(blue);
    expect(pixel(image, 50, 46)).toEqual(blue);
    expect(pixel(image, 9, 32)).toEqual([188, 0, 0, 255]);
    expect(pixel(image, 50, 36)).toEqual([188, 0, 0, 255]);
    expect(pixel(image, 32, 32)).toEqual([0, 0, 0, 0]);
    expect(
      (await expectGolden(image, golden("thumbnail-scene-nested-2d"), { threshold: 0, ratio: 0 }))
        .status,
    ).toBe("match");
    expect(await thumbnail()).toMatchObject({ cached: true, pixelHash: before.pixelHash });

    await (app.world.resource(AssetsResource) as AssetStore).write("halves.texture", solid(green));
    await client.call("asset.reload", { ref: texture });
    await app.assets.settled();
    const meanwhile = await thumbnail();
    expect(meanwhile).not.toHaveProperty("cached");
    expect(meanwhile.pixelHash).toBe(before.pixelHash);
    app.step(0);
    const after = await thumbnail();
    expect(after).not.toHaveProperty("cached");
    expect(after.generation).toBe(before.generation);
    expect(after.pixelHash).not.toBe(before.pixelHash);
    const reloaded = written.get(after.path) as RgbaImage;
    expect(pixel(reloaded, 9, 52)).toEqual(green);

    expect(await client.call("world.hash")).toEqual(hash);
    expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
    app.step(0);
    expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  } finally {
    await app.dispose();
  }
});

test.each(["Sprite", "MeshRenderer"])(
  "a nested %s Thumbnail propagates through Required Transforms and stops at Entities without one",
  async (kind) => {
    const Pivot = tag("acme.Pivot", { requires: [Transform] });
    const Joint = tag("acme.Joint", { requires: [Pivot] });
    const Hierarchy = definePlugin({
      name: "acme.hierarchy",
      build: (app) => void app.add(ComponentKind, Pivot).add(ComponentKind, Joint),
    });
    const draw =
      kind === "Sprite"
        ? { size: [1, 1], color: [1, 0, 0, 1] }
        : { mesh: "icicle.mesh:orange.mesh" };
    const drawable = (id: string, x?: number): Scene["entities"][number] => ({
      id,
      components: {
        [`icicle.${kind}`]: draw,
        ...(x === undefined ? {} : { "icicle.Transform": { translation: [x, 0, 0] } }),
      },
    });
    const { app, client } = await start({ path2dOnly: kind === "Sprite", plugins: [Hierarchy] });
    const child = "leaf.scene.json";
    try {
      const store = app.world.resource(AssetsResource) as AssetStore;
      await store.write(child, sceneFile(drawable("Draw")));
      await store.write(
        "flat.scene.json",
        sceneFile(drawable("A", 0), drawable("B", 2), drawable("C", -8)),
      );
      await store.write(
        "hierarchy.scene.json",
        sceneFile(
          { id: "Far", components: { "icicle.Transform": { translation: [12, 0, 0] } } },
          {
            id: "TransformlessInstance",
            components: {
              "icicle.ChildOf": { parent: "Far" },
              "icicle.SceneInstance": { scene: `icicle.scene:${child}` },
            },
          },
          { id: "Group", components: { "icicle.ChildOf": { parent: "Far" } } },
          instance("UnderGroup", child, { translation: [2, 0, 0] }, "Group"),
          { id: "Near", components: { "icicle.Transform": { translation: [-6, 0, 0] } } },
          {
            id: "WithRequiredTransform",
            components: { "acme.Joint": {}, "icicle.ChildOf": { parent: "Near" } },
          },
          instance("UnderJoint", child, { translation: [-2, 0, 0] }, "WithRequiredTransform"),
        ),
      );
      const nested = "icicle.scene:hierarchy.scene.json";
      const flat = "icicle.scene:flat.scene.json";
      await client.call("asset.load", { ref: nested });
      await client.call("asset.load", { ref: flat });
      await app.assets.settled();
      app.step(0);
      const thumbnail = (ref: string) => client.call("render.thumbnail", { ref, size: 64 });
      expect((await thumbnail(nested)).pixelHash).toBe((await thumbnail(flat)).pixelHash);
    } finally {
      await app.dispose();
    }
  },
);

test("a Scene Thumbnail places a Sprite under a deep Hierarchy in any Scene Entity order", async () => {
  const { app, client } = await start({ path2dOnly: true });
  const depth = 12_000;
  const sprite = { size: [1, 1], color: [1, 0, 0, 1] };
  const marker = {
    id: "Marker",
    components: { "icicle.Sprite": { ...sprite, color: [0, 0, 1, 1] } },
  };
  const chain = Array.from({ length: depth }, (_, i): Scene["entities"][number] => ({
    id: `Parent${i}`,
    components:
      i + 1 === depth
        ? { "icicle.Transform": { translation: [2, 0, 0] } }
        : { "icicle.Transform": {}, "icicle.ChildOf": { parent: `Parent${i + 1}` } },
  }));
  try {
    const store = app.world.resource(AssetsResource) as AssetStore;
    await store.write(
      "deep.scene.json",
      sceneFile(
        marker,
        {
          id: "Draw",
          components: { "icicle.Sprite": sprite, "icicle.ChildOf": { parent: "Parent0" } },
        },
        ...chain,
      ),
    );
    await store.write(
      "flat.scene.json",
      sceneFile(marker, {
        id: "Draw",
        components: { "icicle.Sprite": sprite, "icicle.Transform": { translation: [2, 0, 0] } },
      }),
    );
    const flat = "icicle.scene:flat.scene.json";
    const deep = "icicle.scene:deep.scene.json";
    app.assets.load(flat);
    app.assets.load(deep);
    await app.assets.settled();
    app.step(0);
    const hash = worldHash(app.world).hash;
    const thumbnail = (ref: string) => client.call("render.thumbnail", { ref, size: 64 });
    expect((await thumbnail(deep)).pixelHash).toBe((await thumbnail(flat)).pixelHash);
    expect(worldHash(app.world).hash).toBe(hash);
  } finally {
    await app.dispose();
  }
});

test("a Sprite Scene Thumbnail uses the Scene's Sort Keys and frames Sprites with area", async () => {
  const { app, client, written } = await start({ path2dOnly: true });
  try {
    const ref = "icicle.scene:stacked-sprites.scene.json";
    await client.call("asset.load", { ref });
    await app.assets.settled();
    app.step(0);
    const { path } = await client.call("render.thumbnail", { ref, size: 32 });
    const image = written.get(path) as RgbaImage;
    expect(pixel(image, 6, 16)).toEqual(blue);
    expect(pixel(image, 16, 16)).toEqual(red);
    expect(pixel(image, 26, 16)).toEqual(green);
  } finally {
    await app.dispose();
  }
});

test("a Path2d-only App draws Material Thumbnails without changing its World or window frames", async () => {
  const { app, client, written } = await start({ path2dOnly: true });
  try {
    const hash = await client.call("world.hash");
    const frame = (await client.call("render.screenshot", {})).pixelHash;

    const ramp = await client.call("render.thumbnail", {
      ref: "icicle.material:ramp.material.json",
      size: 64,
    });
    expect(
      (
        await expectGolden(written.get(ramp.path) as RgbaImage, golden("thumbnail-material-2d"), {
          threshold: 0,
          ratio: 0,
        })
      ).status,
    ).toBe("match");

    const teal = await client.call("render.thumbnail", {
      ref: "icicle.material:teal.material.json",
      size: 64,
    });
    // The Sprite fills the image, including the corners outside a sphere's silhouette.
    expect(written.get(teal.path)?.data[3]).toBe(255);

    expect(await client.call("world.hash")).toEqual(hash);
    expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
    app.step(1 / 60);
    expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  } finally {
    await app.dispose();
  }
});

test("render.thumbnail draws a Mesh and a Material in a scene of their own, leaving the World, its hash and its frame as they were", async () => {
  const { app, client, written } = await start();
  const hash = worldHash(app.world).hash;
  const frame = (await client.call("render.screenshot", {})).pixelHash;

  const mesh = await client.call("render.thumbnail", { ref: "icicle.mesh:orange.mesh", size: 64 });
  expect(mesh).toMatchObject({ width: 64, height: 64 });
  const meshImage = written.get(mesh.path) as RgbaImage;
  expect((await expectGolden(meshImage, golden("thumbnail-mesh"))).status).toMatch(
    /^(match|updated)$/,
  );
  const material = await client.call("render.thumbnail", {
    ref: "icicle.material:teal.material.json",
    size: 64,
  });
  const materialImage = written.get(material.path) as RgbaImage;
  expect((await expectGolden(materialImage, golden("thumbnail-material"))).status).toMatch(
    /^(match|updated)$/,
  );

  expect(worldHash(app.world).hash).toBe(hash);
  expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  // Nor does the next frame the World renders show any of it.
  app.step(1 / 60);
  expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  await app.dispose();
});

test("render.thumbnail draws a whole Scene, each MeshRenderer where its hierarchy puts it, leaving the World, its hash and its frame as they were", async () => {
  const { app, client, written } = await start();
  const hash = worldHash(app.world).hash;
  const frame = (await client.call("render.screenshot", {})).pixelHash;

  const scene = await client.call("render.thumbnail", {
    ref: "icicle.scene:board.scene.json",
    size: 64,
  });
  const image = written.get(scene.path) as RgbaImage;
  expect(
    (await expectGolden(image, golden("thumbnail-scene"), { threshold: 0, ratio: 0 })).status,
  ).toBe("match");

  const ref = "icicle.scene:mixed.scene.json";
  await client.call("asset.load", { ref });
  await app.assets.settled();
  app.step(0);
  const mixed = await client.call("render.thumbnail", { ref, size: 64 });
  expect(mixed.pixelHash).toBe(scene.pixelHash);

  expect(worldHash(app.world).hash).toBe(hash);
  expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  app.step(1 / 60);
  expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  await app.dispose();
});

test("render.thumbnail frames the Meshes and Material overrides of two levels of Scene Instances", async () => {
  const { app, client, written } = await start();
  try {
    const ref = "icicle.scene:nested-mesh.scene.json";
    await client.call("asset.load", { ref });
    await app.assets.settled();
    app.step(0);
    const hash = await client.call("world.hash");
    const frame = (await client.call("render.screenshot", {})).pixelHash;
    const { geometry } = await client.call("render.residency", {});

    const { path } = await client.call("render.thumbnail", { ref, size: 64 });
    const image = written.get(path) as RgbaImage;
    expect(pixel(image, 16, 27)).toEqual([159, 105, 0, 255]);
    expect(pixel(image, 17, 35)).toEqual([39, 154, 157, 255]);
    expect(pixel(image, 51, 32)).toEqual([143, 93, 0, 255]);
    expect(pixel(image, 51, 39)).toEqual([38, 153, 157, 255]);
    expect(pixel(image, 32, 32)).toEqual([0, 0, 0, 0]);
    expect(
      (await expectGolden(image, golden("thumbnail-scene-nested-3d"), { threshold: 0, ratio: 0 }))
        .status,
    ).toBe("match");

    expect((await client.call("render.residency", {})).geometry).toEqual(geometry);
    expect(await client.call("world.hash")).toEqual(hash);
    expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
    app.step(0);
    expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  } finally {
    await app.dispose();
  }
});

test("render.thumbnail reports a pending Scene Instance dependency until its Scene takes effect", async () => {
  const ref = "icicle.scene:nested-mesh.scene.json";
  const child = "icicle.scene:mesh-branch.scene.json";
  const ready = Promise.withResolvers<void>();
  const DelayChild = definePlugin({
    name: "acme.delayChild",
    build: (app) =>
      void app.replace(AssetKindKind, SceneAssetKind.id, {
        ...SceneAssetKind,
        async decode(bytes, ctx) {
          if (ctx.path === "mesh-branch.scene.json") await ready.promise;
          return SceneAssetKind.decode(bytes, ctx);
        },
      }),
  });
  const { app, client, written } = await start({ plugins: [DelayChild] });
  try {
    await client.call("asset.load", { ref });
    await expect
      .poll(async () => {
        app.step(0);
        return client.call("asset.info", { ref });
      })
      .toMatchObject({ state: "ready", pending: false });
    const { generation } = await client.call("asset.info", { ref: child });
    await expect(client.call("render.thumbnail", { ref })).rejects.toMatchObject({
      kind: "icicle.thumbnail_pending",
      details: { waitingFor: [{ ref: child, generation }] },
    });

    ready.resolve();
    await app.assets.settled();
    app.step(0);
    const { path } = await client.call("render.thumbnail", { ref, size: 64 });
    expect(written.get(path)?.data.some((v, i) => i % 4 === 3 && v === 255)).toBe(true);
  } finally {
    ready.resolve();
    await app.dispose();
  }
});

test.each(["section", "whole-mesh", "section with an inline replacement"])(
  "a nested Mesh Thumbnail draws the %s Material through MaterialOverrides while the replacement is resident",
  async (base) => {
    const { app, client } = await start();
    const orange = "icicle.material:orange.material.json";
    const teal = "icicle.material:teal.material.json";
    const [from, to] = base === "whole-mesh" ? [teal, orange] : [orange, teal];
    const inline = base === "section with an inline replacement";
    const mesh = "icicle.mesh:orange.mesh";
    const board = (material: string): Scene["entities"][number] => ({
      id: "Board",
      components: { "icicle.MeshRenderer": { mesh, material } },
    });
    try {
      const store = app.world.resource(AssetsResource) as AssetStore;
      const entity = board(from);
      await store.write(
        "override.scene.json",
        sceneFile({
          ...entity,
          components: {
            "icicle.MeshRenderer": base === "whole-mesh" ? { mesh, material: from } : { mesh },
            "icicle.MaterialOverrides": {
              from: [from, ...Array(7).fill(null)],
              to: [
                inline
                  ? {
                      shadingModel: "icicle.pbr@1",
                      params: { baseColorFactor: [0.1, 0.6, 0.6, 1] },
                    }
                  : to,
                ...Array(7).fill(null),
              ],
            },
          },
        }),
      );
      await store.write(
        "nested-override.scene.json",
        sceneFile(instance("Nested", "override.scene.json", {})),
      );
      await store.write("from.scene.json", sceneFile(entity));
      await store.write("to.scene.json", sceneFile(board(to)));
      const load = async (name: string) => {
        const ref = `icicle.scene:${name}.scene.json`;
        await client.call("asset.load", { ref });
        return ref;
      };
      const [nested, fromScene, toScene] = await Promise.all([
        load("nested-override"),
        load("from"),
        load("to"),
      ]);
      await app.assets.settled();
      app.step(0);
      const thumbnail = (ref: string) => client.call("render.thumbnail", { ref, size: 64 });
      expect((await thumbnail(nested)).pixelHash).toBe((await thumbnail(toScene)).pixelHash);
      const fallback = await thumbnail(fromScene);
      const release = inline
        ? store.refs().find((ref) => ref.startsWith("icicle.material:#inline/"))
        : to;
      expect(release).toBeDefined();
      await client.call("asset.release", { ref: release as string });
      app.step(0);
      expect(await thumbnail(nested)).toMatchObject({ pixelHash: fallback.pixelHash });
    } finally {
      await app.dispose();
    }
  },
);

test("render.thumbnail reports a Scene Instance cycle", async () => {
  const { app, client } = await start({ path2dOnly: true });
  try {
    const ref = "icicle.scene:cycle-a.scene.json";
    await client.call("asset.load", { ref });
    await app.assets.settled();
    app.step(0);
    await expect(client.call("render.thumbnail", { ref })).rejects.toMatchObject({
      kind: "icicle.bad_state",
      message: expect.stringContaining(`Scene Instance references "${ref}" in its own ancestry.`),
    });
  } finally {
    await app.dispose();
  }
});

test("a pure Sprite Scene draws its inline Material independently and instances share the dependency across reloads", async () => {
  const { app, client, written } = await start({ path2dOnly: true });
  const ref = "icicle.scene:inline-sprite.scene.json";
  const sprite = {
    size: [1, 1],
    material: { shadingModel: "acme.ramp@1", params: { ink: [1, 0.5, 0] } },
  };
  const scene = sceneFile({ id: "InlineSprite", components: { "icicle.Sprite": sprite } });
  try {
    const store = app.world.resource(AssetsResource) as AssetStore;
    await store.write("inline-sprite.scene.json", scene);
    const handle = app.assets.load(ref);
    await app.assets.settled();
    app.step(0);
    const thumbnail = () => client.call("render.thumbnail", { ref, size: 64 });
    const view = await thumbnail();
    const image = written.get(view.path) as RgbaImage;
    expect(pixel(image, 50, 32)[3]).toBeGreaterThan(pixel(image, 10, 32)[3] as number);
    expect(app.assets.get(handle)).toEqual(JSON.parse(new TextDecoder().decode(scene)));

    const [material] = app.assets.dependsOn(handle) as [number];
    const initial = app.assets.info(material);
    expect(initial).toMatchObject({
      ref: expect.stringMatching(/^icicle\.material:#inline\//),
      state: "ready",
    });
    for (const sceneId of ["a", "b"]) {
      await client.call("world.spawn_entity", {
        sceneId,
        components: { "icicle.SceneInstance": { scene: ref } },
      });
    }
    app.step(0);
    await app.assets.settled();
    app.step(0);
    expect(app.assets.info(material)).toEqual(initial);
    for (const entity of ["a/InlineSprite", "b/InlineSprite"]) {
      const { components } = await client.call("world.get_components", { entity });
      expect(components["icicle.Sprite"]).toMatchObject({ material: initial.ref });
    }

    await client.call("asset.release", { ref: initial.ref });
    app.step(0);
    await expect(thumbnail()).rejects.toMatchObject({ kind: "icicle.bad_state" });

    await client.call("asset.reload", { ref });
    await client.call("asset.reload", { ref });
    await app.assets.settled();
    app.step(0);
    expect(app.assets.dependsOn(handle)).toEqual([material]);
    expect(app.assets.info(material)).toMatchObject({
      state: "ready",
      generation: initial.generation + 2,
    });
    expect(await thumbnail()).toMatchObject({ pixelHash: view.pixelHash });
  } finally {
    await app.dispose();
  }
});

test("a Scene with no drawable Entity has an empty Thumbnail", async () => {
  const { app, client, written } = await start();
  app.assets.load("icicle.scene:empty.scene.json");
  await app.assets.settled();
  app.step(1 / 60);
  const { path } = await client.call("render.thumbnail", {
    ref: "icicle.scene:empty.scene.json",
    size: 2,
  });
  expect(written.get(path)).toEqual({ width: 2, height: 2, data: new Uint8Array(16) });
  await app.dispose();
});

test("a Material only the 2D Render Path draws is drawn on a white Sprite filling its Thumbnail, leaving the World, its hash and its frame as they were", async () => {
  const { app, client, written } = await start();
  const hash = worldHash(app.world).hash;
  const frame = (await client.call("render.screenshot", {})).pixelHash;

  const material = await client.call("render.thumbnail", {
    ref: "icicle.material:ramp.material.json",
    size: 64,
  });
  const image = written.get(material.path) as RgbaImage;
  expect((await expectGolden(image, golden("thumbnail-material-2d"))).status).toMatch(
    /^(match|updated)$/,
  );

  expect(worldHash(app.world).hash).toBe(hash);
  expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  app.step(1 / 60);
  expect((await client.call("render.screenshot", {})).pixelHash).toBe(frame);
  await app.dispose();
});

test("one Registry replacement per kind draws Material and Scene Thumbnails for both Render Paths", async () => {
  const green = { width: 1, height: 1, data: new Uint8Array([0, 255, 0, 255]) };
  const Flat = definePlugin({
    name: "acme.flat",
    build(app) {
      for (const id of ["icicle.material", "icicle.scene"]) {
        app.replace(ThumbnailerKind, id, { id, draw: async () => green });
      }
    },
  });
  const { app, client, written } = await start({ plugins: [Flat] });
  try {
    const { entries } = await client.call("registry.report");
    for (const id of ["icicle.material", "icicle.scene"]) {
      expect(
        entries.filter((entry) => entry.kind === ThumbnailerKind.id && entry.id === id),
      ).toMatchObject([{ enabled: true, overriddenBy: Flat.name }]);
    }

    for (const ref of [
      "icicle.material:ramp.material.json",
      "icicle.material:teal.material.json",
      "icicle.scene:board.scene.json",
    ]) {
      const { path } = await client.call("render.thumbnail", { ref, size: 64 });
      expect(written.get(path)).toEqual(green);
    }
  } finally {
    await app.dispose();
  }
});

test("a resident Texture's Thumbnail is read from its source, since residency dropped its pixels", async () => {
  const { app, client, written } = await start();
  const { path } = await client.call("render.thumbnail", {
    ref: "icicle.texture:halves.texture",
    size: 2,
  });
  expect(written.get(path)).toEqual({
    width: 2,
    height: 1,
    data: new Uint8Array([...red, ...blue]),
  });
  await app.dispose();
});

test("Thumbnails asked for at once are each drawn as if alone", async () => {
  const { app, client, written } = await start();
  const [mesh, material] = await Promise.all([
    client.call("render.thumbnail", { ref: "icicle.mesh:orange.mesh", size: 64 }),
    client.call("render.thumbnail", { ref: "icicle.material:teal.material.json", size: 64 }),
  ]);
  const meshImage = written.get(mesh.path) as RgbaImage;
  expect((await expectGolden(meshImage, golden("thumbnail-mesh"))).status).toBe("match");
  const materialImage = written.get(material.path) as RgbaImage;
  expect((await expectGolden(materialImage, golden("thumbnail-material"))).status).toBe("match");
  await app.dispose();
});

test("a Material's Thumbnail shows its Texture anew once a reload of the Texture takes effect", async () => {
  const { app, client } = await start();
  const ref = "icicle.material:painted.material.json";
  app.assets.load(ref);
  const step = async () => {
    await app.assets.settled();
    app.step(1 / 60);
  };
  await step();
  await step();
  const before = await client.call("render.thumbnail", { ref, size: 16 });

  await (app.world.resource(AssetsResource) as AssetStore).write("paint.texture", solid(blue));
  app.assets.reload("icicle.texture:paint.texture");
  await app.assets.settled();
  // Until the reload takes effect, the Thumbnail shows the old Texture, and is not kept.
  const meanwhile = await client.call("render.thumbnail", { ref, size: 16 });
  expect(meanwhile.pixelHash).toBe(before.pixelHash);
  await step();
  const after = await client.call("render.thumbnail", { ref, size: 16 });
  expect(after).not.toHaveProperty("cached");
  expect(after.generation).toBe(before.generation);
  expect(after.pixelHash).not.toBe(before.pixelHash);
  await app.dispose();
});

test("a Material's Thumbnail drawn without a file shows the data asset.preview put in place of its file", async ({
  skip,
}) => {
  const { app, client } = await start();
  try {
    skip(
      !app.registry.entries(InspectionMethodKind).some((e) => e.id === "asset.preview"),
      "this App has no asset.preview yet",
    );
    const ref = "icicle.material:grey.imaterial";
    app.assets.load(ref);
    const step = async () => {
      await app.assets.settled();
      app.step(1 / 60);
    };
    await step();
    const draw = async () => {
      const { pixelHash, preview } = await client.call("render.thumbnail", {
        ref,
        size: 64,
        file: false,
        inline: "preview",
      });
      const image = decodePng(Uint8Array.from(atob(preview?.base64 ?? ""), (c) => c.charCodeAt(0)));
      return { pixelHash, center: pixel(image, 32, 32) };
    };
    const before = await draw();

    await client.call("asset.preview", {
      ref,
      json: { shadingModel: "icicle.pbr@2", params: { baseColorFactor: [1, 0, 0, 1] } },
    });
    await step();
    const after = await draw();
    expect(after.pixelHash).not.toBe(before.pixelHash);
    const [r = 0, g = 0, b = 0] = after.center;
    expect(r).toBeGreaterThan(2 * Math.max(g, b, 8));
  } finally {
    await app.dispose();
  }
});
