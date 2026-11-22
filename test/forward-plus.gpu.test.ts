import { fileURLToPath } from "node:url";
import { type CapabilityTier, createGpuSession, createRenderGraph } from "@icicle-engine/gpu";
import { compareImages, expectGolden, type RgbaImage } from "@icicle-engine/host-node";
import {
  type CameraView,
  compositeFeature,
  createForwardPlus,
  GeometryPool,
  InstancePool,
  type MeshData,
  pbrShadingModel,
  projectionMatrix,
  readMaterial,
  TexturePages,
  TextureTable,
  unlitShadingModel,
} from "@icicle-engine/render";
import { expect, test } from "vitest";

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

/** A unit sphere of 24 rings by 32 segments, counter-clockwise from outside. */
function sphere(): MeshData {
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
  return clustered(positions, positions, uvs, indices);
}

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

/** Two PBR spheres and an unlit one on a PBR floor, lit by the sun with its shadow. */
async function renderScene(tier: CapabilityTier): Promise<RgbaImage> {
  const session = await createGpuSession(navigator.gpu, { tier });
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
    shadowMapSize: 1024,
    shadowDistance: 20,
  });
  const material = (json: object) => forwardPlus.materials.add(readMaterial(json, models));
  const ball = geometry.add(sphere());
  const ground = geometry.add(floor());
  let entity = 0;
  const place = (mesh: typeof ball, at: Vec3, scale: number, slot: number) => {
    const first = instances.allocate(++entity, 1);
    instances.write(first, {
      world: [scale, 0, 0, at[0], 0, scale, 0, at[1], 0, 0, scale, at[2]],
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
  forwardPlus.lighting = { ...forwardPlus.lighting, sunDirection: [0.5, 1, 0.4] };

  const target = device.createTexture({
    size: [width, height],
    format: "rgba8unorm",
    usage: GPUTextureUsage.RENDER_ATTACHMENT | GPUTextureUsage.COPY_SRC,
  });
  views.views = [
    {
      id: "camera-1",
      camera: 1 as CameraView["camera"],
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
      compositeFeature(session, views),
      // The Render Path ends in Debug Draw, which RenderPlugin registers; here it draws nothing.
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
  expect((await expectGolden(t1, golden, { threshold: 0.05, ratio: 0.005 })).status).toMatch(
    /match|updated/,
  );
});
