import { fileURLToPath } from "node:url";
import type { JsonObject } from "@icicle-engine/core";
import {
  createApp,
  createInspectionClient,
  definePlugin,
  type Entity,
  f32,
  InspectionPlugin,
  memoryAssetSource,
  type Optional,
  serveInspection,
  Transform,
  tomlText,
} from "@icicle-engine/core";
import { type CapabilityTier, createGpuSession, createRenderGraph } from "@icicle-engine/gpu";
import { compareImages, expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import {
  type CameraView,
  camera3d,
  compositeFeature,
  createForwardPlus,
  defaultLighting,
  defineShadingModel,
  encodeBakedMesh,
  encodeOctahedral,
  GeometryPool,
  InstancePool,
  type MeshData,
  MeshRenderer,
  pbrShadingModel,
  projectionMatrix,
  Renderer,
  RenderPlugins,
  readMaterial,
  SceneLighting,
  TexturePages,
  TextureTable,
  ToonPlugin,
  unlitShadingModel,
  Visibility,
} from "@icicle-engine/render";
import { expect, test } from "vitest";
import { forwardPlusScene, square } from "../packages/render/src/test/forward-plus-scene.ts";
import { needT2 } from "./t2-gpu.ts";
import { gpuAt } from "./tier-gpu.ts";

type Vec3 = [number, number, number];

/** Cuts a triangle list into Clusters in order: at most 128 triangles and 256 vertices each. */
function clustered(
  positions: number[],
  normals: number[],
  uvs: number[],
  indices: number[],
): MeshData {
  const clusters: number[] = [];
  const slots: number[] = [];
  const triangles: number[] = [];
  for (let t = 0; t < indices.length / 3; ) {
    const local = new Map<number, number>();
    const first = { slots: slots.length, triangles: triangles.length };
    let count = 0;
    while (t < indices.length / 3 && count < 128) {
      const corners = indices.slice(3 * t, 3 * t + 3);
      if (local.size + corners.filter((v) => !local.has(v)).length > 256) break;
      for (const v of corners) {
        if (!local.has(v)) {
          local.set(v, local.size);
          slots.push(v);
        }
        triangles.push(local.get(v) as number);
      }
      count++;
      t++;
    }
    clusters.push(first.slots, first.triangles, local.size, count);
  }
  const vertices = positions.length / 3;
  const attributes = new Uint32Array(3 * vertices);
  for (let v = 0; v < vertices; v++) {
    new Float32Array(attributes.buffer, 12 * v, 2).set(uvs.slice(2 * v, 2 * v + 2));
    attributes[3 * v + 2] = 0xffffffff;
  }
  const lo = [0, 1, 2].map((a) => Math.min(...positions.filter((_, i) => i % 3 === a)));
  const hi = [0, 1, 2].map((a) => Math.max(...positions.filter((_, i) => i % 3 === a)));
  return {
    bounds: new Float32Array([...lo, ...hi]),
    sections: [{ firstCluster: 0, clusterCount: clusters.length / 4 }],
    clusters: new Uint32Array(clusters),
    clusterBounds: new Float32Array(2 * clusters.length),
    clusterVertices: new Uint32Array(slots),
    clusterTriangles: new Uint8Array(triangles),
    positions: new Float32Array(positions),
    // Tangents are unused without normal textures.
    normals: new Float32Array(
      Array.from({ length: vertices }, (_, v) => [
        ...normals.slice(3 * v, 3 * v + 3),
        1,
        0,
        0,
        1,
      ]).flat(),
    ),
    attributes,
  };
}

/**
 * A unit sphere of 24 rings by 32 segments, counter-clockwise from outside; `position` and
 * `normal` map each point of the unit sphere to its vertex's position and normal.
 */
function sphere(position = (p: Vec3) => p, normal = (p: Vec3) => p): MeshData {
  const positions: number[] = [];
  const uvs: number[] = [];
  const indices: number[] = [];
  const rings = 24;
  const segments = 32;
  for (let r = 0; r <= rings; r++) {
    const theta = (Math.PI * r) / rings;
    for (let s = 0; s <= segments; s++) {
      const phi = (2 * Math.PI * s) / segments;
      positions.push(
        Math.sin(theta) * Math.cos(phi),
        Math.cos(theta),
        -Math.sin(theta) * Math.sin(phi),
      );
      uvs.push(s / segments, r / rings);
    }
  }
  for (let r = 0; r < rings; r++) {
    for (let s = 0; s < segments; s++) {
      const a = r * (segments + 1) + s;
      const b = a + segments + 1;
      indices.push(a, b, a + 1, a + 1, b, b + 1);
    }
  }
  const points = Array.from(
    { length: positions.length / 3 },
    (_, v) => positions.slice(3 * v, 3 * v + 3) as Vec3,
  );
  return clustered(points.flatMap(position), points.flatMap(normal), uvs, indices);
}

/** The squashed sphere: scaled by `scale` along its own axes, then turned by `yaw` about Y. */
const squash = { at: [-0.7, 0.3, 2.3] as Vec3, scale: [0.75, 0.3, 0.5] as Vec3, yaw: 0.6 };
const turn = ([x, y, z]: Vec3): Vec3 => {
  const [c, s] = [Math.cos(squash.yaw), Math.sin(squash.yaw)];
  return [c * x + s * z, y, -s * x + c * z];
};

/** A 12 m square floor at y = 0 facing +Y. */
function floor(): MeshData {
  const positions = [-6, 0, 6, 6, 0, 6, 6, 0, -6, -6, 0, -6];
  return clustered(
    positions,
    [0, 1, 0, 0, 1, 0, 0, 1, 0, 0, 1, 0],
    [0, 1, 1, 1, 1, 0, 0, 0],
    [0, 1, 2, 0, 2, 3],
  );
}

/** A cube of edge 2 centered on the origin, a flat normal per face, with baked Outline Normals. */
function cube(): MeshData {
  const positions: number[] = [];
  const normals: number[] = [];
  const uvs: number[] = [];
  const indices: number[] = [];
  for (const axis of [0, 1, 2]) {
    for (const sign of [1, -1]) {
      const n = [0, 0, 0];
      n[axis] = sign;
      // u and v span the face so that u x v = n, counter-clockwise from outside.
      const u = [0, 0, 0];
      const v = [0, 0, 0];
      u[(axis + 1) % 3] = 1;
      v[(axis + 2) % 3] = sign;
      const first = positions.length / 3;
      for (const [a, b] of [
        [-1, -1],
        [1, -1],
        [1, 1],
        [-1, 1],
      ] as const) {
        positions.push(...n.map((c, i) => c + a * (u[i] as number) + b * (v[i] as number)));
        normals.push(...n);
        uvs.push((a + 1) / 2, (1 - b) / 2);
      }
      indices.push(first, first + 1, first + 2, first, first + 2, first + 3);
    }
  }
  // The faces around a corner average to the corner's own direction, as baking welds them.
  const outlineNormals = Uint32Array.from({ length: positions.length / 3 }, (_, v) =>
    encodeOctahedral(...(positions.slice(3 * v, 3 * v + 3) as Vec3)),
  );
  return { ...clustered(positions, normals, uvs, indices), outlineNormals };
}

/** World from view for a camera at `eye` looking at `at`, row-major 3x4. */
function lookAt(eye: Vec3, at: Vec3): number[] {
  const norm = (v: number[]) => v.map((c) => c / Math.hypot(...v));
  const cross = (a: number[], b: number[]) => [
    (a[1] as number) * (b[2] as number) - (a[2] as number) * (b[1] as number),
    (a[2] as number) * (b[0] as number) - (a[0] as number) * (b[2] as number),
    (a[0] as number) * (b[1] as number) - (a[1] as number) * (b[0] as number),
  ];
  const z = norm(eye.map((e, i) => e - (at[i] as number)));
  const x = norm(cross([0, 1, 0], z));
  const y = cross(z, x);
  return [0, 1, 2].flatMap((r) => [x[r], y[r], z[r], eye[r]] as number[]);
}

const width = 128;
const height = 96;

/**
 * Two PBR spheres, an unlit one and a squashed PBR one on a PBR floor, lit by the sun with its
 * shadow. The squashed one is the unit sphere under a non-uniform world matrix, or with
 * `baked`, an ellipsoid Mesh carrying its surface's own normals, placed without scale.
 */
async function renderScene(
  tier: CapabilityTier,
  squashed: "scaled" | "baked" = "scaled",
  gpu: GPU = navigator.gpu,
): Promise<RgbaImage> {
  const session = await createGpuSession(gpu, { tier });
  const { device } = session;
  const geometry = new GeometryPool(session);
  const instances = new InstancePool();
  const views: { views: CameraView[] } = { views: [] };
  const models = [pbrShadingModel, unlitShadingModel];
  const forwardPlus = createForwardPlus({
    session,
    models,
    geometry,
    instances,
    textures: new TextureTable(),
    pages: new TexturePages(session, {
      renderTargets: { format: "rgba8unorm", size: 1, layers: 1 },
      bindGroup: 1,
    }),
    views,
    frame: { lighting: { ...defaultLighting, sunDirection: [0.5, 1, 0.4] }, time: 0 },
    shadowMapSize: 1024,
    shadowDistance: 20,
  });
  const material = (json: object) => forwardPlus.materials.add(readMaterial(json, models));
  const ball = geometry.add(sphere());
  const ground = geometry.add(floor());
  let entity = 0;
  /** Places `mesh` at `at`, scaled by `scale`, or transformed by it as a row-major 3x3 matrix. */
  const place = (mesh: typeof ball, at: Vec3, scale: number | number[], slot: number) => {
    const m = typeof scale === "number" ? [scale, 0, 0, 0, scale, 0, 0, 0, scale] : scale;
    const first = instances.allocate(++entity, 1);
    instances.write(first, {
      world: [0, 1, 2].flatMap((r) => [...m.slice(3 * r, 3 * r + 3), at[r] as number]),
      bounds: mesh.bounds,
      firstCluster: mesh.sections[0]?.firstCluster ?? 0,
      clusterCount: mesh.sections[0]?.clusterCount ?? 0,
      material: slot,
      flags: 0,
      deformVertexBase: mesh.vertexBase,
      staticVertexBase: mesh.vertexBase,
      instanceData: 0,
    });
  };
  place(
    ground,
    [0, 0, 0],
    1,
    material({
      shadingModel: "icicle.pbr@1",
      params: { baseColorFactor: [0.6, 0.6, 0.6, 1], metallicFactor: 0, roughnessFactor: 0.9 },
    }),
  );
  place(
    ball,
    [0, 1, 0],
    1,
    material({
      shadingModel: "icicle.pbr@1",
      params: { baseColorFactor: [0.8, 0.1, 0.08, 1], metallicFactor: 0, roughnessFactor: 0.35 },
    }),
  );
  place(
    ball,
    [2.2, 0.7, -0.6],
    0.7,
    material({
      shadingModel: "icicle.pbr@1",
      params: { baseColorFactor: [1, 0.78, 0.34, 1], metallicFactor: 1, roughnessFactor: 0.3 },
    }),
  );
  place(
    ball,
    [-2, 0.5, 0.6],
    0.5,
    material({ shadingModel: "icicle.unlit@1", params: { baseColorFactor: [0.1, 0.6, 0.9, 1] } }),
  );
  const green = material({
    shadingModel: "icicle.pbr@1",
    params: { baseColorFactor: [0.2, 0.7, 0.3, 1], metallicFactor: 0, roughnessFactor: 0.4 },
  });
  if (squashed === "scaled") {
    // Column j of the matrix is axis j, scaled, then turned.
    const columns = [0, 1, 2].map((j) =>
      turn([0, 1, 2].map((i) => (i === j ? squash.scale[j] : 0)) as Vec3),
    );
    place(
      ball,
      squash.at,
      [0, 1, 2].flatMap((r) => columns.map((c) => c[r] as number)),
      green,
    );
  } else {
    // The ellipsoid's normal at the image of unit point p is turn(p / scale), its surface's gradient.
    const ellipsoid = geometry.add(
      sphere(
        (p) => turn(p.map((c, i) => c * (squash.scale[i] as number)) as Vec3),
        (p) => turn(p.map((c, i) => c / (squash.scale[i] as number)) as Vec3),
      ),
    );
    place(ellipsoid, squash.at, 1, green);
  }

  const target = device.createTexture({
    size: [width, height],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  views.views = [
    {
      id: "camera-1",
      camera: 1 as CameraView["camera"],
      window: "main",
      path: forwardPlus.path,
      target,
      order: 0,
      viewport: [0, 0, width, height],
      clearColor: [0.02, 0.02, 0.03, 1],
      layers: 1,
      projection: projectionMatrix(
        {
          kind: "perspective",
          fovY: Math.PI / 4,
          near: 0.1,
          far: 100,
          scaling: "pixelsPerUnit",
          pixelsPerUnit: 100,
          height: 10,
          matrix: [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1],
        },
        width,
        height,
      ),
      transform: lookAt([0, 3.2, 7.5], [0, 0.8, 0]),
    },
  ];
  const graph = createRenderGraph(session, {
    features: [
      ...forwardPlus.features,
      compositeFeature(session),
      // The Render Path includes upscaling and overlay features that RenderPlugin registers; here they draw nothing.
      { id: "icicle.motion_vectors", setup() {} },
      { id: "icicle.sky", setup() {} },
      { id: "icicle.upscale", setup() {} },
      { id: "icicle.view_mode", setup() {} },
      { id: "icicle.grid", setup() {} },
      { id: "icicle.highlight", setup() {} },
      { id: "icicle.debug_draw", setup() {} },
    ],
  });
  graph.render(views.views);
  await forwardPlus.ready();
  graph.render(views.views);

  const bytesPerRow = 4 * width;
  const readback = device.createBuffer({
    size: bytesPerRow * height,
    usage: GPUBufferUsage.COPY_DST | GPUBufferUsage.MAP_READ,
  });
  const encoder = device.createCommandEncoder();
  encoder.copyTextureToBuffer({ texture: target }, { buffer: readback, bytesPerRow }, [
    width,
    height,
  ]);
  device.queue.submit([encoder.finish()]);
  await readback.mapAsync(GPUMapMode.READ);
  const data = new Uint8Array(readback.getMappedRange().slice(0));
  device.destroy();
  return { width, height, data };
}

const golden = fileURLToPath(new URL("golden/forward-plus-pbr.png", import.meta.url));

test("a PBR scene renders as its Golden Image, the same at T1 and forced T0", async () => {
  const t1 = await renderScene("T1");
  const t0 = await renderScene("T0");

  expect(compareImages(t0, t1, { threshold: 1 / 255, ratio: 0 }).match).toBe(true);
  expect((await expectGolden(t1, golden)).status).toMatch(/^(match|updated)$/);
});

test("a non-uniformly scaled sphere is lit as the ellipsoid Mesh with its own normals", async () => {
  const scaled = await renderScene("T1", "scaled");
  const baked = await renderScene("T1", "baked");

  expect(compareImages(scaled, baked, { threshold: 1 / 255, ratio: 0 }).match).toBe(true);
});

test("the PBR scene renders the same at T2 as at T1", async () => {
  if (!(await needT2())) return;

  const t2 = await renderScene("T2", "scaled", navigator.gpu);
  const t1 = await renderScene("T1", "scaled", navigator.gpu);

  expect(compareImages(t2, t1, { threshold: 1 / 255, ratio: 0 }).match).toBe(true);
  expect((await expectGolden(t2, golden)).status).toBe("match");
});

const cutLibrary = {
  name: "acme",
  edition: "2026_pre",
  modules: {
    "./cut.wesl": `
import acme_cut_params::Params;
import icicle::shading::{SurfaceInput, LightSample};
struct Surface { color: vec3f }
fn surface(p: Params, i: SurfaceInput) -> Surface { return Surface(vec3f(p.level)); }
fn direct(s: Surface, l: LightSample, v: vec3f) -> vec3f { return vec3f(0.0); }
fn indirect(s: Surface, v: vec3f) -> vec3f { return vec3f(0.0); }
fn resolve(s: Surface, lit: vec3f, v: vec3f) -> vec4f { return vec4f(s.color, 1.0); }
@if(acme_cut_dither) fn coverage(p: Params, i: SurfaceInput) -> f32 { return fract(i.uv0.x * 8.0); }
@if(!acme_cut_dither) fn coverage(p: Params, i: SurfaceInput) -> f32 { return 1.0; }
`,
  },
};

/** Its one switch changes only the alpha-tested coverage, so its opaque Materials share one pipeline. */
const cut = defineShadingModel({
  id: "acme.cut",
  shader: { library: cutLibrary, module: "acme::cut" },
  schema: { level: f32 },
  switches: ["dither"],
  functions: ["coverage"],
});

test("at T2 adjacent Draw Buckets on one pipeline go out as one multi-draw, still counted per Draw Bucket", async () => {
  if (!(await needT2())) return;
  const opaque = async (tier: CapabilityTier) => {
    const s = await forwardPlusScene(navigator.gpu, tier, [cut], 16);
    for (const [x, level, dither] of [
      [-1, 0.25, false],
      [1, 0.75, true],
    ] as const) {
      const material = readMaterial(
        { shadingModel: "acme.cut@1", params: { level }, switches: { dither } },
        [cut],
      );
      s.add(square, s.forwardPlus.materials.add(material), x);
    }
    const pixels = await s.render();
    const pass = s.graph.snapshot().passes.find((p) => p.id === "camera-1/opaque");
    const ran = s.session.tier;
    s.session.device.destroy();
    // Red of the middle row, left and right of center: one square each.
    const red = (x: number) => pixels[4 * (8 * 16 + x)];
    return {
      ran,
      draws: pass?.draws,
      drawBuckets: pass?.drawBuckets,
      pixels,
      sides: [red(2), red(13)],
    };
  };

  const t2 = await opaque("T2");
  const t1 = await opaque("T1");

  const drawBuckets = {
    "icicle.opaque/acme.cut/opaque": 1,
    "icicle.opaque/acme.cut+dither/opaque": 1,
  };
  expect(t2).toMatchObject({ ran: "T2", draws: 1, drawBuckets });
  expect(t1).toMatchObject({ ran: "T1", draws: 2, drawBuckets });
  // Each square shows its own level, so the one multi-draw drew both Draw Buckets.
  const [left = 0, right = 0] = t2.sides;
  expect(left).toBeGreaterThan(0);
  expect(right).toBeGreaterThan(left);
  expect(t2.pixels).toEqual(t1.pixels);
});

test("at T2 Draw Buckets on one pipeline go out as one multi-draw even with another Shading Model's Draw Bucket numbered between them", async () => {
  if (!(await needT2())) return;
  const opaque = async (tier: CapabilityTier) => {
    const s = await forwardPlusScene(navigator.gpu, tier, [cut, pbrShadingModel], 16);
    // 0.8 m squares side by side; the middle one's Material brings its Draw Bucket second.
    const at = (x: number) => [0.4, 0, 0, x, 0, 0.4, 0, 0, 0, 0, 0.4, 0];
    const cutMaterial = (level: number, dither: boolean) =>
      s.forwardPlus.materials.add(
        readMaterial({ shadingModel: "acme.cut@1", params: { level }, switches: { dither } }, [
          cut,
        ]),
      );
    s.add(square, cutMaterial(0.25, false), at(-0.8));
    s.add(
      square,
      s.forwardPlus.materials.add(
        readMaterial({ shadingModel: "icicle.pbr@1" }, [pbrShadingModel]),
      ),
      at(0),
    );
    s.add(square, cutMaterial(0.75, true), at(0.8));
    const pixels = await s.render();
    const pass = s.graph.snapshot().passes.find((p) => p.id === "camera-1/opaque");
    const ran = s.session.tier;
    const opaqueBuckets = s.forwardPlus
      .drawBuckets()
      .map((b) => b.drawBucket)
      .filter((key) => key.startsWith("icicle.opaque/"));
    s.session.device.destroy();
    // Red of the middle row through each square.
    const red = (x: number) => pixels[4 * (8 * 16 + x)];
    return {
      ran,
      draws: pass?.draws,
      drawBuckets: pass?.drawBuckets,
      opaqueBuckets,
      pixels,
      squares: [red(3), red(8), red(13)],
    };
  };

  const t2 = await opaque("T2");
  const t1 = await opaque("T1");

  const opaqueBuckets = [
    "icicle.opaque/acme.cut/opaque",
    "icicle.opaque/icicle.pbr/opaque",
    "icicle.opaque/acme.cut+dither/opaque",
  ];
  const drawBuckets = Object.fromEntries(opaqueBuckets.map((key) => [key, 1]));
  expect(t2).toMatchObject({ ran: "T2", draws: 2, drawBuckets, opaqueBuckets });
  expect(t1).toMatchObject({ ran: "T1", draws: 3, drawBuckets, opaqueBuckets });
  // Each square shows its own Material, so the one multi-draw drew both acme.cut Draw Buckets.
  const [left = 0, middle = 0, right = 0] = t2.squares;
  expect(left).toBeGreaterThan(0);
  expect(middle).toBeGreaterThan(0);
  expect(right).toBeGreaterThan(left);
  expect(t2.pixels).toEqual(t1.pixels);
});

/** A Material file of `shadingModel` with `params`. */
const materialFile = (shadingModel: string, params: JsonObject) =>
  tomlText({ shadingModel, params });

const toonOutline = (
  base: number[],
  shade: number[],
  outline: number[],
  mode: string,
  width: number,
) =>
  materialFile("icicle.toon@1", {
    baseColorFactor: base,
    shadeColorFactor: shade,
    shadingToonyFactor: 0.95,
    outlineWidthMode: mode,
    outlineWidthFactor: width,
    outlineColorFactor: outline,
    outlineLightingMixFactor: 0.3,
  });

/** A Mesh file of `mesh`, its one Section drawn with the floor's Material unless overridden. */
const meshFile = (mesh: MeshData) =>
  encodeBakedMesh({
    ...mesh,
    sections: (mesh.sections as MeshData["sections"]).map((s) => ({
      ...s,
      material: "icicle.material:floor.material",
    })),
  });

/**
 * The Destination's 3D scene through the default render Plugins and the toon Plugin: on a PBR
 * floor, a PBR sphere, a toon sphere outlined in screen heights and a toon box outlined in
 * meters, whose shadow falls on the toon sphere; one sun with its cascade, hemisphere GI and
 * PBR Neutral, its Assets settled. Returns the App, an Inspection Client on it, a screenshot
 * function and the box.
 */
async function destinationApp(gpu: GPU) {
  const files = {
    "ball.mesh": meshFile(sphere()),
    "floor.mesh": meshFile(floor()),
    "box.mesh": meshFile(cube()),
    "floor.material": materialFile("icicle.pbr@1", {
      baseColorFactor: [0.6, 0.62, 0.6, 1],
      metallicFactor: 0,
      roughnessFactor: 0.9,
    }),
    "red.material": materialFile("icicle.pbr@1", {
      baseColorFactor: [0.8, 0.1, 0.08, 1],
      metallicFactor: 0,
      roughnessFactor: 0.35,
    }),
    // Shade hue far from the base hue, outlined 2 pixels wide.
    "peach.material": toonOutline(
      [0.95, 0.55, 0.4, 1],
      [0.35, 0.2, 0.6],
      [0.12, 0.06, 0.1],
      "screenCoordinates",
      0.0125,
    ),
    "sky.material": toonOutline(
      [0.35, 0.65, 0.95, 1],
      [0.15, 0.2, 0.5],
      [0.04, 0.06, 0.14],
      "worldCoordinates",
      0.06,
    ),
  };
  const Scene = definePlugin({
    name: "acme",
    requires: [RenderPlugins, ToonPlugin],
    register: [memoryAssetSource("acme.files", files)],
  });
  const images = new Map<string, RgbaImage>();
  const app = createApp({
    plugins: [InspectionPlugin, Scene],
    host: {
      sharedMemory: false,
      threads: false,
      canBlock: false,
      coreBudget: 1,
      gpu,
      writeImage: async (path, image) => void images.set(path, image),
    },
    configure: { "icicle.render": { width: 256, height: 160 } },
  });
  await app.start();
  const { world, assets } = app;
  const place = (
    mesh: string,
    material: string,
    translation: Vec3,
    scale: number,
    yaw = 0,
  ): Entity =>
    world.spawn(
      [
        MeshRenderer,
        {
          mesh: assets.load(`icicle.mesh:${mesh}.mesh`),
          material: assets.load(`icicle.material:${material}.material`),
        },
      ],
      [
        Transform,
        {
          translation,
          rotation: [0, Math.sin(yaw / 2), 0, Math.cos(yaw / 2)],
          scale: [scale, scale, scale],
        },
      ],
    );
  place("floor", "floor", [0, 0, 0], 1);
  place("ball", "red", [-2.2, 0.8, 0.2], 0.8);
  place("ball", "peach", [0, 1, 0.2], 1);
  const box = place("box", "sky", [2, 0.65, 0.8], 0.65, Math.PI / 5);
  // From (0, 3.2, 7.5), pitched down to look at (0, 0.8, 0).
  const pitch = -Math.atan2(2.4, 7.5);
  world.spawn(...camera3d({ clearColor: [0.42, 0.6, 0.85, 1] }), [
    Transform,
    { translation: [0, 3.2, 7.5], rotation: [Math.sin(pitch / 2), 0, 0, Math.cos(pitch / 2)] },
  ]);
  world.insertResource(SceneLighting, {
    sunDirection: [1, 0.6, 0.25],
    sunColor: [1.1, 1.06, 1],
    sky: [0.32, 0.36, 0.45],
    ground: [0.12, 0.1, 0.08],
  });
  const client = createInspectionClient(serveInspection(app));
  await assets.settled();
  const shot = async () => {
    const { path } = await client.call("render.screenshot", {});
    return images.get(path) as RgbaImage;
  };
  return { app, client, shot, box };
}

/** The Destination 3D scene's screenshot after one Step, and the tier it ran at. */
async function destinationScene(gpu: GPU): Promise<[RgbaImage, Optional<CapabilityTier>]> {
  const { app, shot } = await destinationApp(gpu);
  app.step(1 / 60);
  const image = await shot();
  const tier = app.world.resource(Renderer)?.session.tier;
  await app.dispose();
  return [image, tier];
}

test("the Destination 3D scene renders as its Golden Image, the same at T1 and forced T0", async () => {
  const [t1, t1Tier] = await destinationScene(gpuAt("T1"));
  const [t0, t0Tier] = await destinationScene(gpuAt("T0"));
  const golden = fileURLToPath(new URL("golden/destination-3d.png", import.meta.url));

  expect([t1Tier, t0Tier]).toEqual(["T1", "T0"]);
  expect(compareImages(t0, t1, { threshold: 1 / 255, ratio: 0 }).match).toBe(true);
  expect((await expectGolden(t1, golden)).status).toMatch(/^(match|updated)$/);
});

test("a Mesh hidden by Visibility or Render Hiding draws nothing, not its shadow nor its outline, cannot be picked or highlighted, and shown again draws as before", async () => {
  const { app, client, shot, box } = await destinationApp(navigator.gpu);
  const { world } = app;
  const frame = async () => {
    app.step(1 / 60);
    return shot();
  };
  const instances = async () =>
    (await client.call("perf.read", { names: ["icicle.render.instances"] })).counters[
      "icicle.render.instances"
    ];
  const same = (a: RgbaImage, b: RgbaImage) =>
    compareImages(a, b, { threshold: 1 / 255, ratio: 0 }).match;
  const shown = await frame();
  expect(await instances()).toBe(4);

  world.insert(box, Visibility, { mode: "hidden" });
  const hidden = await frame();
  expect(same(shown, hidden)).toBe(false);
  expect(await instances()).toBe(3);
  // The middle of the pixels that changed right of the toon sphere, where the box was.
  const covered: [number, number][] = [];
  for (let i = 0; i < hidden.width * hidden.height; i++) {
    const [x, y] = [i % hidden.width, Math.floor(i / hidden.width)];
    const differs = [0, 1, 2].some((c) => hidden.data[4 * i + c] !== shown.data[4 * i + c]);
    if (differs && x > hidden.width / 2 + 30) covered.push([x, y]);
  }
  const mid = (axis: 0 | 1) =>
    Math.round(covered.reduce((sum, p) => sum + p[axis], 0) / covered.length);
  const [x, y] = [mid(0), mid(1)];
  expect((await client.call("render.pick", { x, y }))?.entity).not.toBe(box);
  await client.call("render.set_highlight", { entities: [box], color: [1, 0, 1, 1] });
  expect(same(await frame(), hidden)).toBe(true);
  await client.call("render.set_highlight", { entities: [] });

  world.insert(box, Visibility, { mode: "inherited" });
  expect(same(await frame(), shown)).toBe(true);
  expect(await instances()).toBe(4);
  expect((await client.call("render.pick", { x, y }))?.entity).toBe(box);

  await client.call("render.set_hidden", { entities: [box] });
  expect(same(await frame(), hidden)).toBe(true);
  expect(await instances()).toBe(3);
  expect((await client.call("render.pick", { x, y }))?.entity).not.toBe(box);
  await client.call("render.set_hidden", { entities: [box], only: true });
  await frame();
  expect(await instances()).toBe(1);
  await client.call("render.set_hidden", { entities: [] });
  expect(same(await frame(), shown)).toBe(true);
  expect(await instances()).toBe(4);

  // Hidden, the frame is the one without the box at all: none of its shadow or outline is left.
  world.despawn(box);
  expect(same(await frame(), hidden)).toBe(true);
  await app.dispose();
});

test("the Destination 3D scene renders as its Golden Image at T2", async () => {
  if (!(await needT2())) return;

  const [t2, tier] = await destinationScene(navigator.gpu);
  const golden = fileURLToPath(new URL("golden/destination-3d.png", import.meta.url));

  expect(tier).toBe("T2");
  expect((await expectGolden(t2, golden)).status).toBe("match");
});
